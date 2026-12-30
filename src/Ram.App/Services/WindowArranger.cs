using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ram.App.Services;

/// <summary>Places game windows side by side. Only moves and resizes them from outside, like the user would with the mouse.</summary>
public static partial class WindowArranger
{
    /// <summary>Returns how many windows were placed. Slow windows can delay this, so call it off the UI thread.</summary>
    public static int Arrange(IEnumerable<int> processIds, System.Drawing.Rectangle area)
    {
        var windows = processIds.Order().Select(FindWindow).Where(h => h != 0).ToList();
        if (windows.Count == 0) return 0;
        var (columns, rows) = GridFor(windows.Count, area.Width, area.Height);
        foreach (var window in windows)
        {
            ShowWindow(window, Restore);
            // Without the "changing" message, the window is not asked for its minimum size and can become smaller than that.
            SetWindowPos(window, 0, area.X, area.Y, area.Width / columns, area.Height / rows, NoZOrder | NoActivate | NoSendChanging);
        }
        Thread.Sleep(SettleTime);
        for (var i = 0; i < windows.Count; i++)
        {
            // The game may still go back to a larger window. Then the windows overlap evenly instead of leaving the screen.
            GetWindowRect(windows[i], out var real);
            SetWindowPos(windows[i], 0,
                area.X + Offset(i % columns, columns, area.Width, real.Right - real.Left),
                area.Y + Offset(i / columns, rows, area.Height, real.Bottom - real.Top), 0, 0, NoZOrder | NoActivate | NoSize | NoSendChanging);
        }
        return windows.Count;
    }

    /// <summary>The grid whose cells come closest to the shape of a game window.</summary>
    public static (int Columns, int Rows) GridFor(int count, int width, int height) =>
        Enumerable.Range(1, count).Select(c => (Columns: c, Rows: (count + c - 1) / c))
            .MaxBy(g => Math.Min((double)width / g.Columns / 4, (double)height / g.Rows / 3));

    public static int Offset(int index, int cells, int total, int size) => cells <= 1 ? 0 : Math.Max(0, total - size) * index / (cells - 1);

    private static nint FindWindow(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var window = process.MainWindowHandle;
            return window != 0 && !IsHungAppWindow(window) ? window : 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return 0; // Closed in the meantime.
        }
    }

    private const int Restore = 9;
    private const uint NoSize = 0x1, NoZOrder = 0x4, NoActivate = 0x10, NoSendChanging = 0x400;
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(300);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);
}