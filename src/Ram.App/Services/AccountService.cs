using System.Collections.Concurrent;
using Ram.Core;

namespace Ram.App.Services;

/// <summary>
/// Single source of truth for accounts while the app runs. Holds immutable-by-convention snapshots:
/// every change clones, replaces and then saves. Safe to call from any thread.
/// </summary>
public sealed class AccountService(IAccountStore store) : ILaunchAccountSource
{
    private readonly ConcurrentDictionary<Guid, Account> _accounts = new();
    private readonly ConcurrentDictionary<Guid, RobloxSession> _sessions = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly object _changeLock = new();

    /// <summary>Raised on the thread that made the change.</summary>
    public event Action<Guid>? Changed;

    public AppSettings Settings { get; private set; } = new();
    public IAccountStore Store => store;
    public IReadOnlyCollection<Account> All => _accounts.Values.ToList();

    public Account? GetAccount(Guid accountId) => _accounts.TryGetValue(accountId, out var a) ? a.Clone() : null;

    public async Task LoadAsync()
    {
        Settings = await store.LoadDocumentAsync<AppSettings>(DocumentKeys.Settings) ?? new AppSettings();
        var accounts = await store.LoadAccountsAsync();
        _accounts.Clear();
        _sessions.Clear();
        foreach (var a in accounts) _accounts[a.Id] = a;
    }

    /// <summary>Drops everything readable from memory when the vault is locked.</summary>
    public void Clear()
    {
        _accounts.Clear();
        _sessions.Clear();
    }

    public Task SaveSettingsAsync() => store.SaveDocumentAsync(DocumentKeys.Settings, Settings);

    public async Task UpdateAsync(Guid id, Action<Account> change)
    {
        lock (_changeLock)
        {
            if (!_accounts.TryGetValue(id, out var current)) return;
            var next = current.Clone();
            change(next);
            _accounts[id] = next;
        }
        Changed?.Invoke(id);

        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Always save the newest state, so quick successive changes cannot be stored out of order.
            if (_accounts.TryGetValue(id, out var latest)) await store.SaveAccountAsync(latest.Clone()).ConfigureAwait(false);
        }
        finally { _saveLock.Release(); }
    }

    public async Task UpdateSecretsAsync(Guid id, Action<AccountSecrets> change)
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var hasPassword = false;
            var hasSession = false;
            await store.UpdateSecretsAsync(id, s =>
            {
                change(s);
                hasPassword = s.Password.Length > 0;
                hasSession = s.Session.Length > 0;
            }).ConfigureAwait(false);
            lock (_changeLock)
            {
                if (_accounts.TryGetValue(id, out var current))
                {
                    var next = current.Clone();
                    next.HasPassword = hasPassword;
                    next.HasSession = hasSession;
                    _accounts[id] = next;
                }
            }
        }
        finally { _saveLock.Release(); }
        Changed?.Invoke(id);
    }

    public async Task AddAsync(IReadOnlyList<(Account Account, AccountSecrets? Secrets)> items)
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var order = _accounts.IsEmpty ? 0 : _accounts.Values.Max(a => a.SortOrder) + 1;
            foreach (var (account, _) in items) account.SortOrder = order++;
            await store.SaveAccountsAsync(items).ConfigureAwait(false);
            foreach (var (account, _) in items) _accounts[account.Id] = account;
        }
        finally { _saveLock.Release(); }
    }

    public async Task DeleteAsync(IReadOnlyCollection<Guid> ids)
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await store.DeleteAccountsAsync(ids).ConfigureAwait(false);
            foreach (var id in ids)
            {
                _accounts.TryRemove(id, out _);
                _sessions.TryRemove(id, out _);
            }
        }
        finally { _saveLock.Release(); }
    }

    public async Task<RobloxSession> GetSessionAsync(Guid accountId, CancellationToken ct)
    {
        if (_sessions.TryGetValue(accountId, out var known)) return known;
        var secrets = await store.GetSecretsAsync(accountId, ct).ConfigureAwait(false);
        if (secrets.Session.Length == 0)
            throw new RamException(ErrorCode.SessionExpired, "Dieser Account ist nicht angemeldet.", "Rechtsklick auf den Account und „Anmelden“ wählen.");
        return _sessions.GetOrAdd(accountId, id => CreateSession(id, secrets.Session));
    }

    /// <summary>Stores a fresh login.</summary>
    public async Task SetSessionAsync(Guid id, string cookie, RobloxUser user)
    {
        await UpdateSecretsAsync(id, s => s.Session = cookie).ConfigureAwait(false);
        _sessions[id] = CreateSession(id, cookie);
        await UpdateAsync(id, a =>
        {
            a.Username = user.Name;
            a.DisplayName = user.DisplayName;
            a.RobloxUserId = user.Id;
            a.SessionExpired = false;
            a.LastValidatedAt = DateTimeOffset.UtcNow;
        }).ConfigureAwait(false);
    }

    public async Task RemoveSessionAsync(Guid id)
    {
        _sessions.TryRemove(id, out _);
        await UpdateSecretsAsync(id, s => s.Session = "").ConfigureAwait(false);
        await UpdateAsync(id, a => a.SessionExpired = false).ConfigureAwait(false);
    }

    public Task MarkExpiredAsync(Guid id)
    {
        _sessions.TryRemove(id, out _);
        return UpdateAsync(id, a => a.SessionExpired = true);
    }

    private RobloxSession CreateSession(Guid id, string cookie) =>
        new(id, cookie, renewed => UpdateSecretsAsync(id, s => s.Session = renewed));
}
