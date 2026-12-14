using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace RestoreWin10;

/// <summary>
/// Windows' Control Panel items (Power Options, Device Manager...) and tasks ("Edit the system environment variables"),
/// read from Windows' own Control Panel folders in the user's language, so Start and taskbar search find them as Windows
/// 10's did.
/// <list type="bullet">
/// <item>The folders are read by a short-lived copy of RestoreWin10 started for that alone (<see cref="HelperSwitch"/>),
/// never inside the shell. Reading them can load code another program registered for its Control Panel entry; that code
/// then runs in the helper, which ends a moment later together with any program it started (its job), and a helper that
/// takes longer than 20 seconds is ended.</item>
/// <item>What the helper writes is data: every line is checked again here (<see cref="Parse"/>).</item>
/// <item>An entry is kept only in one of the two exact id forms (Launcher.IsControlPanelEntry), and only with a name of its
/// own. An item the folder names by a plain name ("...\Fonts") is kept in its id form when its folder object gives its
/// class id and that id form leads back to the same item; otherwise it is left out, and counted.</item>
/// <item>For its icon an entry gives only the file and index Windows names. The icon is read from that file as data, and
/// only from a file in the Windows or Program Files folders; any other entry shows Control Panel's own icon.</item>
/// <item>A task is opened by such a helper too (<see cref="OpenSwitch"/>). Windows does not parse a task's name back, so File
/// Explorer cannot be handed one; the helper finds the task in Windows' own list and runs it as Control Panel does.</item>
/// </list>
/// </summary>
static class ControlPanelIndex
{
    /// <summary>The helper's only argument (Program.Main).</summary>
    public const string HelperSwitch = "--control-panel-index";
    /// <summary>The opening helper's first argument; the second is the task (Program.Main).</summary>
    public const string OpenSwitch = "--control-panel-open";

    const string ItemsFolder = "::{21EC2020-3AEA-1069-A2DD-08002B30309D}";
    const string TasksFolder = "shell:::{ED7BA470-8E54-465E-825C-99712043E01C}";
    const string Header = "RestoreWin10 Control Panel index 1";
    const int HelperTimeoutMs = 20_000, GiveUpMs = 5_000, MaxChars = 1 << 20, MaxLine = 2048, MaxEntries = 4000, MaxDropped = 50;

    /// <summary>What a read found, and what it left out.</summary>
    public sealed class Result
    {
        public List<AppEntry> Entries { get; } = new();
        /// <summary>How many entries the two folders listed.</summary>
        public int Listed { get; set; }
        /// <summary>Entries the helper left out, each with the reason (no id form, no usable name...).</summary>
        public List<string> Dropped { get; } = new();
        /// <summary>Entries refused when checked again here, or listed twice.</summary>
        public int Refused { get; set; }
        /// <summary>Entries without an icon file of their own that may be read: they show Control Panel's icon.</summary>
        public int PlainIcons { get; set; }
        /// <summary>A folder that could not be opened or listed to the end, with Windows' error code.</summary>
        public List<string> Problems { get; } = new();
        /// <summary>Why nothing usable came back (the previous list then stays), or null.</summary>
        public string? Failure { get; init; }

        internal static Result Fail(string why) => new() { Failure = why };

        /// <summary>This read as a failure that keeps what it found out: the folders' problems with Windows' error codes, the
        /// entries left out, and the counts.</summary>
        internal Result AsFailure(string why)
        {
            var f = new Result { Failure = why, Listed = Listed, Refused = Refused, PlainIcons = PlainIcons };
            f.Problems.AddRange(Problems);
            f.Dropped.AddRange(Dropped);
            return f;
        }

        public string Counts => $"{Listed} listed, {Entries.Count} kept, {Dropped.Count} left out, {Refused} refused, {PlainIcons} with Control Panel's icon";
    }

    // ---------- the shell's side ----------

