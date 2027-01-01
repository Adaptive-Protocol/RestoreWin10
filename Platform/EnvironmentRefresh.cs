using System.Collections;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RestoreWin10;

/// <summary>
/// Keeps the environment that programs started from Start and the taskbar get up to date, as File Explorer does.
/// <para>A program gets its environment variables (PATH...) from the program that starts it. RestoreWin10's own were fixed
/// when it started, so a PATH edited in "Edit environment variables" reached programs started from it only after
/// RestoreWin10 restarted. When RestoreWin10 starts, and whenever Windows announces a change (WM_SETTINGCHANGE
/// "Environment", sent by the Environment Variables window, setx and installers), the variables Windows gives this account
/// are built again (CreateEnvironmentBlock, for this user, without RestoreWin10's own) and copied into this process.
/// Variables Windows never gave (this process's own) are left alone. Nothing is written anywhere else.</para>
/// <para>.NET reads the variables that can load code into a program (startup hooks, profiler, garbage collector) when the
/// program starts, so a changed environment cannot load anything into this process. It can into the helper and into programs
/// started later: startup hooks and DOTNET_ROOT are ignored there, the others are not (see the project file). Whoever can
/// set them already runs programs as this user.</para>
/// </summary>
static class EnvironmentRefresh
{
    static readonly object Gate = new();
    static Dictionary<string, string>? s_windows;   // what Windows gave this account when last asked
    static int s_queued;                            // 1 while a refresh is waiting to start: a burst of announcements reads once

    /// <summary>
    /// Notes the account's variables as they are now, brings this process's up to date once, and listens on
    /// <paramref name="listener"/>, a top-level window.
    /// </summary>
    public static void Start(Window listener)
    {
        lock (Gate) s_windows = Read();
        var src = HwndSource.FromHwnd(new WindowInteropHelper(listener).EnsureHandle());
        src?.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            // The sender waits for every window's answer: answer at once, read in the background.
            if (msg == 0x001A /* WM_SETTINGCHANGE */ && l != 0 &&
                string.Equals(Marshal.PtrToStringUni(l), "Environment", StringComparison.OrdinalIgnoreCase))
                Queue();
            return 0;
        });
        // The program that started RestoreWin10 may have had an older environment than the account's (the installer run from
        // the previous RestoreWin10, a terminal opened earlier, Task Scheduler): without this, that environment would be
        // handed on until Windows' next announcement.
        Queue();
    }

    /// <summary>One refresh on the thread pool; announcements that arrive before it starts are covered by it.</summary>
    static void Queue()
    {
        if (Interlocked.Exchange(ref s_queued, 1) == 0)
            ThreadPool.QueueUserWorkItem(_ => { Interlocked.Exchange(ref s_queued, 0); Refresh(); });
    }

    /// <summary>Builds the account's variables again and brings this process's up to date. Returns how many changed, or -1.</summary>
    public static int Refresh()
    {
        lock (Gate)
        {
            try
            {
                var now = Read();
                if (now == null) return -1;
                var changes = Changes(s_windows ?? new(), now, Current());
                foreach (var (name, value) in changes) Environment.SetEnvironmentVariable(name, value);
                s_windows = now;
                if (changes.Count > 0) AppEntry.ForgetCommands();   // a command typed into search is looked up on the new PATH
                return changes.Count;
            }
            catch (Exception ex) { CrashLog.Write("reading the environment again", ex); return -1; }
        }
    }

    /// <summary>
    /// What to set (or remove: value null) so that this process has every variable Windows now gives the account, with
    /// its value, and none that Windows gave <paramref name="before"/> and no longer gives. Variables Windows never gave
    /// (this process's own) are not touched.
    /// </summary>
    internal static List<(string Name, string? Value)> Changes(IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> now, IReadOnlyDictionary<string, string> current)
    {
        var list = new List<(string, string?)>();
        foreach (var (name, value) in now)
            if (!current.TryGetValue(name, out var have) || have != value) list.Add((name, value));
        foreach (var name in before.Keys)
            if (!now.ContainsKey(name) && current.ContainsKey(name)) list.Add((name, null));
        return list;
    }

    static Dictionary<string, string> Current()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) d[(string)e.Key] = e.Value as string ?? "";
        return d;
    }

    /// <summary>The variables Windows gives this account now (system, then the account's own, PATH joined), or null.</summary>
    internal static Dictionary<string, string>? Read()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY | TOKEN_DUPLICATE, out var token)) return null;
        try
        {
            if (!CreateEnvironmentBlock(out var block, token, false) || block == 0) return null;
            try { return Parse(block); }
            finally { DestroyEnvironmentBlock(block); }
        }
        finally { CloseHandle(token); }
    }

    /// <summary>"NAME=value\0...\0\0" into a dictionary; the per-drive entries ("=C:=C:\...") are left out.</summary>
    static Dictionary<string, string> Parse(nint block)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long at = 0;
        for (int n = 0; n < 4096 && at < (1 << 21); n++)
        {
            var s = Marshal.PtrToStringUni(block + (nint)(at * 2));
            if (string.IsNullOrEmpty(s)) break;
            int eq = s.IndexOf('=', 1);
            if (eq > 0 && s[0] != '=') d[s[..eq]] = s[(eq + 1)..];
            at += s.Length + 1;
        }
        return d;
    }

    const uint TOKEN_QUERY = 0x0008, TOKEN_DUPLICATE = 0x0002;
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out nint block, nint token, bool inherit);
    [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(nint block);
}
