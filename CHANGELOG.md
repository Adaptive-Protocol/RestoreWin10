# Changelog

## 2.1.2 (2027-01-01)

### Your settings and tiles

* A power cut, a crash or a full disk during a save could empty the settings file, and all tiles, pins and options with
  it. The new file is now written aside and takes the old one's place only when it is complete.
* A settings file that another program held at the start was taken for a damaged one and replaced by first-run settings.
  It is now waited for, and if it stays locked it is left alone and picked up as soon as it can be read; until then,
  changes are not kept. The settings from the last good start are kept as `state.json.bak` and used when the file is
  locked or damaged.
* Moving, resizing, pinning or unpinning a tile in the first moments after RestoreWin10 started removed every Store app's
  tile for good.
* One Start Menu folder closed to your account (on some company PCs) left Start without apps and tiles.

### Staying there

* When you cancelled a restart or sign-out because a program had unsaved work, RestoreWin10 could already be gone. Windows
  now asks it last.
* Crashes caused by another program's DLL were not counted by the limit of three crashes in ten minutes, so RestoreWin10
  could crash and start without end. They are counted now, from Windows' own record.
* `--restore-taskbar` closed a RestoreWin10 that did not answer, but it came back a few minutes later. It now stays closed
  until you sign in again or start it.
* `--uninstall` and `--install` started from the installed copy waited for themselves and failed after 15 seconds.
* Uninstalling after RestoreWin10 had crashed or been ended in Task Manager could leave the Windows taskbar hidden or set
  to hide itself. It is shown again now. From *Settings › Apps*, the uninstaller cannot know whether you chose the hiding
  yourself, so it tells you where to turn it off.
* After three crashes in ten minutes, or a fourth end from outside within 30, the Windows taskbar is given back with its
  own settings.
* An install that failed or was cancelled could leave a RestoreWin10 that had been running closed.

### Full-screen games

* A game in full screen at another resolution than the desktop's minimised itself as soon as it opened: RestoreWin10 took
  the change of screen mode for a reason to claim its place again, and came up over the game. The taskbar now stays as it
  is when nothing changed for it, and never comes up over a window that went above it.

### Windows key

* The first press after unlocking a PC locked with Win+L could open Windows 11's Start menu instead.

### Documentation

* The README said that DLLs are loaded only from Windows' and .NET's own folders. That is not so in two cases, which it now
  names.

## 2.1.1 (2026-12-15)

### Start menu

* Letters typed while a row of the app list had the keyboard focus (after Down, for example) jumped to a matching app in
  the list instead of searching, and Enter then started the app highlighted there. Typing now goes to the search box from
  the list too, and closes the left strip if it is open.
* Holding Enter could start an app nobody chose: after the first press chose an entry of a right-click menu or ended the
  renaming of a tile group, the repeats started the highlighted app or the best match. A held Enter now acts once.
* Ctrl with Up or Down in the app list scrolled the list and left the highlight behind, so Enter could start an app out of
  view. The highlight now moves with Ctrl+Up and Ctrl+Down, and Enter on a row other than the highlighted one only
  highlights it.
* Moving the open Start menu to another screen, with the Start button there, left the left strip and an open Power or
  account panel open. They now close, and the keys are as when Start opens.
* Letters typed after a click on a letter heading of the app list, with the grid of letters open or after a letter was
  picked, were lost. They now go to the search box.

## 2.1.0 (2026-12-14)

### Search

* Search in Start and in the taskbar's box finds Control Panel items and tasks, as Windows 10's did: "environment"
  finds "Edit the system environment variables". They are listed after the apps, marked "Control Panel". Items are
  opened by File Explorer, tasks by a short-lived helper that finds them in Windows' own list of tasks.
* In Start's search results, the first presses of Down changed nothing, and typing then no longer reached the search
  box. Each press now moves the highlight one row, and typing goes on in the box.
* In Start's search results and its full app list, Up and Down go round from the last row to the first and back, as
  they already did in the taskbar's search box.

### Start menu

