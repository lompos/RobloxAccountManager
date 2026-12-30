using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Ram.Core;

namespace Ram.App.ViewModels;

/// <summary>One line of the account list.</summary>
public sealed partial class AccountRow : ObservableObject
{
    private AccountStateChange? _runtime;

    public AccountRow(Account account) => Account = account;

    public Account Account { get; private set; }
    public Guid Id => Account.Id;
    public string Title => Account.Alias.Length > 0 ? Account.Alias : Account.Username;
    public string Subtitle => Account.Alias.Length > 0 ? Account.Username
        : Account.DisplayName is { Length: > 0 } d && d != Account.Username ? d : "";
    public string Initial => Title.Length > 0 ? Title[..1].ToUpperInvariant() : "?";
    public string Notes => Account.Notes.ReplaceLineEndings(" ");
    public string GroupName { get; private set; } = "";
    public string LastPlayed => FormatAge(Account.LastLaunchedAt);

    [ObservableProperty]
    public partial ImageSource? Avatar { get; set; }

    public AccountStatus Status => _runtime?.Status switch
    {
        // Signed-in states always come from the stored account, so a fresh login shows immediately.
        null or AccountStatus.SignedIn or AccountStatus.NotSignedIn or AccountStatus.SessionExpired => BaseStatus,
        var s => s.Value,
    };

    private AccountStatus BaseStatus => !Account.HasSession ? AccountStatus.NotSignedIn
        : Account.SessionExpired ? AccountStatus.SessionExpired : AccountStatus.SignedIn;

    public bool IsRunning => Status is AccountStatus.ClientOpen or AccountStatus.InGame;
    public bool IsBusy => Status is AccountStatus.Queued or AccountStatus.Launching;
    public bool CanStop => IsRunning || IsBusy;
    public bool NeedsLogin => !CanStop && BaseStatus != AccountStatus.SignedIn;

    public string StatusText => Status switch
    {
        AccountStatus.NotSignedIn => L.T("Not signed in"),
        AccountStatus.SignedIn => L.T("Signed in"),
        AccountStatus.SessionExpired => L.T("Sign-in expired"),
        AccountStatus.Queued => L.T("Queued"),
        AccountStatus.Launching => L.T("Starting"),
        AccountStatus.ClientOpen => L.T("Roblox open"),
        AccountStatus.InGame => L.T("In game"),
        _ => L.T("Error"),
    };

    public string? StatusDetail => _runtime is { Message: { Length: > 0 } m } r && r.Status == Status
        ? r.Hint is { Length: > 0 } h ? $"{m} {h}" : m
        : null;

    public void Update(Account account, string groupName)
    {
        Account = account;
        GroupName = groupName;
        OnPropertyChanged(string.Empty);
    }

    public void SetRuntime(AccountStateChange? change)
    {
        _runtime = change;
        OnPropertyChanged(string.Empty);
    }

    public bool Matches(string search) => search.Length == 0
        || Account.Username.Contains(search, StringComparison.CurrentCultureIgnoreCase)
        || Account.Alias.Contains(search, StringComparison.CurrentCultureIgnoreCase)
        || Account.Notes.Contains(search, StringComparison.CurrentCultureIgnoreCase)
        || (Account.DisplayName?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false)
        || GroupName.Contains(search, StringComparison.CurrentCultureIgnoreCase);

    private static string FormatAge(DateTimeOffset? time)
    {
        if (time is null) return L.T("Never");
        var days = (DateTime.Today - time.Value.LocalDateTime.Date).Days;
        return days switch
        {
            <= 0 => L.F($"Today, {time.Value.LocalDateTime:HH:mm}"),
            1 => L.T("Yesterday"),
            < 30 => L.F($"{days} days ago"),
            _ => L.Date(time.Value.LocalDateTime),
        };
    }
}

public enum FilterKind { All, Playing, SignedIn, NeedsLogin, Error, Group }

/// <summary>Entry of the left side bar.</summary>
public sealed partial class FilterItem(FilterKind kind, string name, string icon, AccountGroup? group = null) : ObservableObject
{
    public FilterKind Kind { get; } = kind;
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    public AccountGroup? Group { get; } = group;

    [ObservableProperty]
    public partial int Count { get; set; }

    public bool Includes(AccountRow row) => Kind switch
    {
        FilterKind.All => true,
        FilterKind.Playing => row.IsRunning || row.IsBusy,
        FilterKind.SignedIn => row.Account is { HasSession: true, SessionExpired: false },
        FilterKind.NeedsLogin => row.Account is { HasSession: false } or { SessionExpired: true },
        FilterKind.Error => row.Status == AccountStatus.Error,
        _ => row.Account.GroupId == Group!.Id,
    };
}

public sealed record SortOption(string Name, Comparison<AccountRow> Compare);
