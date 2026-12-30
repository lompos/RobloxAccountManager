using System.Diagnostics;
using System.IO;
using Ram.App.Services;
using Ram.Core;
using Ram.Guard;

namespace Ram.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--guard")) return RunGuard(args);

        using var instance = SingleInstance.TryAcquire(AppPaths.InstanceName);
        if (instance is null) return 0; // The running window was brought to the front.

        var app = new App(instance);
        app.InitializeComponent();
        return app.Run();
    }

    private static int RunGuard(string[] args)
    {
        try
        {
            var config = AppPaths.LoadRobloxConfig();
            return GuardHost.Run(new GuardOptions
            {
                Config = config,
                InstanceName = AppPaths.InstanceName,
                ProtectSharedStorage = !args.Contains("--no-storage-protection"),
                Processes = new RobloxProcesses(config),
            }, CancellationToken.None);
        }
        catch (Exception e)
        {
            AppLog.Error("guard", e);
            return 1;
        }
    }

    public static bool StartGuardProcess(bool protectSharedStorage)
    {
        // Any other program that loads this code would not know "--guard" and could start itself again without end.
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), typeof(Program).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("--guard");
            if (!protectSharedStorage) info.ArgumentList.Add("--no-storage-protection");
            using var process = Process.Start(info);
            return process is not null;
        }
        catch (Exception e)
        {
            AppLog.Error("guard-start", e);
            return false;
        }
    }
}