* A press elsewhere (the left strip, the tiles' background, another app), slid onto an app in the list and let go
  there, started it. An app in the list now starts, and its right-click menu opens, only when the mouse button goes
  down and comes up on it.
* A click on the list beside the open left strip, meant to close the strip, also started the app under the pointer,
  hidden under the strip; so did the click that closed a right-click menu, and the second click of a double-click. A
  click beside the open strip (which closes it and any open panel), or one that closes a right-click menu, now does
  only that, and the keys are then as when Start opens.
* A press on the last, partly shown app in the list scrolled the list, so the app below it started instead.
* Enter on a focused button of the left strip (reached with Tab, or clicked) started the highlighted app, or the best
  match of a search, instead of pressing the button. Enter now acts on the highlighted app only from the search box or
  the app list; on the strip's buttons it presses the button, as in Windows 10, so on Power it opens the Power panel.
  While the Power or account panel is open, Enter starts nothing: on the panel's own button it closes the panel, and
  the panel's entries are chosen with a click (or Space).
* A press on a button of the left strip, or on an entry of its Power or account panel, gave it the keyboard focus,
  unseen, even when the press was slid off and nothing was clicked; Space then carried the entry out (Restart, Shut
  down...). A press now leaves the keyboard focus where it was.
* The keyboard focus on the strip's buttons and the panels' entries was hard to see. A clear frame now marks it, as in
  Windows 10.
* The keyboard focus could leave an open Power or account panel: Tab went on into the app list, and Up from Power went
  to the list under the open strip. The panel now keeps it: Up and Down go round its entries and its button, and Esc
  closes it.
* While the left strip was open, Enter in the search box or the app list started an app hidden under the strip. It now
  starts nothing, and typing closes an open panel, then the strip.
* Letters typed while a button of the strip had the keyboard focus vanished. They now go into the search box.
* Enter right after opening Start, with nothing typed, started the app last highlighted or clicked in the app list (or
  opened or closed that folder). It now does nothing, and Down starts at the first app, as in Windows 10.
* End in the app list could stop one row short, with the last row cut off. It now goes to the last row.

### Programs started from RestoreWin10

* They get the environment variables (such as PATH) your account has now, as File Explorer does: when RestoreWin10
  starts, and whenever Windows announces a change (as the Environment Variables window and installers do).
* Windows PowerShell from the Start button's right-click menu opened in `C:\Windows\System32`. It now opens in your
  own folder, as in Windows 10; "Windows PowerShell (Admin)" still opens in `System32`.

### Security

* Control Panel's folders are read in a short-lived helper process, never in the shell. Its answer is checked line by
  line, and only exact Control Panel ids are opened. Programs the helper itself starts while it reads end with it.
* Control Panel icons are read only from files in the Windows and Program Files folders.

### Known limits

* Settings pages and files are not searched. Control Panel entries are found by name, not by keyword. Legacy Control
  Panel applets without a class id may be left out. Names are matched in Windows' display language. Control Panel is
  read at the first search, so its entries join the results a moment later, and read again at most once an hour.

## 2.0.14 (2026-11-19)

### Reliability

* RestoreWin10 comes back by itself after another program ends it. Office's Click-to-Run updates ended it three
  times (and other programs, such as Firefox, once), which leaves no crash record, so the taskbar stayed gone until
  it was started by hand. A second scheduled task, "RestoreWin10 Revive", checks every 2 minutes while you are
  signed in and starts RestoreWin10 only when its last run was ended from outside since Windows started (its
  `running.txt` record is still there but no longer refreshed). Exit from the tray, `--exit`, an update, signing out
  and crashes are left alone (crashes are restarted by the sign-in task, as before). After three ends from outside
  within 30 minutes it stays off and says so in `crash.log`. When there is nothing to do, the check exits in about
  50 ms, before any window loads. It is off when "Start RestoreWin10 when I sign in" is off, and uninstalling
  removes it.
* A self-check notes in `crash.log` any file from outside Windows and .NET that gets loaded or mapped into
  RestoreWin10 (one line for its first minute, then a line for anything new), to show what an update ends it for.

## 2.0.13 (2026-11-08)

### Reliability

* When RestoreWin10 was ended without a trace (by Task Manager's End task, `taskkill /F` or another program),
  nothing showed when or why it stopped, and the taskbar simply disappeared. RestoreWin10 now keeps a one-line
  record of its run (`%APPDATA%\RestoreWin10\running.txt`, refreshed every minute) and removes it when it exits
  normally, when you sign out or shut down, and after a crash it has logged. Found at the next start, the record
  gives a note in `crash.log`: when the last run was last seen running (to within about a minute) and whether
  Windows has restarted since (a restart or power loss) or not (ended from outside). A run ended from outside is
  still not restarted automatically, as that is usually deliberate.

## 2.0.12 (2026-10-26)

### Taskbar

* A taskbar button's preview stays open on the way up to it, even when the path crosses a neighbouring button.
  Touching another button closed it (when that program was not running) or replaced it at once, so a slightly
  slanted path from the button to its preview often closed it. Another button now takes over an open preview only
  once the pointer stays on it for a moment (0.2 s). Moving to another running program's button still shows its
  preview, after that moment.
* The thin gap between a preview and the taskbar counts as part of the way between them, so pausing there no
  longer closes the preview.

## 2.0.11 (2026-10-26)

### Taskbar

* The preview's X and "Close window" close programs running as administrator (Task Manager, for example) and
  programs that do not respond again. Since 2.0.4 they did nothing for these windows: closing them goes through
  Windows' own "end task" request, which failed when sent from the background thread the taskbar uses so that a
  frozen program cannot freeze it. Checked in every window state (normal, maximised, minimised from either),
  for ordinary programs and programs running as administrator; a program that does not respond gets Windows'
  own question whether to end it.
* As in Windows 10, a window's preview disappears as soon as its X is clicked, instead of when the program has
  closed and the taskbar next noticed. A program that asks to save keeps its window, and it is in the preview
  again the next time.

## 2.0.10 (2026-10-26)

### Taskbar

* A UAC prompt waiting on the taskbar opens again when its button is clicked. When a program in the background (an
  installer, for example) asks for permission, Windows puts a flashing button on the taskbar instead of showing the
  prompt at once; clicking it did nothing, because Windows refuses the usual restore request from a program with
  normal rights to a window with more. The same applied to minimised programs running as administrator (Task
  Manager, for example). RestoreWin10 now switches to such windows the way Alt+Tab does, and minimising them from
  their button works again too.
* Esc closes a jump list or taskbar menu, and the arrow keys and Enter work in it, as in Windows 10.

### Performance

* Fixed a handle leak: each time File Explorer was started from the taskbar or Start, RestoreWin10 kept some of the
  shell's registry handles open (about 800 after a few days of use). Windows' File Explorer and Control Panel
  shortcuts point at a shell folder rather than a program; they are now started as their program directly.

## 2.0.9 (2026-10-22)

### Installing and updating

* Double-click `RestoreWin10.exe` to install: an install window says whether it will install, update (for example
  2.0.8 → 2.0.9) or reinstall, and offers "Start RestoreWin10 when I sign in" (remembered for the next update). The
  finish page offers "Start RestoreWin10 now". There is no folder choice: RestoreWin10 always goes into Program Files,
  where only administrators can change it.
* Updating closes a running RestoreWin10 through Windows' Restart Manager and starts it again by itself afterwards,
  always with your normal rights.
* An older installer never replaces a newer installed version; the window says so and changes nothing.
* The installed copy opened by double-click starts RestoreWin10 (replacing the taskbar); the preview is now
  `--preview`. `--install` still installs without the window, for scripts.
* `tools\sign-release.ps1` signs and timestamps a release once a code-signing certificate is available. Releases are
  still unsigned for now, so check the SHA-256 before installing.

## 2.0.8 (2026-10-20)

### Volume flyout

* Choose the playback device, as in Windows 10: with two or more playback devices connected, the device name at
  the top of the volume flyout has a chevron and opens the list of devices; the current one is marked, and
  choosing another makes it the default for sound, media and calls. Windows' Default Beep then plays on the new
  device. If Windows does not allow the change, Settings > Sound opens instead.
* The slider jumps to wherever you press it and follows the mouse until you let go (it used to drag smoothly only
  from its thumb), and a click lands exactly where you click.
* Letting go of the slider plays Windows' Default Beep at the new level, as Windows 10 does.

## 2.0.5 (2026-10-19)

### Shell

* RestoreWin10 comes back after an installer or update closes it. Updaters (Windows Installer, Office
  Click-to-Run, Windows Update) close programs that hold files they must replace, through Windows' Restart
  Manager; RestoreWin10 can hold such files (icons and shell extensions of installed programs) and then stayed
  closed until the next sign-in. It now registers with Windows to be started again once the update is done.
  Crashes are still handled by the sign-in task, and End task in Task Manager still leaves it closed.
* Tested with Restart Manager: closed in order in about half a second, Windows' taskbar shown meanwhile, and
  started again with the taskbar replaced about four seconds later.

## 2.0.4 (2026-10-15)

### Taskbar

* A program that freezes (for example a game that hangs) can no longer freeze the taskbar with it. Minimising,
  switching to a window, cascading or tiling windows and closing them used Windows calls that wait for the program
  to respond, on the taskbar's own thread; they now hand the request over without waiting, or wait on a worker
  thread instead, as Explorer does. Windows of programs that do not respond are left out of cascading and tiling.
* Requests left waiting on frozen programs are limited and noted in `crash.log`.

## 2.0.3 (2026-10-12)

### Notification area

* Windows Security's icon opens Windows Security again after RestoreWin10 restarts (for example after an update).
  Some programs register their icon again with a short "modify" and send the full registration, which says where
  clicks go, only if the taskbar answers that the icon is unknown, as Explorer does. RestoreWin10 now answers the
  same way, so their icons stay clickable.
* If Windows Security's own icon still cannot take clicks, clicking it opens Windows Security directly.

## 2.0.2 (2026-10-12)

### Notification area

* An icon whose program gives no tooltip shows the program's name on hover, in the `^` flyout and on the taskbar.
  Electron apps such as Claude register their icon again without a tooltip after the taskbar restarts (for
  example when RestoreWin10 is updated), so their icons used to show nothing. A program's own tooltip still wins.

## 2.0.1 (2026-10-09)

### Taskbar

* Store and packaged apps (such as Claude) can be pinned to the taskbar from Start, from the app list and from tiles
* Their buttons and pins go by the app's ID instead of the program file inside its version-named folder, so a pin
  keeps working after the app updates, and a pinned Store app starts the way Windows starts it
* Pins of such apps made by earlier versions are converted automatically and keep their place

## 2.0.0 (2026-10-09)

First public release: a rebuild of RestoreWin10 1.x on .NET 10, based on a threat-model review.

### Security

* Installs into Program Files with one UAC prompt; the shell runs without administrator rights
* The installer copies only the file Windows started and never writes to the user's profile
* One launcher for everything: full paths, argument lists, local programs and documents only
* DLL and .NET search limited to Windows' and .NET's folders; .NET startup hooks ignored
* Single-instance lock and signals restricted to the user's account, with an ownership check
* Settings, jump lists and program task lists size-limited and validated
* Notification-area requests checked; only the messages Windows itself sends are passed to programs
* Search runs only recognised items; command lookup stays on this PC

### Start menu

* Recently added, Start Menu folders, letter grid, live updates when programs are installed or removed
* Theme-aware tiles, group handles, tile folders
* Left strip with account and power panels and the Folders setting; Settings opens on its main page

### Taskbar

* Windows 10 details: logo, search icon, button size, running-program line, centred clock
* Taskbar styles (Clear, Acrylic, Opaque, Normal)
* Battery icon on PCs with a battery
* Jump lists with pinned folders and programs' own tasks
* `^` overflow as a square grid
* *Close window* also closes programs running as administrator
* Restart after a crash; `--restore-taskbar` for recovery

### Performance

* About 48 MB private memory (down from 68 MB in early 2.0 builds and 99–160 MB in 1.x)
