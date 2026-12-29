using Ram.Core;

namespace Ram.Guard;

/// <summary>Settings for the separate, window-less guard process.</summary>
public sealed class GuardOptions
{
    public GuardOptions()
    {
    }

    public GuardOptions(RobloxConfig config, IRobloxProcesses processes)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        Processes = processes ?? throw new ArgumentNullException(nameof(processes));
    }

    public RobloxConfig Config { get; set; } = new();
    public string InstanceName { get; set; } = "RobloxAccountManager";
    public bool ProtectSharedStorage { get; set; }
    public IRobloxProcesses Processes { get; set; } = null!;
    public string? RobloxFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox");
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan IdleExit { get; set; } = TimeSpan.FromSeconds(20);
}