    /// <summary>
    /// Runs the helper and reads what it writes (on a background thread: this waits for another program). Never throws;
    /// a failure comes back in <see cref="Result.Failure"/>.
    /// </summary>
    public static Result Load() => Run(HelperTimeoutMs, GiveUpMs, HelperSwitch);

#if DEV_BUILD
    /// <summary>Self-test only: the helper also starts a program that runs on for half a minute, as Control Panel code might.</summary>
    internal const string StartChildTest = "--start-child-test";
    internal static Result LoadWithChildTest() => Run(HelperTimeoutMs, GiveUpMs, HelperSwitch, StartChildTest);

    /// <summary>
    /// Self-test only: the helper gives this process a copy of its output (something outside the helper holding it open),
    /// writes nothing and waits to be ended: here after 1.5 seconds, and the read is given up 1 second later.
    /// </summary>
    internal const string HoldOutputTest = "--hold-output-test";
    internal static Result LoadWithHeldOutputTest() =>
        Run(1500, 1000, HelperSwitch, HoldOutputTest, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
#endif

    /// <summary>
    /// Starts the helper with <paramref name="args"/> and reads its answer. The helper is ended (with everything it started)
    /// after <paramref name="timeoutMs"/>; should its output still be held open by anything else, the read is given up
    /// <paramref name="giveUpMs"/> later, so a read always ends and search can read the list again later.
    /// </summary>
    static Result Run(int timeoutMs, int giveUpMs, params string[] args)
    {
        var exe = Environment.ProcessPath;
        if (exe == null || !Path.IsPathFullyQualified(exe) || !File.Exists(exe)) return Result.Fail("RestoreWin10's own file was not found");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = new UTF8Encoding(false), WorkingDirectory = Launcher.System32,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return Result.Fail("the helper did not start");
            using var reading = new ReadGuard();
            int timedOut = 0;
            // Ending the helper (and so everything it started) closes its output, which ends the read below.
            using (new Timer(_ => { Interlocked.Exchange(ref timedOut, 1); End(p); }, null, timeoutMs, Timeout.Infinite))
            using (new Timer(_ => reading.GiveUp(), null, timeoutMs + giveUpMs, Timeout.Infinite))
            {
                var text = new StringBuilder();
                var buf = new char[8192];
                try
                {
                    int n;
                    while ((n = reading.Read(p.StandardOutput, buf)) > 0)
                    {
                        if (text.Length + n > MaxChars) { End(p); return Result.Fail("the helper wrote more than a Control Panel list and was ended"); }
                        text.Append(buf, 0, n);
                    }
                }
                catch (Exception) when (reading.GivenUp)
                {
                    return Result.Fail("the helper's output stayed open after it was ended, and the read was given up");
                }
                finally { reading.Done(); }
                if (!p.WaitForExit(5000)) End(p);   // its output ended but it did not: it is not left running
                if (Volatile.Read(ref timedOut) == 1) return Result.Fail($"the helper took longer than {timeoutMs / 1000} seconds and was ended");
                return Parse(text.ToString());
            }
        }
        catch (Exception ex) { return Result.Fail("the helper could not be run: " + ex.Message); }
    }

