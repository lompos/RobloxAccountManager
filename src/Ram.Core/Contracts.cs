namespace Ram.Core;

// ---------------------------------------------------------------- Storage

public enum VaultState { Uninitialized, Locked, Unlocked }

/// <summary>
/// Encrypted local storage. All methods are thread-safe and do their work off the calling thread.
/// Account objects returned are copies; change them and call Save to persist.
/// </summary>
public interface IAccountStore : IAsyncDisposable
{
    VaultState State { get; }
    bool HasMasterPassword { get; }
    /// <summary>Set when OpenAsync found a damaged database and restored a backup. Text for the user.</summary>
    string? RecoveryNotice { get; }

    /// <summary>Opens or creates the database. Without a master password the state is Unlocked afterwards.</summary>
    Task OpenAsync(CancellationToken ct = default);
    /// <summary>Returns false for a wrong password.</summary>
    Task<bool> UnlockAsync(string masterPassword, CancellationToken ct = default);
    /// <summary>Forgets the key. Only valid with a master password.</summary>
    void Lock();
    /// <summary>Sets, changes or (newPassword null) removes the master password. Throws WrongPassword.</summary>
    Task ChangeMasterPasswordAsync(string? currentPassword, string? newPassword, CancellationToken ct = default);

    Task<IReadOnlyList<Account>> LoadAccountsAsync(CancellationToken ct = default);
    Task<AccountSecrets> GetSecretsAsync(Guid accountId, CancellationToken ct = default);
    /// <summary>Saves list data only; secrets stay untouched.</summary>
    Task SaveAccountAsync(Account account, CancellationToken ct = default);
    /// <summary>One transaction: either everything is stored or nothing.</summary>
    Task SaveAccountsAsync(IReadOnlyList<(Account Account, AccountSecrets? Secrets)> items, CancellationToken ct = default);
    /// <summary>Atomic read-modify-write of the secrets of one account.</summary>
    Task UpdateSecretsAsync(Guid accountId, Action<AccountSecrets> change, CancellationToken ct = default);
    Task DeleteAccountsAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken ct = default);

    /// <summary>Stores any small object encrypted under a key (settings, groups, games, profiles).</summary>
    Task<T?> LoadDocumentAsync<T>(string key, CancellationToken ct = default) where T : class;
    Task SaveDocumentAsync<T>(string key, T value, CancellationToken ct = default) where T : class;

    /// <summary>Password-protected backup that also opens on another PC.</summary>
    Task ExportBackupAsync(string filePath, string password, CancellationToken ct = default);
    /// <summary>Adds accounts that do not exist yet (compared by username). Returns the number added.</summary>
    Task<int> ImportBackupAsync(string filePath, string password, CancellationToken ct = default);
}

public static class DocumentKeys
{
    public const string Settings = "settings";
    public const string Groups = "groups";
    public const string Games = "games";
    public const string Profiles = "profiles";
}

// ---------------------------------------------------------------- Import

public enum ImportField
{
    Ignore, G2GCodeId, Username, Password, CharacterId, SecretQuestion, SecretAnswer,
    FirstName, LastName, Country, DateOfBirth, Email, EmailPassword, AdditionalNote,
}

/// <summary>A parsed file. Every cell is the original text; nothing is ever converted to a number or date.</summary>
public sealed record CsvDocument(IReadOnlyList<string> Headers, IReadOnlyList<CsvRow> Rows, char Delimiter);

/// <param name="LineNumber">1-based line in the file where the row starts.</param>
/// <param name="Error">Description for the user when the row cannot be read, otherwise null.</param>
public sealed record CsvRow(int LineNumber, IReadOnlyList<string> Cells, string? Error)
{
    public override string ToString() => $"CsvRow(line {LineNumber})";
}

public enum ImportRowState { New, DuplicateInFile, AlreadyExists, Invalid }

public sealed class ImportRow
{
    public required int LineNumber { get; init; }
    public required ImportRowState State { get; init; }
    public string Username { get; init; } = "";
    /// <summary>Explanation for the user for every state except New.</summary>
    public string? Message { get; init; }
    /// <summary>Set for AlreadyExists.</summary>
    public Guid? ExistingAccountId { get; init; }
    public AccountSecrets Secrets { get; init; } = new();

    public override string ToString() => $"ImportRow(line {LineNumber}, {State})";
}

