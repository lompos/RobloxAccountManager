namespace Ram.Core;

public enum AccountStatus
{
    NotSignedIn,
    SignedIn,
    SessionExpired,
    Queued,
    Launching,
    /// <summary>Client window is open, but Roblox has not confirmed a game yet (home screen, captcha, loading).</summary>
    ClientOpen,
    InGame,
    Error,
}

/// <summary>Everything the account list needs. Contains no passwords and no session data.</summary>
public sealed class Account
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = "";
    public string Alias { get; set; } = "";
    public string Notes { get; set; } = "";
    public Guid? GroupId { get; set; }
    public long? RobloxUserId { get; set; }
    public string? DisplayName { get; set; }
    public string? AvatarUrl { get; set; }
    public bool HasPassword { get; set; }
    public bool HasSession { get; set; }
    public bool SessionExpired { get; set; }
    public int SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLaunchedAt { get; set; }
    public DateTimeOffset? LastValidatedAt { get; set; }
    /// <summary>Stable 13-digit id, sent with every launch of this account.</summary>
    public long BrowserTrackerId { get; set; } = Random.Shared.NextInt64(1_000_000_000_000, 9_999_999_999_999);
    /// <summary>Game this account joins when the user picks no other target.</summary>
    public LaunchTarget? DefaultTarget { get; set; }

    public Account Clone() => (Account)MemberwiseClone();
}

/// <summary>Sensitive data. Deliberately a class with a redacted ToString, so it can never end up in a log by accident.</summary>
public sealed class AccountSecrets
{
    public string Password { get; set; } = "";
    /// <summary>Value of the .ROBLOSECURITY cookie, or empty.</summary>
    public string Session { get; set; } = "";
    public string G2GCodeId { get; set; } = "";
    public string CharacterId { get; set; } = "";
    public string SecretQuestion { get; set; } = "";
    public string SecretAnswer { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Country { get; set; } = "";
    public string DateOfBirth { get; set; } = "";
    public string Email { get; set; } = "";
    public string EmailPassword { get; set; } = "";
    public string AdditionalNote { get; set; } = "";

    public override string ToString() => "AccountSecrets(***)";
}

public sealed class AccountGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
}

public enum LaunchTargetKind
{
    /// <summary>Any public server of a place.</summary>
    Place,
    /// <summary>One specific public server (JobId).</summary>
    Server,
    /// <summary>Private server through LinkCode (old link) or ShareCode (new roblox.com/share link).</summary>
    PrivateServer,
    /// <summary>Join the server a user is currently in.</summary>
    FollowUser,
}

public sealed record LaunchTarget
{
    public LaunchTargetKind Kind { get; init; }
    public long PlaceId { get; init; }
    public string? JobId { get; init; }
    public string? LinkCode { get; init; }
    public string? ShareCode { get; init; }
    public long? FollowUserId { get; init; }
    public string? DisplayName { get; init; }

    // Private server codes grant access, so they stay out of logs as well.
    public override string ToString() => $"{Kind} (Place {PlaceId})";
}

public sealed class GameEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public LaunchTarget Target { get; set; } = new();
    public string Name { get; set; } = "";
    public string? IconUrl { get; set; }
    public bool IsFavorite { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }
}

/// <summary>A saved combination of accounts and a game.</summary>
public sealed class LaunchProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public List<Guid> AccountIds { get; set; } = [];
    public LaunchTarget? Target { get; set; }
}

public sealed class AppSettings
{
    /// <summary>"System", "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";
    /// <summary>Minimum pause between two client starts.</summary>
    public int LaunchDelaySeconds { get; set; } = 8;
    /// <summary>Keep parallel clients from overwriting each other's shared login files.</summary>
    public bool ProtectSharedStorage { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    /// <summary>One switch for all accounts: rejoin after a lost connection.</summary>
    public bool AutoRejoin { get; set; } = true;
    public int RejoinDelaySeconds { get; set; } = 3;
    /// <summary>Failed attempts in a row before rejoining stops for an account.</summary>
    public int RejoinMaxAttempts { get; set; } = 5;
    /// <summary>Free the RAM of a Roblox client whenever it uses more than MemoryLimitMb.</summary>
    public bool LimitMemory { get; set; } = false;
    public int MemoryLimitMb { get; set; } = 1000;
    public bool LimitFps { get; set; } = false;
    public int FpsLimit { get; set; } = 30;
    /// <summary>All limits the app wrote since it was turned on, and the value of the user from before. Empty when the app changed nothing.</summary>
    public List<int> FpsWritten { get; set; } = [];
    public int? FpsBefore { get; set; }
    public double WindowWidth { get; set; } = 1240;
    public double WindowHeight { get; set; } = 780;
}
