using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Ram.ClientLog;

/// <summary>Asks the Windows Restart Manager which process uses a file. This does not open or touch that process.</summary>
internal static class FileOwner
{
    private const int ErrorMoreData = 234;

    public static IReadOnlyList<int> Find(string path)
    {
        if (RmStartSession(out var session, 0, Guid.NewGuid().ToString("N")) != 0) return [];
        try
        {
            if (RmRegisterResources(session, 1, [path], 0, null, 0, null) != 0) return [];
            uint count = 0, reasons = 0;
            var result = RmGetList(session, out var needed, ref count, null, ref reasons);
            if (result != ErrorMoreData || needed == 0) return [];
            var processes = new ProcessInfo[needed + 2];
            count = (uint)processes.Length;
            if (RmGetList(session, out _, ref count, processes, ref reasons) != 0) return [];
            return [.. processes.Take((int)count).Select(p => p.Pid)];
        }
        finally { _ = RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public int Pid;
        public FILETIME StartTime;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public int ApplicationType;
        public uint Status;
        public uint SessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, string key);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] names, uint apps, ProcessInfo[]? applications, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? processes, ref uint reasons);
}
