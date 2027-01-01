#if DEV_BUILD
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;

namespace RestoreWin10;

/// <summary>
/// Development builds only: "--searchprobe" measures Control Panel search inside RestoreWin10 itself. What the shell
/// process holds before any read, after the first read and after 200 more (private bytes, handles, GDI and USER objects,
/// loaded modules), then how long Start's searches take, icons drawn, in the off-screen menu. Nothing is shown on screen
/// and nothing is started except the helper. Results go to searchprobe.txt in the development copy's folder; the process
/// then exits. "--keyprobe" runs only the key checks of Start's search results and full list, Enter's, those of Start's
/// left strip, and those of its list and the mouse (keyprobe.txt).
/// </summary>
static class SearchProbe
{
    public static async void Run(StartMenu menu, Task preload)
    {
        var log = new StringBuilder($"search probe, {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        try
        {
            await preload;
            await Task.Delay(3000);
            await Settle();
            var before = Modules();
            log.AppendLine(Snapshot("apps loaded, nothing read yet"));
            var sw = Stopwatch.StartNew();
            var first = await Task.Run(ControlPanelIndex.Load);
            log.AppendLine($"first read: {first.Counts}, {sw.ElapsedMilliseconds} ms, failure: {first.Failure ?? "none"}");
            await Settle();
            log.AppendLine(Snapshot("after the first read"));
            var added = Modules().Except(before, StringComparer.OrdinalIgnoreCase).Select(Path.GetFileName).ToList();
            log.AppendLine($"modules the read added to this process: {added.Count}{(added.Count > 0 ? " (" + string.Join(", ", added) + ")" : "")}");
            sw.Restart();
            int ok = 0;
            for (int i = 0; i < 200; i++) if ((await Task.Run(ControlPanelIndex.Load)).Failure == null) ok++;
            log.AppendLine($"200 more reads: {ok} succeeded, {sw.ElapsedMilliseconds / 200} ms each on average");
            await Settle();
            log.AppendLine(Snapshot("after 201 reads"));
            // Start's search, off-screen: the first search starts the menu's own read; the later ones include its entries.
            log.AppendLine($"Start search \"e\" (the first: Control Panel not read yet): {await menu.ProbeTimedSearchAsync("e")}");
            await Task.Delay(1500);
            foreach (var q in new[] { "e", "a", "sys", "env", "environment" })
                log.AppendLine($"Start search \"{q}\": {await menu.ProbeTimedSearchAsync(q)}");
            await KeyChecks(menu, log);
            await Settle();
            log.AppendLine(Snapshot("after the searches"));
        }
        catch (Exception ex) { log.AppendLine("failed: " + ex); }
        File.WriteAllText(Identity.DataFile("searchprobe.txt"), log.ToString());
        Application.Current.Shutdown();
    }

    /// <summary>
    /// "--keyprobe": the key checks alone, after one search as a user types before trying the keys (only that search is
    /// timed; no Control Panel reads are counted and no memory is measured). Results go to keyprobe.txt in the development
    /// copy's folder; the process then exits.
    /// </summary>
    public static async void RunKeys(StartMenu menu, Task preload)
    {
        var log = new StringBuilder($"key probe, {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        try
        {
            await preload;
            await Task.Delay(1500);
            log.AppendLine($"Start search \"sys\": {await menu.ProbeTimedSearchAsync("sys")}");
            await KeyChecks(menu, log);
        }
        catch (Exception ex) { log.AppendLine("failed: " + ex); }
        File.WriteAllText(Identity.DataFile("keyprobe.txt"), log.ToString());
        Application.Current.Shutdown();
    }

    /// <summary>
    /// Start's keys, in its search results and in its full list, Enter, its left strip, and its list and the mouse: one line
    /// each, ending "pass", "FAIL" or "not a result", and a last line with the counts. A run passes only if every check passes:
    /// "not a result" is no pass.
    /// </summary>
    static async Task KeyChecks(StartMenu menu, StringBuilder log)
    {
        menu.ProbeNoLaunch = true;   // from here on Start only notes what it would start (the process ends after the probe)
        int pass = 0, fail = 0, none = 0;
        void Verdict(string line)
        {
            log.AppendLine(line);
            if (line.EndsWith(" -> pass", StringComparison.Ordinal)) pass++;
            else if (line.Contains(" -> FAIL", StringComparison.Ordinal)) fail++;
            else none++;
        }
        // The arrows in search results: each moves the highlight one row, round from the last row to the first and back,
        // and typing stays in the search box. With three rows or more, Down, Up, Up, Down tells a step, a wrap at either
        // end and a wrong direction apart (with two, a step up and a step down land on the same row).
        var arrows = new[] { Key.Down, Key.Up, Key.Up, Key.Down };
        var (found, _, steps, _) = await menu.ProbeKeysAsync("e", arrows);
        Verdict(KeysLine("Start search \"e\"", arrows, found, steps, ExpectedInResults(found.Count, arrows)));
        // The full list (search box empty): the first Down goes into the list at the first app. Through the menu's own code,
        // Down on the last row and Up on the first go round, and End goes to the last row. The second End comes right after
        // a wrap down to the top, the third after Home: once the list has been scrolled about, the list's own End stopped one
        // row short from there. The second Up, Home and the Down after it are the list's own keys: the second Up shows the
        // focus is on the last row's own entry and that Up from any other row does not go round. The wraps down and Home
        // show the whole top of the list, its title too; End and the wrap up show its whole last row.
        var keys = new[] { Key.Down, Key.End, Key.Down, Key.Up, Key.Down, Key.End, Key.Up, Key.Home, Key.Down, Key.End };
        var (rows, visible, listSteps, listView) = await menu.ProbeKeysAsync("", keys);
        Verdict(KeysLine("Start's full list", keys, rows, listSteps, ExpectedInFullList(rows, visible, keys), Unfit(rows, visible)));
        log.AppendLine($"  the list after each key: {listView}");
        // Closed (above) and opened again: nothing is chosen any more, so Down goes to the first app, not back to the row
        // highlighted last (which Enter would have started). End comes first, from the search box: there it is the box's
        // own key (the caret), so nothing is highlighted and the list stays at its top.
        var again = new[] { Key.End, Key.Down };
        var (rowsAgain, visibleAgain, againSteps, _) = await menu.ProbeKeysAsync("", again);
        Verdict(KeysLine("Start's full list, opened again", again, rowsAgain, againSteps,
                         ExpectedInFullList(rowsAgain, visibleAgain, again), Unfit(rowsAgain, visibleAgain)));
        // Enter, nothing started (the menu notes what Enter would start). From the search box it starts the best match, and from
        // a row, or the list itself, the highlighted app. On a button of the strip it is the button's own key: Power opens the
        // Power panel, the hamburger the strip, the account button the account panel, and nothing starts, though a row is
        // highlighted (it used to start that row). Power is reached as Shift+Tab reaches it; the list itself, the hamburger and
        // the account button are focused directly. While the strip is open, held open by the hamburger or opened by the
        // pointer resting on it, Enter from the search box or a row starts nothing: they lie under it, blurred.
        var enter = new (string What, string Text, int Downs, int Backs, string? Focus, Func<int, string> Expected)[]
        {
            ("Enter in the search box, search \"e\"", "e", 0, 0, null,
             _ => "the focus on the search box; Enter: would start row 1, no panel open, row 1 highlighted"),
            ("Enter on a row, the full list after Down", "", 1, 0, null,
             f => $"the focus on row {f}; Enter: would start row {f}, no panel open, row {f} highlighted"),
            ("Enter on the list itself, the full list after Down", "", 1, 0, "the list",
             f => $"the focus on the list; Enter: would start row {f}, no panel open, row {f} highlighted"),
            ("Enter on Power, the full list after Down and Shift+Tab", "", 1, 1, null,
             f => $"the focus on Power; Enter: nothing started, the Power panel open, row {f} highlighted"),
            ("Enter on Power, search \"e\" after Shift+Tab twice", "e", 0, 2, null,
             _ => "the focus on Power; Enter: nothing started, the Power panel open, row 1 highlighted"),
            ("Enter on the hamburger, the full list after Down", "", 1, 0, "the hamburger",
             f => $"the focus on the hamburger; Enter: nothing started, the strip open, row {f} highlighted"),
            ("Enter on the account button, the full list after Down", "", 1, 0, "the account button",
             f => $"the focus on the account button; Enter: nothing started, the account panel open, row {f} highlighted"),
            ("Enter in the search box with the strip held open, search \"e\"", "e", 0, 0, "the strip held open",
             _ => "the focus on the search box; Enter: nothing started, the strip open, row 1 highlighted"),
            ("Enter on a row with the strip held open, the full list after Down", "", 1, 0, "the strip held open",
             f => $"the focus on row {f}; Enter: nothing started, the strip open, row {f} highlighted"),
            ("Enter in the search box with the strip opened by the pointer, search \"e\"", "e", 0, 0, "the strip opened by the pointer",
             _ => "the focus on the search box; Enter: nothing started, the strip open, row 1 highlighted"),
        };
        foreach (var c in enter)
        {
            var (enterRows, result) = await menu.ProbeEnterAsync(c.Text, c.Downs, c.Backs, c.Focus);
            int firstApp = enterRows.ToList().FindIndex(r => r.IsApp) + 1;   // as a row number; 0: no app
            Verdict($"{c.What}: {result} -> " + (firstApp == 0 ? "not a result: no app in the list"
                                                : result == c.Expected(firstApp) ? "pass" : "FAIL, expected: " + c.Expected(firstApp)));
        }
        // Start's left strip, from the mouse and the keyboard (StartMenu.ProbeStripAsync): a press on a strip button or a panel's
        // entry leaves the keyboard focus where it was, slid off or not; the keyboard focus on a strip button or entry shows a
        // frame as wide as the strip shows; an open panel keeps the keyboard (Up and Down go round its entries and its own
        // button, Left, Right and Tab do nothing, Tab and Shift+Tab from the list never reach an entry); typing closes an open
        // panel, then the strip, one layer per change, so a letter then Enter starts nothing; letters typed on the strip go to
        // the search box; a held key presses once, Up does nothing while Space is held down, and lets go of an entry that Space
        // has pressed; Space does nothing on an entry while the pointer rests on another; the keys skip an entry that an
        // overfull panel cuts off; a click opening a panel takes a keyboard focus on another strip button to the panel's own
        // button; a press on the strip leaves a group's name box the focus. f is the first app's row, n the account panel's
        // entries.
        const string none0 = "nothing started, nothing chosen";
        var strip = new (string Name, Func<int, int, string> Expected)[]
        {
            ("a press", (f, _) => $"a press on the hamburger: the focus on row {f}, no frame, nothing open; " +
                                  $"a press on Power: the focus on row {f}, no frame, nothing open; Shift+Tab: Power, a frame 48 px wide; {none0}"),
            ("a press slid off", (f, _) => $"the Power panel open, the focus on row {f}; " +
                                           $"a press slid off the last entry: the focus on row {f}, no frame, the Power panel open; " +
                                           $"opened again, a press slid off the account button: the focus on the search box, no frame, nothing open; {none0}"),
            ("Power from the keyboard", (f, _) => "Shift+Tab: Power, a frame 48 px wide, WPF's dotted rectangle off; " +
                                                  "Enter: the Power panel open, the focus on Power, framed; Up at once: the last entry, framed; Down: Power, framed; " +
                                                  "once open: Power, a frame 256 px wide; Up: the last entry, a frame 256 px wide, WPF's dotted rectangle off; " +
                                                  "Enter there: Start took it and did nothing; Down: Power, a frame 256 px wide; Down: the first entry, a frame 256 px wide; " +
                                                  "Up: Power, a frame 256 px wide; Tab: Power, a frame 256 px wide; Shift+Tab: Power, a frame 256 px wide; " +
                                                  "Left: Power, a frame 256 px wide; Right: Power, a frame 256 px wide; Up: the last entry, a frame 256 px wide; " +
                                                  "Tab: the last entry, a frame 256 px wide; Esc: the strip open, the focus on Power, a frame 256 px wide; " +
                                                  $"Enter: the Power panel open; Enter: the strip open; row {f} highlighted; {none0}"),
            ("the account panel", (_, _) => "the account button focused: the account button, a frame 48 px wide; " +
                                            "Enter: the account panel open, the focus on the account button, framed; Up: the last entry, a frame 256 px wide; " +
                                            "Down: the account button, a frame 256 px wide; Down: the first entry, a frame 256 px wide; " +
                                            "Tab: the first entry, a frame 256 px wide; Right: the first entry, a frame 256 px wide; " +
                                            $"Esc: the strip open, the focus on the account button, a frame 256 px wide; {none0}"),
            ("from outside a panel", (_, _) => "the Power panel open: Enter on the row: Start took it and did nothing; " +
                                               "Shift+Tab from the row: Power, a frame 256 px wide; Tab: Power, a frame 256 px wide; " +
                                               $"the account panel open: Shift+Tab from the row: the account button, a frame 256 px wide; {none0}"),
            ("typing closes the strip", (_, _) => "the strip held open, typing: nothing open, the focus on the search box; Enter: would start row 1; " +
                                                  "the strip opened by the pointer, typing: nothing open; " +
                                                  "the Power panel open, typing: the strip open, the focus on the search box; Enter: nothing started; " +
                                                  $"a second letter: nothing open; Enter: would start row 1; {none0}"),
            ("letters typed on the strip", (_, _) => "the last entry, framed, typing \"n\": the strip open, the focus on the search box, which reads \"n\"; " +
                                                     "Enter: nothing started; typing \"o\": nothing open, the focus on the search box, which reads \"no\"; " +
                                                     $"Power, framed, typing \"n\": nothing open, the focus on the search box, which reads \"n\"; {none0}"),
            ("held keys", (_, _) => "Power, framed: Enter held: Start took it and did nothing; Space held: Start took it and did nothing; " +
                                    "Enter: the Power panel open; Up with Space held down: Power, framed; " +
                                    string.Concat(new[] { "Up", "Down", "Left", "Right", "Tab", "Enter" }.Select(k => $"Up: the last entry, framed; {k} on it with Space held down: Power, framed; ")) +
                                    $"Up: the last entry, framed; Space held: Start took it and did nothing; Space: Start left it to the element (not delivered); {none0}"),
            ("the pointer on another entry", (_, _) => "Up: the last entry, a frame 256 px wide; " +
                                                       "the pointer on the first entry: Space: Start took it and did nothing; " +
                                                       "the pointer on Power: Space: Start took it and did nothing; " +
                                                       "the pointer on the hamburger: Space: Start took it and did nothing; " +
                                                       "the pointer on the last entry: Space: Start left it to the element (not delivered); " +
                                                       $"the pointer elsewhere: Space: Start left it to the element (not delivered); {none0}"),
            ("an account panel taller than its room", (_, n) => $"the account panel open with its last entry cut off; Up: {Entry(n - 1, n)}, framed; " +
                                                                $"Down: the account button, framed; Down: the first entry, framed; {none0}"),
            ("a click on Power with the keyboard on another strip button",
             (_, _) => $"the account button focused: the account button, a frame 48 px wide; Power's panel opened: the focus on Power, framed; {none0}"),
            ("a press during a rename", (_, _) => "the focus on a group's name box; a press on Power: the focus on a group's name box, no frame, nothing open; " +
                                                  $"closing Start: the tiles saved once; {none0}"),
        };
        foreach (var c in strip)
        {
            var (stripRows, count, result) = await menu.ProbeStripAsync(c.Name);
            int firstApp = stripRows.ToList().FindIndex(r => r.IsApp) + 1;
            Verdict($"Strip: {c.Name}: {result} -> " + (result.StartsWith("not ", StringComparison.Ordinal) ? "not a result"
                                                       : firstApp == 0 ? "not a result: no app in the list"
                                                       : result == c.Expected(firstApp, count) ? "pass" : "FAIL, expected: " + c.Expected(firstApp, count)));
        }
        // Start's list and the mouse (StartMenu.ProbeListAsync). A release on a row acts (a left one starts it, a right one opens
        // its menu) only if the press of that button began on that same row: a press begun on the tile area, on the strip or on
        // another row, then released on a row, does nothing (5.3 point 11), nor does a release after a press that ended unseen,
        // ended on the tile area, or came before Start closed. A press that closes something does nothing else, nor does its
        // release (point 15): a press beside the open strip (held open, with the Power panel open, or opened by the pointer and
        // left by a finger), the rest of a double-click whose first click closed the strip (beside it, or the hamburger's own
        // click), and the press that closes a menu, whether WPF tells the menu of it (Start's own menu or another) or the
        // outside-click guard closes the menu first, and the rest of its double-click, judged by the double-click time of the
        // menu's press (a pen's longer); a later press acts. A press so taken leaves the keys as a fresh opening does: the focus
        // in the search box (a name box being typed in, or an open panel, keeps it) and, with nothing typed, no row highlighted,
        // so Enter starts nothing (from a row, the search box or a strip button); with the A-Z grid over the list, Down highlights
        // nothing and Enter starts nothing. A press in a text box beside the open strip closes the strip and is left to the box;
        // a press on the open strip itself is left to the strip. Neither button acts on a row once the strip has opened over it. A row pressed in part view does not
        // scroll the list, which the keys still scroll. Each check that blocks something also shows its own means acting (a row
        // started, a menu opened, the list moved), and each ends with whether a panel entry would have been carried out. f is
        // the first app's row, g the next app's, n the row in part view.
        const string chosen0 = "; nothing chosen";
        static string Elsewhere(int f, int g, string a, string none, string acts, bool leaves) =>
            $"a {a}press on the tile area, released on row {f}: {none}; " +
            $"a {a}press on the strip, released on row {f}: {none}; " +
            $"a {a}press on row {f}, released on row {g}: {none}; " +
            $"a {a}press on row {f}, let go on the tile area (its MouseUp not raised), then a {a}press on the tile area, released on row {f}: {none}; " +
            $"a {a}press on row {f}, let go on the tile area; then a {a}release alone on row {f}: {none}; " +
            (leaves ? $"a {a}press on row {f}, the pointer leaving Start; then a {a}release alone on row {f}: {none}; " : "") +
            $"a {a}press on row {f}, Start closed and opened again; then a {a}release alone on row {f}: {none}; " +
            $"a {a}press and a {a}release on row {f}: {acts}";
        var list = new (string Name, Func<int, int, int, string> Expected)[]
        {
            ("typing on a row",
             (_, _, _) => "nothing open: typing \"e\": nothing open, the focus on the search box, which reads \"e\"; Enter: would start row 1; " +
                          "the list itself focused: typing \"e\": nothing open, the focus on the search box, which reads \"e\"; Enter: would start row 1; " +
                          "the strip held open: typing \"e\": nothing open, the focus on the search box, which reads \"e\"; Enter: would start row 1; " +
                          "the Power panel open: typing \"e\": the strip open, the focus on the search box, which reads \"e\"; Enter: nothing started; " +
                          "on a result: Space: Start took it and did nothing, the focus on the search box, which reads \"e \"" + chosen0),
            ("a held Enter, as Windows sends it",
             (_, _, _) => "another key let go, then Enter's repeat: nothing started; Enter pressed: an app would have started; " +
                          "its release never seen, Enter pressed again: an app would have started; its repeat: nothing started" + chosen0),
            ("typing with the A-Z grid",
             (_, _, _) => string.Join("; ", new[] { "the grid open: the list hidden", "a letter picked: the list shown" }.Select(w =>
                              w + ", no row highlighted, Enter: nothing started; typing \"e\": nothing open, the focus on the search box, which reads \"e\", " +
                              "the list shown; Enter: would start row 1")) + chosen0),
            ("a held Enter",
             (f, _, _) => "in the search box, \"e\" typed: held: Start took it and did nothing; pressed: Start took it and an app would have started; " +
                          $"on row {f}: held: Start took it and did nothing; pressed: Start took it and an app would have started; " +
                          "in a name box: held: Start took it and did nothing, the focus on a group's name box; " +
                          "pressed: Start took it and did nothing, the focus on the search box" + chosen0),
            ("Ctrl with the keys",
             (f, g, n) => $"Down alone: not taken, the focus on row {f}, row {f} highlighted; " +
                          $"Ctrl+Down: taken, the focus on row {n}, row {n} highlighted; Ctrl+Up: taken, the focus on row {f}, row {f} highlighted; " +
                          $"the focus on row {g}, row {f} highlighted: Enter: Start took it and did nothing, row {g} highlighted; " +
                          "Enter: Start took it and an app would have started" + chosen0),
            ("Start moved to another screen",
             (f, _, _) => $"the Power panel open, the focus on the last entry, framed, row {f} highlighted; " +
                          "moved: nothing open, the focus on the search box, no row highlighted; Enter: nothing started; " +
                          "\"e\" typed, the strip open; moved: nothing open, the search box reads \"e\", row 1 highlighted; Enter: would start row 1" + chosen0),
            ("a press begun elsewhere",
             (f, g, _) => Elsewhere(f, g, "", "nothing started", $"would start row {f}", leaves: false) + "; " +
                          Elsewhere(f, g, "right ", "nothing started, no menu", "nothing started, a menu would have opened", leaves: true) + chosen0),
            ("a click beside the open strip",
             (f, _, _) => $"the strip held open: a press on row {f}: taken, nothing open; its release: taken, nothing started; " +
                          $"the strip held open: a press on row {f}: taken, nothing open; its release: taken, nothing started; " +
                          $"the second press of a double-click: taken; its release: taken, nothing started; a new press: not taken; its release: would start row {f}; " +
                          $"the Power panel open: a press on row {f}: taken, nothing open; its release: taken, nothing started; " +
                          $"the strip held open: a right press on row {f}: taken, nothing open; its release: taken, nothing started, no menu; " +
                          $"the strip closed by the hamburger's own click: nothing open; the second press of a double-click on row {f}: taken; its release: taken, nothing started; " +
                          $"the strip opened by the pointer, a finger leaving it: the strip open; a press on row {f}: taken, nothing open; " +
                          "its release: taken, nothing started; " +
                          "the strip opened by the pointer, the mouse leaving it: nothing open; " +
                          "the strip held open: a press on the search box: not taken, nothing open; its release: nothing started; " +
                          "the strip held open: a press on a group's name box: not taken, nothing open; its release: nothing started; " +
                          "a group's name box focused, the strip held open: a press on the tile area: taken, nothing open, the focus on a group's name box; " +
                          "its release: taken, nothing started; " +
                          "a row focused, the strip held open: a press on the tile area: taken, nothing open, the focus on the search box, no row highlighted; " +
                          "its release: taken, nothing started; Enter: nothing started; " +
                          "a row focused, a menu closed by a press on the tile area: taken, the focus on the search box, no row highlighted; " +
                          "its release: taken, nothing started; Enter: nothing started; " +
                          "a row highlighted, the search box focused, the strip held open: a press on the tile area: taken, no row highlighted; " +
                          "its release: taken, nothing started; Enter: nothing started; " +
                          "Power, a frame 48 px wide, the strip held open: a press on the tile area: taken, the focus on the search box; " +
                          "its release: taken, nothing started; " +
                          "the A-Z grid open, the strip held open: a press on the tile area: taken, nothing open; Down: no row highlighted; Enter: nothing started; " +
                          $"row {f} highlighted under the grid: Enter: nothing started; " +
                          $"the strip held open: a right press on the hamburger: not taken, the strip open; let go on row {f}: nothing started, no menu; " +
                          $"a press on row {f}, then the Power panel opened from the keyboard: the Power panel open; its release: nothing started; " +
                          $"a right press on row {f}, then the Power panel opened from the keyboard: the Power panel open; its release: nothing started, no menu; " +
                          $"nothing open: a press on row {f}: not taken; its release: would start row {f}; " +
                          $"a right press on row {f}: not taken; its release: nothing started, a menu would have opened" + chosen0),
            ("a press on the open strip",
             (_, _, _) => "the strip held open, the pointer on the hamburger: a press: not taken, the strip open; its release: nothing started; " +
                          "the Power panel open, the pointer on Power: a press: not taken, the Power panel open; its release: nothing started; " +
                          "the pointer on the Power panel: a press: not taken, the Power panel open; its release: nothing started; " +
                          "the Power panel opened from the keyboard, a menu closed by a press on the panel: taken, the Power panel open, the focus on Power, framed; " +
                          "its release: taken, nothing started" + chosen0),
            ("a click that closes a menu",
             (f, _, _) => $"a right press on row {f}: not taken; its release: nothing started, a menu would have opened; " +
                          $"the row's menu told of a press outside it, that press on row {f}: taken; its release: taken, nothing started; " +
                          $"a menu Start did not build told of a press outside it, that press on row {f}: taken; its release: taken, nothing started; " +
                          $"the menu told of a press outside it, a later press on row {f}: not taken; its release: would start row {f}; " +
                          $"a double-click closing the menu, on row {f}: the first press taken; the second, counted by WPF as a first: taken; " +
                          "its release: taken, nothing started; " +
                          $"a third press soon after, counted by WPF as a first: not taken; its release: would start row {f}; " +
                          $"a menu closed by a press on row {f}, then a press after the double-click time: not taken; its release: would start row {f}; " +
                          $"a menu closed by a press on row {f}, then a pen's press after it, within a pen's 800 ms: taken; its release: taken, nothing started; " +
                          $"a menu closed by a press on row {f}, then a mouse press as late: not taken; its release: would start row {f}; " +
                          $"the guard closing the menu, a press on row {f} made as it closed: taken; its release: taken, nothing started; " +
                          $"the guard closing the menu, a press on row {f} made after: not taken; its release: would start row {f}; " +
                          $"the guard closing the menu, a press on row {f} made as the guard ran, the menu closed already: not taken; its release: would start row {f}" + chosen0),
            ("a press on a row in part view",
             (_, _, n) => $"a press on row {n}, partly in view, the row taking the focus: the list stayed; its release: would start row {n}; " +
                          "the row taking the focus, no button held: the list moved down; " +
                          "the row taking the focus, the button held, the pointer on another row: the list moved down; " +
                          "the row taking the focus, no button held, the pointer on it: the list moved down" + chosen0),
        };
        foreach (var c in list)
        {
            var (listRows, count, result) = await menu.ProbeListAsync(c.Name);
            var all = listRows.ToList();
            int f = all.FindIndex(r => r.IsApp), g = f < 0 ? -1 : all.FindIndex(f + 1, r => r.IsApp);
            Verdict($"List: {c.Name}: {result} -> " + (result.StartsWith("not ", StringComparison.Ordinal) ? "not a result"
                                                     : g < 0 ? "not a result: fewer than two apps in the list"
                                                     : result == c.Expected(f + 1, g + 1, count) ? "pass" : "FAIL, expected: " + c.Expected(f + 1, g + 1, count)));
        }
        // Tiles before the list of Store apps is there: every one is shown, so a change then saves every one.
        {
            const string calc = @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", notes = @"shell:AppsFolder\Example.Notes_8wekyb3d8bbwe!App";
            var saved = new List<State.GroupRef>
            {
                new("Store only", new() { new(calc, "W") }),
                new("Mixed", new() { new(Launcher.Explorer, "S"), new("", "M", new() { new(notes, "S"), new(calc, "M") }, "Folder"), new(notes, "L") }),
            };
            var (tiles, held) = menu.ProbeTilesBeforeScan(saved);
            static string Text(List<State.GroupRef> groups) => System.Text.Json.JsonSerializer.Serialize(groups);
            Verdict("Tiles: changed before the Store apps are known -> " + (Text(tiles) == Text(saved) ? "pass" : "FAIL, saved: " + Text(tiles)));
            Verdict("Tiles: changed before any tiles are loaded -> " + (held ? "pass" : "FAIL, it was saved"));
            var (kept, forgotten) = menu.ProbeUnreadShortcuts();
            Verdict("App list: after the Start Menu folders could not be read, no program is forgotten -> " +
                    (kept && forgotten ? "pass" : !forgotten ? "not a result (Start is open)" : "FAIL"));
            // A full-screen game above the bar: the bar may not come up over it again when it is placed (all off-screen).
            Taskbar.Offscreen = true;
            var bar = new Taskbar(menu, replace: false);
            bar.Show();
            var game = new Window { WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Topmost = true, Left = -32000, Top = -32000, Width = 300, Height = 200 };
            game.Show();
            var (was, stays, regained) = bar.ProbePlace(new System.Windows.Interop.WindowInteropHelper(game).Handle);
            game.Close(); bar.Close();
            Verdict("Taskbar: placed again under a topmost window that went above it -> " + (!was ? "not a result" : stays ? "pass" : "FAIL, it came up over that window"));
            Verdict("Taskbar: one that lost its topmost place gets it back -> " + (regained ? "pass" : "FAIL"));
            Verdict($"Shutting down: the shell itself asked to be closed last (level 0x{AppRestart.ShutdownLevel:x}) -> " + (AppRestart.ShutdownLevel == AppRestart.LastLevel ? "pass" : "FAIL"));
        }
        log.AppendLine($"key checks: {pass} pass, {fail} FAIL, {none} not a result");
        log.AppendLine($"  Windows' Start settings as this copy reads them: most used {Personalization.ShowMostUsed}, recently added {Personalization.ShowRecentlyAdded}");
        // The rows by kind, never by name: the probes name nothing of the PC's own apps.
        var kinds = rows.Select((r, i) => $"{i + 1} {(r.IsApp ? "app" : r.IsFolder ? "folder" : r.IsInteractive ? "letter" : "title")}").ToList();
        log.AppendLine($"  its rows: {string.Join(" | ", kinds.Take(12))} ... {string.Join(" | ", kinds.TakeLast(30))}");
    }

    /// <summary>
    /// One log line: the keys, what the menu reported, and "pass" or "FAIL" against what was expected; or "not a result"
    /// when the expectation cannot hold for these rows (<paramref name="unfit"/> says why).
    /// </summary>
    static string KeysLine(string what, Key[] keys, IReadOnlyList<Row> rows, string steps, string expected, string? unfit = null) =>
        $"{what}, then {string.Join(", ", keys)}: {rows.Count} rows; {steps} -> " +
        (rows.Count(r => r.IsInteractive) < 3 ? "not a result: fewer than three rows take the highlight"
         : unfit != null ? "not a result: " + unfit
         : steps == expected ? "pass" : "FAIL, expected: " + expected);

    /// <summary>
    /// Why the full list's expectations cannot hold for <paramref name="rows"/>, or null. They take the list's first and
    /// last screens to be apart, so a list under two screens long is no test.
    /// </summary>
    static string? Unfit(IReadOnlyList<Row> rows, int visible) => rows.Count < 2 * visible ? "the list is under two screens long" : null;

    /// <summary>
    /// Search results: the best match highlighted first, then each arrow one row on, from the last row to the first and
    /// from the first to the last, with the focus kept in the search box. (Spelt out case by case, not with the menu's own
    /// formula, so that a mistake there cannot agree with itself here.)
    /// </summary>
    static string ExpectedInResults(int rows, Key[] keys)
    {
        int at = rows > 0 ? 0 : -1;
        var steps = new List<string> { RowText(at) };
        foreach (var k in keys)
        {
            if (rows > 0) at = k == Key.Down ? (at == rows - 1 ? 0 : at + 1) : (at == 0 ? rows - 1 : at - 1);
            steps.Add($"{k}: {RowText(at)}");
        }
        return $"{string.Join(", ", steps)}; the search box has the focus";
    }

    /// <summary>
    /// The full list: nothing highlighted at first, and Down from the search box goes to the first app. In the list, Home and
    /// End go to the first and last rows that take the highlight (apps, folders and letters; not "Most used" or "Recently
    /// added"), and Down and Up to the next such row, round from the last to the first and back. For these keys the list is
    /// at its very top ("top") whenever the highlight is within its first screen of <paramref name="visible"/> rows: the
    /// probe starts there, and Home and the wrap down both go back to it. Likewise its last row is wholly in view ("bottom")
    /// whenever the highlight is within its last screen: End and the wrap up go there, and the second Up stays on that
    /// screen. (Both rules need the two screens apart: see <see cref="Unfit"/>.) End with nothing highlighted is the search
    /// box's own key, so it changes nothing here. The list has the focus.
    /// </summary>
    static string ExpectedInFullList(IReadOnlyList<Row> rows, int visible, Key[] keys)
    {
        var stops = Enumerable.Range(0, rows.Count).Where(i => rows[i].IsInteractive).ToList();
        int firstApp = -1;
        for (int i = 0; i < rows.Count && firstApp < 0; i++) if (rows[i].IsApp) firstApp = i;
        int at = -1;
        var steps = new List<string> { Step(at) };
        foreach (var k in keys)
        {
            if (stops.Count > 0)
                at = at < 0 ? (k == Key.Down ? firstApp : at)
                   : k switch
                   {
                       Key.Home => stops[0],
                       Key.End => stops[^1],
                       Key.Down => at == stops[^1] ? stops[0] : stops.First(i => i > at),
                       Key.Up => at == stops[0] ? stops[^1] : stops.Last(i => i < at),
                       _ => at,
                   };
            steps.Add($"{k}: {Step(at)}");
        }
        return $"{string.Join(", ", steps)}; the list has the focus";

        string Step(int i) => RowText(i) + (i < visible - 1 ? ", top" : "") + (i >= rows.Count - (visible - 1) ? ", bottom" : "");
    }

    static string RowText(int i) => i < 0 ? "no row" : $"row {i + 1}";

    /// <summary>A panel's entry <paramref name="k"/> of <paramref name="n"/> (from 1) as the strip probe names it: by place.</summary>
    static string Entry(int k, int n) => k == 1 ? "the first entry" : k == n ? "the last entry" : $"entry {k} of {n}";

    static async Task Settle()
    {
        await Task.Delay(500);
        MemoryTrim.Now();
        await Task.Delay(1000);
    }

    static HashSet<string> Modules()
    {
        using var p = Process.GetCurrentProcess();
        return p.Modules.Cast<ProcessModule>().Select(m => m.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    static string Snapshot(string label)
    {
        using var p = Process.GetCurrentProcess();
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        return string.Format(CultureInfo.InvariantCulture,
            "{0,-32} private {1,6:F1} MB | GC committed {2,5:F1} MB | handles {3,5} | GDI {4,4} | USER {5,4} | modules {6,4} | threads {7,3}",
            label, p.PrivateMemorySize64 / 1048576.0, info.TotalCommittedBytes / 1048576.0, p.HandleCount,
            GetGuiResources(p.Handle, 0), GetGuiResources(p.Handle, 1), p.Modules.Count, p.Threads.Count);
    }

    [DllImport("user32.dll")] static extern uint GetGuiResources(nint process, uint flags);
}
#endif