public sealed record ImportPreview(IReadOnlyList<ImportRow> Rows)
{
    public int NewCount => Rows.Count(r => r.State == ImportRowState.New);
    public int DuplicateCount => Rows.Count(r => r.State is ImportRowState.DuplicateInFile or ImportRowState.AlreadyExists);
    public int InvalidCount => Rows.Count(r => r.State == ImportRowState.Invalid);
}

public interface ICsvImporter
{
    Task<CsvDocument> ReadAsync(string filePath, CancellationToken ct = default);
    /// <summary>One entry per column. Null when the file does not have the exact known header, so the user must map columns.</summary>
    IReadOnlyList<ImportField>? DetectKnownFormat(CsvDocument document);
    /// <summary>Best guess by column name, for prefilling the manual mapping.</summary>
    IReadOnlyList<ImportField> SuggestMapping(CsvDocument document);
    ImportPreview BuildPreview(CsvDocument document, IReadOnlyList<ImportField> mapping, IReadOnlyCollection<Account> existing);
}

// ---------------------------------------------------------------- Roblox web

/// <summary>Session of one account. Roblox renews the cookie now and then; OnRenewed must persist the new value.</summary>
public sealed class RobloxSession(Guid accountId, string cookie, Func<string, Task>? onRenewed = null)
{
    private string _cookie = cookie;
    public Guid AccountId { get; } = accountId;
    public string Cookie => Volatile.Read(ref _cookie);

    public async Task RenewAsync(string newCookie)
    {
        if (string.IsNullOrEmpty(newCookie) || newCookie == Cookie) return;
        Volatile.Write(ref _cookie, newCookie);
        if (onRenewed is not null) await onRenewed(newCookie).ConfigureAwait(false);
    }

    public override string ToString() => $"RobloxSession({AccountId})";
}

public sealed record RobloxUser(long Id, string Name, string DisplayName);
public sealed record GameInfo(long UniverseId, long PlaceId, string Name, string? IconUrl, long Playing);
public sealed record ServerInfo(string JobId, int Playing, int MaxPlayers, int? Ping, double? Fps);
public sealed record ServerPage(IReadOnlyList<ServerInfo> Servers, string? NextCursor);
public enum PresenceKind { Offline, Website, InGame, InStudio, Unknown }
public sealed record UserPresence(long UserId, PresenceKind Kind, long? PlaceId, string? JobId);

/// <summary>All failures are thrown as RamException with a fitting ErrorCode.</summary>
public interface IRobloxApi
{
    /// <summary>Throws SessionExpired when the cookie is no longer valid.</summary>
    Task<RobloxUser> GetAuthenticatedUserAsync(RobloxSession session, CancellationToken ct = default);
    /// <summary>One-time ticket for a single client start. Never log or store it.</summary>
    Task<string> GetAuthTicketAsync(RobloxSession session, CancellationToken ct = default);
    /// <summary>Turns a ShareCode into PlaceId + LinkCode. Returns other targets unchanged.</summary>
    Task<LaunchTarget> ResolveTargetAsync(RobloxSession session, LaunchTarget target, CancellationToken ct = default);
    Task<IReadOnlyList<UserPresence>> GetPresenceAsync(RobloxSession session, IReadOnlyCollection<long> userIds, CancellationToken ct = default);
    Task<RobloxUser?> FindUserAsync(string username, CancellationToken ct = default);
    Task<IReadOnlyDictionary<long, string>> GetAvatarUrlsAsync(IReadOnlyCollection<long> userIds, CancellationToken ct = default);
    Task<GameInfo?> GetGameByPlaceAsync(long placeId, CancellationToken ct = default);
    Task<IReadOnlyList<GameInfo>> SearchGamesAsync(string query, CancellationToken ct = default);
    Task<ServerPage> GetServersAsync(long placeId, bool smallestFirst, string? cursor = null, CancellationToken ct = default);
}

public interface ILaunchTargetParser
{
    /// <summary>Accepts a place id, game link, private server link (old and new), roblox:// link, or place id plus JobId. Null = not recognised.</summary>
    LaunchTarget? Parse(string? text, string? jobId = null);
}

public interface ILaunchUriBuilder
{
    /// <summary>Contains the ticket: hand it to the client only, never log it.</summary>
    string Build(string ticket, LaunchTarget? target, long browserTrackerId, long launchTimeMs);
}

// ---------------------------------------------------------------- Launching