    static void End(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    /// <summary>
    /// Lets a timer give up a read that is waiting on the thread that made this (CancelSynchronousIo). The helper's output
    /// ends when every holder of it has closed it; ending the helper closes its own copy and those of what it started, but
    /// not one that something else may hold.
    /// </summary>
    sealed class ReadGuard : IDisposable
    {
        readonly nint _thread = OpenThread(THREAD_TERMINATE, false, GetCurrentThreadId());
        readonly object _gate = new();
        bool _reading = true;
        volatile bool _givenUp;

        public bool GivenUp => _givenUp;

        public int Read(StreamReader r, char[] buf) => _givenUp ? throw new OperationCanceledException() : r.Read(buf, 0, buf.Length);

        /// <summary>Cancels the read again and again until it has ended: a cancel just before the read starts finds nothing.</summary>
        public void GiveUp()
        {
            _givenUp = true;
            for (int i = 0; i < 100; i++)   // 5 seconds at most
            {
                lock (_gate)
                {
                    if (!_reading) return;
                    if (_thread != 0) CancelSynchronousIo(_thread);
                }
                Thread.Sleep(50);
            }
        }

        /// <summary>The read has ended: nothing is cancelled on this thread from now on.</summary>
        public void Done() { lock (_gate) _reading = false; }

        public void Dispose()
        {
            Done();
            if (_thread != 0) CloseHandle(_thread);
        }
    }

    /// <summary>
    /// The helper's output, checked line by line: a header, then "P" (a folder's problem), "D" (an entry left out), "E"
    /// (name, path, icon), "N" (how many were listed) and "END". Anything else, a missing header or end, or more than
    /// <see cref="MaxEntries"/> entries fails the whole read. Each entry's name, path and icon are checked again.
    /// </summary>
    internal static Result Parse(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length < 3 || lines[0] != Header) return Result.Fail("the helper's answer was not understood");
        var r = new Result();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool end = false;
        foreach (var line in lines.Skip(1))
        {
            if (end) { if (line.Length == 0) continue; return Result.Fail("the helper's answer went on after its end"); }
            if (line.Length > MaxLine) return Result.Fail("the helper's answer had an overlong line");
            var f = line.Split('\t');
            switch (f[0])
            {
                case "END" when f.Length == 1: end = true; break;
                case "N" when f.Length == 2 && int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out int listed): r.Listed = listed; break;
                case "P" when f.Length == 2: if (r.Problems.Count < MaxDropped) r.Problems.Add(f[1]); break;
                case "D" when f.Length == 2: if (r.Dropped.Count < MaxDropped) r.Dropped.Add(f[1]); break;
                case "E" when f.Length == 4:
                    if (r.Entries.Count >= MaxEntries) return Result.Fail("the helper listed more entries than Control Panel has");
                    if (NameOk(f[1]) && Launcher.IsControlPanelEntry(f[2]) && seen.Add(f[2]))
                    {
                        var icon = IconSourceAllowed(f[3]) ? f[3] : null;
                        if (icon == null) r.PlainIcons++;
                        r.Entries.Add(new AppEntry { Name = f[1], Path = f[2], IconSource = icon });
                    }
                    else r.Refused++;
                    break;
                default: return Result.Fail("the helper's answer was not understood");
            }
        }
        if (!end) return Result.Fail("the helper's answer was cut short");
        if (r.Entries.Count == 0) return r.AsFailure("no Control Panel entries came back");
        return r;
    }

    static bool NameOk(string? name) => name is { Length: > 0 and < 200 } && !name.Any(char.IsControl) && !IsId(name);

    /// <summary>
    /// Whether a "name" is in fact an id. An entry without a name of its own comes back named by its parsing path
    /// ("::{21EC2020-...}\::{38A98528-...}"): there is nothing in it to search for, and its id would match "a" or "b".
    /// </summary>
    internal static bool IsId(string? name) =>
        name != null && (name.Contains("::{", StringComparison.Ordinal) || (name.Length == 38 && Launcher.IsBracedGuid(name)));

    /// <summary>
    /// "file,index" for an icon RestoreWin10 may read: a local file that exists in the Windows or Program Files folders
    /// ("..\" resolved first). Never a network or mapped drive, never another folder: those get Control Panel's icon.
    /// </summary>
    internal static bool IconSourceAllowed(string? source) =>
        SplitIconSource(source) is { } s && IconFileAllowed(s.File) && File.Exists(s.File);

    /// <summary>The folder rule of <see cref="IconSourceAllowed"/> alone (no file access): checked again before every read.</summary>
    internal static bool IconFileAllowed(string file)
    {
        if (!Launcher.IsLocalPath(file)) return false;
        string full;
        try { full = Path.GetFullPath(file); } catch { return false; }
        return full.Equals(file, StringComparison.OrdinalIgnoreCase) &&
               TrustedFolders.Any(d => full.StartsWith(d, StringComparison.OrdinalIgnoreCase));
    }

    static readonly string[] TrustedFolders =
        new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(d => d.Length > 3).Select(d => d.TrimEnd('\\') + "\\").ToArray();

    /// <summary>"C:\Windows\System32\sysdm.cpl,-6" into its file and index (the index in invariant digits), or null.</summary>
    internal static (string File, int Index)? SplitIconSource(string? source)
    {
        int comma = source?.LastIndexOf(',') ?? -1;
        return comma > 0 && int.TryParse(source!.AsSpan(comma + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int index)
            ? (source![..comma], index) : null;
    }

    // ---------- the helper's side ----------

    /// <summary>
    /// The helper's whole run, from Program.Main before WPF loads: reads both folders and writes what it found to its
    /// standard output (UTF-8). A fault in someone else's Control Panel code ends the helper without an error box.
    /// </summary>
    public static int RunHelper(bool startChild = false, int holdOutputIn = 0)
    {
        SetErrorMode(0x0001 | 0x0002 | 0x8000);   // SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX
        // The output pipe stays this process's own. .NET starts programs with handle inheritance on, so a program that
        // Control Panel code started from here would otherwise hold the pipe open and keep the shell's read waiting.
        SetHandleInformation(GetStdHandle(STD_OUTPUT_HANDLE), HANDLE_FLAG_INHERIT, 0);
        string? jobProblem = EndWithThisProcess();
        try
        {
#if DEV_BUILD
            if (startChild)
                Process.Start(new ProcessStartInfo(Launcher.Sys("PING.EXE")) { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "-n", "30", "127.0.0.1" } })?.Dispose();
            if (holdOutputIn > 0)
            {
                // A copy of this output for the reading process, as if something outside the helper held it open; nothing is
                // written, and the helper waits to be ended.
                var reader = OpenProcess(PROCESS_DUP_HANDLE, false, (uint)holdOutputIn);
                DuplicateHandle(GetCurrentProcess(), GetStdHandle(STD_OUTPUT_HANDLE), reader, out _, 0, false, DUPLICATE_SAME_ACCESS);
                Thread.Sleep(Timeout.Infinite);
            }
#endif
            var r = ReadHere();
            if (jobProblem != null) r.Problems.Add(jobProblem);
            using var w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n" };
            w.WriteLine(Header);
            foreach (var p in r.Problems) w.WriteLine("P\t" + OneLine(p));
            foreach (var d in r.Dropped.Take(MaxDropped)) w.WriteLine("D\t" + OneLine(d));
            foreach (var a in r.Entries) w.WriteLine($"E\t{a.Name}\t{a.Path}\t{a.IconSource}");
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"N\t{r.Listed}"));
            w.WriteLine("END");
            return 0;
        }
        catch { return 1; }
    }

    /// <summary>
    /// Puts this process in a job of its own that ends every program in it once its last handle is closed. That handle is
    /// never closed here, so the job ends when the helper exits or is ended, and with it whatever Control Panel code started
    /// from the helper (a window an applet opened does not stay behind). Tidiness, not a security boundary: code running
    /// here could still ask another program to start something. Returns why it could not be done (the read goes on, and the
    /// shell notes it), or null.
    /// </summary>
    static string? EndWithThisProcess()
    {
        var job = CreateJobObject(0, null);   // no security attributes: the handle is not inherited, so nothing else keeps the job
        if (job == 0) return $"job: none could be made (error {Marshal.GetLastPInvokeError()})";
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()) ||
            !AssignProcessToJobObject(job, GetCurrentProcess()))
            return $"job: programs started while reading would not end with the helper (error {Marshal.GetLastPInvokeError()})";
        return null;
    }

    // ---------- opening a task: the shell's side, then the helper's ----------

    /// <summary>
    /// Opens a Control Panel task (Launcher.ControlPanel): starts the helper that finds and runs it (<see cref="RunOpener"/>)
    /// and does not wait for it. Returns whether the helper was started.
    /// </summary>
    public static bool Open(string entry)
    {
        var exe = Environment.ProcessPath;
        if (exe == null || !Path.IsPathFullyQualified(exe) || !File.Exists(exe)) return false;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Launcher.System32 };
        psi.ArgumentList.Add(OpenSwitch);
        psi.ArgumentList.Add(entry);
        try { Process.Start(psi)?.Dispose(); return true; }
        catch (Exception ex) { CrashLog.Write("starting the Control Panel helper", ex); return false; }
    }

    /// <summary>
    /// The opening helper's whole run, from Program.Main before WPF loads. Windows does not parse a task's name back (it
    /// answers "not found", and File Explorer shows Documents instead), so only the item that listing Windows' All Tasks
    /// folder gives can be opened. The folder is listed here, never in the shell, and the task is run as Control Panel runs
    /// it when clicked: its own command, with no text from RestoreWin10. No job, unlike the read: what the task starts must
    /// outlive this helper. Returns 0 when the task was started.
    /// </summary>
    public static int RunOpener(string entry)
    {
        SetErrorMode(0x0001 | 0x0002 | 0x8000);   // as the read: a fault in Control Panel code ends the helper without an error box
        if (!Launcher.OpensThroughHelper(entry)) return 2;
        try
        {
            var pidl = FindTask(entry);
            if (pidl == 0) { CrashLog.Note("search: a Control Panel task was not found in Windows' list: " + entry); return 3; }
            try
            {
                var info = new SHELLEXECUTEINFO
                {
                    cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(), fMask = SEE_MASK_INVOKEIDLIST | SEE_MASK_NOASYNC,
                    lpIDList = pidl, nShow = SW_SHOWNORMAL,
                };
                if (ShellExecuteEx(ref info)) return 0;
                int error = Marshal.GetLastPInvokeError();
                if (error != 1223) CrashLog.Note($"search: a Control Panel task could not be opened (error {error}): {entry}");   // 1223: a UAC prompt declined
                return 1;
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }
        catch (Exception ex) { CrashLog.Note($"search: opening a Control Panel task failed (0x{ex.HResult:X8}): {entry}"); return 1; }
    }

    /// <summary>
    /// The id list (the caller frees it) of the task Windows' All Tasks folder lists under exactly <paramref name="entry"/>,
    /// or 0. Runs Control Panel code in this process: the helper and the self-test only.
    /// </summary>
    static nint FindTask(string entry)
    {
        foreach (var (path, item) in TaskItems())
            if (string.Equals(path, entry, StringComparison.OrdinalIgnoreCase))
                return SHGetIDListFromObject(item, out var pidl) == 0 ? pidl : 0;
        return 0;
    }

    /// <summary>Each task Windows' All Tasks folder lists, with its parsing name. An item is released once the next is read.</summary>
    static IEnumerable<(string? Path, IShellItem Item)> TaskItems()
    {
        if (SHCreateItemFromParsingName(TasksFolder, 0, typeof(IShellItem).GUID, out var f) != 0 || f == null) yield break;
        try
        {
            if (f.BindToHandler(0, BHID_EnumItems, typeof(IEnumShellItems).GUID, out var pe) != 0 || pe == 0) { Release(pe); yield break; }
            IEnumShellItems e;
            try { e = (IEnumShellItems)Marshal.GetObjectForIUnknown(pe); }
            finally { Marshal.Release(pe); }
            try
            {
                for (int listed = 0; listed < MaxEntries; listed++)
                {
                    if (e.Next(1, out var item, out uint got) != 0 || got != 1 || item == null) yield break;
                    try { yield return (Name(item, SIGDN_DESKTOPABSOLUTEPARSING), item); }
                    finally { Marshal.ReleaseComObject(item); }
                }
            }
            finally { Marshal.ReleaseComObject(e); }
        }
        finally { Marshal.ReleaseComObject(f); }
    }

#if DEV_BUILD
    /// <summary>Self-test: whether File Explorer can be handed <paramref name="entry"/> by name (its name parses back).</summary>
    internal static bool ParsesBack(string entry) => ParsingName("shell:" + entry) != null;

    /// <summary>Self-test: how many of the tasks <paramref name="entries"/> the opening helper finds, the way it finds one.</summary>
    internal static int TasksFound(IEnumerable<string> entries)
    {
        var wanted = new HashSet<string>(entries, StringComparer.OrdinalIgnoreCase);
        int found = 0;
        foreach (var (path, item) in TaskItems())
            if (path != null && wanted.Remove(path) && SHGetIDListFromObject(item, out var pidl) == 0 && pidl != 0) { Marshal.FreeCoTaskMem(pidl); found++; }
        return found;
    }
#endif

    static string OneLine(string s) => new(s.Select(c => char.IsControl(c) ? ' ' : c).Take(500).ToArray());

    /// <summary>Every Control Panel item, then every task, read in this process. Must run on an STA thread.</summary>
    internal static Result ReadHere()
    {
        var r = new Result();
        ReadFolder(ItemsFolder, "items", r);
        ReadFolder(TasksFolder, "tasks", r);
        return r;
    }

    static void ReadFolder(string folder, string label, Result r)
    {
        int hr = SHCreateItemFromParsingName(folder, 0, typeof(IShellItem).GUID, out var f);
        if (hr != 0 || f == null) { r.Problems.Add($"{label}: the folder could not be opened (0x{hr:X8})"); return; }
        try
        {
            hr = f.BindToHandler(0, BHID_EnumItems, typeof(IEnumShellItems).GUID, out var pe);
            if (hr != 0 || pe == 0) { Release(pe); r.Problems.Add($"{label}: the folder could not be listed (0x{hr:X8})"); return; }
            IEnumShellItems e;
            try { e = (IEnumShellItems)Marshal.GetObjectForIUnknown(pe); }
            finally { Marshal.Release(pe); }
            try
            {
                int listed = 0;
                while (listed < MaxEntries)
                {
                    hr = e.Next(1, out var item, out uint got);
                    if (hr != 0 || got != 1 || item == null) break;   // S_FALSE: the end of the list
                    listed++;
                    try { Keep(item, r); }
                    catch (Exception ex) { r.Dropped.Add($"error 0x{ex.HResult:X8}: an entry of {label}"); }
                    finally { Marshal.ReleaseComObject(item); }
                }
                if (hr < 0) r.Problems.Add($"{label}: the list stopped after {listed} entries (0x{hr:X8})");
                r.Listed += listed;
            }
            finally { Marshal.ReleaseComObject(e); }
        }
        catch (Exception ex) { r.Problems.Add($"{label}: reading failed (0x{ex.HResult:X8})"); }
        finally { Marshal.ReleaseComObject(f); }
    }

    static void Keep(IShellItem item, Result r)
    {
        var name = Name(item, SIGDN_NORMALDISPLAY);
        var path = Name(item, SIGDN_DESKTOPABSOLUTEPARSING);
        if (path != null && !Launcher.IsControlPanelEntry(path) && IdForm(item, path) is { } id) path = id;
        if (!Launcher.IsControlPanelEntry(path)) { r.Dropped.Add("no id form: " + (path ?? "(no path)")); return; }
        if (IsId(name)) { r.Dropped.Add("no name of its own: " + path); return; }
        if (!NameOk(name)) { r.Dropped.Add("no usable name: " + path); return; }
        var icon = IconLocation(item);
        r.Entries.Add(new AppEntry { Name = name!, Path = path!, IconSource = icon == null || icon.Any(char.IsControl) ? null : icon });
    }

    static string? Name(IShellItem item, uint sigdn)
    {
        if (item.GetDisplayName(sigdn, out var p) != 0 || p == 0) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    /// <summary>
    /// An item listed by a plain name ("...\Fonts") in its id form ("...\::{BD84B380-...}"): the class id of the item's
    /// folder object, kept only when that id form leads back to this same item. Null otherwise.
    /// </summary>
    static string? IdForm(IShellItem item, string path)
    {
        if (!path.StartsWith(ItemsFolder + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        int hr = item.BindToHandler(0, BHID_SFObject, typeof(IPersist).GUID, out var pp);
        if (hr != 0 || pp == 0) { Release(pp); return null; }
        try
        {
            var o = (IPersist)Marshal.GetObjectForIUnknown(pp);
            try
            {
                if (o.GetClassID(out var clsid) != 0) return null;
                var id = Launcher.ControlPanelItems + "::" + clsid.ToString("B").ToUpperInvariant();
                return ParsingName("shell:" + id) is { } back && back.Equals(path, StringComparison.OrdinalIgnoreCase) ? id : null;
            }
            finally { Marshal.ReleaseComObject(o); }
        }
        catch { return null; }
        finally { Marshal.Release(pp); }
    }

    /// <summary>The parsing name of what <paramref name="text"/> leads to, or null.</summary>
    static string? ParsingName(string text)
    {
        if (SHParseDisplayName(text, 0, out var pidl, 0, out _) != 0 || pidl == 0) return null;
        try
        {
            if (SHGetNameFromIDList(pidl, SIGDN_DESKTOPABSOLUTEPARSING, out var p) != 0 || p == 0) return null;
            try { return Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    /// <summary>"file,index" of the entry's icon as Windows names it, or null (then the Control Panel icon is used).</summary>
    static string? IconLocation(IShellItem item)
    {
        int hr = item.BindToHandler(0, BHID_SFUIObject, typeof(IExtractIconW).GUID, out var pi);
        if (hr != 0 || pi == 0) { Release(pi); return null; }
        IExtractIconW? x = null;
        nint buf = 0;
        try
        {
            x = (IExtractIconW)Marshal.GetObjectForIUnknown(pi);
            const int chars = 260;
            buf = Marshal.AllocCoTaskMem(chars * 2);
            Marshal.WriteInt16(buf, 0);
            if (x.GetIconLocation(GIL_FORSHELL, buf, chars, out int index, out uint flags) != 0 || (flags & GIL_NOTFILENAME) != 0) return null;
            Marshal.WriteInt16(buf, (chars - 1) * 2, 0);   // never read past the buffer
            var file = Environment.ExpandEnvironmentVariables(Marshal.PtrToStringUni(buf) ?? "");
            return file.Length > 0 ? string.Create(CultureInfo.InvariantCulture, $"{file},{index}") : null;
        }
        catch { return null; }
        finally
        {
            if (buf != 0) Marshal.FreeCoTaskMem(buf);
            if (x != null) Marshal.ReleaseComObject(x);
            Marshal.Release(pi);
        }
    }

    static void Release(nint p) { if (p != 0) Marshal.Release(p); }

    const uint SIGDN_NORMALDISPLAY = 0, SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000, GIL_FORSHELL = 0x2, GIL_NOTFILENAME = 0x8;
    static readonly Guid BHID_EnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
    static readonly Guid BHID_SFObject = new("3981e224-f559-11d3-8e3a-00c04f6837d5");
    static readonly Guid BHID_SFUIObject = new("3981e225-f559-11d3-8e3a-00c04f6837d5");

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid bhid, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint sigdn, out nint name);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumShellItems { [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched); }

    [ComImport, Guid("000214FA-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IExtractIconW
    {
        [PreserveSig] int GetIconLocation(uint flags, nint file, int size, out int index, out uint outFlags);
    }

    [ComImport, Guid("0000010c-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPersist { [PreserveSig] int GetClassID(out Guid clsid); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, nint bc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string name, nint bc, out nint pidl, uint sfgaoIn, out uint sfgaoOut);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHGetNameFromIDList(nint pidl, uint sigdn, out nint name);
    [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);
    const int STD_OUTPUT_HANDLE = -11;
    const uint HANDLE_FLAG_INHERIT = 1;
    [DllImport("kernel32.dll")] static extern nint GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool SetHandleInformation(nint h, uint mask, uint flags);

    [DllImport("shell32.dll")] static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out nint pidl);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        public string? lpVerb, lpFile, lpParameters, lpDirectory;
        public int nShow;
        public nint hInstApp, lpIDList;
        public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor, hProcess;
    }
    const uint SEE_MASK_INVOKEIDLIST = 0x0000000C, SEE_MASK_NOASYNC = 0x00000100;
    const int SW_SHOWNORMAL = 1;
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    const int JobObjectExtendedLimitInformation = 9;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(nint job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();

    const uint THREAD_TERMINATE = 0x0001;
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern nint OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll")] static extern bool CancelSynchronousIo(nint thread);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
#if DEV_BUILD
    const uint PROCESS_DUP_HANDLE = 0x0040, DUPLICATE_SAME_ACCESS = 0x2;
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")]
    static extern bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess, out nint target, uint access, bool inherit, uint options);
#endif
}
