namespace Ram.Core;

public enum ErrorCode
{
    Unknown,
    NetworkUnavailable,
    RateLimited,
    SessionExpired,
    /// <summary>Roblox asks for a captcha or another verification.</summary>
    VerificationRequired,
    RobloxNotInstalled,
    /// <summary>A Roblox client owns the single-instance name, so a second client would close the first.</summary>
    MultiInstanceBlocked,
    ClientDidNotStart,
    ClientExited,
    InvalidTarget,
    PrivateServerUnavailable,
    /// <summary>Roblox answered in a way this version does not understand.</summary>
    RobloxChanged,
    VaultLocked,
    WrongPassword,
    StorageCorrupt,
    StorageUnavailable,
}

/// <summary>
/// The only exception type shown to users. Message = what happened, Hint = what to do about it (both translated through L).
/// Never put passwords, cookies, tickets, URLs with codes or response bodies into either text.
/// </summary>
public sealed class RamException : Exception
{
    public RamException(ErrorCode code, string message, string hint, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        Hint = hint;
    }

    public ErrorCode Code { get; }
    public string Hint { get; }
    /// <summary>Set for RateLimited when Roblox says how long to wait.</summary>
    public TimeSpan? RetryAfter { get; init; }
}