public enum GuardState
{
    /// <summary>Names are ours (or held by a compatible tool): parallel clients work.</summary>
    Active,
    /// <summary>Only a background Roblox process without a window is in the way; it can be closed safely.</summary>
    BlockedByTrayClient,
    /// <summary>A visible Roblox window owns the name; closing it needs the user's consent.</summary>
    BlockedByOpenClient,
    NotRunning,
}

/// <summary>Controls the separate guard process that keeps multi-instance working even if the main window is closed.</summary>
public interface IInstanceGuard
{
    GuardState GetState();
    /// <summary>Starts the guard if needed, closes tray-only clients and waits until the names are held.</summary>
    Task<GuardState> EnsureActiveAsync(CancellationToken ct = default);
    /// <summary>Closes every Roblox client that blocks the guard, including visible ones. Call only after the user agreed.</summary>
    Task<GuardState> CloseBlockingClientsAsync(CancellationToken ct = default);
}

public sealed record AccountStateChange(Guid AccountId, AccountStatus Status, string? Message = null, string? Hint = null);

/// <summary>What the launcher needs from the application. Implemented by the app.</summary>
public interface ILaunchAccountSource
{
    /// <summary>Copy of the current list data, or null if the account was deleted.</summary>
    Account? GetAccount(Guid accountId);
    /// <summary>Throws SessionExpired when no session is stored.</summary>
    Task<RobloxSession> GetSessionAsync(Guid accountId, CancellationToken ct);
    AppSettings Settings { get; }
}

/// <summary>Starts clients one after another, watches them and rejoins if wanted. Never throws for a single account; reports via StateChanged.</summary>
public interface ILaunchService : IAsyncDisposable
{
    /// <summary>Raised on a background thread.</summary>
    event Action<AccountStateChange>? StateChanged;
    /// <summary>Queues all accounts and returns immediately. target null = each account's DefaultTarget, otherwise the Roblox home screen.</summary>
    void Enqueue(IReadOnlyList<Guid> accountIds, LaunchTarget? target);
    /// <summary>Removes waiting accounts from the queue; running clients stay open.</summary>
    void CancelQueue();
    /// <summary>Closes the client of this account and stops rejoining until the next launch.</summary>
    Task StopAsync(Guid accountId);
    bool IsRunning(Guid accountId);
    /// <summary>Client process ids by account, for window arrangement and memory display.</summary>
    IReadOnlyDictionary<Guid, int> RunningClients { get; }
    /// <summary>Re-attaches to clients that were started before the app was restarted.</summary>
    Task RestoreAsync(CancellationToken ct = default);
}

// ---------------------------------------------------------------- Roblox processes

/// <param name="LaunchTimeMs">The launchtime value of the start URI; unique per launch and used to match process and account.</param>
public sealed record RobloxProcess(int Pid, DateTimeOffset StartedAt, bool HasVisibleWindow, bool IsTrayClient, long? LaunchTimeMs, long? BrowserTrackerId);

public interface IRobloxProcesses
{
    /// <summary>All running clients. Command lines contain tickets: only the parsed numbers may leave this method.</summary>
    IReadOnlyList<RobloxProcess> List();
    /// <summary>Hands the URI to the installed Roblox. Throws RobloxNotInstalled.</summary>
    void Start(string launchUri);
    /// <summary>Asks the window to close, ends the process after a short wait. Verifies the start time so a reused pid is never closed.</summary>
    Task CloseAsync(RobloxProcess process, CancellationToken ct = default);
}

public enum ClientSignal
{
    /// <summary>The client connected to a game server.</summary>
    Joined,
    /// <summary>The game moves the player to another place; the connection ends for a moment on purpose.</summary>
    Teleporting,
    /// <summary>The user left the game or closed the window.</summary>
    LeftByUser,
    /// <summary>The connection was lost or the server ended it.</summary>
    Disconnected,
}

/// <param name="PlaceId">Only for Joined.</param>
/// <param name="ReasonCode">Only for Disconnected, if Roblox gave one (for example 277).</param>
public sealed record ClientEvent(int Pid, ClientSignal Signal, long? PlaceId = null, int? ReasonCode = null);

/// <summary>Reads connection events from the local Roblox logs (read-only). Nothing else from the logs is kept.</summary>
public interface IClientLogWatcher
{
    /// <summary>New events since the last call, in order. Never throws; a client without readable log simply has no events.</summary>
    IReadOnlyList<ClientEvent> Poll(IReadOnlyCollection<RobloxProcess> clients);
    /// <summary>True when the log of this client was found, so its events can be trusted.</summary>
    bool IsWatching(int pid);
}
