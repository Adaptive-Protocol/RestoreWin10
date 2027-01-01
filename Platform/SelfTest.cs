#if DEV_BUILD
using System.IO;
using System.Text;

namespace RestoreWin10;

/// <summary>
/// Development builds only: `RestoreWin10.exe --selftest` checks the security rules without starting any program or
/// showing any window, writes the results to selftest.txt in the development settings folder, and exits with the number
/// of failures.
/// </summary>
static class SelfTest
{
    public static int Run()
    {
        var log = new StringBuilder();
        int failures = 0;
        void Check(string what, bool ok)
        {
            if (!ok) failures++;
            log.AppendLine($"{(ok ? "PASS" : "FAIL")}  {what}");
        }

        // ---- Hardening.Apply ran in App's static constructor ----
        Check("current folder is System32", string.Equals(Environment.CurrentDirectory.TrimEnd('\\'), Environment.SystemDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

        // ---- what Launcher accepts ----
        var sys = Environment.SystemDirectory;
        foreach (var (path, expected) in new (string, bool)[]
        {
            (@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Firefox.lnk", true),
            (@"C:\Program Files\Example\Example.EXE", true),
            (Path.Combine(sys, "eventvwr.msc"), true),
            (@"shell:AppsFolder\SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", true),
            ("https://example.com/setup.exe", false),
            (@"\\server\share\tool.exe", false),
            (@"\\?\C:\Windows\notepad.exe", false),
            ("//server/share/tool.exe", false),
            (@"notepad.exe", false),
            (@"C:relative.exe", false),
            (@"C:\Tools\app.exe:hidden", false),
            (@"C:\Tools\script.bat", false),
            (@"C:\Tools\page.url", false),
            ("C:\\Tools\\a\".exe", false),
            (@"shell:AppsFolder\..\..\cmd.exe", false),
            (@"shell:AppsFolder\NoBangHere", false),
            ("", false),
        })
            Check($"IsLaunchable({(path.Length == 0 ? "(empty)" : path)}) = {expected}", Launcher.IsLaunchable(path) == expected);
        Check("File Explorer is started directly, not through the shell",
              !Launcher.ThroughShell(new(@"C:\WINDOWS\explorer.exe") { UseShellExecute = true }) &&
              !Launcher.ThroughShell(new(Launcher.Explorer) { UseShellExecute = true }));
        Check("other programs, File Explorer with a verb and Settings addresses still go through the shell",
              Launcher.ThroughShell(new(@"C:\Windows\System32\notepad.exe") { UseShellExecute = true }) &&
              Launcher.ThroughShell(new(Launcher.Explorer) { UseShellExecute = true, Verb = "runas" }) &&
              Launcher.ThroughShell(new("ms-settings:home") { UseShellExecute = true }));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Check("Windows PowerShell opens in the user's folder, and in System32 when elevated; other programs start in System32",
              string.Equals(Launcher.StartFolder(Launcher.PowerShell, false), home, StringComparison.OrdinalIgnoreCase) &&
              Launcher.StartFolder(Launcher.PowerShell, true) == Launcher.System32 &&
              string.Equals(Launcher.StartFolder(Launcher.PowerShell.ToUpperInvariant(), false), home, StringComparison.OrdinalIgnoreCase) &&
              Launcher.StartFolder(Launcher.Sys("Taskmgr.exe"), false) == Launcher.System32);

        // ---- state.json validation ----
        const string json = """
        {
          "Groups": [ { "Name": "Test", "Tiles": [
              { "Path": "C:\\ProgramData\\Microsoft\\Windows\\Start Menu\\Programs\\Firefox.lnk", "Size": "W" },
              { "Path": "https://example.com/x.exe", "Size": "M" },
              { "Path": "\\\\server\\share\\x.lnk", "Size": "Q" },
              { "Path": "shell:AppsFolder\\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "Size": "Q" } ] } ],
          "TaskbarPins": [ "C:\\Windows\\explorer.exe", "C:\\Tools\\evil.bat", "ftp://x/y.exe",
                           "shell:AppsFolder\\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "shell:AppsFolder\\..\\x!y" ],
          "TaskbarPinLaunch": { "C:\\Windows\\explorer.exe": "C:\\Users\\a\\x.url", "C:\\Program Files\\A\\a.exe": "C:\\Users\\a\\a.lnk" },
          "Usage": { "C:\\ok.lnk": 3, "\\\\srv\\x.lnk": 2, "C:\\zero.lnk": 0 },
          "StartHeight": 7.5, "SearchMode": 9, "KeepBlueWhileAccent": "not-hex"
        }
        """;
        var st = State.Parse(json, out var rejected);
        Check("tiles: 2 of 4 kept (local shortcut, Store id)", st.Groups.Single().Tiles.Count == 2);
        Check("tiles: unknown size becomes M", st.Groups.Single().Tiles.All(t => t.Size is "W" or "M"));
        Check("taskbar pins: the local program and the Store app id kept",
              st.TaskbarPins.SequenceEqual(new[] { @"C:\Windows\explorer.exe", @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App" }));
        Check("pin shortcuts: only the .lnk kept", st.TaskbarPinLaunch.Count == 1 && st.TaskbarPinLaunch.ContainsKey(@"C:\Program Files\A\a.exe"));
        Check("usage: network path and zero count left out", st.Usage.Count == 1 && st.Usage.ContainsKey(@"C:\ok.lnk"));
        Check("numbers brought into range", st.StartHeight == 0 && st.SearchMode == 2 && st.KeepBlueWhileAccent == null);
        Check($"rejected list names what was left out ({rejected.Count})", rejected.Count == 7);

        // ---- packaged apps on the taskbar (pinned by app id, not by their versioned exe) ----
        Check("package family from a WindowsApps exe",
              TaskTracker.PackageFamilyOf(@"C:\Program Files\WindowsApps\Example.App_2.1.0.0_x64__abcdefghjkmnp\app\example.exe") == "Example.App_abcdefghjkmnp");
        Check("no package family for an ordinary program", TaskTracker.PackageFamilyOf(@"C:\Program Files\Example\example.exe") == null);
        Check("no package family for an odd WindowsApps folder", TaskTracker.PackageFamilyOf(@"C:\Program Files\WindowsApps\odd\x.exe") == null);
        Check("Store key from an app id", TaskTracker.StoreKey("Example.App_abcdefghjkmnp!App") == @"shell:AppsFolder\Example.App_abcdefghjkmnp!App");
        Check("no Store key from a malformed id", TaskTracker.StoreKey(@"..\x") == null && TaskTracker.StoreKey(null) == null);
        Check("this process is not a packaged app", Win.PackagedAumid((uint)Environment.ProcessId) == null);
        var rk = State.Parse("""{ "TaskbarPins": [ "C:\\Windows\\explorer.exe", "C:\\Program Files\\WindowsApps\\Example.App_2.1.0.0_x64__abcdefghjkmnp\\app\\example.exe", "C:\\Windows\\notepad.exe" ] }""", out _);
        bool moved = TaskTracker.RekeyPin(rk, @"C:\Program Files\WindowsApps\Example.App_2.1.0.0_x64__abcdefghjkmnp\app\example.exe", @"shell:AppsFolder\Example.App_abcdefghjkmnp!App");
        Check("an old exe pin becomes the app id in the same place",
              moved && rk.TaskbarPins.SequenceEqual(new[] { @"C:\Windows\explorer.exe", @"shell:AppsFolder\Example.App_abcdefghjkmnp!App", @"C:\Windows\notepad.exe" }));
        Check("re-keying an exe that is not pinned changes nothing", !TaskTracker.RekeyPin(rk, @"C:\x\y.exe", @"shell:AppsFolder\A_b!C"));

        // ---- named objects ----
        string name = Identity.Name + ".SelfTest." + Environment.ProcessId;
        using (var first = NamedObjects.Lock(name, out bool isFirst, out bool trusted))
        {
            Check("lock: first holder is first and trusted", first != null && isFirst && trusted);
            using var second = NamedObjects.Lock(name, out bool isFirst2, out bool trusted2);
            Check("lock: second taker sees it held, made by this account", second != null && !isFirst2 && trusted2);
        }
        using (var signal = NamedObjects.CreateSignal(name + ".Signal"))
        {
            Check("signal: created", signal != null);
            Check("signal: can be set by name", NamedObjects.SetExisting(name + ".Signal"));
            Check("signal: setting it wakes a waiter", signal != null && signal.WaitOne(1000));
        }
        Check("signal: one that does not exist cannot be set", !NamedObjects.SetExisting(name + ".Missing"));

        // ---- setup pieces that can be checked without administrator rights ----
        try
        {
            var image = Setup.ReadOwnImage();
            Check("installer: own exe read and confirmed as the running image", image.Length == new FileInfo(Environment.ProcessPath!).Length && image[0] == 'M' && image[1] == 'Z');
        }
        catch (Exception ex) { Check("installer: own exe read and confirmed as the running image (" + ex.Message + ")", false); }
        using (var other = new FileStream(Path.Combine(Environment.SystemDirectory, "notepad.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Check("installer: a different file is not taken for the running image", !Setup.IsRunningImage(other));
        var copy = Path.Combine(Path.GetTempPath(), "RestoreWin10_selftest_" + Environment.ProcessId + ".exe");
        try
        {
            File.Copy(Environment.ProcessPath!, copy, overwrite: true);   // same bytes, different file
            using var twin = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read);
            Check("installer: an identical copy is not taken for the running image", !Setup.IsRunningImage(twin));
        }
        finally { try { File.Delete(copy); } catch { } }

        var xml = new System.Xml.XmlDocument();
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        xml.LoadXml(SignInTask.Xml(@"C:\Program Files\RestoreWin10\RestoreWin10.exe", user));
        var ns = new System.Xml.XmlNamespaceManager(xml.NameTable);
        ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
        Check("sign-in task: well-formed, starts the Program Files copy with --replace",
              xml.SelectSingleNode("//t:Exec/t:Command", ns)?.InnerText == @"C:\Program Files\RestoreWin10\RestoreWin10.exe" &&
              xml.SelectSingleNode("//t:Exec/t:Arguments", ns)?.InnerText == "--replace");
        Check("sign-in task: this account, not elevated, normal priority",
              xml.SelectSingleNode("//t:Principal/t:UserId", ns)?.InnerText == user.Value &&
              xml.SelectSingleNode("//t:Principal/t:RunLevel", ns)?.InnerText == "LeastPrivilege" &&
              xml.SelectSingleNode("//t:Settings/t:Priority", ns)?.InnerText == "4");
        Check("sign-in task: starts at sign-in by default", xml.SelectSingleNode("//t:LogonTrigger/t:Enabled", ns)?.InnerText == "true");
        var off = new System.Xml.XmlDocument();
        off.LoadXml(SignInTask.Xml(@"C:\Program Files\RestoreWin10\RestoreWin10.exe", user, signIn: false));
        Check("sign-in task: 'start at sign-in' off disables only the sign-in trigger (the crash restart stays)",
              off.SelectSingleNode("//t:LogonTrigger/t:Enabled", ns)?.InnerText == "false" &&
              off.SelectSingleNode("//t:EventTrigger/t:Enabled", ns)?.InnerText == "true");
        var revive = new System.Xml.XmlDocument();
        revive.LoadXml(SignInTask.ReviveXml(@"C:\Program Files\RestoreWin10\RestoreWin10.exe", user));
        Check("revive task: every 2 minutes, the Program Files copy with --replace --revive, this account, not elevated, one at a time",
              revive.SelectSingleNode("//t:TimeTrigger/t:Repetition/t:Interval", ns)?.InnerText == "PT2M" &&
              revive.SelectSingleNode("//t:TimeTrigger/t:Enabled", ns)?.InnerText == "true" &&
              revive.SelectSingleNode("//t:Exec/t:Command", ns)?.InnerText == @"C:\Program Files\RestoreWin10\RestoreWin10.exe" &&
              revive.SelectSingleNode("//t:Exec/t:Arguments", ns)?.InnerText == "--replace --revive" &&
              revive.SelectSingleNode("//t:Principal/t:UserId", ns)?.InnerText == user.Value &&
              revive.SelectSingleNode("//t:Principal/t:RunLevel", ns)?.InnerText == "LeastPrivilege" &&
              revive.SelectSingleNode("//t:Settings/t:MultipleInstancesPolicy", ns)?.InnerText == "IgnoreNew");
        var reviveOff = new System.Xml.XmlDocument();
        reviveOff.LoadXml(SignInTask.ReviveXml(@"C:\Program Files\RestoreWin10\RestoreWin10.exe", user, signIn: false));
        Check("revive task: off when 'start at sign-in' is off", reviveOff.SelectSingleNode("//t:TimeTrigger/t:Enabled", ns)?.InnerText == "false");

        // ---- the install window: which version replaces which, and when it opens ----
        var v207 = new System.Version(2, 0, 7); var v208 = new System.Version(2, 0, 8);
        Check("installer: nothing installed = install; older installed = update; same = reinstall",
              Setup.PlanFor(v208, null) == Setup.Plan.Install && Setup.PlanFor(v208, v207) == Setup.Plan.Update &&
              Setup.PlanFor(v208, v208) == Setup.Plan.Reinstall);
        Check("installer: a newer installed version is never replaced by an older one", Setup.PlanFor(v207, v208) == Setup.Plan.NewerInstalled);
        Check("installer: versions read from 'x.y.z+commit', and 2.0.10 is newer than 2.0.9",
              Setup.ParseVersion("2.0.8+0673a8c") == v208 && Setup.ParseVersion("2.0.10") > Setup.ParseVersion("2.0.9") &&
              Setup.ParseVersion("not a version") == null && Setup.ParseVersion(null) == null);
        Check("installer window: a downloaded release copy opened without arguments",
              Program.IsInstallerLaunch(dev: false, args: [], installedCopy: false));
        Check("installer window: not for the installed copy, a development build, or any arguments (--preview, --install...)",
              !Program.IsInstallerLaunch(false, [], installedCopy: true) && !Program.IsInstallerLaunch(true, [], false) &&
              !Program.IsInstallerLaunch(false, ["--preview"], false) && !Program.IsInstallerLaunch(false, ["--install"], false));
        try
        {
            SignInTask.DeleteIfPresent(SignInTask.RootFolder(), "RestoreWin10.SelfTest.NoSuchTask");
            Check("sign-in task: deleting a task that is not there is not an error (second install)", true);
        }
        catch (Exception ex) { Check($"sign-in task: deleting a task that is not there is not an error ({ex.GetType().Name}: {ex.Message})", false); }
        Check("sign-in task: also starts RestoreWin10 again 5 s after Windows records it crashing",
              xml.OuterXml.Contains("<EventTrigger>") && xml.OuterXml.Contains("Application Error") && xml.OuterXml.Contains("RestoreWin10.exe") && xml.OuterXml.Contains("<Delay>PT5S</Delay>"));
        var crashClock = new DateTime(2026, 10, 9, 12, 0, 0);
        var crashLines = new[]
        {
            "2026-10-09 11:52:00 [fatal] System.InvalidOperationException", "   at somewhere", "",
            "2026-10-09 11:55:30 [UI thread] System.Exception", "2026-10-09 11:58:10 [fatal] x", "2026-10-09 11:40:00 [fatal] too old",
        };
        Check("crash loop: fatal crashes counted only within the ten minutes", CrashLog.CountFatal(crashLines, crashClock, TimeSpan.FromMinutes(10)) == 2);
        Check("install folder is under Program Files", Setup.InstalledExe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\RestoreWin10\", StringComparison.OrdinalIgnoreCase));

        var st2 = State.Parse("""{ "ExplorerTaskbarState": 9 }""", out _);
        Check("taskbar state out of range is dropped", st2.ExplorerTaskbarState == null);
        var st3 = State.Parse("""{ "ExplorerTaskbarState": 2 }""", out _);
        Check("taskbar state in range is kept", st3.ExplorerTaskbarState == 2);
        Check("taskbar style: a known one is kept", State.Parse("""{ "TaskbarStyle": "acrylic" }""", out _).TaskbarStyle == "acrylic");
        var big = Path.Combine(Path.GetTempPath(), "RestoreWin10.SelfTest.big.json");
        try
        {
            File.WriteAllText(big, """{ "Groups": [] }""" + new string(' ', 5 * 1024 * 1024));
            var loaded = State.LoadFrom(big);
            Check("settings: an oversized state.json is not read, and is kept aside as .bad", loaded.Groups.Count == 0 && File.Exists(big + ".bad"));
        }
        finally { try { File.Delete(big); File.Delete(big + ".bad"); } catch { } }
        Check("taskbar style: anything else means the default (clear)", State.Parse("""{ "TaskbarStyle": "<script>" }""", out _).TaskbarStyle == null);

        // ---- the app list (Phase 3) ----
        Check("groups: & # A-Z globe", AppList.KeyOf("(Beta) Tool") == "&" && AppList.KeyOf("7-Zip") == "#" && AppList.KeyOf("calibre") == "C" &&
                                       AppList.KeyOf("Écran") == "E" && AppList.KeyOf("Пример") == "globe" && AppList.KeyOf("") == "&");
        Check("groups: Windows 10 order", new[] { "globe", "B", "#", "&", "A" }.OrderBy(AppList.Order).SequenceEqual(new[] { "&", "#", "A", "B", "globe" }));

        var now = new DateTime(2026, 10, 8, 12, 0, 0);
        AppEntry App(string name, string? folder = null) => new() { Name = name, Path = $@"C:\SM\{folder}\{name}.lnk".Replace(@"\\", @"\"), Folder = folder };
        var apps = new List<AppEntry> { App("Access"), App("7-Zip File Manager", "7-Zip"), App("7-Zip Help", "7-Zip"), App("Word"), App("Excel"),
                                        App("Weather"), App("Calculator"), App("calibre 64bit", "calibre"), App("E-book viewer", "calibre") };
        var seen = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        DateTime? Created(string p) => p.Contains("Weather") ? now.AddDays(-1) : p.Contains("Word") ? now.AddDays(-2) : now.AddDays(-30);
        AppList.NoteFirstSeen(seen, apps, now, Created);
        Check("first run: shortcut dates decide what is recent", seen[apps[5].Path] == now.AddDays(-1) && seen[apps[0].Path] == now.AddDays(-30));
        var newcomer = App("Zoom");
        AppList.NoteFirstSeen(seen, apps.Append(newcomer).ToList(), now, Created);
        Check("later: a new app is stamped now", seen[newcomer.Path] == now);
        apps.Add(newcomer);

        var rows = AppList.Build(apps, new Dictionary<string, int>(), seen, now, showRecent: true, showMostUsed: false, new HashSet<string>());
        var recent = rows.SkipWhile(r => r.Header != "Recently added").Skip(1).TakeWhile(r => r.IsApp).Select(r => r.App!.Name).ToList();
        Check("recently added: top of the list, newest first, at most 3", rows[0].Header == "Recently added" && recent.SequenceEqual(new[] { "Zoom", "Weather", "Word" }));
        Check("folders: listed once under their letter, closed", rows.Count(r => r.IsFolder) == 2 && rows.Any(r => r.Folder?.Name == "7-Zip") && !rows.Any(r => r.IsIndented));
        Check("headers: & first is absent, # before A", rows.Where(r => r.IsHeader && r.Key != AppList.Recent).Select(r => r.Key).First() == "#");
        var open = AppList.Build(apps, new Dictionary<string, int>(), seen, now, true, false, new HashSet<string>(StringComparer.CurrentCultureIgnoreCase) { "calibre" });
        int fi = open.FindIndex(r => r.Folder?.Name == "calibre");
        Check("open folder: its apps follow it, indented", fi >= 0 && open[fi + 1].IsIndented && open[fi + 2].IsIndented && !open[fi + 3].IsIndented);
        var noRecent = AppList.Build(apps, new Dictionary<string, int>(), seen, now, showRecent: false, showMostUsed: false, new HashSet<string>());
        Check("Windows setting off: no Recently added", !noRecent.Any(r => r.Header == "Recently added"));
        AppList.NoteLaunched(seen, newcomer.Path, now);
        var afterLaunch = AppList.Build(apps, new Dictionary<string, int>(), seen, now, true, false, new HashSet<string>());
        Check("started once: leaves Recently added", !afterLaunch.TakeWhile(r => r.Header != "#").Any(r => r.App == newcomer));
        var keys = AppList.JumpKeys(rows);
        Check("jump grid: clock, &, #, A-Z, globe; empty ones dimmed", keys.Count == 30 && keys[0].Enabled && !keys[1].Enabled && keys[2].Enabled &&
                                                                        keys.First(k => k.Key == "B").Enabled == false && keys.First(k => k.Key == "W").Enabled);
        var later = apps.Where(a => a.Name != "Excel").ToList();
        AppList.NoteFirstSeen(seen, later, now, Created);
        Check("uninstalled: forgotten", !seen.ContainsKey(apps.First(a => a.Name == "Excel").Path));

        // ---- Start's left strip: Windows' Folders setting (Phase 4) ----
        var docs = new Guid("2d34d5ce-fa5a-4543-82f2-22e6eaf7773c");
        var pics = new Guid("383f07a0-e80a-4c80-b05a-86db845dbc4d");
        var setting = new Guid("52730886-51aa-4243-9f7b-2776584659d4");
        var raw = docs.ToByteArray().Concat(pics.ToByteArray()).Concat(setting.ToByteArray()).Concat(new byte[5]).ToArray();   // + a stray tail
        var on = StartPlaces.Enabled(raw);
        Check("strip folders: Windows' list of ids is read (Documents, Pictures, Settings)", on.SetEquals(new[] { docs, pics, setting }));
        Check("strip folders: nothing set means none", StartPlaces.Enabled(null).Count == 0 && StartPlaces.Enabled(Array.Empty<byte>()).Count == 0);
        // ---- tile folders (Phase 4b) ----
        const string folders = """
        { "Groups": [ { "Name": "G", "Tiles": [
            { "Path": "", "Size": "M", "Name": "Office", "Items": [
                { "Path": "C:\\SM\\Word.lnk", "Size": "M" }, { "Path": "C:\\SM\\Excel.lnk", "Size": "Q" }, { "Path": "https://x/y.exe", "Size": "M" } ] },
            { "Path": "", "Size": "W", "Items": [ { "Path": "C:\\SM\\Only.lnk", "Size": "S" }, { "Path": "\\\\srv\\a.lnk", "Size": "M" } ] },
            { "Path": "", "Size": "M", "Items": [ { "Path": "", "Size": "M", "Items": [ { "Path": "C:\\SM\\Deep.lnk", "Size": "M" } ] } ] },
            { "Path": "C:\\SM\\Plain.lnk", "Size": "M" } ] } ] }
        """;
        var fs = State.Parse(folders, out var fr);
        var ft = fs.Groups.Single().Tiles;
        Check("folders: a folder keeps its good tiles and name", ft[0].Items?.Count == 2 && ft[0].Name == "Office" && ft[0].Items![1].Size == "M");
        Check("folders: one good tile left = that tile", ft[1].Items == null && ft[1].Path == @"C:\SM\Only.lnk" && ft[1].Size == "S");
        Check("folders: a folder inside a folder is refused (and the empty folder goes)", ft.Count == 3 && ft[2].Path == @"C:\SM\Plain.lnk");
        Check($"folders: what was left out is listed ({fr.Count})", fr.Count == 3);
        var bandTiles = new[] { new Tile { App = Tile.FolderPlaceholder, Size = "M" }, new Tile { App = Tile.FolderPlaceholder, Size = "W" } };
        Check("folder band: chrome plus one row of medium/wide tiles", Math.Abs(TilePanel.BandHeight(bandTiles) - (TilePanel.BandChrome + 98)) < 0.01);

        // ---- Phase 6: the notification-area host (F-06) ----
        Check("tray: only app-bar requests and icon-position queries go on to Explorer",
              TrayHost.Relays(0) && TrayHost.Relays(3) && !TrayHost.Relays(2) && !TrayHost.Relays(7));
        Check("tray: callbacks only in the application range",
              !TrayHost.IsAppMessage(0x10) && TrayHost.IsAppMessage(0x400) && TrayHost.IsAppMessage(0xC123) && !TrayHost.IsAppMessage(0x10000));
        using (var owner = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("RestoreWin10.SelfTest")))
        {
            var host = new TrayHost(new State());
            bool Send(int cmd, nint hwnd, uint uid, uint flags, uint callback)
            {
                var raw = new byte[8 + 804];
                BitConverter.GetBytes(cmd).CopyTo(raw, 4);
                BitConverter.GetBytes((int)hwnd).CopyTo(raw, 8 + 4);
                BitConverter.GetBytes(uid).CopyTo(raw, 8 + 8);
                BitConverter.GetBytes(flags).CopyTo(raw, 8 + 12);
                BitConverter.GetBytes(callback).CopyTo(raw, 8 + 16);
                var mem = System.Runtime.InteropServices.Marshal.AllocHGlobal(raw.Length);
                try { System.Runtime.InteropServices.Marshal.Copy(raw, 0, mem, raw.Length); return host.HandleTray(mem, raw.Length); }
                finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(mem); }
            }
            Check("tray: an icon for a window that does not exist is refused", !Send(0, 0x7FFFFFF0, 7, 1, 0x8001) && host.Find(0x7FFFFFF0, 7) == null);
            Check("tray: a system message (WM_CLOSE) as callback is not kept", Send(0, owner.Handle, 7, 1, 0x10) && host.Find(owner.Handle, 7)?.Callback == 0);
            Check("tray: an application message is kept, with the owner's process",
                  Send(1, owner.Handle, 7, 1, 0x8001) && host.Find(owner.Handle, 7) is { Callback: 0x8001 } t && t.Pid == (uint)Environment.ProcessId);
            Check("tray: removed on request", Send(2, owner.Handle, 7, 0, 0) && host.Find(owner.Handle, 7) == null);
            // Windows Security re-registers after a taskbar restart with a "modify" and no callback, and sends the full
            // "add" only if that fails, as it does with Explorer.
            Check("tray: a modify for an unknown icon without a callback shows it but reports failure",
                  !Send(1, owner.Handle, 9, 0x2, 0) && host.Find(owner.Handle, 9) is { Callback: 0 });
            Check("tray: the full add that follows supplies the callback",
                  Send(0, owner.Handle, 9, 0x3, 0x8002) && host.Find(owner.Handle, 9) is { Callback: 0x8002 });
            Check("tray: a modify for an unknown icon that carries its callback still succeeds",
                  Send(1, owner.Handle, 10, 0x3, 0x8003) && host.Find(owner.Handle, 10) is { Callback: 0x8003 });
            // An Electron app re-registers after a taskbar restart with only the icon and the callback (flags 0x3).
            Check("tray: an icon added without a tooltip shows its program's name",
                  Send(0, owner.Handle, 8, 0x3, 0x8001) && host.Find(owner.Handle, 8) is { Tooltip.Length: 0 } nt &&
                  nt.DisplayTip.Length > 0 && nt.DisplayTip == TrayIcon.ProgramName(Environment.ProcessPath!));
        }
        // ---- choosing the playback device in the volume flyout (read-only here: the default is never changed) ----
        var (audioDevices, audioDefault) = Audio.Devices();
        Check($"audio: the active playback devices are listed ({audioDevices.Count})", audioDevices.All(d => d.Id.Length > 0 && d.Name.Length > 0));
        Check("audio: the default device is one of them", audioDefault == null || audioDevices.Any(d => d.Id == audioDefault));
        Check("audio: Windows' default-device interface is available", Audio.CanSetDefault());
        Check("audio: an id that is not an active device is refused", !Audio.SetDefault("{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}"));
        log.AppendLine($"info  this PC's playback devices: {string.Join(" | ", audioDevices.Select(d => d.Name + (d.Id == audioDefault ? " (default)" : "")))}");
        // The volume slider: a point on the track maps straight to a level (a 200-px track, 8-px thumb, 0..100).
        Check("volume slider: the ends of the thumb's travel are 0 and 100",
              VolumeFlyout.LevelFromX(4, 200, 8, 0, 100) == 0 && VolumeFlyout.LevelFromX(196, 200, 8, 0, 100) == 100);
        Check("volume slider: the middle is 50, a quarter of the travel is 25",
              VolumeFlyout.LevelFromX(100, 200, 8, 0, 100) == 50 && VolumeFlyout.LevelFromX(4 + 48, 200, 8, 0, 100) == 25);
        Check("volume slider: points beyond the ends stay at 0 and 100",
              VolumeFlyout.LevelFromX(-30, 200, 8, 0, 100) == 0 && VolumeFlyout.LevelFromX(260, 200, 8, 0, 100) == 100);
        Check("volume slider: the same point always gives the same level (no dependence on the previous value)",
              Enumerable.Range(0, 5).Select(_ => VolumeFlyout.LevelFromX(137, 200, 8, 0, 100)).Distinct().Count() == 1);

        // ---- closed by an installer, started again afterwards ----
        Check("restart after updates: '--replace', and not after a crash, a hang or a restart of the PC",
              AppRestart.CommandLine == "--replace" && AppRestart.Flags == (1 | 2 | 8));
        if (AppRestart.Register())
        {
            var reg = AppRestart.Registered();
            Check($"restart after updates: Windows has it on record ({reg?.CommandLine} / {reg?.Flags})",
                  reg is { } r && r.CommandLine == AppRestart.CommandLine && r.Flags == AppRestart.Flags);
            AppRestart.Unregister();
        }
        else Check("restart after updates: registration accepted", false);
        Check("an installer's close (WM_ENDSESSION, ENDSESSION_CLOSEAPP) is told apart from a sign-out",
              AppRestart.IsInstallerClose(1, 0x1) && !AppRestart.IsInstallerClose(1, 0) &&
              !AppRestart.IsInstallerClose(1, unchecked((nint)0x80000000) /* ENDSESSION_LOGOFF */) && !AppRestart.IsInstallerClose(0, 0x1));

        // ---- a frozen program cannot freeze the taskbar ----
        // A window whose thread stops handling messages, as a game's does when it hangs. Minimising it, switching to
        // it and closing it must return at once; only a worker thread may wait on it.
        {
            using var frozen = new ManualResetEventSlim();
            using var created = new ManualResetEventSlim();
            nint frozenHwnd = 0;
            var owner = new Thread(() =>
            {
                // Hidden and off-screen: the test never shows anything or takes the foreground from the user.
                var src = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("RestoreWin10.SelfTest.Frozen")
                    { WindowStyle = unchecked((int)0x80000000) /* WS_POPUP, not visible */, PositionX = -32000, PositionY = -32000, Width = 10, Height = 10 });
                frozenHwnd = src.Handle;
                created.Set();
                // "Frozen": no messages handled until released. (Not frozen.Wait: a wait on an STA thread still
                // handles sent messages, so the window would answer.)
                var until = DateTime.Now.AddSeconds(10);
                while (!frozen.IsSet && DateTime.Now < until) Thread.Sleep(20);
                src.Dispose();
            }) { IsBackground = true };
            owner.SetApartmentState(ApartmentState.STA);
            owner.Start();
            created.Wait(5_000);
            int before = Win.WaitingRequests;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Win.MinimizeOther(frozenHwnd);
            // What switching does to a frozen window (a call that waits on it), run the way switching runs it.
            Win.OffUiThread(() => Win.SendMessage(frozenHwnd, 0 /* WM_NULL: waits for the program, changes nothing */, 0, 0), "self-test");
            Check($"frozen program: minimise and switch return at once ({sw.ElapsedMilliseconds} ms)", sw.ElapsedMilliseconds < 500);
            Thread.Sleep(200);
            Check("frozen program: the waiting is done by a worker thread", Win.WaitingRequests == before + 1);
            frozen.Set();
            owner.Join(5_000);
            var deadline = DateTime.Now.AddSeconds(5);
            while (Win.WaitingRequests > before && DateTime.Now < deadline) Thread.Sleep(50);
            Check("frozen program: the worker finishes once the program responds again", Win.WaitingRequests == before);
        }
        {
            using var gate = new ManualResetEventSlim();
            int before = Win.WaitingRequests;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Win.OffUiThread(() => gate.Wait(5_000), "self-test");
            Check($"window requests run off the UI thread ({sw.ElapsedMilliseconds} ms)", sw.ElapsedMilliseconds < 200 && Win.WaitingRequests == before + 1);
            for (int i = 0; i < 6; i++) Win.OffUiThread(() => gate.Wait(5_000), "self-test");
            Check("at most four requests wait at a time; more are dropped", Win.WaitingRequests == 4);
            gate.Set();
            var deadline = DateTime.Now.AddSeconds(5);
            while (Win.WaitingRequests > before && DateTime.Now < deadline) Thread.Sleep(50);
            Check("waiting requests are released", Win.WaitingRequests == before);
        }
        // ---- closing through EndTask (programs running as administrator, frozen programs) works from a request ----
        {
            using var created = new ManualResetEventSlim();
            nint target = 0;
            var owner = new Thread(() =>
            {
                // Hidden and off-screen, answering messages; EndTask asks it to close, as it would a program's window.
                var src = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("RestoreWin10.SelfTest.Close")
                    { WindowStyle = unchecked((int)0x80000000) /* WS_POPUP, not visible */, PositionX = -32000, PositionY = -32000, Width = 10, Height = 10 });
                target = src.Handle;
                src.Disposed += (_, _) => System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Send);
                created.Set();
                System.Windows.Threading.Dispatcher.Run();
            }) { IsBackground = true };
            owner.SetApartmentState(ApartmentState.STA);
            owner.Start();
            created.Wait(5_000);
            bool gui = false, ended = false;
            using var done = new ManualResetEventSlim();
            Win.OffUiThread(() => { gui = Win.IsGUIThread(false); ended = Win.EndTask(target, false, false); done.Set(); }, "self-test");
            done.Wait(5_000);
            var deadline = DateTime.Now.AddSeconds(5);
            while (Win.IsWindow(target) && DateTime.Now < deadline) Thread.Sleep(50);
            Check("window requests run as GUI threads", gui);
            Check("EndTask from a window request closes the window (from a new thread it failed: invalid handle)", ended && !Win.IsWindow(target));
            owner.Join(2_000);
        }
        // ---- the preview drops a window's card as soon as its X is clicked ----
        {
            var pv = new ThumbnailPopup();   // never shown
            var item = new TaskItem { Key = "self-test" };
            item.SetWindows(new List<nint> { 101, 102 });
            pv.LeaveOut(101);
            Check("preview: a window whose X was clicked is left out at once", pv.Showing(item).SequenceEqual(new nint[] { 102 }));
            pv.Dismiss();
            Check("preview: it is back the next time (a program asking to save keeps its window)", pv.Showing(item).SequenceEqual(new nint[] { 101, 102 }));
            pv.Close();
        }
        // ---- a run ended without a trace is dated at the next start (running.txt) ----
        {
            var boot = new DateTime(2026, 11, 4, 12, 15, 19);
            var outside = RunRecord.Describe("pid=4321 started=2026-11-04T12:16:48 seen=2026-11-06T07:31:00", boot);
            Check("run record: a run gone without a trace while Windows kept running reads as ended from outside, with its times",
                  outside != null && outside.Contains("4321") && outside.Contains("2026-11-06 07:31:00") && outside.Contains("from outside"));
            var restart = RunRecord.Describe("pid=4321 started=2026-11-01T09:00:00 seen=2026-11-03T22:10:00", boot);
            Check("run record: one last seen before Windows started reads as a restart or power loss",
                  restart != null && restart.Contains("restarted") && !restart.Contains("from outside"));
            Check("run record: anything not in its exact format is ignored",
                  RunRecord.Describe("", boot) == null && RunRecord.Describe("pid=1 started=yesterday seen=today", boot) == null &&
                  RunRecord.Describe("pid=1 started=2026-11-04T12:16:48 seen=2026-11-06T07:31:00 extra=1", boot) == null);

            // The revive task's decision, at 07:35 (the record was last refreshed at 07:31: the run is gone).
            var rec = "pid=4321 started=2026-11-04T12:16:48 seen=2026-11-06T07:31:00";
            var at = new DateTime(2026, 11, 6, 7, 35, 0);
            Check("revive: a run ended from outside since Windows started is started again",
                  RunRecord.Decide(rec, boot, at, 0) == RunRecord.Revival.Yes);
            Check("revive: not while its record is still being refreshed (it is running)",
                  RunRecord.Decide(rec, boot, new DateTime(2026, 11, 6, 7, 32, 0), 0) == RunRecord.Revival.No);
            Check("revive: not for a run from before Windows started (the sign-in task starts it)",
                  RunRecord.Decide("pid=1 started=2026-11-01T09:00:00 seen=2026-11-03T22:10:00", boot, at, 0) == RunRecord.Revival.No);
            Check("revive: not without its record (a normal exit, an installer, a logged crash) or with anything else in it",
                  RunRecord.Decide("", boot, at, 0) == RunRecord.Revival.No && RunRecord.Decide("pid=1 started=x seen=y", boot, at, 0) == RunRecord.Revival.No);
            Check("revive: after three ends from outside within 30 minutes it stays off",
                  RunRecord.Decide(rec, boot, at, 2) == RunRecord.Revival.Yes && RunRecord.Decide(rec, boot, at, 3) == RunRecord.Revival.Capped);
            var notes = new[]
            {
                "2026-11-06 07:00:00 [note] the last run (process 1, started 2026-11-06 06:00:00) did not exit normally. It was last seen running at 2026-11-06 06:59:00 and ended within about a minute after that. Windows has not restarted since then, so it was ended from outside (Task Manager's End task, taskkill /F or another program).",
                "2026-11-06 07:20:00 [note] the last run (process 2, started 2026-11-06 07:01:00) did not exit normally. It was last seen running at 2026-11-06 07:19:00 and ended within about a minute after that. Windows has started again since then, so the PC was most likely restarted, shut down or lost power while it ran.",
                "2026-11-06 07:30:00 [note] the last run (process 3, started 2026-11-06 07:21:00) did not exit normally. It was last seen running at 2026-11-06 07:29:00 and ended within about a minute after that. Windows has not restarted since then, so it was ended from outside (Task Manager's End task, taskkill /F or another program).",
                "2026-11-06 07:31:00 [fatal] System.InvalidOperationException",
            };
            Check("revive: counts only ends from outside within the last 30 minutes (not restarts, crashes or older ones)",
                  CrashLog.CountForcedEnds(notes, at, TimeSpan.FromMinutes(30)) == 1 && CrashLog.CountForcedEnds(notes, at, TimeSpan.FromMinutes(40)) == 2);
        }
        // ---- search finds Windows' Control Panel items and tasks; only their exact id forms are opened ----
        {
            const string task = Launcher.ControlPanelTasks, items = Launcher.ControlPanelItems;
            const string envTask = "{E2394C16-F45A-496F-83CC-49E163281662}", accountTask = "{37092408-D49C-451D-B56D-78B243DC475C}";
            const string power = "::{025A5937-A6BE-4686-A844-36FE4BEC8B6D}", fontsId = "::{BD84B380-8CA2-1069-AB1D-08000948F534}";
            Check("Control Panel: a task and an item by their ids are accepted, in either letter case",
                  Launcher.IsControlPanelEntry(task + envTask) && Launcher.IsControlPanelEntry(items + power) &&
                  Launcher.IsControlPanelEntry(items + fontsId.ToLowerInvariant()));
            Check("Control Panel: look-alikes are refused (other folders, extra parts, commands, paths, plain names)",
                  !Launcher.IsControlPanelEntry(task + envTask + "\\x") && !Launcher.IsControlPanelEntry(task + "calc") &&
                  !Launcher.IsControlPanelEntry(items + @"..\..\Windows") && !Launcher.IsControlPanelEntry(items + "Fonts") &&
                  !Launcher.IsControlPanelEntry(items + "Fonts & calc") && !Launcher.IsControlPanelEntry(items + "::{025A5937}") &&
                  !Launcher.IsControlPanelEntry("shell:" + items + power) && !Launcher.IsControlPanelEntry(@"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}") &&
                  !Launcher.IsControlPanelEntry(@"C:\Windows\System32\control.exe") && !Launcher.IsControlPanelEntry(null) &&
                  !Launcher.IsControlPanelEntry(items + new string('a', 41)));
            // What Guid.TryParseExact lets through (white space around the id, "0x" or "+" inside a part) is refused too.
            string[] odd = { envTask + " ", envTask + "\t", envTask + "\r\n", envTask + "\u00A0", " " + envTask, "\t" + envTask,
                             "{0x394C16-F45A-496F-83CC-49E163281662}", "{+2394C16-F45A-496F-83CC-49E163281662}",
                             "{E2394C16-F45A-496F-83CC-49E16328166}", "{E2394C16F-45A-496F-83CC-49E163281662}",
                             "E2394C16-F45A-496F-83CC-49E163281662", "(E2394C16-F45A-496F-83CC-49E163281662)",
                             "{E2394C16-F45A-496F-83CC-49E16328166G}", "{E2394C16-F45A-496F-83CC-49E1632816\u0661\u0662}" };
            Check($"Control Panel: ids with anything extra or odd in them are refused ({odd.Length} forms)",
                  odd.All(g => !Launcher.IsControlPanelEntry(task + g) && !Launcher.IsControlPanelEntry(items + "::" + g)));
            Check("Control Panel: anything else is refused before File Explorer is asked", !Launcher.ControlPanel(@"C:\Windows\System32\calc.exe"));

            // Read here (the helper's own code), then through the helper process as the shell does: the same entries.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var inProcess = ControlPanelIndex.ReadHere();
            long readMs = sw.ElapsedMilliseconds;
            int nameless = inProcess.Dropped.Count(d => d.StartsWith("no name of its own: ", StringComparison.Ordinal));
            Check($"Control Panel: every entry Windows lists is kept but those with no name of their own ({inProcess.Listed} listed, {inProcess.Entries.Count} kept, {nameless} with no name, in {readMs} ms)" +
                  string.Concat(inProcess.Problems.Concat(inProcess.Dropped.Where(d => !d.StartsWith("no name of its own: ", StringComparison.Ordinal))).Take(3).Select(p => "; " + p)),
                  inProcess.Problems.Count == 0 && inProcess.Dropped.Count == nameless && inProcess.Listed > 0 && inProcess.Entries.Count + nameless == inProcess.Listed);
            sw.Restart();
            var read = ControlPanelIndex.Load();
            Check($"Control Panel: the helper process reads the same entries ({read.Counts}, in {sw.ElapsedMilliseconds} ms){(read.Failure == null ? "" : ": " + read.Failure)}",
                  read.Failure == null && read.Problems.Count == 0 && read.Refused == 0 && read.Listed == inProcess.Listed &&
                  read.Entries.Select(e => e.Path).SequenceEqual(inProcess.Entries.Select(e => e.Path)) &&
                  read.Entries.Select(e => e.Name).SequenceEqual(inProcess.Entries.Select(e => e.Name)));
            // Every entry opens the way search opens it: an item by name through File Explorer (its name must parse back), a
            // task through the opening helper, which finds it in Windows' own list. (2.1.0's first build handed tasks to File
            // Explorer too; it cannot parse a task's name, and showed Documents for every one.)
            var viaHelper = inProcess.Entries.Where(e => Launcher.OpensThroughHelper(e.Path)).Select(e => e.Path).ToList();
            var viaExplorer = inProcess.Entries.Where(e => !Launcher.OpensThroughHelper(e.Path)).Select(e => e.Path).ToList();
            sw.Restart();
            int parsed = viaExplorer.Count(ControlPanelIndex.ParsesBack), found = ControlPanelIndex.TasksFound(viaHelper);
            int taskNamesParsing = viaHelper.Count(ControlPanelIndex.ParsesBack);
            Check($"Control Panel: every entry opens the way search opens it ({parsed} of {viaExplorer.Count} items by name through File Explorer, " +
                  $"{found} of {viaHelper.Count} tasks found by the opening helper; {taskNamesParsing} task names parse back; {sw.ElapsedMilliseconds} ms)",
                  viaExplorer.Count > 0 && viaHelper.Count > 0 && parsed == viaExplorer.Count && found == viaHelper.Count);
            // Control Panel code may start a program that runs on (here PING, half a minute): it must not keep search waiting.
            var childStart = DateTime.Now;
            sw.Restart();
            var withChild = ControlPanelIndex.LoadWithChildTest();
            Check($"Control Panel: a program started inside the helper cannot keep search waiting ({sw.ElapsedMilliseconds} ms){(withChild.Failure == null ? "" : ": " + withChild.Failure)}",
                  withChild.Failure == null && withChild.Entries.Count == read.Entries.Count && sw.ElapsedMilliseconds < 10_000);
            // ...and that program ends with the helper (the helper's job): nothing the folders' code starts stays behind.
            int PingsSince() => System.Diagnostics.Process.GetProcessesByName("PING").Count(p =>
            {
                using (p) { try { return p.StartTime >= childStart; } catch { return false; } }
            });
            var gone = System.Diagnostics.Stopwatch.StartNew();
            while (PingsSince() > 0 && gone.ElapsedMilliseconds < 3000) Thread.Sleep(50);
            int pingsLeft = PingsSince();
            Check($"Control Panel: a program started inside the helper ends with it ({(pingsLeft == 0 ? $"none left {gone.ElapsedMilliseconds} ms after the read" : $"{pingsLeft} still running after 3 s")})",
                  pingsLeft == 0);
            // Something other than the helper may hold its output open (here this process, given a copy by the helper): the
            // read is given up a moment after the helper is ended, so search can read the list again later. (The copy stays
            // open in this process until it exits.)
            ControlPanelIndex.Result? held = null;
            var heldWatch = System.Diagnostics.Stopwatch.StartNew();
            var heldRead = new Thread(() => held = ControlPanelIndex.LoadWithHeldOutputTest()) { IsBackground = true };
            heldRead.Start();
            bool heldEnded = heldRead.Join(10_000);
            Check($"Control Panel: a read whose output something else keeps open is given up after the helper is ended ({(heldEnded ? heldWatch.ElapsedMilliseconds + " ms" : "still waiting after 10 s")}{(held?.Failure is { } heldWhy ? ": " + heldWhy : "")})",
                  heldEnded && held?.Failure?.Contains("given up") == true && heldWatch.ElapsedMilliseconds >= 2000);
            var panel = read.Entries;
            AppEntry? Entry(string path) => panel.FirstOrDefault(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            var system = Entry(task + envTask);
            var account = Entry(task + accountTask);
            var fonts = Entry(items + fontsId);
            Check($"Control Panel: both environment-variable tasks are there, and Fonts in its id form ('{system?.Name}', '{account?.Name}', '{fonts?.Name}')",
                  system != null && account != null && fonts != null);
            Check("Control Panel: an entry is found by the start of its name, in any language, and never by its id",
                  system != null && system.Matches(system.Name[..3]) && !system.Matches("e2394c16") && !system.Matches("49E163") &&
                  fonts != null && fonts.Matches(fonts.Name[..3]) && !fonts.Matches("BD84B"));

            var winFile = Path.Combine(Environment.SystemDirectory, "shell32.dll");
            Check($"Control Panel: icons come from the file Windows names ({read.PlainIcons} of {panel.Count} show Control Panel's own)",
                  system?.IconSource is { Length: > 0 } && AppEntry.IconFromSource(system.IconSource) != null &&
                  AppEntry.IconFromSource(winFile + ",99999") == null && read.PlainIcons * 10 < panel.Count &&
                  AppEntry.ControlPanelIcon(null) != null && ReferenceEquals(AppEntry.ControlPanelIcon(null), AppEntry.ControlPanelIcon("nonsense")));
            // Real files, so that only the folder rule can refuse them: a copy of control.exe (which has an icon) outside
            // those folders, and shell32.dll itself reached by a detour through "..".
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var detour = Path.Combine(windowsDir, "..", Path.GetFileName(windowsDir), "System32", "shell32.dll");
            var outside = Path.Combine(Path.GetTempPath(), $"RestoreWin10.SelfTest.{Environment.ProcessId}.exe");
            try
            {
                File.Copy(Launcher.Sys("control.exe"), outside, overwrite: true);
                Check("Control Panel: icons are read only from files in the Windows and Program Files folders, never elsewhere or by a detour",
                      ControlPanelIndex.IconSourceAllowed(winFile + ",-16") && AppEntry.IconFromSource(Launcher.Sys("control.exe") + ",0") != null &&
                      File.Exists(outside) && !ControlPanelIndex.IconSourceAllowed(outside + ",0") && AppEntry.IconFromSource(outside + ",0") == null &&
                      File.Exists(detour) && !ControlPanelIndex.IconSourceAllowed(detour + ",0") && AppEntry.IconFromSource(detour + ",0") == null &&
                      !ControlPanelIndex.IconSourceAllowed(@"\\server\share\a.dll,0") && !ControlPanelIndex.IconSourceAllowed(winFile) &&
                      !ControlPanelIndex.IconSourceAllowed(winFile + ",x") &&
                      !ControlPanelIndex.IconSourceAllowed(Path.Combine(Environment.SystemDirectory, "no-such-file.dll") + ",0"));
            }
            finally { try { File.Delete(outside); } catch { } }
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                var tilde = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
                tilde.NumberFormat.NegativeSign = "~";   // a display language whose minus sign is not "-"
                System.Globalization.CultureInfo.CurrentCulture = tilde;
                Check("Control Panel: an icon's index reads the same in any display language",
                      ControlPanelIndex.SplitIconSource(winFile + ",-16") is { Index: -16 } s && s.File == winFile &&
                      ControlPanelIndex.SplitIconSource(winFile + ",~16") == null && ControlPanelIndex.SplitIconSource("-16") == null);
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = culture; }

            // The helper's answer is data: checked line by line.
            string good = "E\tEnvironment\t" + task + envTask + "\t" + winFile + ",-16";
            string Answer(params string[] lines) => string.Join("\n", lines.Prepend("RestoreWin10 Control Panel index 1")) + "\n";
            var p1 = ControlPanelIndex.Parse(Answer(good, "N\t1", "END"));
            Check("Control Panel: the helper's answer is understood only in its own form (a header, known lines, an end)",
                  p1.Failure == null && p1.Entries.Count == 1 && p1.Listed == 1 && p1.Entries[0].IconSource != null &&
                  ControlPanelIndex.Parse(Answer(good, "N\t1")).Failure != null &&                                // cut short
                  ControlPanelIndex.Parse(Answer(good, "END").Replace("index 1", "index 2")).Failure != null &&    // another format
                  ControlPanelIndex.Parse(Answer(good, "X\ta", "END")).Failure != null &&                         // a line it does not know
                  ControlPanelIndex.Parse(Answer(good, "END", good)).Failure != null &&                           // more after the end
                  ControlPanelIndex.Parse(Answer(good, "E\ta\tb\tc\td", "END")).Failure != null &&                // a field too many
                  ControlPanelIndex.Parse(Answer(good, "E\t" + new string('x', 3000) + "\t\t", "END")).Failure != null &&   // an overlong line
                  ControlPanelIndex.Parse(Answer("E\tCalc\tC:\\Windows\\System32\\calc.exe\t", "END")).Failure != null &&     // nothing usable
                  ControlPanelIndex.Parse("").Failure != null);
            var p2 = ControlPanelIndex.Parse(Answer(good, "E\tCalc\tC:\\Windows\\System32\\calc.exe\t", "E\tBell\u0007\t" + task + accountTask + "\t",
                                                    "E\tTwice\t" + task + envTask + "\t", "E\tFar icon\t" + items + power + "\t\\\\server\\share\\a.dll,0", "END"));
            Check("Control Panel: entries that are not exact ids, have odd names or come twice are refused; an icon from elsewhere is not read",
                  p2.Failure == null && p2.Entries.Count == 2 && p2.Refused == 3 && p2.PlainIcons == 1 && p2.Entries[1].IconSource == null);
            // Entries Windows names only by their id ("::{21EC2020-...}\::{38A98528-...}") are never listed, as their id would
            // match "a" or "b": not in what either read kept, and refused when the helper's answer holds one.
            var idNamed = ControlPanelIndex.Parse(Answer(good, "E\t" + items + power + "\t" + items + power + "\t",
                                                         "E\t{025A5937-A6BE-4686-A844-36FE4BEC8B6D}\t" + task + accountTask + "\t", "END"));
            Check($"Control Panel: an entry with no name of its own (named by its id) is never listed ({nameless} on this PC left out)",
                  inProcess.Entries.Concat(read.Entries).All(e => !ControlPanelIndex.IsId(e.Name)) &&
                  idNamed.Failure == null && idNamed.Entries.Count == 1 && idNamed.Refused == 2);
            // A read with nothing usable still says why: the folders' error codes and what was left out reach crash.log.
            var unread = ControlPanelIndex.Parse(Answer("P\titems: the folder could not be listed (0x80070005)", "D\tno id form: " + items + "Fonts", "N\t1", "END"));
            var unreadNote = StartMenu.ControlPanelNote(unread) ?? "";
            Check("Control Panel: a read with nothing usable keeps Windows' error codes and what was left out, and crash.log gets them",
                  unread.Failure != null && unread.Problems.Count == 1 && unread.Dropped.Count == 1 && unread.Listed == 1 &&
                  unreadNote.Contains("not read") && unreadNote.Contains("0x80070005") && unreadNote.Contains("no id form"));
            // Failed reads are tried again ever more rarely; one that works starts that over.
            var cpWaits = new List<long>();
            int cpFailures = 0;
            foreach (var failedRead in new[] { true, true, true, true, false, true })
            {
                (cpFailures, var cpWait) = StartMenu.AfterControlPanelRead(cpFailures, failedRead);
                cpWaits.Add(cpWait / 60_000);
            }
            Check($"search: a failed Control Panel read is tried again after 5 minutes, then 15, then hourly; one that works starts over ({string.Join(", ", cpWaits)} min)",
                  cpWaits.SequenceEqual(new long[] { 5, 15, 60, 60, 60, 5 }));

            // Ranking, and the taskbar box's eight places.
            var cp = new AppEntry { Name = "Edit the system environment variables", Path = task + envTask };
            var app = new AppEntry { Name = "Credential Manager", Path = @"C:\x\a.lnk" };
            Check("search: the start of the name ranks first, then a word's start, then anywhere inside; short queries find Control Panel entries by a word's start only",
                  cp.Rank("Edit") == AppEntry.NameStart && cp.Rank("env") == AppEntry.WordStart && cp.Rank("ironment") == AppEntry.Inside &&
                  cp.Rank("vi") == AppEntry.NoMatch && cp.Rank("va") == AppEntry.WordStart && cp.Rank("zz") == AppEntry.NoMatch &&
                  app.Rank("ed") == AppEntry.Inside && app.Rank("man") == AppEntry.WordStart);
            var nine = Enumerable.Range(1, 9).Select(i => new AppEntry { Name = $"App {i} env", Path = $@"C:\x\{i}.lnk" }).ToList();
            var strong = new AppEntry { Name = "Environment variables", Path = task + accountTask };
            var weak = new AppEntry { Name = "Reenvisioned", Path = items + power };
            var many = StartMenu.Arrange(nine.Append(strong).Append(weak).ToList(), "env", 8);
            var few = StartMenu.Arrange(nine.Take(2).Append(strong).Append(weak).ToList(), "env", 8);
            var none = StartMenu.Arrange(nine.Append(weak).ToList(), "env", 8);
            Check("search: in the taskbar box a Control Panel entry whose name or word starts with the query keeps a place; one that merely contains it never takes an app's",
                  many.Count == 8 && many.Contains(strong) && !many.Contains(weak) && many.Count(a => !a.IsControlPanel) == 7 &&
                  few.Count == 4 && few[2] == strong && few[3] == weak && none.Count == 8 && !none.Contains(weak));
            Check("search: results redrawn with the same Control Panel list are recognised as unchanged",
                  StartMenu.SameEntries(panel, panel.ToList()) && !StartMenu.SameEntries(panel, panel.Skip(1).ToList()) &&
                  !StartMenu.SameEntries(new() { cp }, new() { new AppEntry { Name = cp.Name, Path = cp.Path, IconSource = winFile + ",0" } }));
            Check("search: in both boxes the arrows go round: one row on, from the last row to the first and back; from no row, Down starts at the first and Up at the last",
                  StartMenu.NextRow(0, 1, 3) == 1 && StartMenu.NextRow(2, 1, 3) == 0 && StartMenu.NextRow(0, -1, 3) == 2 && StartMenu.NextRow(1, -1, 3) == 0 &&
                  StartMenu.NextRow(-1, 1, 3) == 0 && StartMenu.NextRow(-1, -1, 3) == 2 && StartMenu.NextRow(0, 1, 1) == 0 && StartMenu.NextRow(0, -1, 1) == 0 &&
                  StartMenu.NextRow(-1, 1, 0) == -1);
        }
        // ---- the self-check sees files mapped into this process, and leaves Windows, .NET and its own folder out ----
        {
            var probe = Path.Combine(Path.GetTempPath(), $"RestoreWin10.SelfTest.{Environment.ProcessId}.bin");
            try
            {
                File.WriteAllBytes(probe, new byte[4096]);
                using (var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(probe, FileMode.Open, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read))
                using (var view = map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read))
                {
                    var mapped = ModuleWatch.Mapped();
                    Check("self-check: a file mapped as data is seen, with its drive-letter path",
                          mapped.Any(m => !m.image && string.Equals(m.path, probe, StringComparison.OrdinalIgnoreCase)));
                    Check("self-check: DLLs are seen as images (kernel32.dll)",
                          mapped.Any(m => m.image && m.path.EndsWith(@"\kernel32.dll", StringComparison.OrdinalIgnoreCase)));
                }
            }
            finally { try { File.Delete(probe); } catch { } }
            Check("self-check: Windows, .NET and its own folder are expected; anything else is noted",
                  ModuleWatch.Ignored(Path.Combine(Environment.SystemDirectory, "kernel32.dll")) &&
                  ModuleWatch.Ignored(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"dotnet\shared\x.dll")) &&
                  ModuleWatch.Ignored(Path.Combine(AppContext.BaseDirectory, "RestoreWin10.dll")) &&
                  ModuleWatch.Ignored(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Explorer\iconcache_48.db")) &&
                  ModuleWatch.Ignored(@"C:\$Extend\$Deleted\00AD000000014AB6047B27E0") &&
                  !ModuleWatch.Ignored(@"C:\Program Files\Common Files\microsoft shared\ClickToRun\C2R64.dll") &&
                  !ModuleWatch.Ignored(probe));
        }
        // ---- the strip between the preview and its button counts as the way between them (measured at 200 %) ----
        {
            var preview = new System.Windows.Rect(200, 1390, 896, 322);   // above a bottom bar, 8 px of gap
            var button = new System.Windows.Rect(600, 1720, 96, 80);
            Check("preview gap: a pointer in the strip between the preview and its button is on its way",
                  Taskbar.InGap(preview, button, new System.Windows.Point(650, 1715)) && Taskbar.InGap(preview, button, new System.Windows.Point(300, 1712)));
            Check("preview gap: over the preview, beside it or on the bar is not the strip",
                  !Taskbar.InGap(preview, button, new System.Windows.Point(650, 1500)) && !Taskbar.InGap(preview, button, new System.Windows.Point(1200, 1715)) &&
                  !Taskbar.InGap(preview, button, new System.Windows.Point(650, 1760)));
            Check("preview gap: below a bar docked at the top as well",
                  Taskbar.InGap(new System.Windows.Rect(200, 88, 896, 322), new System.Windows.Rect(600, 0, 96, 80), new System.Windows.Point(650, 84)));
        }

        Check("tray: only System32's SecurityHealthSystray.exe counts as Windows Security",
              TrayHost.IsWindowsSecurity(new TrayIcon { Owner = Path.Combine(Environment.SystemDirectory, "SecurityHealthSystray.exe") }) &&
              !TrayHost.IsWindowsSecurity(new TrayIcon { Owner = @"C:\Users\a\Downloads\SecurityHealthSystray.exe" }));
        Check("tray: the program's own tooltip wins when it gives one",
              new TrayIcon { Owner = Path.Combine(Environment.SystemDirectory, "notepad.exe"), Tooltip = "Mine" }.DisplayTip == "Mine");
        Check("tray: a program name comes from its file description",
              TrayIcon.ProgramName(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) is { Length: > 0 } en && en != "explorer");

        // ---- Phase 6: jump lists (F-09) and the Run-box lookup (F-10) ----
        Check("jump lists: full paths are offered, local or network",
              Launcher.IsDocumentPath(@"C:\Users\a\report.docx") && Launcher.IsDocumentPath(@"\\server\share\report.docx"));
        Check("jump lists: shell names, web addresses, device paths and quotes are not",
              !Launcher.IsDocumentPath("knownfolder:{FDD39AD0-238F-46AF-ADB4-6C85480369C7}") && !Launcher.IsDocumentPath("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}") &&
              !Launcher.IsDocumentPath("https://example.com/a.docx") && !Launcher.IsDocumentPath(@"\\?\C:\a.txt") && !Launcher.IsDocumentPath("C:\\a\"b.txt"));
        Check("network paths are not on this PC (no icon lookups there)", Launcher.IsOnThisPc(Environment.SystemDirectory) && !Launcher.IsOnThisPc(@"\\server\share\a.txt"));
        Check("Run-box lookup: a protocol link, a web address or a network path is never a command",
              AppEntry.FromCommand("ms-msdt:/id") == null && AppEntry.FromCommand("https://example.com") == null && AppEntry.FromCommand(@"\\server\x.exe") == null);
        Check("Run-box lookup: Windows' own commands are still found", AppEntry.FromCommand("regedit")?.Path.StartsWith(
              Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase) == true && AppEntry.FromCommand("services.msc") != null);

        // ---- memory (Phase 7) ----
        Check("memory: the managed heap has its 64 MB ceiling", GC.GetGCMemoryInfo().TotalAvailableMemoryBytes == 64L * 1024 * 1024);
        Check("memory: no tiered compilation (precompiled code is not compiled again)",
              AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out bool tiered) ? !tiered : AppContext.GetData("System.Runtime.TieredCompilation") is "false" or false);

        // ---- program tasks in jump lists (Phase 6) ----
        var sample = JumpTasks.Read(JumpTasks.Sample(Environment.ProcessPath!));
        Check("tasks: a named category and the tasks are read, separators kept",
              sample.Count == 4 && sample[0] is { Category: "Pinned sites", Title: "Open example", Arguments: "--site example" } &&
              sample[1] is { Category: "Tasks", Title: "New window", Arguments: "-new-window" } && sample[2].IsSeparator && sample[3].Title == "New private window");
        var cut = JumpTasks.Sample(Environment.ProcessPath!);
        Check("tasks: a file cut short gives what was whole before the cut, no more", JumpTasks.Read(cut[..(cut.Length / 2)]).Count < 4);
        Check("tasks: only programs from the program's own folder, or the folder above it",
              JumpTasks.SameHome(@"C:\Program Files\Mozilla Firefox\firefox.exe", @"C:\Program Files\Mozilla Firefox\firefox.exe") &&
              JumpTasks.SameHome(@"C:\Users\a\AppData\Local\Discord\Update.exe", @"C:\Users\a\AppData\Local\Discord\app-1.0\Discord.exe") &&
              !JumpTasks.SameHome(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", @"C:\Program Files\Mozilla Firefox\firefox.exe") &&
              !JumpTasks.SameHome(@"C:\Program Files\Other\x.exe", @"C:\Program Files\Mozilla Firefox\firefox.exe"));
        Check("tasks: not a jump-list file", JumpTasks.Read(new byte[] { 2, 0, 0, 0, 200, 0, 0, 0, 0, 0, 0, 0, 9, 9, 9, 9 }).Count == 0);
        int taskFiles = 0, tasksFound = 0;
        foreach (var f in Directory.EnumerateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Recent\CustomDestinations"), "*.customDestinations-ms"))
        {
            taskFiles++;
            tasksFound += JumpTasks.Read(File.ReadAllBytes(f)).Count(t => !t.IsSeparator);
        }
        log.AppendLine($"info  program tasks on this PC: {tasksFound} in {taskFiles} files");

        // ---- Windows key (Phase 5 fix): the hook lives on its own thread, so a busy UI thread cannot get it dropped ----
        var winKey = new KeyHook();
        winKey.Install();
        Check("Windows key: hook accepted by Windows, on its own thread", winKey.Installed);
        winKey.Dispose();
        Check("Windows key: hook released on exit", !winKey.Installed);

        // ---- battery icon (Phase 5): only when Windows reports a system battery ----
        static Battery.Status Power(byte ac, byte flag, byte pct, byte saver = 0, int left = -1) =>
            new() { ACLineStatus = ac, BatteryFlag = flag, BatteryLifePercent = pct, SystemStatusFlag = saver, BatteryLifeTime = left, BatteryFullLifeTime = -1 };
        Check("battery: a desktop (no system battery) shows no icon", Battery.Describe(Power(1, 128, 255)) == null);
        Check("battery: Windows unable to tell shows no icon", Battery.Describe(Power(255, 255, 255)) == null);
        Check("battery: on battery, 57% with time left", Battery.Describe(Power(0, 0, 57, left: 2 * 3600 + 5 * 60)) is { Glyph: "", Tooltip: "2 hr 5 min (57%) remaining" });
        Check("battery: under an hour, minutes only", Battery.Describe(Power(0, 2, 30, left: 45 * 60))?.Tooltip == "45 min (30%) remaining");
        Check("battery: plugged in and charging", Battery.Describe(Power(1, 8, 57)) is { Glyph: "", Tooltip: "57% available (plugged in)" });
        Check("battery: plugged in and full", Battery.Describe(Power(1, 1, 100)) is { Glyph: "", Tooltip: "Fully charged (100%)" });
        Check("battery: battery saver on", Battery.Describe(Power(0, 0, 4, saver: 1))?.Glyph == "");
        Check("battery: charge unknown", Battery.Describe(Power(0, 1, 255))?.Glyph == "");
        var here = Battery.Read();
        log.AppendLine("info  this PC's battery: " + (here == null ? "none (no icon)" : here.Tooltip));

        // How many of File Explorer's frequent folders read back (a count only: the paths themselves stay private).
        var fe = JumpLists.Recent(new[] { "f01b4d95cf55d32a" }, 15);
        log.AppendLine($"info  File Explorer jump list: {fe.Count} entries readable, {fe.Count(e => e.Pinned)} pinned, {fe.Count(e => e.Name != null)} Windows folders by name" +
                       $" ({string.Join(", ", fe.Where(e => e.Name != null).Select(e => e.Name))}); pinned in order: {fe.Where(e => e.Pinned).Select(e => e.PinOrder).SequenceEqual(fe.Where(e => e.Pinned).Select(e => e.PinOrder).Order())}");
        log.AppendLine("info  this PC's Folders setting: " + StartPlaces.Signature() + " -> " +
                       string.Join(", ", StartPlaces.Read(_ => { }, () => { }, () => { }, () => { }).Select(p => p.Label)));

        // ---- native calls: each one Windows has in an ANSI and a Unicode form is bound to the Unicode one. A declaration
        //      without CharSet binds to the ANSI form ("SendMessageA"), which would turn text into the ANSI code page. ----
        {
            const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
                                                       System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            int declared = 0;
            var ansiBound = new List<string>();
            foreach (var type in typeof(App).Assembly.GetTypes())
                foreach (var m in type.GetMethods(all))
                {
                    if (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Runtime.InteropServices.DllImportAttribute>(m) is not { } d) continue;
                    declared++;
                    if (d.CharSet is System.Runtime.InteropServices.CharSet.Unicode or System.Runtime.InteropServices.CharSet.Auto || d.ExactSpelling) continue;
                    if (!System.Runtime.InteropServices.NativeLibrary.TryLoad(d.Value, typeof(App).Assembly,
                            System.Runtime.InteropServices.DllImportSearchPath.System32, out var lib)) continue;
                    // An ANSI declaration binds to the plain name if Windows has one, otherwise to the name with "A".
                    var entry = d.EntryPoint ?? m.Name;
                    if (!System.Runtime.InteropServices.NativeLibrary.TryGetExport(lib, entry, out _) &&
                        System.Runtime.InteropServices.NativeLibrary.TryGetExport(lib, entry + "A", out _) &&
                        System.Runtime.InteropServices.NativeLibrary.TryGetExport(lib, entry + "W", out _))
                        ansiBound.Add(type.Name + "." + m.Name);
                }
            Check($"native calls: none is bound to Windows' ANSI form where a Unicode one exists ({declared} declarations){(ansiBound.Count == 0 ? "" : ": " + string.Join(", ", ansiBound))}",
                  declared > 100 && ansiBound.Count == 0);
        }

        // ---- programs started from RestoreWin10 get the environment Windows gives the account now (last: it changes this
        //      process's variables) ----
        {
            var cmp = StringComparer.OrdinalIgnoreCase;
            var before = new Dictionary<string, string>(cmp) { ["Path"] = @"C:\a", ["Gone"] = "1", ["Same"] = "s" };
            var after = new Dictionary<string, string>(cmp) { ["Path"] = @"C:\a;C:\b", ["Same"] = "s", ["New"] = "n" };
            var current = new Dictionary<string, string>(cmp) { ["PATH"] = @"C:\a", ["Gone"] = "1", ["Same"] = "s", ["Mine"] = "m" };
            var changes = EnvironmentRefresh.Changes(before, after, current);
            Check("environment: changed and new variables are set, ones Windows no longer gives go, this process's own stay",
                  changes.Count == 3 && changes.Contains(("Path", @"C:\a;C:\b")) && changes.Contains(("New", "n")) && changes.Contains(("Gone", null)) &&
                  !changes.Any(c => c.Name is "Same" or "Mine"));
            var windows = EnvironmentRefresh.Read();
            Check($"environment: the variables Windows gives this account are read ({windows?.Count ?? 0})",
                  windows != null && windows.ContainsKey("Path") && windows.ContainsKey("SystemRoot") && windows.ContainsKey("USERPROFILE"));
            var oldPath = Environment.GetEnvironmentVariable("Path");
            try
            {
                Environment.SetEnvironmentVariable("Path", @"C:\stale");                 // as if the PATH had been edited since the start
                Environment.SetEnvironmentVariable("RESTOREWIN10_SELFTEST", "kept");     // a variable of this process alone
                int changed = EnvironmentRefresh.Refresh();
                var (code, output) = Launcher.Helper(Launcher.Sys("cmd.exe"), "/d", "/c", "set");
                Check($"environment: once Windows announces a change, this process and the programs it starts have Windows' PATH ({changed} changed)",
                      changed >= 1 && windows != null && Environment.GetEnvironmentVariable("Path") == windows["Path"] &&
                      Environment.GetEnvironmentVariable("RESTOREWIN10_SELFTEST") == "kept" && code == 0 &&
                      output.Contains("\r\nPath=" + windows["Path"] + "\r\n", StringComparison.OrdinalIgnoreCase) &&
                      !output.Contains(@"C:\stale", StringComparison.OrdinalIgnoreCase) && output.Contains("RESTOREWIN10_SELFTEST=kept"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("Path", oldPath);
                Environment.SetEnvironmentVariable("RESTOREWIN10_SELFTEST", null);
            }
            // The announcement as Windows delivers it to a top-level window (here a hidden one of the self-test's own): only
            // "Environment" starts a read, and that read brings the PATH back with nothing else done.
            var listener = new System.Windows.Window();
            var announced = System.Runtime.InteropServices.Marshal.StringToHGlobalUni("Environment");
            var announcedAnsi = System.Runtime.InteropServices.Marshal.StringToHGlobalAnsi("Environment");
            var policy = System.Runtime.InteropServices.Marshal.StringToHGlobalUni("Policy");
            var pathBefore = Environment.GetEnvironmentVariable("Path");
            // Milliseconds until the PATH, made stale first, is Windows' again after the announcement; -1 if it never is.
            long Followed(Action announce)
            {
                Environment.SetEnvironmentVariable("Path", @"C:\stale");
                announce();
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (Environment.GetEnvironmentVariable("Path") == @"C:\stale" && waited.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                return windows != null && Environment.GetEnvironmentVariable("Path") == windows["Path"] ? waited.ElapsedMilliseconds : -1;
            }
            try
            {
                // Started by a program with an older environment (the installer run from a previous RestoreWin10, Task
                // Scheduler): the PATH is Windows' again at the start, with no announcement.
                Environment.SetEnvironmentVariable("Path", @"C:\stale");
                var started = System.Diagnostics.Stopwatch.StartNew();
                EnvironmentRefresh.Start(listener);
                while (Environment.GetEnvironmentVariable("Path") == @"C:\stale" && started.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                bool startFixed = windows != null && Environment.GetEnvironmentVariable("Path") == windows["Path"];
                long startMs = started.ElapsedMilliseconds;
                EnvironmentRefresh.Refresh();   // one refresh at a time: this waits for the start's own to finish
                Check($"environment: at the start, a PATH older than Windows' is brought up to date with no announcement ({(startFixed ? startMs + " ms" : "still old after 5 s")})",
                      startFixed);
                var hwnd = new System.Windows.Interop.WindowInteropHelper(listener).Handle;
                Environment.SetEnvironmentVariable("Path", @"C:\stale");
                SendMessageW(hwnd, 0x001A /* WM_SETTINGCHANGE */, 0, policy);
                Thread.Sleep(500);
                bool otherIgnored = Environment.GetEnvironmentVariable("Path") == @"C:\stale";
                long unicode = Followed(() => SendMessageW(hwnd, 0x001A, 0, announced));
                long ansi = Followed(() => SendMessageA(hwnd, 0x001A, 0, announcedAnsi));   // as a program built for ANSI sends it
                Check($"environment: Windows' announcement reaches the window from Unicode and ANSI senders, and the PATH follows ({unicode} / {ansi} ms); other announcements read nothing",
                      otherIgnored && unicode >= 0 && ansi >= 0);
            }
            finally
            {
                listener.Close();
                System.Runtime.InteropServices.Marshal.FreeHGlobal(announced);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(announcedAnsi);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(policy);
                Environment.SetEnvironmentVariable("Path", pathBefore);
            }
        }
        Since212(Check, log);

        log.AppendLine($"{failures} failure(s)");
        Directory.CreateDirectory(Identity.DataDir);
        File.WriteAllText(Identity.DataFile("selftest.txt"), log.ToString());
        return failures;
    }

    /// <summary>The checks added with 2.1.2 (the audit of 2.1.1).</summary>
    static void Since212(Action<string, bool> Check, StringBuilder log)
    {
        // ---- 2.1.2: settings survive a cut-off save, a locked file and a damaged one ----
        {
            var dir = Path.Combine(Path.GetTempPath(), "RestoreWin10.SelfTest.settings");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            try
            {
                var file = Path.Combine(dir, "state.json");
                static byte[] Settings(string pin) => Encoding.UTF8.GetBytes(
                    $$"""{ "TaskbarSeeded": true, "TaskbarPins": [ "C:\\Windows\\{{pin}}.exe", "\\\\server\\share\\x.exe" ] }""");
                static string Pins(State s) => string.Join(",", s.TaskbarPins.Select(Path.GetFileNameWithoutExtension));

                // A save under way, seen by a reader that opened the file before it: still the whole old file. (Written in
                // place, the file is emptied first, which is what a power cut at that moment leaves.)
                State.WriteFile(file, Settings("first"));
                using (var before = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    State.WriteFile(file, Settings("second"));
                    using var r = new StreamReader(before);
                    Check("settings: a save never touches the old file, only takes its place", r.ReadToEnd() == Encoding.UTF8.GetString(Settings("first")) &&
                          File.ReadAllBytes(file).SequenceEqual(Settings("second")) && !File.Exists(file + ".tmp"));
                }
                bool refused = false;
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // a program that lets nobody replace it
                    try { State.WriteFile(file, Settings("third")); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
                Check("settings: a save that cannot take the file's place says so and leaves the old file whole", refused && File.ReadAllBytes(file).SequenceEqual(Settings("second")));

                var good = State.LoadFrom(file);
                Check("settings: a file that loads well is used, checked, and kept as .bak", Pins(good) == "second" && !good.KeepFile && !good.Recovered &&
                      File.ReadAllBytes(file + ".bak").SequenceEqual(Settings("second")));

                State.WriteFile(file, Settings("newer"));
                State locked;
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) locked = State.LoadFrom(file, tries: 3);
                Check("settings: a file another program holds is left alone, and the .bak is used for this run",
                      Pins(locked) == "second" && locked.KeepFile && locked.Recovered && !File.Exists(file + ".bad") && File.ReadAllBytes(file).SequenceEqual(Settings("newer")));
                var real = Identity.DataFile("state.json");
                var was = File.Exists(real) ? File.ReadAllBytes(real) : null;
                locked.Save();
                Check("settings: such a run saves nothing", was == null ? !File.Exists(real) : File.ReadAllBytes(real).SequenceEqual(was));
                var release = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var freed = new Thread(() => { Thread.Sleep(250); release.Dispose(); });
                freed.Start();
                var waited = State.LoadFrom(file);
                freed.Join();
                Check("settings: a file held only for a moment is waited for", Pins(waited) == "newer" && !waited.KeepFile && !waited.Recovered);

                // Once the program lets go, the run that had to do without the file takes it over.
                locked.ExplorerTaskbarState = 2;
                locked.TaskbarPins.Add(@"C:\Windows\meanwhile.exe");
                bool early;
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) early = locked.ReadAgain(file);
                Check("settings: a file that is still held is not taken over yet", !early && locked.KeepFile && Pins(locked) == "second,meanwhile");
                File.WriteAllBytes(file, new byte[64]);
                early = locked.ReadAgain(file);
                Check("settings: nor is one that turns out to be damaged", !early && locked.KeepFile && !File.Exists(file + ".bad"));
                var full = new State { Seeded = true, TaskbarSeeded = true, WindowsPinsImported = true, StartHeight = 0.5, SearchMode = 2, ShowTaskView = false,
                    TaskbarOptionsMigrated = true, KeepBlueWhileAccent = "0078D7", TaskbarStyle = "opaque" };
                full.TaskbarPins.Add(Launcher.Explorer); full.TrayPinned.Add(Launcher.Explorer); full.Usage[Launcher.Explorer] = 3;
                full.TaskbarPinLaunch[Launcher.Explorer] = @"C:\Windows\a.lnk"; full.FirstSeen[Launcher.Explorer] = new DateTime(2026, 11, 4);
                full.Groups.Add(new("Group", new() { new(Launcher.Explorer, "W") })); full.Tiles.Add(new(Launcher.Explorer, "S"));
                static string Text(State s) => System.Text.Json.JsonSerializer.Serialize(s);
                var untouched = typeof(State).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    .Where(p => p.Name != nameof(State.ExplorerTaskbarState) &&
                                System.Text.Json.JsonSerializer.Serialize(p.GetValue(full)) == System.Text.Json.JsonSerializer.Serialize(p.GetValue(new State()))).Select(p => p.Name).ToList();
                State.WriteFile(file, Encoding.UTF8.GetBytes(Text(full)));
                bool taken = locked.ReadAgain(file);
                full.ExplorerTaskbarState = 2;   // the file has none: this run's stays
                Check($"settings: once it can be read, every setting in it is in use, and saving goes on (not covered: {untouched.Count} {string.Join(" ", untouched)})",
                      untouched.Count == 0 && taken && !locked.KeepFile && !locked.Recovered && Text(locked) == Text(full) && !locked.ReadAgain(file));
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) locked = State.LoadFrom(file, tries: 1);
                locked.ExplorerTaskbarState = 2;
                full.ExplorerTaskbarState = 1;   // the file has one, from a run that ended abruptly: the user's own
                State.WriteFile(file, Encoding.UTF8.GetBytes(Text(full)));
                Check("settings: the taskbar setting recorded in the file wins over what this run found", locked.ReadAgain(file) && locked.ExplorerTaskbarState == 1);
                State.WriteFile(file, Settings("newer"));
                State.LoadFrom(file);

                foreach (var (what, bytes) in new[] { ("emptied", Array.Empty<byte>()), ("filled with zeros", new byte[4096]), ("cut off", Settings("cut")[..40]) })
                {
                    File.WriteAllBytes(file, bytes);
                    var s = State.LoadFrom(file);
                    Check($"settings: a file that was {what} is kept as .bad and the .bak takes its place", Pins(s) == "newer" && s.Recovered && !s.KeepFile &&
                          File.ReadAllBytes(file + ".bad").SequenceEqual(bytes) && File.ReadAllBytes(file + ".bak").SequenceEqual(Settings("newer")));
                }
                State.WriteFile(file, Encoding.UTF8.GetBytes("{ }"));
                var blank = State.LoadFrom(file);
                Check("settings: a blank file does not take the .bak's place", Pins(blank) == "" && File.ReadAllBytes(file + ".bak").SequenceEqual(Settings("newer")));
                File.Delete(file);
                var none = State.LoadFrom(file);
                Check("settings: no file at all is a first run (deleting it still resets RestoreWin10)", Pins(none) == "" && !none.Recovered && !none.KeepFile);
                File.WriteAllBytes(file, new byte[10]); File.Delete(file + ".bak");
                var lost = State.LoadFrom(file);
                Check("settings: damaged and no .bak: blank, and known to be so", Pins(lost) == "" && lost.Recovered && !lost.KeepFile);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
        // ---- 2.1.2: a Start Menu folder closed to this account does not empty Start ----
        {
            var root = Path.Combine(Path.GetTempPath(), "RestoreWin10.SelfTest.menu");
            var closed = new DirectoryInfo(Path.Combine(root, "Closed"));
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var deny = new System.Security.AccessControl.FileSystemAccessRule(me, System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "Open", "Deeper"));
                closed.Create();
                foreach (var f in new[] { "a.lnk", @"Open\b.lnk", @"Open\Deeper\c.LNK", @"Open\other.txt", @"Closed\d.lnk" }) File.WriteAllText(Path.Combine(root, f), "");
                File.SetAttributes(Path.Combine(root, "a.lnk"), FileAttributes.Hidden | FileAttributes.System);
                string Found() => string.Join(" ", AppEntry.LinksIn(root).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
                var all = Found();
                var acl = closed.GetAccessControl(); acl.AddAccessRule(deny); closed.SetAccessControl(acl);
                bool isClosed = false;
                try { Directory.GetFiles(closed.FullName); } catch (UnauthorizedAccessException) { isClosed = true; }
                string without;
                try { without = Found(); } catch (Exception ex) { without = ex.GetType().Name; }
                Check($"app list: hidden shortcuts and subfolders are read, and a folder this account may not open is left out ({all} / {without})",
                      isClosed && all == "a.lnk b.lnk c.LNK d.lnk" && without == "a.lnk b.lnk c.LNK");
            }
            finally
            {
                try { var acl = closed.GetAccessControl(); acl.RemoveAccessRule(deny); closed.SetAccessControl(acl); Directory.Delete(root, true); } catch { }
            }
        }
        // ---- 2.1.2: the first Windows-key tap after Win+L ----
        {
            // W/w: a Windows key down/up; x/X: another key down/up. The answer has a T where a tap ended.
            static string Taps(string keys)
            {
                var hook = new KeyHook();   // never installed: only its bookkeeping
                return string.Concat(keys.Select(c => hook.IsTap(c is 'W' or 'w', c is 'W' or 'x', c is 'w' or 'X') ? "T" : "-"));
            }
            foreach (var (what, keys, expected) in new[]
            {
                ("a tap", "Ww", "-T"),
                ("two taps", "WwWw", "-T-T"),
                ("held down (it repeats)", "WWWWw", "----T"),
                ("Win+E", "WxXw", "----"),
                ("Win+E with E let go last", "WxwX", "----"),
                ("Win+E, then a tap", "WxXwWw", "-----T"),
                ("Win+L with Win let go on the lock screen, then a tap", "WxWw", "---T"),
                ("Win+L with Win let go on the lock screen, then Win+E", "WxWxXw", "------"),
                ("a key held before Win", "xWwX", "--T-"),
                ("typing", "xXxX", "----"),
            })
            {
                var got = Taps(keys);
                Check($"Windows key: {what}: {got}", got == expected);
            }
        }
        // ---- 2.1.2: asked last to close when Windows shuts down ----
        AppRestart.CloseLast();
        Check($"shutting down: Windows asks RestoreWin10 after the ordinary programs (level 0x{AppRestart.ShutdownLevel:x})", AppRestart.ShutdownLevel == AppRestart.LastLevel);
        // ---- 2.1.2: crashes .NET does not report are counted from Windows' own log ----
        {
            var now = DateTime.UtcNow;   // (local times would be an hour out across a clock change)
            var seen = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);
            try
            {
                using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery("Application",
                    System.Diagnostics.Eventing.Reader.PathType.LogName, "*[System[Provider[@Name='Application Error'] and EventID=1000]]"));
                while (reader.ReadEvent() is { } ev)
                    using (ev)
                        if (ev.TimeCreated?.ToUniversalTime() is { } at && ev.Properties.Count > 0 && ev.Properties[0].Value is string p && !p.Contains('\''))
                            (seen.TryGetValue(p, out var l) ? l : seen[p] = new()).Add(at);
            }
            catch (Exception ex) { log.AppendLine("info  Windows' application log could not be read: " + ex.Message); }
            var year = TimeSpan.FromDays(400);
            int right = seen.Count(kv => RecentCrashes.InWindowsLog(year, kv.Key) == Math.Min(10, kv.Value.Count(t => now - t < year)));
            int newest = seen.Count(kv => RecentCrashes.InWindowsLog(now - kv.Value.Max() + TimeSpan.FromMinutes(1), kv.Key) >= 1 &&
                                          RecentCrashes.InWindowsLog(now - kv.Value.Max() - TimeSpan.FromMinutes(1), kv.Key) == 0);
            Check($"crash loop: Windows' log is counted right for every program in it, and only within the time asked for ({right} and {newest} of {seen.Count} programs)",
                  seen.Count > 0 && right == seen.Count && newest == seen.Count);
            Check("crash loop: a program that never crashed counts 0, and so does no time at all",
                  RecentCrashes.InWindowsLog(year, "RestoreWin10.SelfTest.NoSuchProgram.exe") == 0 && RecentCrashes.InWindowsLog(TimeSpan.Zero) == 0);
            var boot = new DateTime(2026, 11, 4, 12, 15, 19);
            var note = RunRecord.Describe("pid=4321 started=2026-11-04T12:16:48 seen=2026-11-06T07:31:00", boot, crashed: true);
            Check("run record: a crash Windows recorded is called one, and does not count as ended from outside",
                  note != null && note.Contains("recorded a crash") && !note.Contains("from outside") &&
                  CrashLog.CountForcedEnds(new[] { "2026-11-06 07:33:00 [note] " + note }, new DateTime(2026, 11, 6, 7, 35, 0), TimeSpan.FromMinutes(30)) == 0);
        }
        // ---- 2.1.2: a crash always gets into crash.log, or is known not to have ----
        {
            var crashLog = Identity.DataFile("crash.log");
            var test = new InvalidOperationException("self-test, not a crash");
            CrashLog.ProbeCount(60);
            bool ordinary = CrashLog.Write("self-test", test), fatal = CrashLog.Write("fatal", test), unwritable;
            using (new FileStream(crashLog, FileMode.Open, FileAccess.Read, FileShare.None)) unwritable = CrashLog.Write("fatal", test);
            CrashLog.ProbeCount(0);
            Check("crash loop: a crash is written after 50 other entries too, and one that could not be written is known",
                  !ordinary && fatal && !unwritable && CrashLog.RecentFatal(TimeSpan.FromMinutes(1)) > 0);
        }
        // ---- 2.1.2: a record that looks old just after the PC wakes ----
        {
            static string Record(int pid) => $"pid={pid} started=2026-11-04T12:16:48 seen=2026-11-06T07:31:00";
            Check("run record: a RestoreWin10 that is still running is not revived or given up, whatever its record's age",
                  RunRecord.IsRunning(Record(Environment.ProcessId), own: 0) && !RunRecord.IsRunning(Record(Environment.ProcessId), own: Environment.ProcessId) &&
                  !RunRecord.IsRunning(Record(4), own: 0) && !RunRecord.IsRunning("", own: 0));
        }
        // ---- 2.1.2: a full-screen game switching the screen's mode changes nothing for the bar ----
        {
            static Win.RECT R(int l, int t, int r, int b) => new() { Left = l, Top = t, Right = r, Bottom = b };
            var bar = R(0, 1400, 2560, 1440); var clear = R(0, 0, 2560, 1400); var all = R(0, 0, 2560, 1440);
            Check("taskbar: left alone after a screen change that changed nothing for it, at the bottom and (preview) at the top",
                  Taskbar.InPlace(bar, bar, bar, clear, top: false) && Taskbar.InPlace(R(0, 0, 2560, 40), R(0, 0, 2560, 40), R(0, 0, 2560, 40), R(0, 40, 2560, 1440), top: true));
            foreach (var (what, asked, docked, window, work) in new[]
            {
                ("another resolution", R(0, 1040, 1920, 1080), bar, bar, clear),
                ("another scale", R(0, 1360, 2560, 1440), bar, bar, clear),
                ("Windows moved it", bar, bar, R(0, 1040, 1920, 1080), clear),
                ("its strip is not kept clear", bar, bar, bar, all),
                ("it sits above another app bar's strip", bar, R(0, 1352, 2560, 1392), R(0, 1352, 2560, 1392), R(0, 0, 2560, 1352)),
                ("it was never docked", bar, new Win.RECT(), bar, clear),
            })
                Check($"taskbar: docked again after a screen change: {what}", !Taskbar.InPlace(asked, docked, window, work, top: false));
        }
        // ---- 2.1.2: an elevated uninstall says what it cannot put right ----
        Check("uninstall: the taskbar left hiding itself is mentioned only when no RestoreWin10 was there to put it back, and only elevated",
              TaskbarRecovery.HideNote(true, false, true).Contains("Taskbar behaviors") && TaskbarRecovery.HideNote(true, true, true) == "" &&
              TaskbarRecovery.HideNote(true, false, false) == "" && TaskbarRecovery.HideNote(false, false, true) == "");
        // ---- 2.1.2: --restore-taskbar and the crash limit take the run record away, whoever wrote it ----
        {
            var record = Identity.DataFile("running.txt");
            Directory.CreateDirectory(Identity.DataDir);
            var was = File.Exists(record) ? File.ReadAllText(record) : null;
            File.WriteAllText(record, "pid=4 started=2026-11-04T12:16:48 seen=2026-11-06T07:31:00");
            bool there = RunRecord.Exists, cleared = RunRecord.Clear(), gone = !File.Exists(record), again = RunRecord.Clear();
            if (was != null) File.WriteAllText(record, was);
            Check("run record: cleared so that the revive task leaves RestoreWin10 closed; nothing to clear is no error", there && cleared && gone && !again);
        }
        // ---- 2.1.2: setup does not wait for the copy that waits for it ----
        {
            var exe = Setup.InstalledExe;
            Check("setup: the running shell is waited for, not this step nor the copy that started it",
                  Setup.IsShell(100, exe, own: 300, waiting: 200) && Setup.IsShell(100, exe.ToUpperInvariant(), 300, 200) &&
                  !Setup.IsShell(200, exe, 300, 200) && !Setup.IsShell(300, exe, 300, 200) && Setup.IsShell(200, exe, 300, 0) &&
                  !Setup.IsShell(100, @"C:\Users\a\Downloads\RestoreWin10.exe", 300, 200) && !Setup.IsShell(100, null, 300, 200));
            Check("setup: the number of that copy is read as a plain number or not at all",
                  Setup.WaitingId(new[] { "--uninstall-elevated", "--quiet", "--waiting=1234" }) == 1234 &&
                  new[] { "--waiting=", "--waiting=-5", "--waiting=+5", "--waiting= 5", "--waiting=5x", "--waiting=0x10", "--waiting=99999999999", "waiting=5" }
                      .All(a => Setup.WaitingId(new[] { "--uninstall-elevated", a }) == 0) && Setup.WaitingId(Array.Empty<string>()) == 0);
        }
    }

    /// <summary>The Unicode form, as Windows itself sends its announcements (Win.SendMessage is bound to the ANSI form).</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern nint SendMessageW(nint h, uint msg, nint w, nint l);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageA", ExactSpelling = true)]
    static extern nint SendMessageA(nint h, uint msg, nint w, nint l);   // deliberately ANSI: a program built for ANSI
}
#endif
