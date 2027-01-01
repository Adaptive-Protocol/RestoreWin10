using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RestoreWin10;

public partial class StartMenu : Window
{
    readonly State _state = State.Shared;
    readonly ObservableCollection<TileGroup> _groups = new();
    List<AppEntry> _all = new();
    ObservableCollection<Row> _rows = new();                                              // what the list shows
    readonly HashSet<string> _openFolders = new(StringComparer.CurrentCultureIgnoreCase);  // folders opened in the list
    AppWatcher? _watcher;            // installs and uninstalls while running
    List<AppEntry>? _pendingApps;    // a new app list that waits until the menu is closed (rows never move under the user)
    bool _refreshing, _againShortcuts, _againStore;
    DateTime _hiddenAt = DateTime.MinValue;
    bool _popupOpen;       // a context menu is up: don't treat the focus change as "click away"
    bool _railExpanded;

    // drag state
    Tile? _pressed, _dragTile;
    FrameworkElement? _pressedEl;
    Point _downPos, _grab;
    bool _drag;
    TileGroup? _dragGroup, _zoneGroup;
    bool _zoneEnd;
    FrameworkElement? _ghost;
    DateTime _lastShuffle;
    AppEntry? _listApp;     // a list row the button went down on (becomes a drag if the mouse travels)
    Row? _pressRow;         // the row a left press on the list began on: only a release on that same row acts on it (OnAppClick)
    Row? _rightPressRow;    // the same for the right button: only a release on that same row opens its menu (OnAppRightClick)
    bool _appDrag;          // the dragged tile is a new pin coming from the list, not an existing tile
    bool _overTiles;        // the ghost's centre is somewhere in the tile area
    bool _overList;         // ... or over the app list: letting go there unpins the tile
    DateTime _dragEndedAt;
    readonly List<(Tile Tile, UIElement Ghost)> _landing = new();   // dropped tiles whose ghost is still gliding home
    Point _lastPt;
    DispatcherTimer? _shuffleRetry;   // re-checks the ghost's position after a cooldown swallowed a move

    /// <summary>A press closing a context menu, as WPF tells the menu (any menu: see the static constructor). Read by OnRootPreviewDown.</summary>
    static (MouseButton Button, int Time)? s_menuClickAway;

    static StartMenu()
    {
        // A press that closes a context menu does nothing else (OnRootPreviewDown). WPF tells the menu of a press outside it,
        // then passes that press on to what lies under it, so a click meant to close a menu started the row or tile under it.
        // Every menu counts: Start's own (OpenPopup) and WPF's, the text boxes' Cut, Copy and Paste and the scroll bars' menu.
        EventManager.RegisterClassHandler(typeof(ContextMenu), Mouse.PreviewMouseDownOutsideCapturedElementEvent,
            new MouseButtonEventHandler((_, e) => s_menuClickAway = (e.ChangedButton, e.Timestamp)), handledEventsToo: true);
    }

    public StartMenu()
    {
        InitializeComponent();
        Groups.ItemsSource = _groups;
        BuildRail();
        Root.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler(OnRootUp), handledEventsToo: true);
        // A right press on a row is over once any right release reaches the window (after the list's own, OnAppRightClick), or
        // the pointer leaves it: a later release on that row, after a press made elsewhere, opens no menu.
        Root.AddHandler(MouseUpEvent, new MouseButtonEventHandler((_, e) => { if (e.ChangedButton == MouseButton.Right) _rightPressRow = null; }),
                        handledEventsToo: true);
        Root.MouseLeave += (_, _) => _rightPressRow = null;
        // The end of a left press on the strip: it has been through the button under it (OnRailPress, OnRailPreviewFocus).
        Rail.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => _railPress = false), handledEventsToo: true);

        // Windows' colours (light/dark, accent tiles, transparency, accent-coloured Start), followed live.
        SourceInitialized += (_, _) => Personalization.Follow(this, Personalization.Kind.Start);
        IsVisibleChanged += (_, _) => OpenChanged?.Invoke();
        // Settings > Personalization > Start > "Show most used apps".
        Personalization.OptionsChanged += () =>
        {
            if (!_drag) ShowList(Search.Text.Trim());
            if (_panel == RailPanelKind.None && !_railExpanded) BuildRail();   // Start > Folders changed (not while the strip is in use)
        };
        new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
    }

    // ---------- rail ----------

    Button? _userButton, _powerButton;

    /// <summary>
    /// The left strip: the hamburger with "START" at the top; at the bottom the account, the folders Windows' own setting
    /// switches on (Settings > Personalization > Start > Folders, decision D3), and Power. Rebuilt when that setting changes.
    /// </summary>
    void BuildRail()
    {
        RailTop.Children.Clear();
        RailBottom.Children.Clear();
        RailTop.Children.Add(RailButton("\ue700", "START", OnHamburger, bold: true));
        // The signed-in user, as in Windows 10: picture (or the person glyph) and display name. A left-click opens the
        // account panel; a right-click does nothing (Windows 10 did the same on both, which the user asked to drop).
        _userButton = RailButton("\ue77b", Session.DisplayName, ShowAccountPanel, picture: Session.MyPicture);
        RailBottom.Children.Add(_userButton);
        foreach (var place in StartPlaces.Read(OpenFolder, () => OpenSettings(Launcher.SettingsHome),
                                               () => { Hide(); Launcher.Windows(Launcher.Explorer); },
                                               () => { Hide(); Launcher.Windows(Launcher.Explorer, false, "shell:NetworkPlacesFolder"); }))
        {
            var p = place;
            RailBottom.Children.Add(RailButton(p.Glyph, p.Label, p.Open));
        }
        _powerButton = RailButton("\ue7e8", "Power", ShowPowerPanel);
        RailBottom.Children.Add(_powerButton);
    }

    /// <summary>A strip entry: its glyph (or account picture) in the 48-wide column, and its label beside it, which shows
    /// once the strip is open (the closed strip simply clips it).</summary>
    Button RailButton(string glyph, string label, Action? onClick, ImageSource? picture = null, bool bold = false)
    {
        var lbl = new TextBlock { Text = label, FontSize = bold ? 15 : 14, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                                  VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 24, 0),
                                  Width = 180, TextTrimming = TextTrimming.CharacterEllipsis };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (picture != null)
        {
            // An account picture: a small circle, like Windows 10's.
            sp.Children.Add(new Border
            {
                Width = 48, Height = 48,
                Child = new Image { Source = picture, Width = 24, Height = 24, Stretch = Stretch.UniformToFill,
                                    Clip = new EllipseGeometry(new Point(12, 12), 12, 12) },
            });
        }
        else
        {
            var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16,
                                       Width = 48, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
            sp.Children.Add(icon);
        }
        sp.Children.Add(lbl);
        var b = new Button { Content = sp, Height = 48, Padding = new Thickness(0), Style = (Style)FindResource("Flat"), ToolTip = label };
        if (onClick != null) b.Click += (_, _) => onClick();
        return b;
    }

    // ---------- the strip opening over the list ----------

    const double RailClosedWidth = 48, RailOpenWidth = 256;
    bool _railPinned;                 // opened by the hamburger or a panel (otherwise it follows the pointer)
    DispatcherTimer? _railHover;

    void ToggleRail()
    {
        bool open = !_railExpanded;
        _railPinned = open;
        SetRail(open);
    }

    /// <summary>
    /// The hamburger opens or closes the strip. A click that closes it counts as a press that closed something: the rest of its
    /// double-click does nothing (OnRootPreviewDown). The strip shrinks at once, so the second click landed on the list, on the
    /// row that had lain under the strip, and started it.
    /// </summary>
    void OnHamburger()
    {
        ToggleRail();
        if (!_railExpanded) _dismissal = (MouseButton.Left, Environment.TickCount, false);
    }

    /// <summary>Resting the pointer on the strip opens it after a moment, as in Windows 10.</summary>
    void OnRailEnter(object s, MouseEventArgs e)
    {
        if (_railExpanded || _drag || _movingGroup != null || e.LeftButton == MouseButtonState.Pressed) return;
        if (_railHover == null)
        {
            _railHover = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _railHover.Tick += (_, _) => { _railHover.Stop(); if (Rail.IsMouseOver && !_drag && IsVisible) SetRail(true); };
        }
        _railHover.Start();
    }

    void OnRailLeave(object s, MouseEventArgs e)
    {
        _railHover?.Stop();
        // A finger or a pen leaving the strip is on its way to a tap somewhere else (a finger has no hover): the strip stays
        // open, and the tap only closes it (OnRootPreviewDown). Closed here, the tap went on to the row under it, hidden
        // under the strip until then, and started it.
        if (_railExpanded && !_railPinned && _panel == RailPanelKind.None && !FromPen(e)) SetRail(false);
    }

    void SetRail(bool open, bool animate = true)
    {
        _railExpanded = open;
        if (!open) { _railPinned = false; CloseRailPanel(); }
        if (open) Rail.SetResourceReference(Border.BackgroundProperty, "RailOpenBg");
        else Rail.Background = Brushes.Transparent;
        Rail.Effect = open ? new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Direction = 0, Opacity = 0.45, Color = Colors.Black } : null;
        ListColumn.Effect = open ? new BlurEffect { Radius = 18 } : null;   // the list behind the open strip, as Windows 10's acrylic
        double to = open ? RailOpenWidth : RailClosedWidth;
        if (animate)
            Rail.BeginAnimation(WidthProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(open ? 160 : 110))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        else { Rail.BeginAnimation(WidthProperty, null); Rail.Width = to; }
    }

    // ---------- the Power and account panels (inside the strip, opened by a left-click) ----------

    enum RailPanelKind { None, Power, Account }
    RailPanelKind _panel;

    /// <summary>Windows 10's power choices (Sleep, Hibernate, Shut down, Restart, "Update and ..." while updates wait), with
    /// Lock on top (decision D4).</summary>
    void ShowPowerPanel()
    {
        if (_panel == RailPanelKind.Power) { CloseRailPanel(); return; }
        var items = new List<(string? Glyph, string Text, ImageSource? Picture, Action Act)>();
        if (Session.ShowLock) items.Add(("\ue72e", "Lock", null, () => { Hide(); Session.Lock(); }));
        foreach (var c in Session.PowerChoices()) { var choice = c; items.Add((choice.Glyph, choice.Text, null, () => { Hide(); choice.Act(); })); }
        OpenRailPanel(RailPanelKind.Power, items, _powerButton!);
    }

    /// <summary>Windows 10's account choices: account settings, Lock (decision D4), Sign out, then the other accounts (or Switch user).</summary>
    void ShowAccountPanel()
    {
        if (_panel == RailPanelKind.Account) { CloseRailPanel(); return; }
        // Text only, as Windows 10's account menu was (other accounts show their picture).
        var items = new List<(string? Glyph, string Text, ImageSource? Picture, Action Act)>
        {
            (null, "Change account settings", null, () => OpenSettings("ms-settings:yourinfo")),
        };
        if (Session.ShowLock) items.Add((null, "Lock", null, () => { Hide(); Session.Lock(); }));
        items.Add((null, "Sign out", null, () => { Hide(); Session.SignOut(); }));
        var others = Session.OtherUsers();
        if (others.Count == 0) items.Add((null, "Switch user", null, () => { Hide(); Session.SwitchUser(); }));
        foreach (var (sid, name) in others)   // picking one goes to the sign-in screen, as in Windows 10
            items.Add(("\ue77b", name, Session.PictureOf(sid), () => { Hide(); Session.SwitchUser(); }));
        OpenRailPanel(RailPanelKind.Account, items, _userButton!);
    }

    /// <summary>Opens a panel in the strip, just above the button it belongs to, and keeps the strip open while it is up.</summary>
    void OpenRailPanel(RailPanelKind kind, List<(string? Glyph, string Text, ImageSource? Picture, Action Act)> items, Button anchor)
    {
        // A keyboard focus elsewhere in the strip (Tab put it on another of its buttons, then a click opened this panel) goes
        // to the panel's own button: the strip's other buttons stop taking the focus below, and WPF would then drop it on the
        // window, unseen.
        if (Rail.IsKeyboardFocusWithin && !anchor.IsKeyboardFocused) anchor.Focus();
        RailPanelItems.Children.Clear();
        foreach (var (glyph, text, picture, act) in items)
        {
            var choose = act;
#if DEV_BUILD
            choose = () => { if (ProbeNoLaunch) ProbeChosen = text; else act(); };   // probes: noted, never carried out
#endif
            var row = RailButton(glyph ?? "", text, choose, picture);
            row.Height = 40;
            // Not a Tab stop: an entry is reached only with Up or Down from the panel's own button (OnKey). (Shift+Tab from
            // the list came round to the last entry, Restart perhaps, under the open strip.)
            row.IsTabStop = false;
            RailPanelItems.Children.Add(row);
        }
        _panel = kind;
        // Meanwhile the strip's other buttons take no keyboard focus: some of them lie under the panel, and none is needed
        // while it is open, so Tab, Shift+Tab or an arrow key cannot put the focus on a button that cannot be seen (Space
        // would press it).
        foreach (var b in StripButtons()) b.Focusable = b == anchor;
        _railPinned = true;
        SetRail(true);
        Rail.UpdateLayout();
        double anchorTop = anchor.TranslatePoint(new Point(0, 0), Rail).Y;
        RailPanel.Margin = new Thickness(0, 0, 0, Math.Max(0, Rail.ActualHeight - anchorTop));
        RailPanel.Visibility = Visibility.Visible;
    }

    void CloseRailPanel()
    {
        if (RailPanelItems.IsKeyboardFocusWithin) PanelButton()?.Focus();   // an entry with the focus is about to go: back to the panel's own button, in view
        RailPanel.Visibility = Visibility.Collapsed;
        RailPanelItems.Children.Clear();
        _panel = RailPanelKind.None;
        foreach (var b in StripButtons()) b.Focusable = true;
    }

    /// <summary>The strip's own buttons: the hamburger, the account, the folders and Power (not a panel's entries).</summary>
    IEnumerable<Button> StripButtons() => RailTop.Children.OfType<Button>().Concat(RailBottom.Children.OfType<Button>());

    /// <summary>Whether <paramref name="src"/> is an entry of the open panel.</summary>
    bool IsEntry(object src) => src is Button b && RailPanelItems.Children.Contains(b);

    /// <summary>Whether <paramref name="src"/> is one of the strip's own buttons or a panel's entry.</summary>
    bool IsRailButton(object src) => IsEntry(src) || (src is Button b && StripButtons().Contains(b));

    /// <summary>Whether <paramref name="src"/> is the open panel's own button or one of its entries.</summary>
    bool InPanel(object src) => _panel != RailPanelKind.None && src is Button b && (b == PanelButton() || IsEntry(b));

    /// <summary>
    /// Up (-1) or Down (+1) in an open panel: round its entries, top to bottom, and its own button below them, by the rule of
    /// the search results' arrows (<see cref="NextRow"/>). Only entries wholly in view count: an account panel taller than
    /// the room above its button has its last entries cut off at the bottom (measured), and the keyboard focus never rests on
    /// an entry that cannot be read. While Space is held down nothing moves, so the focus never reaches an entry with Space
    /// already down. (An entry that Space itself pressed is let go instead: OnKey.)
    /// </summary>
    void MoveInPanel(object from, int by)
    {
        if (SpaceDown()) return;
        Rail.UpdateLayout();
        var ring = RailPanelItems.Children.OfType<Button>().Where(InView).Append(PanelButton()!).ToList();
        ring[NextRow(ring.IndexOf((Button)from), by, ring.Count)].Focus();
    }

    /// <summary>Whether all of a panel's <paramref name="entry"/> shows, top to bottom (the panel's list cuts off what does not fit).</summary>
    bool InView(Button entry)
    {
        var shown = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(RailPanelItems)?.Bounds ?? new Rect(RailPanelItems.RenderSize);
        double top = entry.TranslatePoint(default, RailPanelItems).Y;
        return top >= shown.Top - 0.5 && top + entry.ActualHeight <= shown.Bottom + 0.5;
    }

    /// <summary>
    /// Whether the pointer rests on a strip button or entry other than <paramref name="entry"/>: that one shows the hover tint,
    /// which reads as a choice, while Space would carry out the framed <paramref name="entry"/>.
    /// </summary>
    bool HoverElsewhere(Button entry) => RailPanelItems.Children.OfType<Button>().Concat(StripButtons()).Any(b => b != entry && Over(b));

    /// <summary>Whether the pointer rests on <paramref name="e"/> or on anything in it.</summary>
    bool Over(UIElement e)
    {
#if DEV_BUILD
        if (ProbeHover != null) return e == ProbeHover || e.IsAncestorOf(ProbeHover);   // probes: the stand-in
#endif
        return e.IsMouseOver;
    }

    /// <summary>Whether Space is held down.</summary>
    bool SpaceDown()
    {
#if DEV_BUILD
        if (ProbeSpaceDown) return true;   // probes: the stand-in
#endif
        return Keyboard.IsKeyDown(Key.Space);
    }

    /// <summary>Whether Ctrl is held down.</summary>
    bool CtrlDown()
    {
#if DEV_BUILD
        if (ProbeCtrlDown) return true;   // probes: the stand-in
#endif
        return (Keyboard.Modifiers & ModifierKeys.Control) != 0;
    }

    /// <summary>Whether the left or the right mouse button is held down.</summary>
    bool ButtonDown()
    {
#if DEV_BUILD
        if (ProbeButtonDown) return true;   // probes: the stand-in
#endif
        return Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed;
    }

    /// <summary>Whether a mouse event comes from a finger or a pen (WPF turns their input into mouse input as well).</summary>
    bool FromPen(MouseEventArgs e)
    {
#if DEV_BUILD
        if (ProbePen) return true;   // probes: the stand-in
#endif
        return e.StylusDevice != null;
    }

#if DEV_BUILD
    /// <summary>Probes only: stands in for the pointer resting on an element (<see cref="Over"/>; IsMouseOver cannot be set off-screen).</summary>
    internal UIElement? ProbeHover;
    /// <summary>Probes only: stands in for Space being held down (<see cref="SpaceDown"/>; Keyboard.IsKeyDown reads the real keyboard).</summary>
    internal bool ProbeSpaceDown;
    /// <summary>Probes only: stands in for Ctrl being held down (<see cref="CtrlDown"/>; Keyboard.Modifiers reads the real keyboard).</summary>
    internal bool ProbeCtrlDown;
    /// <summary>Probes only: stands in for a mouse button held down (<see cref="ButtonDown"/>; Mouse reads the real mouse).</summary>
    internal bool ProbeButtonDown;
    /// <summary>Probes only: stands in for mouse input that came from a finger or a pen (<see cref="FromPen"/>).</summary>
    internal bool ProbePen;
#endif

    bool _railPress;   // a left press on the strip is on its way to the button under it (OnRailPreviewFocus)

    /// <summary>A left press on the strip: the button under it is not to take the keyboard focus (<see cref="OnRailPreviewFocus"/>).</summary>
    void OnRailPress(object s, MouseButtonEventArgs e) => _railPress = true;

    /// <summary>
    /// The mouse gives the strip's buttons and the panels' entries no keyboard focus. WPF's button takes it on a left press,
    /// click or no click, and nothing gave it back: a press slid off before release left it there, unseen, and Space then
    /// carried out a panel's entry at once. Now the focus stays where it was, so typing goes on where it went, and the frame
    /// shows only where the keyboard put the focus. The button still captures the mouse and clicks. A group or folder name
    /// being typed stays in its box, as after a press on the strip's background: Enter ends the renaming, as before. (Moving
    /// the focus to the search box to end it let that Enter start the search's best match.)
    /// </summary>
    void OnRailPreviewFocus(object s, KeyboardFocusChangedEventArgs e)
    {
        if (_railPress) e.Handled = true;   // a handled PreviewGotKeyboardFocus leaves the focus where it was
    }

    int _dismissing;               // the buttons whose press only closed something, a bit each: their releases are taken too (OnRootPreviewUp)
    // The last press, if it only closed something: the rest of its double-click is taken too. Menu: it closed a context menu.
    (MouseButton Button, int Time, bool Menu)? _dismissal;
    int? _menuClosedAt;            // when a press outside a context menu closed it first (CloseMenuForPress): a press made before then closed it

    static int Bit(MouseButton b) => 1 << (int)b;

    /// <summary>
    /// A press anywhere else closes an open panel. A press that closes something does nothing else: a press outside the open
    /// strip, which closes the strip; a press that closes a context menu; and the next clicks of a double-click whose first
    /// click did one of these, or was a click on the hamburger that closed the strip. It is taken here, before anything under
    /// it sees it (WPF then raises no MouseDown either), and so is its release (<see cref="OnRootPreviewUp"/>). The list lies
    /// under the open strip, blurred, with a row's icon and name under the strip itself, so a click meant to close the strip
    /// looked like one on empty space, and the list started the row under it; a click meant to close a menu started the row or
    /// tile under it. A text box under the press (the search box, a group's or a folder's name) still takes it as usual, the
    /// focus and the caret, as it starts nothing: typing then goes where the user clicked. A press taken leaves the keys as a
    /// fresh opening of Start leaves them (see the end).
    /// </summary>
    void OnRootPreviewDown(object s, MouseButtonEventArgs e)
    {
        // A new press: nothing left over from an earlier one counts. (The strip's own handler and the list's, further down
        // this press's way, set theirs again.)
        _railPress = false;
        _pressRow = null;
        _rightPressRow = null;
        _listApp = null;
        _dismissing &= ~Bit(e.ChangedButton);   // this button's last press is over, its release seen or not
        bool closesMenu = (s_menuClickAway is { } away && away.Button == e.ChangedButton && away.Time == e.Timestamp) ||
                          (_menuClosedAt is { } closed && unchecked(e.Timestamp - closed) <= 0);   // made before the menu closed
        // The rest of a double-click: WPF counts a click as a double-click's second only at the same spot, soon. After a press
        // that closed a menu it counted that press where the menu's own window measured it, so the second is a first one again:
        // there, any press of the button within the double-click time of the menu's press is taken (a pen's double-tap may take
        // longer: WPF allows it 800 ms). A third click at the same spot is a second one again, for WPF.
        uint window = Win.GetDoubleClickTime();
        if (FromPen(e)) window = Math.Max(window, 800u);
        bool again = _dismissal is { } last && last.Button == e.ChangedButton &&
                     (e.ClickCount > 1 || (last.Menu && unchecked(e.Timestamp - last.Time) is var dt && dt >= 0 && dt <= window));
        s_menuClickAway = null;
        _menuClosedAt = null;
        _dismissal = null;
        if (_panel != RailPanelKind.None && !Over(RailPanel) && !Over(PanelButton()!)) CloseRailPanel();
        bool outside = _railExpanded && !Over(Rail);
        if (outside) SetRail(false);
        if (!(outside || closesMenu || again) || TextBoxAt(e.OriginalSource) != null) return;
        _dismissing |= Bit(e.ChangedButton);
        _dismissal = (e.ChangedButton, e.Timestamp, closesMenu);
        e.Handled = true;
        // The keys as a fresh opening of Start leaves them: the keyboard focus in the search box (a group's or a folder's name
        // being typed keeps it, and so does a panel still open, which keeps the keys), and with nothing typed, no row
        // highlighted. Taken, the press no longer moves the focus as it used to (the tile area took it), a menu gives it back
        // to its row as it closes, and a strip button keeps it: typing went to the list, and Enter started the highlighted row,
        // or opened a folder.
        if (Keyboard.FocusedElement is not TextBox && !InPanel(Keyboard.FocusedElement)) Search.Focus();
        if (Search.Text.Trim().Length == 0) Apps.SelectedItem = null;
    }

    /// <summary>The release of a press that only closed something (<see cref="OnRootPreviewDown"/>) is taken too: no row starts, no menu opens.</summary>
    void OnRootPreviewUp(object s, MouseButtonEventArgs e)
    {
        if ((_dismissing & Bit(e.ChangedButton)) == 0) return;
        _dismissing &= ~Bit(e.ChangedButton);
        e.Handled = true;
    }

    /// <summary>The text box <paramref name="src"/> lies in (the search box, a group's or a folder's name box), if any.</summary>
    static TextBox? TextBoxAt(object src)
    {
        for (var d = src as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is TextBox t) return t;
        return null;
    }

    // ---------- data ----------

    public async Task PreloadAsync()
    {
        // Desktop apps first (fast), so the menu is usable at once; Store apps are merged in when their
        // slower enumeration finishes.
        try { _all = await Task.Run(AppEntry.ScanShortcuts); _shortcutsRead = true; }
        catch (Exception ex) { CrashLog.Write("reading the Start Menu folders", ex); }   // go on with what there is
        LoadTiles();
        ShowList(Search.Text.Trim());

        var shortcuts = _all;
        var targets = Task.Run(() => AppEntry.ResolveTargets(shortcuts));   // lets "regedit"-style searches find apps
        var store = await Task.Run(AppEntry.ScanStoreApps);
        _all = AppEntry.Merge(_all, store);
        await targets;

        // (Without the shortcuts neither of these: apps missing from the list would be forgotten, then all count as new.)
        if (_shortcutsRead && !_state.Seeded)
        {
            // First run: pin a few familiar apps so the tile area isn't empty.
            string[] seed = { "Microsoft Edge", "Notepad", "Paint", "Calculator", "Snipping Tool", "Task Manager", "Command Prompt", "Windows PowerShell" };
            foreach (var n in seed)
                if (_all.FirstOrDefault(a => a.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) is { } a)
                    _state.Tiles.Add(new State.TileRef(a.Path, _state.Tiles.Count < 2 ? "W" : "M"));
            _state.Seeded = true; _state.Save();
        }

        if (_shortcutsRead && AppList.NoteFirstSeen(_state.FirstSeen, _all, DateTime.Now, CreatedAt)) _state.Save();
        AppEntry.RetryMissingStoreIcons();
        LoadTiles();
        ShowList(Search.Text.Trim());
        MemoryTrim.Schedule(3000);   // startup is over: drop what the scans needed

        // From now on the list follows programs being installed and removed (no restart needed).
        _watcher = new AppWatcher(AppEntry.ProgramRoots);
        _watcher.Changed += (shortcuts, store) => Dispatcher.BeginInvoke(() => RefreshApps(shortcuts, store));
    }

    static DateTime? CreatedAt(string path)
    {
        try { return File.GetCreationTime(path); } catch { return null; }
    }

    /// <summary>
    /// Rescans what changed (shortcuts, Store apps or both) in the background. Each shortcut that was already known keeps
    /// the program it points to, so searching by program name ("regedit") keeps working.
    /// </summary>
    async void RefreshApps(bool shortcuts, bool store)
    {
        if (_refreshing) { _againShortcuts |= shortcuts; _againStore |= store; return; }
        _refreshing = true;
        try
        {
            var old = _pendingApps ?? _all;   // the newest list, also while it waits for Start to close
            var desktop = old.Where(a => !a.IsStore).ToList();
            if (shortcuts || !_shortcutsRead)
            {
                desktop = await Task.Run(AppEntry.ScanShortcuts);
                var known = old.Where(a => a.Target != null).GroupBy(a => a.Path, StringComparer.OrdinalIgnoreCase)
                               .ToDictionary(g => g.Key, g => g.First().Target, StringComparer.OrdinalIgnoreCase);
                foreach (var a in desktop) if (known.TryGetValue(a.Path, out var t)) a.Target = t;
                var fresh = desktop;
                await Task.Run(() => AppEntry.ResolveTargets(fresh));   // only the new ones still need it
            }
            var storeApps = store ? await Task.Run(AppEntry.ScanStoreApps) : old.Where(a => a.IsStore).ToList();
            _shortcutsRead = true;   // only now: the list that has them takes its place in the same step
            ApplyApps(AppEntry.Merge(desktop, storeApps));
        }
        catch (Exception ex) { CrashLog.Write("refreshing the app list", ex); }
        finally { _refreshing = false; }
        if (_againShortcuts || _againStore)
        {
            var (s, t) = (_againShortcuts, _againStore);
            _againShortcuts = _againStore = false;
            RefreshApps(s, t);
        }
    }

    /// <summary>Puts a new app list in place, or keeps it until the menu is closed so nothing moves under the user.</summary>
    void ApplyApps(List<AppEntry> apps)
    {
        if (IsVisible || _drag) { _pendingApps = apps; return; }
        _all = apps;
        if (_shortcutsRead && AppList.NoteFirstSeen(_state.FirstSeen, _all, DateTime.Now, CreatedAt)) _state.Save();
        LoadTiles();   // tiles of programs that were removed go
        ShowList("");
    }

    bool _shortcutsRead;   // the Start Menu folders have been read: the list is not missing the programs in them
    bool _tilesLoaded;   // the tiles shown are the saved ones: until then nothing may save them (SaveTiles)

    /// <summary>
    /// Builds the tile groups from the saved state. A Store tile whose app is not known (yet: the Store scan has not
    /// finished) is shown with a stand-in name. It must never be left out: what is shown is what the next change saves.
    /// </summary>
    void LoadTiles()
    {
        if (_drag) { _pendingApps = _all; return; }   // never rebuild the tiles under the user's cursor: once Start closes

        if (_state.Groups.Count == 0 && _state.Tiles.Count > 0)   // migrate the old single-list format
        {
            _state.Groups.Add(new State.GroupRef("Pinned", _state.Tiles.ToList()));
            _state.Tiles.Clear();
        }

        Tile? AppTile(State.TileRef t)
        {
            bool store = t.Path.StartsWith("shell:AppsFolder", StringComparison.OrdinalIgnoreCase);
            if (!store && !File.Exists(t.Path)) return null;
            var app = _all.FirstOrDefault(a => a.Path.Equals(t.Path, StringComparison.OrdinalIgnoreCase));
            if (app == null)
            {
                app = store ? new AppEntry { Name = AppEntry.StoreDisplayName(t.Path), Path = t.Path } : AppEntry.ForFile(t.Path);
            }
            return new Tile { App = app, Size = t.Size };
        }

        _groups.Clear();
        foreach (var gr in _state.Groups)
        {
            var g = new TileGroup { Name = gr.Name };
            foreach (var t in gr.Tiles)
            {
                if (t.Items == null) { if (AppTile(t) is { } tile) g.Tiles.Add(tile); continue; }
                // A folder: its apps that are still there. With one left it shows as that tile.
                var inside = t.Items.Select(AppTile).Where(x => x != null).Select(x => x!).ToList();
                if (inside.Count == 1) { g.Tiles.Add(inside[0]); continue; }
                if (inside.Count == 0) continue;
                var folder = new TileFolder { Name = t.Name ?? "" };
                foreach (var x in inside) folder.Tiles.Add(x);
                g.Tiles.Add(new Tile { App = Tile.FolderPlaceholder, Folder = folder, Size = t.Size });
            }
            if (g.Tiles.Count > 0) _groups.Add(g);
        }
        _tilesLoaded = true;
        EmptyTiles.Visibility = _groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void SaveTiles()
    {
        if (!_tilesLoaded) return;   // the saved tiles are not shown yet: saving now would replace them all
#if DEV_BUILD
        ProbeTileSaves++;
        if (ProbeNoLaunch) return;   // probes: the development copy's tiles are never rewritten (a check gives a group's name box the focus)
#endif
        _state.Groups = ShownTiles();
        _state.Tiles.Clear();
        EmptyTiles.Visibility = _groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _state.Save();
    }

    /// <summary>The settings were read again (<see cref="State.ReadAgain"/>): their tiles and counts are shown.</summary>
    public void SettingsReadAgain()
    {
        if (_watcher != null) { ApplyApps(_all); return; }
        LoadTiles();   // the apps are still being read: PreloadAsync goes on with these settings when it has them all
        ShowList(Search.Text.Trim());
    }

    /// <summary>The tiles as they are shown, in the form they are saved in.</summary>
    List<State.GroupRef> ShownTiles()
    {
        static State.TileRef Ref(Tile t) => t.IsFolder
            ? new State.TileRef("", t.Size, t.Folder!.Tiles.Select(c => new State.TileRef(c.App.Path, c.Size)).ToList(), t.Folder.Name)
            : new State.TileRef(t.App.Path, t.Size);
        return _groups.Where(g => g.Tiles.Count > 0)
            .Select(g => new State.GroupRef(g.Name, g.Tiles.Select(Ref).ToList())).ToList();
    }

#if DEV_BUILD
    /// <summary>Check: these saved tiles as they would be saved again before the Store scan has finished (no app known),
    /// and whether a save before any tiles were loaded is held back. The real tiles are put back.</summary>
    internal (List<State.GroupRef> Tiles, bool EarlySaveHeld) ProbeTilesBeforeScan(List<State.GroupRef> saved)
    {
        var (groups, all) = (_state.Groups, _all);
        try
        {
            _state.Groups = saved; _all = new();
            LoadTiles();
            var shown = ShownTiles();
            int saves = ProbeTileSaves;
            _tilesLoaded = false;
            SaveTiles();
            return (shown, ProbeTileSaves == saves);
        }
        finally { _state.Groups = groups; _all = all; LoadTiles(); }
    }

    /// <summary>Check: an app list without the Start Menu's programs (their folders could not be read) forgets none of them
    /// for "Recently added", and one with them does forget what is gone. Everything is put back.</summary>
    internal (bool Kept, bool Forgotten) ProbeUnreadShortcuts()
    {
        var (seen, all, read, pending) = (_state.FirstSeen, _all, _shortcutsRead, _pendingApps);
        const string Program = @"C:\RestoreWin10.Check\a program.lnk";
        try
        {
            _state.FirstSeen = new(StringComparer.OrdinalIgnoreCase) { [Program] = DateTime.MinValue };
            _shortcutsRead = false;
            ApplyApps(new());
            bool kept = _state.FirstSeen.ContainsKey(Program);
            _state.FirstSeen = new(StringComparer.OrdinalIgnoreCase) { [Program] = DateTime.MinValue };
            _shortcutsRead = true;
            ApplyApps(all);
            return (kept, !_state.FirstSeen.ContainsKey(Program));
        }
        finally { (_state.FirstSeen, _all, _shortcutsRead, _pendingApps) = (seen, all, read, pending); _state.Save(); LoadTiles(); ShowList(""); }
    }
#endif

    /// <summary>
    /// The full list (Recently added, Most used, A–Z with folders) or, with search text, the matching apps: never
    /// "Recently added" or folders there, as in Windows 10.
    /// </summary>
    void ShowList(string q, string? keepSelected = null)
    {
        HideJumpGrid();
        var rows = q.Length == 0
            ? AppList.Build(_all, _state.Usage, _state.FirstSeen, DateTime.Now,
                            Personalization.ShowRecentlyAdded, Personalization.ShowMostUsed, _openFolders)
            : FindApps(q).Select(a => new Row { App = a }).ToList();
        _rows = new ObservableCollection<Row>(rows);
        Apps.ItemsSource = _rows;
        // Search results that were redrawn keep the row the user had chosen (by what it opens), wherever it moved to.
        if (q.Length > 0)
            Apps.SelectedItem = (keepSelected == null ? null : _rows.FirstOrDefault(r => r.App?.Path.Equals(keepSelected, StringComparison.OrdinalIgnoreCase) == true))
                                ?? _rows.FirstOrDefault();
    }

    /// <summary>Opens or closes a folder in place: its apps appear (or go) right below it, nothing else moves.</summary>
    void ToggleFolder(Row folderRow)
    {
        var f = folderRow.Folder!;
        int at = _rows.IndexOf(folderRow);
        if (at < 0) return;
        if (f.IsOpen)
        {
            while (at + 1 < _rows.Count && _rows[at + 1].Parent == f) _rows.RemoveAt(at + 1);
            _openFolders.Remove(f.Name);
        }
        else
        {
            foreach (var child in AppList.ChildRows(f).Reverse()) _rows.Insert(at + 1, child);
            _openFolders.Add(f.Name);
        }
        f.IsOpen = !f.IsOpen;
    }

    // ---------- the A–Z jump grid (click a letter header) ----------

    void ShowJumpGrid()
    {
        // The keys go to the search box, with no row highlighted, as when Start opens. (The keyboard was on the letter clicked;
        // with the list hidden it fell to the window, and typed letters were lost, after a letter was picked as well.)
        Search.Focus();
        Apps.SelectedItem = null;
        JumpKeys.ItemsSource = AppList.JumpKeys(_rows);
        Apps.Visibility = Visibility.Hidden;
        JumpGrid.Visibility = Visibility.Visible;
    }

    void HideJumpGrid()
    {
        if (JumpGrid.Visibility != Visibility.Visible) return;
        JumpGrid.Visibility = Visibility.Collapsed;
        Apps.Visibility = Visibility.Visible;
    }

    void OnJumpKey(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.Tag is not string key) return;
        HideJumpGrid();
        var header = _rows.FirstOrDefault(r => r.IsHeader && r.Key == key);
        if (header == null) return;
        int index = _rows.IndexOf(header);
        // The list scrolls by whole rows: put the header at the very top, as Windows 10 does.
        Dispatcher.BeginInvoke(() =>
        {
            Apps.UpdateLayout();
            FindScroller(Apps)?.ScrollToVerticalOffset(index);
        }, DispatcherPriority.Loaded);
    }

    void OnJumpBackground(object s, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == JumpGrid) HideJumpGrid();   // a click between the keys closes the grid
    }

    static ScrollViewer? FindScroller(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroller(VisualTreeHelper.GetChild(d, i)) is { } found) return found;
        return null;
    }

    // ---------- show / hide ----------

    /// <summary>RestoreWin10's bar is docked at the top of the screen (preview mode): the menu opens from there.</summary>
    internal static bool BarAtTop;

    const double DefaultShare = 0.62;   // of the work area's height, roughly where Windows 10 starts out
    const double MinMenuHeight = 400;

    Screens.Info? _screen;   // where the menu is (or was last) open
    bool _top;

    /// <summary>The screen Start is open on (null while it is closed). That screen's taskbar shows its normal look meanwhile.</summary>
    public string? OpenOn => IsVisible ? _screen?.Device : null;
    /// <summary>Start opened, closed, or moved to another screen.</summary>
    public event Action? OpenChanged;

    /// <summary>Win key, tray icon, second launch: closes the menu, or opens it on the screen the mouse is on.</summary>
    public void Toggle()
    {
        if (IsVisible) { Hide(); return; }
        Toggle(Screens.FromCursor(), BarAtTop);
    }

    /// <summary>
    /// Opens the menu on <paramref name="screen"/>, against its taskbar edge. Open on that screen already: closes it.
    /// Open on another screen: moves there (Start was clicked on a different monitor's taskbar).
    /// </summary>
    internal void Toggle(Screens.Info screen, bool top)
    {
        if (IsVisible)
        {
            if (_screen?.Device == screen.Device) { Hide(); return; }
            Place(screen, top);
            TakeKeyboard();   // the click gave it to the other taskbar's Start button: typing and Esc did nothing until a click into Start
            Settle();
            OpenChanged?.Invoke();
            return;
        }
        // A taskbar click deactivates (hides) us just before the toggle; don't instantly reopen.
        if ((DateTime.Now - _hiddenAt).TotalMilliseconds < 150) return;
        Search.Text = "";
        Place(screen, top);
        Show();
        Place(screen, top);   // again now it is visible, in case arriving on that screen changed our DPI
        TakeKeyboard();
        Search.Focus();
        Apps.ScrollIntoView(Apps.Items.Count > 0 ? Apps.Items[0] : null!);
    }

    /// <summary>
    /// Opened by the Windows key, another program still owns the keyboard and Windows may refuse to hand it over; then take
    /// it the way the taskbar's buttons do, so typing goes into Start's search as in Windows 10.
    /// </summary>
    void TakeKeyboard() { if (!Activate()) Win.Activate(Hwnd); }

    /// <summary>
    /// Start moved to another screen while open: the strip and its panel close, the search box has the keyboard, and with
    /// nothing typed no row is highlighted, as when Start opens. Typed text and its results stay.
    /// </summary>
    void Settle()
    {
        SetRail(false, animate: false);
        Search.Focus();
        if (Search.Text.Trim().Length == 0) Apps.SelectedItem = null;
    }

    nint Hwnd => new System.Windows.Interop.WindowInteropHelper(this).Handle;

    /// <summary>
    /// Sizes and positions the menu in physical pixels from the monitor's own work area: its height a share of that
    /// work area (so it fits any resolution or scaling), its corner on the work area's bottom-left (top-left when the
    /// bar is at the top), which is right above (below) the taskbar of that screen.
    /// </summary>
    void Place(Screens.Info screen, bool top)
    {
        _screen = screen; _top = top;
        var wa = Taskbar.UsableArea(screen);
        // Onto the right screen first, so a different DPI there is in effect before the size is worked out.
        Win.SetWindowPos(Hwnd, 0, wa.Left, wa.Top, 0, 0, Win.SWP_NOSIZE | Win.SWP_NOZORDER | Win.SWP_NOACTIVATE);
        double workH = (wa.Bottom - wa.Top) / screen.Scale;
        double share = _state.StartHeight > 0 ? _state.StartHeight : DefaultShare;
        Height = Math.Round(Math.Clamp(workH * share, Math.Min(MinMenuHeight, workH), workH));
        UpdateLayout();
        Anchor();
    }

    /// <summary>Keeps the menu's taskbar-side edge on the work area's edge (after a resize, the other edge moves).</summary>
    void Anchor()
    {
        if (_screen == null) return;
        var wa = Taskbar.UsableArea(_screen);
        Win.GetWindowRect(Hwnd, out var rc);
        int y = _top ? wa.Top : wa.Bottom - (rc.Bottom - rc.Top);
        Win.SetWindowPos(Hwnd, 0, wa.Left, y, 0, 0, Win.SWP_NOSIZE | Win.SWP_NOZORDER | Win.SWP_NOACTIVATE);
        ResizeGrip.VerticalAlignment = _top ? VerticalAlignment.Bottom : VerticalAlignment.Top;
    }

    // ----- resizing by the free edge, as in Windows 10 (the height is remembered as a share of the screen) -----

    bool _resizing;
    int _resizeFromY;
    double _resizeFromH;

    void OnGripDown(object s, MouseButtonEventArgs e)
    {
        if (_screen == null) return;
        Win.GetCursorPos(out var p);
        _resizing = true; _resizeFromY = p.Y; _resizeFromH = ActualHeight;
        ResizeGrip.CaptureMouse();
        e.Handled = true;
    }

    void OnGripMove(object s, MouseEventArgs e)
    {
        if (!_resizing || _screen == null) return;
        Win.GetCursorPos(out var p);
        double dy = (p.Y - _resizeFromY) / _screen.Scale;
        double workH = (Taskbar.UsableArea(_screen).Bottom - Taskbar.UsableArea(_screen).Top) / _screen.Scale;
        double h = _top ? _resizeFromH + dy : _resizeFromH - dy;
        Height = Math.Round(Math.Clamp(h, Math.Min(MinMenuHeight, workH), workH));
        UpdateLayout();
        Anchor();
        e.Handled = true;
    }

    void OnGripUp(object s, MouseButtonEventArgs e)
    {
        if (!_resizing) return;
        ResizeGrip.ReleaseMouseCapture();   // EndResize runs from LostMouseCapture
        e.Handled = true;
    }

    void OnGripLost(object s, MouseEventArgs e)
    {
        if (!_resizing || _screen == null) return;
        _resizing = false;
        double workH = (Taskbar.UsableArea(_screen).Bottom - Taskbar.UsableArea(_screen).Top) / _screen.Scale;
        _state.StartHeight = Math.Round(ActualHeight / workH, 3);
        _state.Save();
    }

    /// <summary>Put the caret back in the search field with its text selected, so typing replaces the old query.</summary>
    public void FocusSearch() { Activate(); Search.Focus(); Search.SelectAll(); }

    public void Dismiss() => Hide();

    /// <summary>
    /// Apps and Control Panel entries matching <paramref name="q"/>, best matches first (used by the taskbar search pane).
    /// See <see cref="Arrange"/>.
    /// </summary>
    public IReadOnlyList<AppEntry> Find(string q, int max) => Arrange(FindApps(q), q, max);

    /// <summary>
    /// At most <paramref name="max"/> results: the apps first, then Control Panel entries, as Windows 10 showed both. Up to
    /// three places are kept for Control Panel entries whose name, or a word in it, starts with the query, so a long list
    /// of apps cannot push them out; an entry that merely contains the query never takes an app's place.
    /// </summary>
    internal static List<AppEntry> Arrange(IReadOnlyList<AppEntry> hits, string q, int max)
    {
        var apps = hits.Where(a => !a.IsControlPanel).ToList();
        var panel = hits.Where(a => a.IsControlPanel).ToList();
        int kept = Math.Min(3, panel.Count(c => c.Rank(q) <= AppEntry.WordStart));
        return apps.Take(max - kept).Concat(panel).Take(max).ToList();
    }

    /// <summary>Raised when new Control Panel entries have been read, so an open search can show them.</summary>
    public event Action? SearchSourcesChanged;

    List<AppEntry> _controlPanel = new();
    long _controlPanelDue;          // Environment.TickCount64 from which the list may be read (again); 0 = at the first search
    bool _readingControlPanel;
    int _controlPanelFailures;      // reads that failed in a row (counted up to three)
    int _controlPanelNotes;         // problems noted in crash.log this run (at most three)

    /// <summary>
    /// Reads Windows' Control Panel items and tasks (ControlPanelIndex, in a helper process) the first time anything is
    /// searched, and again at a search once the list is over an hour old, so newly installed entries turn up. A failed read
    /// keeps the previous list and is tried again 5 minutes later, then 15, then hourly (<see cref="AfterControlPanelRead"/>).
    /// Nothing is read before the first search.
    /// (Times come from the system's tick count: a clock change or daylight saving does not move them.)
    /// </summary>
    void EnsureControlPanel()
    {
        if (_readingControlPanel || Environment.TickCount64 < _controlPanelDue) return;
        _readingControlPanel = true;
        new System.Threading.Thread(() =>
        {
            ControlPanelIndex.Result read;
            try { read = ControlPanelIndex.Load(); }   // waits for the helper: never on the UI thread
            catch (Exception ex) { read = ControlPanelIndex.Result.Fail(ex.GetType().Name + ": " + ex.Message); }
            Dispatcher.BeginInvoke(() => TakeControlPanel(read));
        }) { IsBackground = true, Name = "Control Panel index" }.Start();
    }

    void TakeControlPanel(ControlPanelIndex.Result read)
    {
        _readingControlPanel = false;
        bool failed = read.Failure != null;
        (_controlPanelFailures, var wait) = AfterControlPanelRead(_controlPanelFailures, failed);
        _controlPanelDue = Environment.TickCount64 + wait;
        if (ControlPanelNote(read) is { } note && _controlPanelNotes++ < 3) CrashLog.Note(note);
        if (failed || SameEntries(_controlPanel, read.Entries)) return;   // nothing new: open results stay exactly as they are
        _controlPanel = read.Entries;
        if (IsVisible && Search.Text.Trim() is { Length: > 0 } q) ShowList(q, keepSelected: (Apps.SelectedItem as Row)?.App?.Path);
        SearchSourcesChanged?.Invoke();
    }

    /// <summary>
    /// After a read: how many have now failed in a row, and how long until the next may start. A read that worked is repeated
    /// an hour later; a failed one after 5 minutes, then 15, then hourly, so a helper that always hangs costs at most 20
    /// seconds an hour.
    /// </summary>
    internal static (int Failures, long WaitMs) AfterControlPanelRead(int failuresBefore, bool failed)
    {
        int failures = failed ? Math.Min(failuresBefore + 1, 3) : 0;
        return (failures, failures switch { 1 => 5 * 60_000, 2 => 15 * 60_000, _ => 60 * 60_000 });
    }

    /// <summary>
    /// What crash.log says about a read that failed or met a folder problem, or null for one that did neither. A failed read
    /// carries the folders' problems (with Windows' error codes), the counts and the first entries left out as well.
    /// </summary>
    internal static string? ControlPanelNote(ControlPanelIndex.Result read)
    {
        if (read.Failure == null && read.Problems.Count == 0) return null;
        var parts = new List<string>();
        if (read.Failure != null) parts.Add(read.Failure);
        parts.AddRange(read.Problems.Take(5));
        if (read.Failure == null || read.Listed > 0 || read.Dropped.Count > 0) parts.Add(read.Counts);
        if (read.Dropped.Count > 0)
            parts.Add("left out: " + string.Join(", ", read.Dropped.Take(3)) + (read.Dropped.Count > 3 ? $" and {read.Dropped.Count - 3} more" : ""));
        return $"search: Control Panel entries were {(read.Failure != null ? "not read" : "read in part")} ({string.Join("; ", parts)})";
    }

    internal static bool SameEntries(List<AppEntry> a, List<AppEntry> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Path == p.Second.Path && p.First.Name == p.Second.Name && p.First.IconSource == p.Second.IconSource);

    /// <summary>
    /// Apps whose name or executable name matches <paramref name="q"/>, best matches first; then, if the text is
    /// something the Run box could start and no listed app already is that program, that program too; then the
    /// Control Panel items and tasks whose name matches ("environment" finds "Edit the system environment variables").
    /// </summary>
    List<AppEntry> FindApps(string q)
    {
        EnsureControlPanel();
        var hits = Ranked(_all, q);
        if (AppEntry.FromCommand(q) is { } cmd &&
            !hits.Any(h => h.Name.Equals(cmd.Name, StringComparison.OrdinalIgnoreCase) ||
                           (h.Target != null && h.Target.Equals(cmd.Path, StringComparison.OrdinalIgnoreCase))))
            hits.Add(cmd);
        hits.AddRange(Ranked(_controlPanel, q));
        return hits;
    }

    /// <summary>The entries that match <paramref name="q"/>, best match first, then by name (AppEntry.Rank, worked out once each).</summary>
    static List<AppEntry> Ranked(IEnumerable<AppEntry> entries, string q) =>
        entries.Select(a => (App: a, Rank: a.Rank(q))).Where(x => x.Rank < AppEntry.NoMatch)
               .OrderBy(x => x.Rank).ThenBy(x => x.App.Name, StringComparer.CurrentCultureIgnoreCase)
               .Select(x => x.App).ToList();

    /// <summary>Launches an app exactly as a click in the menu would (usage count, menu closes).</summary>
    public void Launch(AppEntry a) => LaunchApp(a);

    new void Hide()
    {
        if (_resizing) ResizeGrip.ReleaseMouseCapture();
        if (_movingGroup != null) EndGroupMove();
        if (_drag || _pressed != null) CancelDrag();
        _railHover?.Stop();
        _railPress = false;
        // A press or click under way ends with Start: its release cannot act next time.
        _pressRow = null; _rightPressRow = null; _listApp = null;
        _dismissing = 0; _dismissal = null; s_menuClickAway = null; _menuClosedAt = null;
        SetRail(false, animate: false);   // the strip starts closed next time
        foreach (var g in _groups) CloseFolder(g);   // and folders closed
        FinishLandings();
        // A group or folder name being typed is kept. Closing Start raises no LostFocus, and a press on the strip no longer
        // moves the focus (OnRailPreviewFocus), so the name's save (OnGroupNameLostFocus) waited for the next opening: an
        // app list rebuilt meanwhile (ApplyApps, below or while Start is closed) put the old name back, as did an ended
        // process. This moves no focus.
        if (FocusManager.GetFocusedElement(this) is TextBox t && t != Search) SaveTiles();
        _hiddenAt = DateTime.Now;
        base.Hide();
        HideJumpGrid();
        if (Search.Text.Length > 0) Search.Text = "";   // (rebuilds the list)
        if (_pendingApps != null)                       // programs installed or removed while the menu was open
        {
            var apps = _pendingApps;
            _pendingApps = null;
            _openFolders.Clear();
            ApplyApps(apps);
        }
        else if (_openFolders.Count > 0) { _openFolders.Clear(); ShowList(""); }   // folders start closed next time
        // And nothing stays chosen: Down then goes to the first app and Enter does nothing, as in Windows 10. (When nothing
        // above had rebuilt the list, the row last highlighted or clicked stayed chosen: Down jumped back to it, and Enter
        // would start it.)
        Apps.SelectedItem = null;
        MemoryTrim.Schedule();
    }

    void OnDeactivated(object? s, EventArgs e) { if (IsVisible && !_popupOpen) Hide(); }

#if DEV_BUILD
    /// <summary>Memory probe only: opens the menu off-screen without taking focus, lets it render, closes it.</summary>
    internal async Task ProbeShowAsync()
    {
        Place(Screens.Primary, top: false);
        Win.SetWindowPos(Hwnd, 0, -32000, -32000, 0, 0, 0x1 | 0x4 | 0x10);   // NOSIZE | NOZORDER | NOACTIVATE
        ShowActivated = false;
        Show();
        await Task.Delay(1200);
        Hide();
        await Task.Delay(300);
    }

    /// <summary>
    /// Probes only: types <paramref name="text"/> into the off-screen menu and times it until the results are laid
    /// out and drawn (the rows on view read their icons then), and counts the rows WPF actually made.
    /// </summary>
    internal async Task<string> ProbeTimedSearchAsync(string text)
    {
        Place(Screens.Primary, top: false);
        Win.SetWindowPos(Hwnd, 0, -32000, -32000, 0, 0, 0x1 | 0x4 | 0x10);
        ShowActivated = false;
        Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Search.Text = text;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        long ms = sw.ElapsedMilliseconds;
        int made = Enumerable.Range(0, _rows.Count).Count(i => Apps.ItemContainerGenerator.ContainerFromIndex(i) != null);
        var result = $"{ms} ms, {_rows.Count} results ({_rows.Count(r => r.App?.IsControlPanel == true)} Control Panel), {made} rows made";
        Hide();
        await Task.Delay(300);
        return result;
    }

    /// <summary>
    /// Probes only: puts <paramref name="text"/> in the off-screen menu's search box (empty: the full list) with the
    /// box focused, as when the user types, and sends each key as Windows does (PreviewKeyDown, then KeyDown unless that
    /// was handled) to whatever has the focus. Returns the list's rows, and the highlighted row after each key followed by
    /// the part of the menu that has the focus; and, for a look at the scrolling, where the list stood after each key.
    /// </summary>
    internal async Task<(IReadOnlyList<Row> Rows, int Visible, string Steps, string View)> ProbeKeysAsync(string text, params Key[] keys)
    {
        Place(Screens.Primary, top: false);
        Win.SetWindowPos(Hwnd, 0, -32000, -32000, 0, 0, 0x1 | 0x4 | 0x10);
        ShowActivated = false;
        Show();
        Search.Text = text;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        // The keyboard focus as Toggle gives it (local to this thread: the window is never brought to the front), so that
        // WPF's own reactions to it run as in use (a row that takes it is scrolled into view); else the logical focus.
        if (!Search.Focus()) FocusManager.SetFocusedElement(this, Search);
        if (Apps.Items.Count > 0) Apps.ScrollIntoView(Apps.Items[0]);   // at the top, as Start opens
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var rows = _rows.ToList();
        int visible = (int)(FindScroller(Apps)?.ViewportHeight ?? 0);   // rows on one screen (the list scrolls by rows)
        var steps = new List<string> { ProbeHighlighted() };
        var view = new List<string> { "at first: " + ProbeView() };
        foreach (var k in keys)
        {
            ProbeSendKey(k);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            steps.Add($"{k}: {ProbeHighlighted()}");
            view.Add($"{k}: {ProbeView()}");
        }
        var focused = FocusManager.GetFocusedElement(this) as DependencyObject;
        var where = focused == Search ? "the search box has the focus"
                  : focused != null && (focused == Apps || ItemsControl.ContainerFromElement(Apps, focused) != null) ? "the list has the focus"
                  : "the focus is elsewhere";
        (IReadOnlyList<Row> Rows, int Visible, string Steps, string View) result =
            (rows, visible, $"{string.Join(", ", steps)}; {where}", string.Join("; ", view));
        Hide();
        await Task.Delay(300);
        return result;
    }

    /// <summary>Probes only: sends <paramref name="k"/> as Windows does (PreviewKeyDown, then KeyDown unless that was handled) to what has the focus.</summary>
    void ProbeSendKey(Key k) => ProbeSendKeyTo(FocusManager.GetFocusedElement(this) as UIElement ?? Search, k);

    /// <summary>Probes only: sends <paramref name="k"/> as Windows does (PreviewKeyDown, then KeyDown unless that was handled) to <paramref name="target"/>.</summary>
    void ProbeSendKeyTo(UIElement target, Key k)
    {
        var source = PresentationSource.FromVisual(target);
        var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, k) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(preview);
        if (!preview.Handled) target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, k) { RoutedEvent = Keyboard.KeyDownEvent });
    }

    /// <summary>
    /// Probes only: while set, <see cref="LaunchApp"/> (rows, search results, tiles) notes its app in <see cref="ProbeStarted"/>
    /// instead of starting it, and an entry of the Power or account panel notes its name in <see cref="ProbeChosen"/> instead
    /// of carrying it out, and a context menu is counted in <see cref="ProbeMenus"/> instead of opening. Other launches (the
    /// strip's folders and Settings) are not guarded: the probes send no key to them. The tiles are not saved meanwhile either
    /// (<see cref="SaveTiles"/>), so the development copy's state.json stays as it was.
    /// </summary>
    internal bool ProbeNoLaunch;
    /// <summary>Probes only: how often <see cref="SaveTiles"/> was asked to save (counted even while <see cref="ProbeNoLaunch"/> keeps it from writing).</summary>
    internal int ProbeTileSaves;
    /// <summary>Probes only: what Start would have started last while <see cref="ProbeNoLaunch"/> was set.</summary>
    internal AppEntry? ProbeStarted;
    /// <summary>Probes only: the panel entry that would have been carried out last while <see cref="ProbeNoLaunch"/> was set.</summary>
    internal string? ProbeChosen;
    /// <summary>Probes only: how many context menus would have opened while <see cref="ProbeNoLaunch"/> was set (none is opened: <see cref="OpenPopup"/>).</summary>
    internal int ProbeMenus;
    /// <summary>Probes only: the context menu built last while <see cref="ProbeNoLaunch"/> was set (built, never opened).</summary>
    internal ContextMenu? ProbeMenu;
    /// <summary>Probes only: the close that OpenPopup builds for the outside-click guard, for <see cref="ProbeMenu"/>.</summary>
    internal Action? ProbeMenuClose;
    /// <summary>Probes only: stands in for <see cref="ProbeMenu"/> being open (<see cref="MenuOpen"/>).</summary>
    internal bool ProbeMenuOpen;

    /// <summary>Probes only: opens the off-screen menu with <paramref name="text"/> in its search box (empty: the full list), the box focused.</summary>
    async Task ProbeOpenAsync(string text)
    {
        Place(Screens.Primary, top: false);
        Win.SetWindowPos(Hwnd, 0, -32000, -32000, 0, 0, 0x1 | 0x4 | 0x10);
        ShowActivated = false;
        Show();
        Search.Text = text;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!Search.Focus()) FocusManager.SetFocusedElement(this, Search);
        if (Apps.Items.Count > 0) Apps.ScrollIntoView(Apps.Items[0]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Probes only: moves the focus as Shift+Tab (<paramref name="d"/> Previous) or an arrow key would, with WPF's own MoveFocus.</summary>
    async Task ProbeMoveAsync(FocusNavigationDirection d)
    {
        (Keyboard.FocusedElement as UIElement ?? FocusManager.GetFocusedElement(this) as UIElement)?.MoveFocus(new TraversalRequest(d));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Probes only: what has the focus, in words (rows by number; no names of the PC's own apps or accounts).</summary>
    string ProbeWhere(IList<Row> rows)
    {
        var at = FocusManager.GetFocusedElement(this);
        return at == Search ? "the search box" : at == Apps ? "the list" : at == _powerButton ? "Power" : at == _userButton ? "the account button"
             : at is ListBoxItem { DataContext: Row r } ? $"row {rows.IndexOf(r) + 1}"
             : at is Button h && RailTop.Children.Contains(h) ? "the hamburger"
             : at is Button b && RailBottom.Children.Contains(b) ? "another strip button"
             : at is Button p && RailPanelItems.Children.Contains(p) ? "a panel entry"
             : at is Visual v && TilesArea.IsAncestorOf(v) ? "the tile area"
             : at?.GetType().Name ?? "nothing";
    }

    /// <summary>
    /// Probes only: Enter in the off-screen menu, after <paramref name="text"/> is put in its search box (empty: the full list),
    /// Down is pressed <paramref name="downs"/> times and the focus is moved back <paramref name="backs"/> times as Shift+Tab
    /// moves it; then, if <paramref name="focus"/> says so, the focus is put on "the list" itself, "the hamburger" or "the
    /// account button" directly, or, the focus left where it is, the strip is opened: "the strip held open" as a click on the
    /// hamburger opens it, "the strip opened by the pointer" as resting the pointer on it does. Returns the list's rows, and
    /// where the focus then was followed by what Enter did: what it would have started (nothing is started), which panel of
    /// the strip is open, and the highlighted row. Enter is sent only to the search box, the list, Power, the hamburger or the
    /// account button, never with a panel of the strip open and never without <see cref="ProbeNoLaunch"/>; otherwise it is
    /// not sent, and the result says so.
    /// </summary>
    internal async Task<(IReadOnlyList<Row> Rows, string Result)> ProbeEnterAsync(string text, int downs, int backs, string? focus = null)
    {
        if (!ProbeNoLaunch) return (_rows.ToList(), "Enter not sent: ProbeNoLaunch is off");
        await ProbeOpenAsync(text);
        for (int i = 0; i < downs; i++) { ProbeSendKey(Key.Down); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
        for (int i = 0; i < backs; i++) await ProbeMoveAsync(FocusNavigationDirection.Previous);
        var hamburger = RailTop.Children.OfType<Button>().FirstOrDefault();
        if (focus == "the list") Apps.Focus();
        else if (focus == "the hamburger") hamburger?.Focus();
        else if (focus == "the account button") _userButton?.Focus();
        else if (focus == "the strip held open") ToggleRail();
        else if (focus == "the strip opened by the pointer") SetRail(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var rows = _rows.ToList();
        var at = FocusManager.GetFocusedElement(this);
        var where = ProbeWhere(rows);
        string result;
        if (_panel != RailPanelKind.None ||
            !(at == Search || at == Apps || at == _powerButton || at == _userButton || (hamburger != null && at == hamburger) ||
              at is ListBoxItem li && ItemsControl.ItemsControlFromItemContainer(li) == Apps))
            result = $"the focus on {where}; Enter not sent";
        else
        {
            ProbeStarted = null;
            ProbeSendKey(Key.Enter);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            int started = ProbeStarted is { } a ? rows.FindIndex(x => x.App == a) : -1;
            result = $"the focus on {where}; Enter: " +
                     (ProbeStarted == null ? "nothing started" : started >= 0 ? $"would start row {started + 1}" : "would start an entry not in the list") +
                     (_panel switch { RailPanelKind.Power => ", the Power panel open", RailPanelKind.Account => ", the account panel open",
                                      _ => _railExpanded ? ", the strip open" : ", no panel open" }) +
                     (Apps.SelectedIndex < 0 ? ", no row highlighted" : $", row {Apps.SelectedIndex + 1} highlighted");
        }
        Hide();
        await Task.Delay(300);
        return (rows, result);
    }

    // ----- Start's strip from the keyboard and the mouse: a press, the focus frame, an open panel's keys -----

    /// <summary>
    /// Probes only: one check of Start's strip, by name (see SearchProbe.KeyChecks), in the off-screen menu opened with the
    /// full list and the search box focused. Returns the list's rows, a count the check's expectation needs (the account
    /// panel's entries for "an account panel taller than its room", else 0), and what happened step by step, ending with
    /// whether anything would have been started or carried out. Runs only with <see cref="ProbeNoLaunch"/> set. The probe
    /// raises nothing that could start or carry out anything:
    /// - Enter or Space on an entry or another strip button: the window's PreviewKeyDown only, never delivered to the element.
    /// - Enter in full: only on the hamburger, Power or the account button, with the keyboard focus checked to be on it, and
    ///   with a panel open only on that panel's own button; or in the search box with no panel open.
    /// - No click is raised. A press runs through WPF's button only on the hamburger or Power with nothing open and the real
    ///   left button up (the button then captures and clicks nothing); elsewhere only the strip's own press handlers run.
    /// Entries are named by place, never by text.
    /// </summary>
    internal async Task<(IReadOnlyList<Row> Rows, int Count, string Result)> ProbeStripAsync(string check)
    {
        if (!ProbeNoLaunch) return (_rows.ToList(), 0, "not run: ProbeNoLaunch is off");
        ProbeStarted = null;
        ProbeChosen = null;
        var rows = new List<Row>();
        int count = 0;
        string result;
        try
        {
            if (!await ProbeOpenFocusedAsync()) result = "not a result: the menu has no keyboard focus";
            else
            {
                rows = _rows.ToList();
                (result, count) = await ProbeStripCheckAsync(check, rows);
                if (!result.StartsWith("not ", StringComparison.Ordinal)) result += "; " + ProbeOutcome();
            }
        }
        finally { ProbeHover = null; ProbeSpaceDown = false; }
        Hide();
        await Task.Delay(300);
        return (rows, count, result);
    }

    async Task<(string Result, int Count)> ProbeStripCheckAsync(string check, List<Row> rows)
    {
        const string noFocus = "not a result: the menu has no keyboard focus", noList = "not a result: Down did not reach the list",
                     noStrip = "not a result: the strip did not open";
        var steps = new List<string>();
        var hamburger = RailTop.Children.OfType<Button>().First();
        switch (check)
        {
            case "a press":   // point 6, through WPF's own routing of a press
                if (!await ProbeDownAsync()) return (noList, 0);
                foreach (var (b, name) in new[] { (hamburger, "the hamburger"), (_powerButton!, "Power") })
                {
                    if (ProbePressFull(b) is { } why)
                    {
                        if (why.StartsWith("not a result", StringComparison.Ordinal)) return (why, 0);
                        steps.Add($"a press on {name}: {why}");
                        break;
                    }
                    await ProbeIdle();
                    steps.Add($"a press on {name}: the focus on {ProbeAt(rows)}, {ProbeFrames(rows)}, {ProbeState()}");
                }
                await ProbeNavigateAsync(Key.Tab, back: true);
                steps.Add($"Shift+Tab: {ProbeAt(rows)}");
                break;

            case "a press slid off":   // point 6, with a panel open
                if (!await ProbeDownAsync()) return (noList, 0);
                ShowPowerPanel();   // as a click on Power opens it
                if (!await ProbeWaitStripAsync()) return (noStrip, 0);
                steps.Add($"{ProbeState()}, the focus on {ProbeAt(rows)}");
                ProbePressDirect(LastEntry());
                await ProbeIdle();
                steps.Add($"a press slid off the last entry: the focus on {ProbeAt(rows)}, {ProbeFrames(rows)}, {ProbeState()}");
                if (!await ProbeOpenFocusedAsync()) return (noFocus, 0);
                ProbePressDirect(_userButton!);
                await ProbeIdle();
                steps.Add($"opened again, a press slid off the account button: the focus on {ProbeAt(rows)}, {ProbeFrames(rows)}, {ProbeState()}");
                break;

            case "Power from the keyboard":   // points 7 and 10
                if (!await ProbeDownAsync()) return (noList, 0);
                await ProbeNavigateAsync(Key.Tab, back: true);
                steps.Add($"Shift+Tab: {ProbeAt(rows)}{ProbeDotted()}");
                if (!await ProbeEnterOnAsync(_powerButton!)) { steps.Add("stopped: Enter not sent"); break; }
                steps.Add($"Enter: {ProbeState()}, the focus on {ProbeAt(rows, false)}");
                await ProbeNavigateAsync(Key.Up);
                steps.Add($"Up at once: {ProbeAt(rows, false)}");
                await ProbeNavigateAsync(Key.Down);
                steps.Add($"Down: {ProbeAt(rows, false)}");
                if (!await ProbeWaitStripAsync()) { steps.Add("stopped: the strip did not open"); break; }
                steps.Add($"once open: {ProbeAt(rows)}");
                await ProbeNavigateAsync(Key.Up);
                steps.Add($"Up: {ProbeAt(rows)}{ProbeDotted()}");
                steps.Add($"Enter there: {await ProbeKeyHereAsync(Key.Enter)}");
                foreach (var (k, back, label) in new[] { (Key.Down, false, "Down"), (Key.Down, false, "Down"), (Key.Up, false, "Up"),
                                                         (Key.Tab, false, "Tab"), (Key.Tab, true, "Shift+Tab"), (Key.Left, false, "Left"),
                                                         (Key.Right, false, "Right"), (Key.Up, false, "Up"), (Key.Tab, false, "Tab") })
                {
                    await ProbeNavigateAsync(k, back);
                    steps.Add($"{label}: {ProbeAt(rows)}");
                }
                steps.Add(await ProbeEscAsync(rows));
                if (!await ProbeEnterOnAsync(_powerButton!)) { steps.Add("stopped: Enter not sent"); break; }
                steps.Add($"Enter: {ProbeState()}");
                if (!await ProbeEnterOnAsync(_powerButton!)) { steps.Add("stopped: Enter not sent"); break; }
                steps.Add($"Enter: {ProbeState()}");
                steps.Add(Apps.SelectedIndex < 0 ? "no row highlighted" : $"row {Apps.SelectedIndex + 1} highlighted");
                break;

            case "the account panel":
                if (!await ProbeDownAsync()) return (noList, 0);
                _userButton!.Focus();
                await ProbeIdle();
                steps.Add($"the account button focused: {ProbeAt(rows)}");
                if (!await ProbeEnterOnAsync(_userButton)) { steps.Add("stopped: Enter not sent"); break; }
                steps.Add($"Enter: {ProbeState()}, the focus on {ProbeAt(rows, false)}");
                if (!await ProbeWaitStripAsync()) { steps.Add("stopped: the strip did not open"); break; }
                if (!Entries().All(ProbeWhollyShown)) return ("not a result: an entry of the account panel is cut off at this height", 0);
                foreach (var (k, label) in new[] { (Key.Up, "Up"), (Key.Down, "Down"), (Key.Down, "Down"), (Key.Tab, "Tab"), (Key.Right, "Right") })
                {
                    await ProbeNavigateAsync(k);
                    steps.Add($"{label}: {ProbeAt(rows)}");
                }
                steps.Add(await ProbeEscAsync(rows));
                break;

            case "from outside a panel":   // point 10: Tab and Shift+Tab from the list never reach an entry
                if (!await ProbeDownAsync()) return (noList, 0);
                ShowPowerPanel();
                if (!await ProbeWaitStripAsync()) return (noStrip, 0);
                steps.Add($"{ProbeState()}: Enter on the row: {await ProbeKeyHereAsync(Key.Enter)}");
                await ProbeNavigateAsync(Key.Tab, back: true);
                steps.Add($"Shift+Tab from the row: {ProbeAt(rows)}");
                await ProbeNavigateAsync(Key.Tab);
                steps.Add($"Tab: {ProbeAt(rows)}");
                if (!await ProbeOpenFocusedAsync()) return (noFocus, 0);
                if (!await ProbeDownAsync()) return (noList, 0);
                ShowAccountPanel();
                if (!await ProbeWaitStripAsync()) { steps.Add("stopped: the strip did not open"); break; }
                await ProbeNavigateAsync(Key.Tab, back: true);
                steps.Add($"{ProbeState()}: Shift+Tab from the row: {ProbeAt(rows)}");
                break;

            case "typing closes the strip":
                ToggleRail();         // as a click on the hamburger opens it
                Search.Text = "e";    // as typing puts it there
                await ProbeIdle();
                steps.Add($"the strip held open, typing: {ProbeState()}, the focus on {ProbeAt(rows)}");
                steps.Add($"Enter: {await ProbeEnterInSearchAsync()}");
                ProbeStarted = null;   // this one was asked for, with the results in view; the check's own record is of starts nobody asked for
                if (!await ProbeOpenFocusedAsync()) return (noFocus, 0);
                SetRail(true);        // as resting the pointer on it opens it
                Search.Text = "e";
                await ProbeIdle();
                steps.Add($"the strip opened by the pointer, typing: {ProbeState()}");
                if (!await ProbeOpenFocusedAsync()) return (noFocus, 0);
                ShowPowerPanel();     // as a click on Power opens it: the focus stays in the search box
                Search.Text = "e";
                await ProbeIdle();
                steps.Add($"the Power panel open, typing: {ProbeState()}, the focus on {ProbeAt(rows)}");
                steps.Add($"Enter: {await ProbeEnterInSearchAsync()}");
                Search.Text = "ex";
                await ProbeIdle();
                steps.Add($"a second letter: {ProbeState()}");
                // From the second change on, Start is a search with its results in view, and Enter acts on them (the
                // design's accepted boundary).
                steps.Add($"Enter: {await ProbeEnterInSearchAsync()}");
                ProbeStarted = null;   // asked for, with the results in view
                break;

            case "letters typed on the strip":
                if (!await ProbeDownAsync()) return (noList, 0);
                await ProbeNavigateAsync(Key.Tab, back: true);
                if (!await ProbeEnterOnAsync(_powerButton!)) { steps.Add("stopped: Enter not sent"); break; }
                await ProbeNavigateAsync(Key.Up);
                steps.Add($"{ProbeAt(rows, false)}, typing \"n\": {await ProbeTypedAsync("n", rows)}");
                steps.Add($"Enter: {await ProbeEnterInSearchAsync()}");
                if (Keyboard.FocusedElement == Search)   // the next letter, typed in the box (a change of its text, as typing makes)
                {
                    Search.SelectedText = "o";
                    Search.Select(Search.SelectionStart + Search.SelectionLength, 0);
                    await ProbeIdle();
                }
                steps.Add($"typing \"o\": {ProbeState()}, the focus on {ProbeAt(rows)}, which reads \"{Search.Text}\"");
                if (!await ProbeOpenFocusedAsync()) return (noFocus, 0);
                if (!await ProbeDownAsync()) return (noList, 0);
                await ProbeNavigateAsync(Key.Tab, back: true);
                steps.Add($"{ProbeAt(rows, false)}, typing \"n\": {await ProbeTypedAsync("n", rows)}");
                break;

            case "held keys":
                if (!await ProbeDownAsync()) return (noList, 0);
                await ProbeNavigateAsync(Key.Tab, back: true);
                steps.Add($"{ProbeAt(rows, false)}: Enter held: {await ProbeKeyHereAsync(Key.Enter, held: true)}");
                steps.Add($"Space held: {await ProbeKeyHereAsync(Key.Space, held: true)}");
                if (!await ProbeEnterOnAsync(_powerButton!)) { steps.Add("stopped: Enter not sent"); break; }
                steps.Add($"Enter: {ProbeState()}");
                ProbeSpaceDown = true;
                await ProbeNavigateAsync(Key.Up);
                ProbeSpaceDown = false;
                steps.Add($"Up with Space held down: {ProbeAt(rows, false)}");
                // As if Space had pressed the last entry and is still down: each key Start takes there lets the entry go (the
                // focus goes to Power). Space is up again before each Up back to the entry, which it would otherwise block.
                foreach (var k in new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Tab, Key.Enter })
                {
                    await ProbeNavigateAsync(Key.Up);
                    steps.Add($"Up: {ProbeAt(rows, false)}");
                    ProbeSpaceDown = true;
                    if (k == Key.Enter) await ProbeKeyHereAsync(Key.Enter);   // the window's PreviewKeyDown only
                    else await ProbeNavigateAsync(k);
                    ProbeSpaceDown = false;
                    steps.Add($"{(k == Key.Enter ? "Enter" : k.ToString())} on it with Space held down: {ProbeAt(rows, false)}");   // (Key.Enter is also Key.Return)
                }
                await ProbeNavigateAsync(Key.Up);
                steps.Add($"Up: {ProbeAt(rows, false)}");
                steps.Add($"Space held: {await ProbeKeyHereAsync(Key.Space, held: true)}");
                steps.Add($"Space: {await ProbeKeyHereAsync(Key.Space)}");
                break;

            case "the pointer on another entry":
                if (!await ProbeDownAsync()) return (noList, 0);
                await ProbeNavigateAsync(Key.Tab, back: true);
                if (!await ProbeEnterOnAsync(_powerButton!)) { steps.Add("stopped: Enter not sent"); break; }
                if (!await ProbeWaitStripAsync()) return (noStrip, 0);
                if (Entries().Count < 2) return ("not a result: the Power panel has fewer than two entries", 0);
                await ProbeNavigateAsync(Key.Up);
                steps.Add($"Up: {ProbeAt(rows)}");
                foreach (var (over, name) in new (Button?, string)[] { (FirstEntry(), "on the first entry"), (_powerButton, "on Power"),
                                                                        (hamburger, "on the hamburger"), (LastEntry(), "on the last entry"), (null, "elsewhere") })
                {
                    ProbeHover = over;
                    steps.Add($"the pointer {name}: Space: {await ProbeKeyHereAsync(Key.Space)}");
                }
                ProbeHover = null;
                break;

            case "an account panel taller than its room":
            {
                ShowAccountPanel();
                int n = Entries().Count, folders = RailBottom.Children.Count - 2;
                SetRail(false, animate: false);
                // A menu just too low for the panel's last entry. The panel (10 + 40 per entry high) ends at the account button's
                // top, 48 per strip button above the strip's bottom, and its list 5 above that: the last entry shows 10 of its 40.
                Height = 48 * (folders + 2) + 40 * n - 20;
                UpdateLayout();
                _userButton!.Focus();
                await ProbeIdle();
                if (!await ProbeEnterOnAsync(_userButton)) { steps.Add("stopped: Enter not sent"); return (string.Join("; ", steps), n); }
                if (!await ProbeWaitStripAsync()) return (noStrip, n);
                var entries = Entries();
                if (entries.Count != n || ProbeWhollyShown(entries[^1]) || !entries.Take(n - 1).All(ProbeWhollyShown))
                    return (FormattableString.Invariant(
                        $"not a result: the panel did not lose exactly its last entry (entries at {string.Join(", ", entries.Select(b => Math.Round(b.TranslatePoint(default, Rail).Y)))}, the account button at {Math.Round(_userButton.TranslatePoint(default, Rail).Y)}; the strip {Rail.ActualHeight:0} high; {n} entries, {folders} folders)"), n);
                steps.Add("the account panel open with its last entry cut off");
                foreach (var (k, label) in new[] { (Key.Up, "Up"), (Key.Down, "Down"), (Key.Down, "Down") })
                {
                    await ProbeNavigateAsync(k);
                    steps.Add($"{label}: {ProbeAt(rows, false)}");
                }
                return (string.Join("; ", steps), n);
            }

            case "a click on Power with the keyboard on another strip button":
                _userButton!.Focus();
                await ProbeIdle();
                steps.Add($"the account button focused: {ProbeAt(rows)}");
                ShowPowerPanel();   // as a click on Power opens it (its press left the focus where it was)
                await ProbeIdle();
                steps.Add($"Power's panel opened: the focus on {ProbeAt(rows, false)}");
                break;

            case "a press during a rename":
                if (ProbeFind<TextBox>(TilesArea) is not { } nameBox) return ("not a result: no group name box", 0);
                nameBox.Focus();
                await ProbeIdle();
                steps.Add($"the focus on {ProbeAt(rows)}");
                int saves = ProbeTileSaves;
                ProbePressDirect(_powerButton!);
                await ProbeIdle();
                steps.Add($"a press on Power: the focus on {ProbeAt(rows)}, {ProbeFrames(rows)}, {ProbeState()}");
                Hide();   // as a strip action, Esc or a click away closes Start: the name being typed is saved then
                await ProbeIdle();
                steps.Add($"closing Start: the tiles saved {(ProbeTileSaves - saves == 1 ? "once" : $"{ProbeTileSaves - saves} times")}");
                break;

            default:
                return ($"not run: no check named \"{check}\"", 0);
        }
        return (string.Join("; ", steps), 0);
    }

    async Task ProbeIdle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    List<Button> Entries() => RailPanelItems.Children.OfType<Button>().ToList();
    Button FirstEntry() => Entries()[0];
    Button LastEntry() => Entries()[^1];

    /// <summary>Probes only: (re)opens the off-screen menu with the full list; false unless the search box then holds the keyboard focus.</summary>
    async Task<bool> ProbeOpenFocusedAsync()
    {
        if (IsVisible) { Hide(); await Task.Delay(300); }
        await ProbeOpenAsync("");
        return Keyboard.FocusedElement == Search;
    }

    /// <summary>Probes only: Down from the search box, into the list at its first app; false unless a row then holds the keyboard focus.</summary>
    async Task<bool> ProbeDownAsync()
    {
        ProbeSendKeyTo(Search, Key.Down);
        await ProbeIdle();
        return Keyboard.FocusedElement is ListBoxItem;
    }

    /// <summary>
    /// Probes only: Enter in full on <paramref name="b"/>, which must be the hamburger, Power or the account button and hold
    /// the keyboard focus; with a panel open, only if it is that panel's own button. False if not sent.
    /// </summary>
    async Task<bool> ProbeEnterOnAsync(Button b)
    {
        if (Keyboard.FocusedElement != b || !(b == _powerButton || b == _userButton || RailTop.Children.Contains(b))) return false;
        if (_panel != RailPanelKind.None && b != PanelButton()) return false;
        ProbeSendKeyTo(b, Key.Enter);
        await ProbeIdle();
        return true;
    }

    /// <summary>
    /// Probes only: Enter in full in the search box, only while it holds the keyboard focus and no panel is open; then what it
    /// would have started (nothing is started), by its row in the list as it is then.
    /// </summary>
    async Task<string> ProbeEnterInSearchAsync()
    {
        if (Keyboard.FocusedElement != Search || _panel != RailPanelKind.None) return "not sent";
        var results = _rows.ToList();
        var before = ProbeStarted;
        ProbeStarted = null;
        ProbeSendKeyTo(Search, Key.Enter);
        await ProbeIdle();
        int k = ProbeStarted is { } a ? results.FindIndex(r => r.App == a) : -1;
        var what = ProbeStarted == null ? "nothing started" : k >= 0 ? $"would start row {k + 1}" : "would start an entry not in the list";
        ProbeStarted ??= before;
        return what;
    }

    /// <summary>Probes only: Esc in full, only while a panel or the strip is open (it closes one of them); then what is open and where the focus is.</summary>
    async Task<string> ProbeEscAsync(IList<Row> rows)
    {
        if (_panel == RailPanelKind.None && !_railExpanded) return "Esc not sent: nothing open";
        ProbeSendKeyTo(Keyboard.FocusedElement as UIElement ?? Search, Key.Escape);
        await ProbeIdle();
        return $"Esc: {ProbeState()}, the focus on {ProbeAt(rows)}";
    }

    /// <summary>Probes only: waits up to a second for the strip to finish opening (it takes 160 ms); false if it does not.</summary>
    async Task<bool> ProbeWaitStripAsync()
    {
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(50);
            UpdateLayout();
            if (Rail.ActualWidth >= RailOpenWidth - 0.5) { await ProbeIdle(); return true; }
        }
        return false;
    }

    /// <summary>
    /// Probes only: an arrow key or Tab (<paramref name="back"/>: Shift+Tab) on what holds the keyboard focus, as Windows sends
    /// it: PreviewKeyDown, then KeyDown unless that was handled. If neither was handled, the focus moves as WPF's own keyboard
    /// navigation moves it then (a raised key does not pass through it), so a key Start does not take behaves as in use.
    /// </summary>
    async Task ProbeNavigateAsync(Key k, bool back = false)
    {
        if (k is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab) || Keyboard.FocusedElement is not UIElement el) return;
        var source = PresentationSource.FromVisual(el);
        var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, k) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        el.RaiseEvent(preview);
        bool handled = preview.Handled;
        if (!handled)
        {
            var down = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, k) { RoutedEvent = Keyboard.KeyDownEvent };
            el.RaiseEvent(down);
            handled = down.Handled;
        }
        if (!handled)
            el.MoveFocus(new TraversalRequest(k switch
            {
                Key.Up => FocusNavigationDirection.Up, Key.Down => FocusNavigationDirection.Down,
                Key.Left => FocusNavigationDirection.Left, Key.Right => FocusNavigationDirection.Right,
                _ => back ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next,
            }));
        await ProbeIdle();
    }

    /// <summary>
    /// Probes only: Enter or Space on what holds the keyboard focus, as Start's window sees it first: its PreviewKeyDown only,
    /// never followed by a KeyDown, so the element itself never sees it and no button is pressed. <paramref name="held"/> marks
    /// it as a repeat, as when the key is held down (through WPF's own internal KeyEventArgs.SetRepeat). Says whether Start
    /// took it and what came of it.
    /// </summary>
    async Task<string> ProbeKeyHereAsync(Key k, bool held = false)
    {
        if (k is not (Key.Enter or Key.Space) || Keyboard.FocusedElement is not UIElement el) return "not raised";
        var preview = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(el), 0, k) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        if (held)
        {
            if (typeof(KeyEventArgs).GetMethod("SetRepeat", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                                               null, new[] { typeof(bool) }, null) is not { } setRepeat)
                return "not raised: WPF's KeyEventArgs.SetRepeat was not found";
            setRepeat.Invoke(preview, new object[] { true });
            if (!preview.IsRepeat) return "not raised: the key could not be marked as held";
        }
        var (started, chosen) = (ProbeStarted, ProbeChosen);
        ProbeStarted = null;
        ProbeChosen = null;
        el.RaiseEvent(preview);
        await ProbeIdle();
        var what = !preview.Handled ? "Start left it to the element (not delivered)"
                 : ProbeStarted != null ? "Start took it and an app would have started"
                 : ProbeChosen != null ? "Start took it and an entry would have been carried out"
                 : "Start took it and did nothing";
        ProbeStarted ??= started;   // the check's record of anything started or carried out stays
        ProbeChosen ??= chosen;
        return what;
    }

    /// <summary>
    /// Probes only: a left press on the hamburger or Power as WPF routes a real one: PreviewMouseDown from the window down to
    /// the button, then MouseDown back up unless the first was handled (WPF raises none then). The real left button is up,
    /// so WPF's button asks for the keyboard focus but captures and clicks nothing. Only with nothing open (the window's press
    /// handler reads the real pointer, elsewhere, and would close an open panel or strip), only on a button that acts on the
    /// release, and only while the real left button is up. Returns null once raised; otherwise why not, as "not a result" only
    /// when the real left button is down, else as a step the check records (and fails on).
    /// </summary>
    string? ProbePressFull(Button b)
    {
        if (Mouse.LeftButton != MouseButtonState.Released) return "not a result: the left mouse button is down";   // the user's mouse, not the menu
        // The rest are the menu's own state: the check then fails, with the steps before kept.
        if (!(b == _powerButton || RailTop.Children.Contains(b))) return "not raised: a press is raised only on the hamburger or Power";
        if (b.ClickMode != ClickMode.Release) return "not raised: the button would act on the press itself";
        if (_panel != RailPanelKind.None || _railExpanded) return "not raised: something is open";
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
        b.RaiseEvent(down);
        if (down.Handled) return "the press was taken before the button";
        b.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent });
        return null;
    }

    /// <summary>
    /// Probes only: what a left press on a strip button or entry, slid off before release, does to the keyboard focus: the
    /// strip's own handlers for the press, raised on the strip directly, around the focus WPF's button asks for first. WPF's
    /// button itself does not run (nothing is captured or clicked), nor the window's press handler, which reads the real
    /// pointer and would close an open panel.
    /// </summary>
    void ProbePressDirect(Button b)
    {
        Rail.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = PreviewMouseLeftButtonDownEvent });
        b.Focus();
        Rail.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent, Handled = true });
    }

    /// <summary>Probes only: the letter <paramref name="ch"/> typed on what holds the keyboard focus (PreviewTextInput, then TextInput unless handled); then what is open, where the focus is and what the search box reads.</summary>
    async Task<string> ProbeTypedAsync(string ch, IList<Row> rows)
    {
        if (ch.Length != 1 || !char.IsLetter(ch[0]) || Keyboard.FocusedElement is not UIElement el) return "not typed";
        var c = new TextComposition(InputManager.Current, el, ch);
        var preview = new TextCompositionEventArgs(Keyboard.PrimaryDevice, c) { RoutedEvent = TextCompositionManager.PreviewTextInputEvent };
        el.RaiseEvent(preview);
        if (!preview.Handled) el.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, c) { RoutedEvent = TextCompositionManager.TextInputEvent });
        await ProbeIdle();
        return $"{ProbeState()}, the focus on {ProbeAt(rows)}, which reads \"{Search.Text}\"";
    }

    /// <summary>Probes only: what holds the keyboard focus, in words; on a strip button or entry, whether its frame shows (<paramref name="widths"/>: and how wide).</summary>
    string ProbeAt(IList<Row> rows, bool widths = true)
    {
        var at = Keyboard.FocusedElement as DependencyObject;
        return ProbeName(at, rows) + (at is Button b && (StripButtons().Contains(b) || IsEntry(b)) ? ProbeFrame(b, widths) : "");
    }

    /// <summary>Probes only: an element of the menu in words (rows by number, entries by place; no names of the PC's own apps or accounts).</summary>
    string ProbeName(DependencyObject? at, IList<Row> rows) =>
        at == null ? "nothing" : at == Search ? "the search box" : at == Apps ? "the list" : at == this ? "the window"
        : at == _powerButton ? "Power" : at == _userButton ? "the account button"
        : at is ListBoxItem { DataContext: Row r } ? $"row {rows.IndexOf(r) + 1}"
        : at is Button h && RailTop.Children.Contains(h) ? "the hamburger"
        : at is Button s && RailBottom.Children.Contains(s) ? $"strip button {RailBottom.Children.IndexOf(s) + 1}"
        : at is Button p && IsEntry(p) ? (Entries().IndexOf(p) is var k && k == 0 ? "the first entry" : k == Entries().Count - 1 ? "the last entry" : $"entry {k + 1} of {Entries().Count}")
        : at is TextBox && at is Visual t && TilesArea.IsAncestorOf(t) ? "a group's name box"
        : at is Visual v && TilesArea.IsAncestorOf(v) ? "the tile area"
        : at is Visual w && !IsAncestorOf(w) ? "something outside the menu"
        : at.GetType().Name;

    /// <summary>
    /// Probes only: whether <paramref name="b"/>'s focus frame shows, in its two colours (two solid, opaque, different
    /// brushes: a missing resource would leave a line undrawn), how wide (<paramref name="widths"/>), and, for an entry,
    /// whether it is cut off.
    /// </summary>
    string ProbeFrame(Button b, bool widths)
    {
        UpdateLayout();
        if (b.Template?.FindName("f", b) is not Border { IsVisible: true } f) return ", no frame";
        if (!(f is { BorderBrush: SolidColorBrush { Color.A: 255 } outer, Child: Border { BorderBrush: SolidColorBrush { Color.A: 255 } inner } } &&
              outer.Color != inner.Color))
            return ", a frame without its two colours";
        return (widths ? FormattableString.Invariant($", a frame {f.ActualWidth:0} px wide") : ", framed") +
               (IsEntry(b) && _panel != RailPanelKind.None && !ProbeWhollyShown(b) ? ", cut off" : "");
    }

    /// <summary>
    /// Probes only: whether all of a panel's <paramref name="entry"/> shows, judged from where it lies (not from the layout clip
    /// the menu itself reads): within the strip, and above the end of the panel's list, 5 pixels over the top of the panel's
    /// own button (the panel's lower line and its list's margin).
    /// </summary>
    bool ProbeWhollyShown(Button entry)
    {
        double top = entry.TranslatePoint(default, Rail).Y, end = PanelButton()!.TranslatePoint(default, Rail).Y - 5;
        return top >= -0.5 && top + entry.ActualHeight <= end + 0.5;
    }

    /// <summary>Probes only: which strip button or entry shows its focus frame, if any.</summary>
    string ProbeFrames(IList<Row> rows)
    {
        UpdateLayout();
        var framed = StripButtons().Concat(Entries()).FirstOrDefault(b => b.Template?.FindName("f", b) is FrameworkElement { IsVisible: true });
        return framed == null ? "no frame" : "a frame on " + ProbeName(framed, rows);
    }

    /// <summary>Probes only: whether the button holding the keyboard focus shows WPF's own dotted focus rectangle.</summary>
    string ProbeDotted() => Keyboard.FocusedElement is not Button b ? "" : b.FocusVisualStyle == null ? ", WPF's dotted rectangle off" : ", WPF's dotted rectangle on";

    /// <summary>Probes only: which panel of the strip is open, or whether the strip is.</summary>
    string ProbeState() => _panel switch
    {
        RailPanelKind.Power => "the Power panel open",
        RailPanelKind.Account => "the account panel open",
        _ => _railExpanded ? "the strip open" : "nothing open",
    };

    /// <summary>Probes only: whether anything would have been started or carried out since the check began.</summary>
    string ProbeOutcome() => (ProbeStarted == null ? "nothing started" : "an app would have started") + ", " +
                             (ProbeChosen == null ? "nothing chosen" : "an entry would have been carried out");

    /// <summary>Probes only: the first element of type <typeparamref name="T"/> under <paramref name="root"/>, depth first.</summary>
    static T? ProbeFind<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) return t;
            if (ProbeFind<T>(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>
    /// Probes only: the highlighted row. The full list also says when it is scrolled to its very top (its first row, a title
    /// perhaps, in view), and when its last row is wholly in view, judged by where the rows are drawn: what the user sees.
    /// </summary>
    string ProbeHighlighted() => (Apps.SelectedIndex < 0 ? "no row" : $"row {Apps.SelectedIndex + 1}") +
                                 (Search.Text.Length == 0 && FindScroller(Apps)?.VerticalOffset == 0 ? ", top" : "") +
                                 (Search.Text.Length == 0 && _rows.Count > 0 && RowsInView().Last == _rows.Count - 1 ? ", bottom" : "");

    /// <summary>Probes only: the list's own figures (in rows), the rows wholly drawn in view, and where the keyboard focus is.</summary>
    string ProbeView()
    {
        var sv = FindScroller(Apps);
        var (first, last) = RowsInView();
        var kf = Keyboard.FocusedElement as DependencyObject;
        var keyboard = kf == null ? "nothing" : kf == Search ? "the search box"
                     : kf is ListBoxItem { DataContext: Row r } ? $"row {_rows.IndexOf(r) + 1}" : kf.GetType().Name;
        return FormattableString.Invariant(
            $"offset {sv?.VerticalOffset}, viewport {sv?.ViewportHeight}, extent {sv?.ExtentHeight}, rows {first + 1}-{last + 1} in view, keyboard focus on {keyboard}");
    }

    /// <summary>Probes only: the first and last rows whose entries are wholly drawn inside the list's view (-1 if none).</summary>
    (int First, int Last) RowsInView()
    {
        if (FindScroller(Apps) is not { } sv) return (-1, -1);
        var port = sv.Template?.FindName("PART_ScrollContentPresenter", sv) as FrameworkElement ?? sv;
        int first = -1, last = -1;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (Apps.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement c || !c.IsVisible || !port.IsAncestorOf(c)) continue;
            var r = c.TransformToAncestor(port).TransformBounds(new Rect(c.RenderSize));
            if (r.Top >= -0.5 && r.Bottom <= port.ActualHeight + 0.5) { if (first < 0) first = i; last = i; }
        }
        return (first, last);
    }

    // ----- Start's list and the mouse: a row acts only on a release after a press on it; a press that closes something does nothing else -----

    /// <summary>
    /// Probes only: one check of the list and the mouse, by name (see SearchProbe.KeyChecks), in the off-screen menu opened with
    /// the full list and the search box focused. Returns the list's rows, a row number the check's expectation needs (the row in
    /// part view for "a press on a row in part view", else 0), and what happened step by step, ending with whether a Power or
    /// account panel entry would have been carried out. Runs only with <see cref="ProbeNoLaunch"/> set: a row that would start is
    /// only noted, and a context menu that would open is only built and counted, never opened.
    /// A press or a release is its tunnelling part, PreviewMouseDown or PreviewMouseUp, raised on the element the pointer would be
    /// on and routed by WPF from the window down to it, so each of Start's press and release handlers on that way runs (the
    /// window's, the strip's, the list's). The bubbling MouseDown and MouseUp are not raised (WPF raises neither after a handled
    /// preview), except a MouseUp on the tile area's background, where only the window's handler sees it: otherwise the list
    /// would highlight the row and take the real mouse capture, a text box would take it too, and a button would click, which
    /// the probes never let happen. No press or release is raised on a panel's entry. Keys: Enter in full only on the hamburger
    /// (it only opens or closes the strip) and on Power with no panel open (it only opens the Power panel, whose entries are only
    /// noted), each with the keyboard focus checked to be on it (ProbeEnterOnAsync); Down in full in the search box (into the
    /// list, and with the A-Z grid over the list, where it highlights nothing); Enter in the search box only with no panel open
    /// (ProbeEnterInSearchAsync); Shift+Tab from a row as Windows sends it. The window's press handler reads the
    /// pointer through <see cref="Over"/>: the real pointer is never over the off-screen menu, so a press is outside the strip
    /// unless <see cref="ProbeHover"/> stands in for the pointer on it. Rows are named by number.
    /// </summary>
    internal async Task<(IReadOnlyList<Row> Rows, int Count, string Result)> ProbeListAsync(string check)
    {
        if (!ProbeNoLaunch) return (_rows.ToList(), 0, "not run: ProbeNoLaunch is off");
        ProbeStarted = null;
        ProbeChosen = null;
        var rows = new List<Row>();
        int count = 0;
        string result;
        try
        {
            if (!await ProbeOpenFocusedAsync()) result = "not a result: the menu has no keyboard focus";
            else
            {
                rows = _rows.ToList();
                (result, count) = await ProbeListCheckAsync(check, rows);
                if (!result.StartsWith("not ", StringComparison.Ordinal))
                    result += "; " + (ProbeChosen == null ? "nothing chosen" : "an entry would have been carried out");
            }
        }
        finally { ProbeHover = null; ProbeButtonDown = false; ProbeCtrlDown = false; ProbePen = false; ProbeMenu = null; ProbeMenuClose = null; ProbeMenuOpen = false; }
        Hide();
        await Task.Delay(300);
        return (rows, count, result);
    }

    async Task<(string Result, int Count)> ProbeListCheckAsync(string check, List<Row> rows)
    {
        int f = rows.FindIndex(r => r.IsApp), g = f < 0 ? -1 : rows.FindIndex(f + 1, r => r.IsApp);
        if (g < 0) return ("not a result: fewer than two apps in the list", 0);
        if (ProbeRow(f) is not { } rowF || ProbeRow(g) is not { } rowG) return ("not a result: the first two apps' rows were not made", 0);
        if (Rail.IsMouseOver) return ("not a result: the pointer is on the strip", 0);
        string F = $"row {f + 1}", G = $"row {g + 1}";
        var hamburger = RailTop.Children.OfType<Button>().First();
        var steps = new List<string>();
        string Taken(bool taken) => taken ? "taken" : "not taken";
        const MouseButton right = MouseButton.Right;
        switch (check)
        {
            case "typing on a row":   // points 2 and 14: letters typed in the list go to the search box, under the open strip too
                foreach (var (name, open) in new (string, Action?)[]
                         { ("nothing open", null), ("the list itself focused", () => Apps.Focus()), ("the strip held open", ToggleRail), ("the Power panel open", ShowPowerPanel) })
                {
                    if (!await ProbeOpenFocusedAsync() || !await ProbeDownAsync()) return ("not a result: Down did not reach a row", 0);
                    open?.Invoke();
                    await ProbeIdle();
                    if (Keyboard.FocusedElement is not (ListBoxItem or ListBox)) return ("not a result: the focus left the list", 0);
                    steps.Add($"{name}: typing \"e\": {await ProbeTypedAsync("e", rows)}; Enter: {await ProbeEnterInSearchAsync()}");
                }
                // A space, then a letter, typed on a row of the results (a right-click and Esc leave the keyboard on one).
                Search.Text = "e";
                await ProbeIdle();
                if (ProbeRow(0) is not { } result) return ("not a result: no row in the results", 0);
                result.Focus();
                await ProbeIdle();
                steps.Add($"on a result: Space: {await ProbeKeyHereAsync(Key.Space)}, the focus on {ProbeAt(rows)}, which reads \"{Search.Text}\"");
                break;

            case "typing with the A-Z grid":   // opened by a click on a letter: typing searches, with the grid open and after a letter is picked
                foreach (bool pick in new[] { false, true })
                {
                    if (!await ProbeOpenFocusedAsync()) return ("not a result: the menu has no keyboard focus", 0);
                    if (_rows.FirstOrDefault(r => r.IsInteractive && r.IsHeader) is not { } title) return ("not a result: no letter in the list", 0);
                    FocusRow(title);   // as the click leaves it
                    await ProbeIdle();
                    if (Keyboard.FocusedElement is not ListBoxItem) return ("not a result: the letter did not take the focus", 0);
                    ShowJumpGrid();
                    await ProbeIdle();
                    if (pick) { OnJumpKey(new Button { Tag = title.Key }, new RoutedEventArgs()); await ProbeIdle(); }
                    steps.Add($"{(pick ? "a letter picked" : "the grid open")}: the list {(Apps.IsVisible ? "shown" : "hidden")}, {ProbeHighlight()}, Enter: {await ProbeEnterInSearchAsync()}; " +
                              $"typing \"e\": {await ProbeTypedAsync("e", rows)}, the list {(Apps.IsVisible ? "shown" : "hidden")}; Enter: {await ProbeEnterInSearchAsync()}");
                }
                break;

            case "a held Enter":   // point 8: only the press acts, not the repeats
                Search.Text = "e";
                await ProbeIdle();
                steps.Add($"in the search box, \"e\" typed: held: {await ProbeKeyHereAsync(Key.Enter, held: true)}; pressed: {await ProbeKeyHereAsync(Key.Enter)}");
                if (!await ProbeOpenFocusedAsync() || !await ProbeDownAsync()) return ("not a result: Down did not reach a row", 0);
                steps.Add($"on {F}: held: {await ProbeKeyHereAsync(Key.Enter, held: true)}; pressed: {await ProbeKeyHereAsync(Key.Enter)}");
                if (ProbeFind<TextBox>(TilesArea) is not { } held) return ("not a result: no group name box", 0);
                held.Focus();
                steps.Add($"in a name box: held: {await ProbeKeyHereAsync(Key.Enter, held: true)}, the focus on {ProbeAt(rows)}; " +
                          $"pressed: {await ProbeKeyHereAsync(Key.Enter)}, the focus on {ProbeAt(rows)}");
                break;

            case "a held Enter, as Windows sends it":   // point 8: by the messages' own mark, which WPF's IsRepeat does not follow
            {
                // Key messages posted to this off-screen window of the development copy only (nothing is started: ProbeNoLaunch).
                const int keyDown = 0x0100, keyUp = 0x0101, shift = 0x10, enter = 0x0D;
                async Task<string> Send(params (int Msg, int Key, long L)[] keys)
                {
                    ProbeStarted = null;
                    foreach (var k in keys) Win.PostMessage(Hwnd, (uint)k.Msg, (nint)k.Key, (nint)k.L);
                    await Task.Delay(120);
                    await ProbeIdle();
                    return ProbeStarted == null ? "nothing started" : "an app would have started";
                }
                const long down = 0x001C0001, again = 0x401C0001, up = 0xC01C0001, sDown = 0x002A0001, sUp = 0xC02A0001;
                Search.Text = "e";
                await ProbeIdle();
                if (Keyboard.FocusedElement != Search) return ("not a result: the search box has no keyboard focus", 0);
                steps.Add($"another key let go, then Enter's repeat: {await Send((keyDown, shift, sDown), (keyUp, shift, sUp), (keyDown, enter, again))}");
                steps.Add($"Enter pressed: {await Send((keyDown, enter, down))}");
                steps.Add($"its release never seen, Enter pressed again: {await Send((keyDown, enter, down))}");
                steps.Add($"its repeat: {await Send((keyDown, enter, again))}");
                await Send((keyUp, enter, up));
                break;
            }

            case "Ctrl with the keys":   // point 16: Ctrl+Up and Ctrl+Down move the highlight too; Enter never starts a row other than the focused one
            {
                // The arrow as Start's window sees it first (its PreviewKeyDown only): whether Start took it, and where it led.
                async Task<string> Arrow(Key k)
                {
                    if (Keyboard.FocusedElement is not ListBoxItem at) return "not raised";
                    var preview = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(at), 0, k) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    at.RaiseEvent(preview);
                    await ProbeIdle();
                    return $"{Taken(preview.Handled)}, the focus on {ProbeAt(rows)}, {ProbeHighlight()}";
                }
                int n = rows.FindIndex(f + 1, r => r.IsInteractive);
                if (!await ProbeDownAsync()) return ("not a result: Down did not reach a row", 0);
                steps.Add($"Down alone: {await Arrow(Key.Down)}");
                ProbeCtrlDown = true;
                steps.Add($"Ctrl+Down: {await Arrow(Key.Down)}");
                steps.Add($"Ctrl+Up: {await Arrow(Key.Up)}");
                ProbeCtrlDown = false;
                if (ProbeRow(g) is not { } other) return ("not a result: the next app's row was not made", 0);
                other.Focus();
                Apps.SelectedItem = rows[f];   // as Ctrl with Home, Page Up or Page Down leaves it: the focus on one row, the highlight on another
                await ProbeIdle();
                steps.Add($"the focus on {ProbeAt(rows)}, {ProbeHighlight()}: Enter: {await ProbeKeyHereAsync(Key.Enter)}, {ProbeHighlight()}; Enter: {await ProbeKeyHereAsync(Key.Enter)}");
                return (string.Join("; ", steps), n + 1);
            }

            case "Start moved to another screen":   // point 12: what Toggle does after placing Start there (the probe places nothing)
                if (!await ProbeDownAsync()) return ("not a result: Down did not reach a row", 0);
                await ProbeNavigateAsync(Key.Tab, back: true);
                if (!await ProbeEnterOnAsync(_powerButton!)) return ("not a result: Enter not sent to Power", 0);
                await ProbeNavigateAsync(Key.Up);
                steps.Add($"{ProbeState()}, the focus on {ProbeAt(rows, widths: false)}, {ProbeHighlight()}");
                Settle();
                await ProbeIdle();
                steps.Add($"moved: {ProbeState()}, the focus on {ProbeAt(rows)}, {ProbeHighlight()}; Enter: {await ProbeEnterInSearchAsync()}");
                Search.Text = "e";
                await ProbeIdle();
                ToggleRail();
                steps.Add($"\"e\" typed, {ProbeState()}");
                Settle();
                await ProbeIdle();
                steps.Add($"moved: {ProbeState()}, the search box reads \"{Search.Text}\", {ProbeHighlight()}; Enter: {await ProbeEnterInSearchAsync()}");
                break;

            case "a press begun elsewhere":   // point 11: a release on a row acts only after a press on that same row, for either button
                foreach (var (b, a) in new[] { (MouseButton.Left, ""), (right, "right ") })
                {
                    ProbePress(TilesArea, b);
                    steps.Add($"a {a}press on the tile area, released on {F}: {ProbeRelease(rowF, rows, b)}");
                    ProbePress(Rail, b);
                    steps.Add($"a {a}press on the strip, released on {F}: {ProbeRelease(rowF, rows, b)}");
                    ProbePress(rowF, b);
                    steps.Add($"a {a}press on {F}, released on {G}: {ProbeRelease(rowG, rows, b)}");
                    // A press whose release reaches neither the list nor the window's release handlers (its MouseUp not raised),
                    // then a press begun elsewhere: the new press clears the old one's row.
                    ProbePress(rowF, b);
                    ProbeRelease(TilesArea, rows, b);
                    ProbePress(TilesArea, b);
                    steps.Add($"a {a}press on {F}, let go on the tile area (its MouseUp not raised), then a {a}press on the tile area, released on {F}: {ProbeRelease(rowF, rows, b)}");
                    // A press let go on the tile area, as the window sees it: the release clears the press's row.
                    ProbePress(rowF, b);
                    ProbeRelease(TilesArea, rows, b, full: true);
                    ProbeMark();
                    steps.Add($"a {a}press on {F}, let go on the tile area; then a {a}release alone on {F}: {ProbeRelease(rowF, rows, b)}");
                    if (b == right)   // a right press takes no capture, so its release may come outside Start: leaving Start clears its row
                    {
                        ProbePress(rowF, b);
                        Root.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
                        ProbeMark();
                        steps.Add($"a {a}press on {F}, the pointer leaving Start; then a {a}release alone on {F}: {ProbeRelease(rowF, rows, b)}");
                    }
                    // A press on a row, Start closed and opened again: closing Start clears the row.
                    ProbePress(rowF, b);
                    if (!await ProbeOpenFocusedAsync() || ProbeRow(f) is not { } again || ProbeRow(g) is not { } againG)
                        return ("not a result: the menu did not open again", 0);
                    if (RowAt(again) != rows[f]) return ("not a result: the list was rebuilt meanwhile", 0);   // else the old row could not match anyway
                    (rowF, rowG) = (again, againG);
                    ProbeMark();
                    steps.Add($"a {a}press on {F}, Start closed and opened again; then a {a}release alone on {F}: {ProbeRelease(rowF, rows, b)}");
                    ProbePress(rowF, b);
                    steps.Add($"a {a}press and a {a}release on {F}: {ProbeRelease(rowF, rows, b)}");   // the check's own means act
                }
                break;

            case "a click beside the open strip":   // point 15: a press beside the open strip, its release, and the rest of a double-click
                foreach (var (open, name, b, clicks) in new (Action Open, string Name, MouseButton B, int Clicks)[]
                {
                    (ToggleRail, "the strip held open", MouseButton.Left, 1),        // as a click on the hamburger holds it open
                    (ToggleRail, "the strip held open", MouseButton.Left, 2),        // a double-click
                    (ShowPowerPanel, "the Power panel open", MouseButton.Left, 1),   // as a click on Power opens it
                    (ToggleRail, "the strip held open", right, 1),
                })
                {
                    if (_railExpanded) SetRail(false);   // left open by the step before (its press not taken, which the step shows): opened afresh
                    open();
                    await ProbeIdle();
                    if (!_railExpanded) return ("not a result: the strip did not open", 0);
                    var what = $"{name}: a {(b == right ? "right " : "")}press on {F}: {Taken(ProbePress(rowF, b))}, {ProbeState()}; " +
                               $"its release: {ProbeRelease(rowF, rows, b)}";
                    if (clicks == 2)
                    {
                        if (ProbePressClicks(rowF, 2) is not { } second) return ("not a result: WPF's MouseButtonEventArgs.ClickCount could not be set", 0);
                        what += $"; the second press of a double-click: {Taken(second)}; its release: {ProbeRelease(rowF, rows)}";
                        what += $"; a new press: {Taken(ProbePress(rowF))}; its release: {ProbeRelease(rowF, rows)}";   // a single click acts again
                    }
                    steps.Add(what);
                }
                // A double-click on the hamburger: its first click closes the strip, its second lands on the row the strip had
                // covered. The click is the hamburger's own (Enter in full on it: WPF's button raises its Click), after a press that
                // closed nothing, so nothing before it counts.
                if (_railExpanded) SetRail(false);
                ProbePress(TilesArea);
                ProbeRelease(TilesArea, rows);
                ToggleRail();
                hamburger.Focus();
                if (!await ProbeEnterOnAsync(hamburger)) return ("not a result: Enter not sent to the hamburger", 0);
                var closed = ProbeState();
                if (ProbePressClicks(rowF, 2) is not { } onRow) return ("not a result: WPF's MouseButtonEventArgs.ClickCount could not be set", 0);
                steps.Add($"the strip closed by the hamburger's own click: {closed}; the second press of a double-click on {F}: {Taken(onRow)}; its release: {ProbeRelease(rowF, rows)}");
                // The strip opened by the pointer resting on it, the pointer then leaving it for the row: as a finger or a pen
                // leaves it (the tap that follows only closes it), and as the mouse leaves it (it closes, the list in view).
                SetRail(true);
                ProbePen = true;
                Rail.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
                ProbePen = false;
                steps.Add($"the strip opened by the pointer, a finger leaving it: {ProbeState()}; a press on {F}: {Taken(ProbePress(rowF))}, {ProbeState()}; " +
                          $"its release: {ProbeRelease(rowF, rows)}");
                SetRail(true);
                Rail.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
                steps.Add($"the strip opened by the pointer, the mouse leaving it: {ProbeState()}");
                // A press in a text box beside the open strip closes the strip and is left to the box (its focus and caret), raised
                // on the part of the box a real press hits, as WPF's hit test finds it inside the box.
                if (ProbeFind<TextBox>(TilesArea) is not { } nameBox) return ("not a result: no group name box", 0);
                foreach (var (box, name) in new (TextBox, string)[] { (Search, "the search box"), (nameBox, "a group's name box") })
                {
                    if (box.InputHitTest(new Point(box.ActualWidth - 8, box.ActualHeight / 2)) is not UIElement inner || inner == box)
                        return ($"not a result: no part of {name} under a press", 0);
                    ToggleRail();
                    steps.Add($"the strip held open: a press on {name}: {Taken(ProbePress(inner))}, {ProbeState()}; its release: {ProbeRelease(inner, rows)}");
                }
                // A name being typed keeps the keyboard focus when a press elsewhere is taken (the rest of the name must not go to
                // the search box, where Enter would start its best match).
                nameBox.Focus();
                ToggleRail();
                steps.Add($"a group's name box focused, the strip held open: a press on the tile area: {Taken(ProbePress(TilesArea))}, {ProbeState()}, " +
                          $"the focus on {ProbeAt(rows)}; its release: {ProbeRelease(TilesArea, rows)}");
                // A press taken leaves the keys as a fresh opening of Start does: the keyboard focus in the search box and, with
                // nothing typed, no row highlighted, so Enter starts nothing. From a row (beside the open strip, and as a menu closes:
                // a menu gives the focus back to its row as it closes), from the search box with a row highlighted, from a strip button.
                if (!await ProbeOpenFocusedAsync() || !await ProbeDownAsync()) return ("not a result: Down did not reach the list", 0);
                rowF = ProbeRow(f)!;
                ToggleRail();
                steps.Add($"a row focused, the strip held open: a press on the tile area: {Taken(ProbePress(TilesArea))}, {ProbeState()}, the focus on {ProbeAt(rows)}, " +
                          $"{ProbeHighlight()}; its release: {ProbeRelease(TilesArea, rows)}; Enter: {await ProbeEnterInSearchAsync()}");
                FocusRow(rows[f]);
                int t0 = Environment.TickCount;
                new ContextMenu().RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, t0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownOutsideCapturedElementEvent });
                steps.Add($"a row focused, a menu closed by a press on the tile area: {Taken(ProbePress(TilesArea, time: t0))}, the focus on {ProbeAt(rows)}, " +
                          $"{ProbeHighlight()}; its release: {ProbeRelease(TilesArea, rows)}; Enter: {await ProbeEnterInSearchAsync()}");
                FocusRow(rows[f]);
                Search.Focus();   // as a click in the search box puts the focus there, the row still highlighted
                ToggleRail();
                steps.Add($"a row highlighted, the search box focused, the strip held open: a press on the tile area: {Taken(ProbePress(TilesArea))}, " +
                          $"{ProbeHighlight()}; its release: {ProbeRelease(TilesArea, rows)}; Enter: {await ProbeEnterInSearchAsync()}");
                FocusRow(rows[f]);
                await ProbeNavigateAsync(Key.Tab, back: true);   // to Power, framed
                var framed = ProbeAt(rows);
                ToggleRail();
                steps.Add($"{framed}, the strip held open: a press on the tile area: {Taken(ProbePress(TilesArea))}, the focus on {ProbeAt(rows)}; " +
                          $"its release: {ProbeRelease(TilesArea, rows)}");
                // With the A-Z grid over the list (opened by a click on a letter, which stays highlighted), a press taken: Down
                // highlights nothing in the hidden list and Enter starts nothing; nor does Enter with a row highlighted under it.
                if (rows.FindIndex(r => r.IsInteractive && r.IsHeader) is var letter && letter < 0) return ("not a result: no letter in the list", 0);
                Search.Focus();
                Apps.SelectedItem = rows[letter];
                ShowJumpGrid();
                ToggleRail();
                var gridPress = Taken(ProbePress(TilesArea));
                ProbeRelease(TilesArea, rows);
                ProbeSendKeyTo(Search, Key.Down);
                await ProbeIdle();
                steps.Add($"the A-Z grid open, the strip held open: a press on the tile area: {gridPress}, {ProbeState()}; Down: {ProbeHighlight()}; " +
                          $"Enter: {await ProbeEnterInSearchAsync()}");
                Apps.SelectedItem = rows[f];
                steps.Add($"{ProbeHighlight()} under the grid: Enter: {await ProbeEnterInSearchAsync()}");
                HideJumpGrid();
                Apps.SelectedItem = null;
                // A right press on the open strip itself, let go on the blurred list beside it.
                ToggleRail();
                ProbeHover = hamburger;
                var onStrip = ProbePress(hamburger, right);
                ProbeHover = null;
                steps.Add($"the strip held open: a right press on the hamburger: {Taken(onStrip)}, {ProbeState()}; let go on {F}: {ProbeRelease(rowF, rows, right)}");
                // A press on a row, then the strip opened over the list from the keyboard (Enter on Power opens its panel).
                foreach (var (b, a) in new[] { (MouseButton.Left, ""), (right, "right ") })
                {
                    SetRail(false);
                    ProbePress(rowF, b);
                    ShowPowerPanel();
                    await ProbeIdle();
                    steps.Add($"a {a}press on {F}, then the Power panel opened from the keyboard: {ProbeState()}; its release: {ProbeRelease(rowF, rows, b)}");
                }
                // Nothing open, a click and a right-click on the row act: the check's own means can start a row and open a menu.
                SetRail(false);
                steps.Add($"nothing open: a press on {F}: {Taken(ProbePress(rowF))}; its release: {ProbeRelease(rowF, rows)}");
                steps.Add($"a right press on {F}: {Taken(ProbePress(rowF, right))}; its release: {ProbeRelease(rowF, rows, right)}");
                break;

            case "a press on the open strip":   // the window's press handler leaves a press on the open strip to the strip
                ToggleRail();
                ProbeHover = hamburger;
                steps.Add($"the strip held open, the pointer on the hamburger: a press: {Taken(ProbePress(hamburger))}, {ProbeState()}; " +
                          $"its release: {ProbeRelease(hamburger, rows)}");
                SetRail(false);
                ShowPowerPanel();
                ProbeHover = _powerButton;
                steps.Add($"the Power panel open, the pointer on Power: a press: {Taken(ProbePress(_powerButton!))}, {ProbeState()}; " +
                          $"its release: {ProbeRelease(_powerButton!, rows)}");
                ProbeHover = RailPanel;   // the panel itself, between and around its entries (no entry is pressed)
                steps.Add($"the pointer on the Power panel: a press: {Taken(ProbePress(RailPanel))}, {ProbeState()}; its release: {ProbeRelease(RailPanel, rows)}");
                ProbeHover = null;
                // The Power panel opened from the keyboard, then a menu closed by a press on the panel: the press is taken, and the
                // panel, still open, keeps the keyboard focus.
                SetRail(false);
                ProbePress(TilesArea);   // a press that closes nothing: it ends the strip's mark of the presses above, as a real press's MouseDown does
                ProbeRelease(TilesArea, rows);
                _powerButton!.Focus();
                if (!await ProbeEnterOnAsync(_powerButton!)) return ("not a result: Enter not sent to Power", 0);
                int tp = Environment.TickCount;
                new ContextMenu().RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, tp, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownOutsideCapturedElementEvent });
                ProbeHover = RailPanel;
                steps.Add($"the Power panel opened from the keyboard, a menu closed by a press on the panel: {Taken(ProbePress(RailPanel, time: tp))}, {ProbeState()}, " +
                          $"the focus on {ProbeAt(rows, false)}; its release: {ProbeRelease(RailPanel, rows)}");
                ProbeHover = null;
                break;

            case "a click that closes a menu":   // a press that closes a context menu does nothing else
            {
                steps.Add($"a right press on {F}: {Taken(ProbePress(rowF, right))}; its release: {ProbeRelease(rowF, rows, right)}");
                if (ProbeMenu is not { } menu || ProbeMenuClose is not { } close) return ("not a result: no menu was built", 0);
                // WPF tells a menu of a press outside it, then passes that press on to what lies under it: Start's own menu, and
                // one Start did not build (as WPF's own menus of the text boxes and the scroll bars), the same press and a later one.
                // Each at a moment well after anything before (and so below), so that no press continues the double-click of one above.
                int dc = (int)Win.GetDoubleClickTime(), fresh = Environment.TickCount + 10 * dc;
                foreach (var (m, name) in new (ContextMenu, string)[] { (menu, "the row's menu"), (new ContextMenu(), "a menu Start did not build") })
                {
                    m.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, fresh, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownOutsideCapturedElementEvent });
                    steps.Add($"{name} told of a press outside it, that press on {F}: {Taken(ProbePress(rowF, time: fresh))}; its release: {ProbeRelease(rowF, rows)}");
                    fresh += 10 * dc;
                }
                menu.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, fresh, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownOutsideCapturedElementEvent });
                steps.Add($"the menu told of a press outside it, a later press on {F}: {Taken(ProbePress(rowF, time: fresh + 1))}; its release: {ProbeRelease(rowF, rows)}");
                // A double-click closing the menu: WPF counts its second click as a first one (it measured the first where the
                // menu's own window was), so the time decides: a press within Windows' double-click time of the menu's press is
                // taken; a third press, which WPF would count as a second of a new pair, is measured no more by the time; a press
                // after the double-click time acts; and a pen's within its own, longer double-tap time is taken.
                int tm = fresh + 5 * dc;
                menu.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, tm, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownOutsideCapturedElementEvent });
                var first = Taken(ProbePress(rowF, time: tm));
                ProbeRelease(rowF, rows);
                steps.Add($"a double-click closing the menu, on {F}: the first press {first}; the second, counted by WPF as a first: " +
                          $"{Taken(ProbePress(rowF, time: tm + dc / 2))}; its release: {ProbeRelease(rowF, rows)}");
                steps.Add($"a third press soon after, counted by WPF as a first: {Taken(ProbePress(rowF, time: tm + dc / 2 + 10))}; its release: {ProbeRelease(rowF, rows)}");
                int late = dc + (801 - dc) / 2;   // after the double-click time, within a pen's 800 ms (for any double-click time under 800)
                foreach (var (pen, later, name) in new[] { (false, dc + 1, "a press after the double-click time"), (true, late, "a pen's press after it, within a pen's 800 ms"),
                                                          (false, late, "a mouse press as late") })
                {
                    if (pen && dc >= 800) return ("not a result: Windows' double-click time is 800 ms or more, as long as a pen's", 0);
                    tm += 10 * dc;
                    menu.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, tm, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownOutsideCapturedElementEvent });
                    ProbePress(rowF, time: tm);
                    ProbeRelease(rowF, rows);
                    ProbePen = pen;
                    var then = Taken(ProbePress(rowF, time: tm + later));
                    ProbePen = false;
                    steps.Add($"a menu closed by a press on {F}, then {name}: {then}; its release: {ProbeRelease(rowF, rows)}");
                }
                // The outside-click guard closing the menu before WPF has seen the press (its own close, as OpenPopup builds it):
                // a press made then, and one made after; and the guard's close coming once the menu has closed already.
                foreach (var (isOpen, later, name) in new[] { (true, 0, "made as it closed"), (true, 1, "made after"), (false, 0, "made as the guard ran, the menu closed already") })
                {
                    (ProbeMenu, ProbeMenuClose) = (null, null);   // so that a menu not built is seen
                    ProbePress(rowF, right);
                    ProbeRelease(rowF, rows, right);
                    if (ProbeMenuClose is not { } closeNow) return ("not a result: no menu was built", 0);
                    ProbeMenuOpen = isOpen;
                    int before = Environment.TickCount;
                    closeNow();
                    ProbeMenuOpen = false;
                    int at = _menuClosedAt ?? before;   // the moment the guard noted; none noted for a menu closed already
                    steps.Add($"the guard closing the menu, a press on {F} {name}: {Taken(ProbePress(rowF, time: at + later))}; its release: {ProbeRelease(rowF, rows)}");
                }
                break;
            }

            case "a press on a row in part view":   // the list does not scroll under a held button
            {
                if (FindScroller(Apps) is not { } sv) return ("not a result: the list has no scroller", 0);
                // The first place in the list where the row just below those wholly in view is an app, partly in view.
                int n = -1, at = 0;
                for (int top = 0; top < rows.Count && n < 0; top++)
                {
                    sv.ScrollToVerticalOffset(top);
                    Apps.UpdateLayout();
                    int below = RowsInView().Last + 1;
                    if (below > 1 && below < rows.Count && rows[below].IsApp && ProbeRow(below) is { IsVisible: true } c &&
                        FindPort(sv) is { } port && c.TranslatePoint(default, port).Y < port.ActualHeight - 0.5)
                        (n, at) = (below, top);
                }
                if (n < 0 || ProbeRow(n) is not { } part) return ("not a result: no app row partly in view at the list's foot", 0);
                double before = sv.VerticalOffset;
                ProbePress(part);
                ProbeHover = part;
                ProbeButtonDown = true;
                part.Focus();   // as WPF's row does when pressed: it takes the keyboard focus and asks to be brought into view
                await ProbeIdle();
                if (!part.IsKeyboardFocused) return ("not a result: the row did not take the keyboard focus", 0);
                steps.Add($"a press on row {n + 1}, partly in view, the row taking the focus: {ProbeMoved(before, sv.VerticalOffset)}; its release: {ProbeRelease(part, rows)}");
                // The same focus with no button held, then with the button held but the pointer on another row, then the pointer
                // on the row but no button held: each time the list moves, as the keys move it.
                foreach (var (down, hover, name) in new[] { (false, "none", "no button held"), (true, "another row", "the button held, the pointer on another row"),
                                                             (false, "the row", "no button held, the pointer on it") })
                {
                    Search.Focus();
                    sv.ScrollToVerticalOffset(at);
                    Apps.UpdateLayout();
                    if (ProbeRow(n) is not { } again || ProbeRow(n - 1) is not { } other) return ("not a result: the rows were not made again", 0);
                    ProbeButtonDown = down;
                    ProbeHover = hover switch { "another row" => other, "the row" => again, _ => null };
                    before = sv.VerticalOffset;
                    again.Focus();
                    await ProbeIdle();
                    steps.Add($"the row taking the focus, {name}: {ProbeMoved(before, sv.VerticalOffset)}");
                }
                ProbeButtonDown = false;
                ProbeHover = null;
                return (string.Join("; ", steps), n + 1);
            }

            default:
                return ($"not run: no check named \"{check}\"", 0);
        }
        return (string.Join("; ", steps), 0);
    }

    /// <summary>Probes only: the list's highlighted row, in words.</summary>
    string ProbeHighlight() => Apps.SelectedIndex < 0 ? "no row highlighted" : $"row {Apps.SelectedIndex + 1} highlighted";

    /// <summary>Probes only: row <paramref name="i"/>'s own entry in the list, if WPF has made it.</summary>
    ListBoxItem? ProbeRow(int i) => Apps.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;

    /// <summary>Probes only: the part of <paramref name="sv"/> that shows the rows.</summary>
    static FrameworkElement? FindPort(ScrollViewer sv) => sv.Template?.FindName("PART_ScrollContentPresenter", sv) as FrameworkElement ?? sv;

    /// <summary>Probes only: how the list's place changed, in words.</summary>
    static string ProbeMoved(double before, double after) => after > before ? "the list moved down" : after < before ? "the list moved up" : "the list stayed";

    int _probeMenusMark;

    /// <summary>Probes only: from here on, a step's release reports what started and which menu would have opened since.</summary>
    void ProbeMark()
    {
        ProbeStarted = null;
        _probeMenusMark = ProbeMenus;
    }

    /// <summary>
    /// Probes only: the tunnelling part of a press of <paramref name="b"/> on <paramref name="target"/> (PreviewMouseDown, from the
    /// window down to it), made at <paramref name="time"/> (default: now); true if it was taken on the way. Marks the step first.
    /// </summary>
    bool ProbePress(UIElement target, MouseButton b = MouseButton.Left, int? time = null)
    {
        ProbeMark();
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, time ?? Environment.TickCount, b) { RoutedEvent = Mouse.PreviewMouseDownEvent };
        target.RaiseEvent(down);
        return down.Handled;
    }

    /// <summary>
    /// Probes only: the second (third...) press of a left multi-click on <paramref name="target"/>, as WPF counts it (its
    /// ClickCount, set through WPF's own internal setter); true if taken, null if the count could not be set.
    /// </summary>
    bool? ProbePressClicks(UIElement target, int clicks)
    {
        ProbeMark();
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
        if (typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))?.GetSetMethod(nonPublic: true) is not { } set) return null;
        set.Invoke(down, new object[] { clicks });
        if (down.ClickCount != clicks) return null;
        target.RaiseEvent(down);
        return down.Handled;
    }

    /// <summary>
    /// Probes only: the tunnelling part of a release of <paramref name="b"/> on <paramref name="target"/> (PreviewMouseUp, from the
    /// window down to it); with <paramref name="full"/>, also its bubbling MouseUp unless the first was taken (used on the tile
    /// area's background only). Then what came of the step since its press: whether the release was taken on the way, what
    /// would have started (by row), and for the right button whether a context menu would have opened.
    /// </summary>
    string ProbeRelease(UIElement target, IList<Row> rows, MouseButton b = MouseButton.Left, bool full = false)
    {
        var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, b) { RoutedEvent = Mouse.PreviewMouseUpEvent };
        target.RaiseEvent(up);
        if (full && !up.Handled && target == TilesArea)
            target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, b) { RoutedEvent = Mouse.MouseUpEvent });
        // The row released on, if that is the one that started (an app can have two rows: Most used or Recently added, and A-Z).
        int k = ProbeStarted is not { } a ? -1 : RowAt(target) is { } on && on.App == a ? rows.IndexOf(on) : rows.ToList().FindIndex(r => r.App == a);
        return (up.Handled ? "taken, " : "") +
               (ProbeStarted == null ? "nothing started" : k >= 0 ? $"would start row {k + 1}" : "would start an entry not in the list") +
               (b != MouseButton.Right ? "" : ProbeMenus > _probeMenusMark ? ", a menu would have opened" : ", no menu");
    }

    /// <summary>Memory probe only: a search typed into the off-screen menu, then cleared.</summary>
    internal async Task ProbeSearchAsync(string text)
    {
        Place(Screens.Primary, top: false);
        Win.SetWindowPos(Hwnd, 0, -32000, -32000, 0, 0, 0x1 | 0x4 | 0x10);
        ShowActivated = false;
        Show();
        Search.Text = text;
        await Task.Delay(1200);
        Hide();
        await Task.Delay(300);
    }
#endif

    /// <summary>A hidden window runs no animations: finish any drop still gliding home (tile shown, layout saved).</summary>
    void FinishLandings()
    {
        foreach (var (t, g) in _landing.ToList()) FinishDrag(t, g);
        if (!_drag) DragCanvas.Children.Clear();
    }

    void OpenPopup(ContextMenu m)
    {
        // A press under way on the list ends here: the menu takes the mouse, and the press's release, passed on later as the
        // menu closes, must not start the row.
        _pressRow = null; _rightPressRow = null; _listApp = null;
        Action close = () => CloseMenuForPress(m);   // for the outside-click guard, below
#if DEV_BUILD
        if (ProbeNoLaunch) { ProbeMenus++; ProbeMenu = m; ProbeMenuClose = close; return; }   // probes: counted, never opened (it would open at the real pointer, on the user's screen)
#endif
        _popupOpen = true;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        // Belong to this window. (A menu with no placement target gets a window of its own, which the outside-click
        // guard took for "outside": every item click closed the menu instead - Unpin and Resize did nothing.)
        if (m.PlacementTarget == null)
        {
            m.PlacementTarget = Root;
            m.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        }
        PopupGuard.Watch(m, PopupGuard.MenuOf(hwnd, m), close);
        m.Closed += (_, _) => { PopupGuard.Unwatch(m); _popupOpen = false; if (IsVisible) Activate(); };
        m.IsOpen = true;
    }

    /// <summary>
    /// Closes <paramref name="m"/> for a press outside it (PopupGuard), noting when, if it is still open. Should this run before
    /// WPF has seen the press (WPF then never tells the menu of it), the press, made before this moment, still does nothing
    /// else when it reaches the window (OnRootPreviewDown). A menu closed already (WPF saw the press first, or Esc, or an
    /// entry closed it) is left alone: the next press, perhaps already made, is the user's own.
    /// </summary>
    void CloseMenuForPress(ContextMenu m)
    {
        if (!MenuOpen(m)) return;
        _menuClosedAt = Environment.TickCount;
        m.IsOpen = false;
    }

    /// <summary>Whether <paramref name="m"/> is open.</summary>
    bool MenuOpen(ContextMenu m)
    {
#if DEV_BUILD
        if (ProbeMenuOpen && m == ProbeMenu) return true;   // probes: the stand-in (their menus are never opened)
#endif
        return m.IsOpen;
    }

    MenuItem MenuItemFor(string text, Action a, string? glyph = null, ImageSource? picture = null)
    {
        var mi = new MenuItem { Header = text };
        if (picture != null)
            mi.Icon = new Image { Source = picture, Width = 16, Height = 16, Clip = new EllipseGeometry(new Point(8, 8), 8, 8) };
        else if (glyph != null)
        {
            var g = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14 };
            g.SetResourceReference(TextBlock.ForegroundProperty, "MenuFg");
            mi.Icon = g;
        }
        mi.Click += (_, _) => a();
        return mi;
    }

    /// <summary>
    /// A character typed while a strip button, a panel's entry or the app list has the keyboard focus goes into the search box,
    /// which takes the focus: the rest of the typing goes there too, its spaces included. As with any typing there, an open
    /// panel closes, and the next character closes the strip (OnSearchChanged). (On the strip the letters vanished, and the
    /// next space pressed the button: on an entry, it carried it out. On a row, reached with Down, the list's own type-ahead
    /// took them, so typing a name and Enter started the highlighted app instead.)
    /// </summary>
    void OnTextInput(object s, TextCompositionEventArgs e)
    {
        bool list = e.OriginalSource != Search && FromSearchOrList(e.OriginalSource);
        if (!(list || IsRailButton(e.OriginalSource)) || string.IsNullOrWhiteSpace(e.Text) || e.Text.Any(char.IsControl)) return;
        TypeInSearch(e.Text);
        e.Handled = true;
    }

    void TypeInSearch(string text)
    {
        Search.Focus();               // first: an entry with the focus is about to go
        Search.SelectedText = text;   // at the caret, over any selection, as typing does
        Search.Select(Search.SelectionStart + Search.SelectionLength, 0);
    }

    /// <summary>
    /// Whether a key press is a held key's repeat, as Windows marks it in the key's message (bit 30: the key was down already).
    /// WPF's IsRepeat only compares with the last key it saw go down: another key let go meanwhile made a held Enter look
    /// freshly pressed, and an Enter let go in another program (the one it had started) made the next press look held.
    /// </summary>
    static bool Held(KeyEventArgs e)
    {
        var m = System.Windows.Interop.ComponentDispatcher.CurrentKeyboardMessage;
        return m.message is 0x0100 or 0x0104 /* WM_KEYDOWN, WM_SYSKEYDOWN */ && (int)m.wParam == KeyInterop.VirtualKeyFromKey(e.Key)
            ? ((long)m.lParam & 0x40000000) != 0 : e.IsRepeat;
    }

    void OnKey(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox tb && tb != Search && e.Key == Key.Enter)   // finish renaming a group
        {
            if (!Held(e)) { Keyboard.ClearFocus(); Search.Focus(); }   // not by a held Enter's repeats (below)
            e.Handled = true; return;
        }
        switch (e.Key)
        {
            case Key.Escape when _panel != RailPanelKind.None: CloseRailPanel(); e.Handled = true; break;
            case Key.Escape when _railExpanded: SetRail(false); e.Handled = true; break;
            case Key.Escape when JumpGrid.Visibility == Visibility.Visible: HideJumpGrid(); e.Handled = true; break;
            case Key.Escape: Hide(); e.Handled = true; break;
            // An entry that Space has pressed (WPF's button presses on Space's KeyDown and acts on its KeyUp) is let go when a
            // key Start takes comes before Space's release: the focus goes to the panel's own button, which lets go of the
            // entry, so the release acts on nothing. (WPF's button lets go on any other key, but the keys Start takes here
            // never reach it: an arrow pressed to change one's mind no longer cancelled, and the release carried the entry out.)
            case Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab or Key.Enter when IsEntry(e.OriginalSource) && SpaceDown():
                PanelButton()!.Focus(); e.Handled = true; break;
            // An open panel keeps the keyboard. From its own button or an entry, Up and Down go round the entries and the button
            // below them (MoveInPanel); Left, Right and Tab (Shift+Tab and Ctrl+Tab too) are taken. So the focus never leaves
            // for the list or the search box under the open strip, nor rests on another strip button under the panel; Esc, or
            // Enter or Space on the panel's own button, closes the panel. (Tab from the last entry went on into the list, and
            // Up from Power to the highlighted row under the strip.)
            case Key.Up or Key.Down when InPanel(e.OriginalSource): MoveInPanel(e.OriginalSource, e.Key == Key.Down ? 1 : -1); e.Handled = true; break;
            case Key.Left or Key.Right or Key.Tab when InPanel(e.OriginalSource): e.Handled = true; break;
            // A held Enter acts once: its repeats do nothing more in Start. (When its first press chose a menu's entry or
            // ended a renaming, the keyboard came back to the list or the search box, and the repeats started the highlighted
            // app or the best match.)
            case Key.Enter when Held(e): e.Handled = true; break;
            // A held Space presses a strip button or entry once too. (WPF's button has no repeat check.)
            case Key.Space when e.IsRepeat && IsRailButton(e.OriginalSource): e.Handled = true; break;
            // Space on an entry while the pointer rests on another entry or strip button, which shows the hover tint as a choice
            // would: taken, so Space never carries out an entry other than the one that looks chosen. (A click acts on the
            // entry under the pointer, as before.)
            case Key.Space when IsEntry(e.OriginalSource) && HoverElsewhere((Button)e.OriginalSource): e.Handled = true; break;
            // While a panel of the strip is open, Enter starts nothing and carries out no entry: it is taken here, except on the
            // panel's own button, which closes the panel again. The entries (lock, sleep, shut down, restart, sign out...) are
            // chosen with a click, or with Space on the entry the keyboard framed. (Defence in depth: a press no longer leaves
            // the focus on an entry, entries are not Tab stops, and the keys in an open panel stay in it.)
            case Key.Enter when _panel != RailPanelKind.None && e.OriginalSource != PanelButton(): e.Handled = true; break;
            // While the strip is open (the hamburger, a panel, or the pointer resting on it), the search box and the list lie
            // under it, blurred: Enter there acts on nothing. Typing closes it one layer at a time, as Esc does: an open panel
            // first, then the strip (OnSearchChanged); Enter then acts on what is in view. On a button of the strip Enter is
            // still the button's own key.
            case Key.Enter when _railExpanded && FromSearchOrList(e.OriginalSource): e.Handled = true; break;
            // Likewise while the A-Z grid covers the list: Enter in the search box acts on nothing, as nothing of the list shows.
            case Key.Enter when !Apps.IsVisible && FromSearchOrList(e.OriginalSource): e.Handled = true; break;
            // Enter on a row other than the highlighted one, which may be out of view, only highlights it. (With Ctrl held, the
            // list's Home, Page Up and Page Down move the keyboard focus and the list, but not the highlight.)
            case Key.Enter when e.OriginalSource is ListBoxItem { DataContext: Row on } && on != Apps.SelectedItem: FocusRow(on); e.Handled = true; break;
            // Otherwise Enter acts on what is highlighted (starts the app, or opens or closes the folder; with nothing
            // highlighted, starts the best match) only from the search box or the list. On a button of the strip it is the
            // button's own key, as in Windows 10: Power opens its panel, the hamburger the strip, a folder or Settings opens.
            // (Enter was taken from every control but the name boxes: on Power it started the highlighted app, or the best
            // match, instead of opening the Power panel.)
            case Key.Enter when FromSearchOrList(e.OriginalSource): LaunchSelected(); e.Handled = true; break;
            // Search results: each arrow moves the highlight one row, round from the last row to the first and back as in the
            // taskbar's search box, and typing goes on in the box. (Focus used to move to the list here; with the best match
            // already highlighted, the highlight then moved only from the third press.)
            case Key.Down when Search.IsFocused && Search.Text.Trim().Length > 0: MoveSearchSelection(1); e.Handled = true; break;
            case Key.Up when Search.IsFocused && Search.Text.Trim().Length > 0: MoveSearchSelection(-1); e.Handled = true; break;
            // The full list: into the list, with the chosen row's own entry focused, so the list's arrow keys go on from it. Not
            // while the A-Z grid covers it: the row cannot take the focus then, and it was highlighted unseen, for Enter to start.
            case Key.Down when Search.IsFocused && Apps.IsVisible: FocusRow(Apps.SelectedItem as Row ?? _rows.FirstOrDefault(r => r.IsApp)); e.Handled = true; break;
            // The list itself, once it has the focus: round from the last row that takes the highlight to the first and back,
            // as in search results. Between those two rows the list's own arrow keys move one row, as before.
            case Key.Down or Key.Up when RoundFrom(e.OriginalSource, e.Key == Key.Down ? 1 : -1) is { } round:
                FocusRow(round);
                if (e.Key == Key.Down) FindScroller(Apps)?.ScrollToTop();   // the whole top in view, its title too, as Home shows it
                e.Handled = true; break;
            // A space typed on a row of the search's results goes on with the search, as letters do (OnTextInput); the list took it,
            // and "visual studio" became "visualstudio". With nothing typed it only highlights the row, as before.
            case Key.Space when Search.Text.Trim().Length > 0 && !CtrlDown() && e.OriginalSource != Search && FromSearchOrList(e.OriginalSource):
                TypeInSearch(" "); e.Handled = true; break;
            // With Ctrl held, the arrows in the list move as they do alone. (The list's own moved the keyboard focus without the
            // highlight, and scrolled it out of view; Enter then started it unseen.)
            case Key.Down or Key.Up when CtrlDown() && NextInList(e.OriginalSource, e.Key == Key.Down ? 1 : -1) is { } next:
                FocusRow(next); e.Handled = true; break;
            // End in the list: the last row that takes the highlight, wholly in view, as the wrap up shows it. (The list's own End
            // took its row from where the list said its bottom was. Once the list had been scrolled to its bottom and back, End
            // from the top stopped one row short, the last row cut off and the one above it highlighted, until a second End;
            // most likely because letter titles are lower than the other rows and the list estimates the rows it has not drawn.)
            case Key.End when e.OriginalSource is DependencyObject d && RowAt(d) != null:
                FocusRow(_rows.LastOrDefault(r => r.IsInteractive)); e.Handled = true; break;
        }
    }

    /// <summary>Whether a key comes from the search box or from the app list (the list itself or one of its rows).</summary>
    bool FromSearchOrList(object src) => src == Search || src == Apps || (src is DependencyObject d && RowAt(d) != null);

    /// <summary>The button the open panel of the strip belongs to (Power or the account button); null with no panel open.</summary>
    Button? PanelButton() => _panel switch { RailPanelKind.Power => _powerButton, RailPanelKind.Account => _userButton, _ => null };

    /// <summary>
    /// The list itself, from the row <paramref name="from"/> is on: Down on the last row that takes the highlight (an app,
    /// folder or letter) goes round to the first such row, and Up on the first goes round to the last. Returns that row, or
    /// null where the list's own arrow keys move instead: on any other row, or with the focus outside the list.
    /// </summary>
    Row? RoundFrom(object from, int by)
    {
        if (from is not DependencyObject d || RowAt(d) is not { } row) return null;
        Row? first = _rows.FirstOrDefault(r => r.IsInteractive), last = _rows.LastOrDefault(r => r.IsInteractive);
        return by > 0 ? (row == last ? first : null) : (row == first ? last : null);
    }

    /// <summary>The next row (<paramref name="by"/> 1) or the one before (-1) that takes the highlight, from the row <paramref name="from"/> is on; null at the list's end or outside it.</summary>
    Row? NextInList(object from, int by)
    {
        if (from is not DependencyObject d || RowAt(d) is not { } row) return null;
        for (int i = _rows.IndexOf(row) + by; i >= 0 && i < _rows.Count; i += by) if (_rows[i].IsInteractive) return _rows[i];
        return null;
    }

    /// <summary>Search results: moves the highlight <paramref name="by"/> rows, by the rule both search boxes share.</summary>
    void MoveSearchSelection(int by)
    {
        if (_rows.Count == 0) return;
        Apps.SelectedIndex = NextRow(Apps.SelectedIndex, by, _rows.Count);
        Apps.ScrollIntoView(Apps.SelectedItem);
    }

    /// <summary>
    /// The arrows in search results, in Start and in the taskbar's box: the row <paramref name="by"/> rows on from
    /// <paramref name="at"/> among <paramref name="n"/>, round from the last row to the first and back. With no row
    /// highlighted (-1), Down starts at the first row and Up at the last; with no rows, -1.
    /// </summary>
    internal static int NextRow(int at, int by, int n) =>
        n <= 0 ? -1 : at < 0 ? (by > 0 ? 0 : n - 1) : ((at + by) % n + n) % n;

    /// <summary>
    /// Selects <paramref name="row"/> and focuses its own entry. (With only the list itself focused, the list's own arrow
    /// keys start from no row, so the next press lands on the first row rather than the one after this.)
    /// </summary>
    void FocusRow(Row? row)
    {
        Apps.SelectedItem = row;
        if (row == null) { Apps.Focus(); return; }
        Apps.ScrollIntoView(row);
        Apps.UpdateLayout();
        if (Apps.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item) item.Focus(); else Apps.Focus();
    }

    void OnSearchChanged(object s, TextChangedEventArgs e)
    {
        // Typed, deleted or pasted: the strip closes one layer at a time, as Esc closes it, and the pointer resting on the
        // strip does not open it meanwhile. An open panel closes first and the strip stays open, so Enter still acts on
        // nothing (OnKey): a letter typed into a menu of power and session choices may have been meant for the menu, and
        // must not turn the next Enter into a start. The next change closes the strip, and the text and its results are in
        // view. (Closing both at once let a letter, then Enter, start the letter's best match.)
        _railHover?.Stop();
        if (_panel != RailPanelKind.None) CloseRailPanel();
        else if (_railExpanded) SetRail(false);
        var q = Search.Text.Trim();
        Hint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowList(q);
    }

    // ---------- launching ----------

    // Launches go through Launcher (full paths, checked targets); these close Start first.
    void OpenFolder(string path) { Hide(); Launcher.Folder(path); }
    void OpenSettings(string page) { Hide(); Launcher.Settings(page); }

    void LaunchApp(AppEntry a)
    {
#if DEV_BUILD
        if (ProbeNoLaunch) { ProbeStarted = a; return; }   // probes: noted, never started, and Start stays open
#endif
        // A Control Panel entry is a search result only: no usage count and no "Recently added" record (state.json keeps
        // only what Launcher.IsLaunchable accepts, so the next start would throw them away again).
        if (!a.IsControlPanel)
        {
            _state.Usage[a.Path] = _state.Usage.GetValueOrDefault(a.Path) + 1;
            AppList.NoteLaunched(_state.FirstSeen, a.Path, DateTime.Now);   // started: it leaves "Recently added"
        }
        Hide();
        a.Launch();
        if (!a.IsControlPanel) _state.Save();   // last: a save waits for the disk, and the program should not
    }

    void LaunchSelected()
    {
        if (Apps.SelectedItem is Row { App: { } a }) { LaunchApp(a); return; }
        if (Apps.SelectedItem is Row { IsFolder: true } folder) { ToggleFolder(folder); return; }
        // Enter starts the best match: an app, or a command the Run box would recognise ("regedit"). Text that matches
        // nothing is never handed to Windows to run (decision D5, threat model F-10).
        var q = Search.Text.Trim();
        if (q.Length > 0 && FindApps(q).FirstOrDefault() is { } hit) LaunchApp(hit);
    }

    // ---------- app list interaction ----------

    Row? RowAt(object src) =>
        ItemsControl.ContainerFromElement(Apps, (DependencyObject)src) is ListBoxItem it ? it.DataContext as Row : null;

    /// <summary>
    /// A row under a held mouse button does not scroll into view. WPF's row takes the keyboard focus when pressed and then asks
    /// to be brought into view, so a press on the list's last row, partly shown, moved the list up a row: the release landed on
    /// the next row, which then started, and since the same-row rule (OnAppClick) nothing started. The keys still scroll.
    /// </summary>
    void OnRowBringIntoView(object s, RequestBringIntoViewEventArgs e)
    {
        if (s is ListBoxItem row && ButtonDown() && Over(row)) e.Handled = true;
    }

    /// <summary>
    /// A left release on the list acts on the row under it only if the press began on that same row, as a button clicks
    /// only when pressed and released on it. (A press begun elsewhere - the strip, the tile area's background, the window's
    /// margin, another row - then slid onto a row and released there started it.)
    /// </summary>
    void OnAppClick(object s, MouseButtonEventArgs e)
    {
        var pressed = _pressRow;
        _pressRow = null;   // one release per press
        // The release that ends a tile drag over the list is the drop, never a launch.
        if (_drag || (DateTime.Now - _dragEndedAt).TotalMilliseconds < 300) return;
        // Nor while the strip is open over the list, blurred (a press on a row, then the strip opened from the keyboard).
        if (_railExpanded) return;
        var row = RowAt(e.OriginalSource);
        if (row == null || row != pressed) return;
        switch (row)
        {
            case { App: { } a }: LaunchApp(a); break;                       // Windows 10 launches on single click
            case { IsFolder: true } folder: ToggleFolder(folder); e.Handled = true; break;
            case { IsInteractive: true, IsHeader: true }: ShowJumpGrid(); e.Handled = true; break;   // a letter: the A–Z grid
        }
    }

    /// <summary>A right press on a list row: remembered, so that only a right release on that same row opens its menu (OnAppRightClick).</summary>
    void OnAppRightDown(object s, MouseButtonEventArgs e) => _rightPressRow = RowAt(e.OriginalSource);

    /// <summary>
    /// A right release on a row opens its menu only if the right press began on that same row, and never while the strip is open
    /// over the list. (A right press on the open strip, let go on the blurred list beside it, opened the menu of a row hidden
    /// under the strip; the menu does not name its app.)
    /// </summary>
    void OnAppRightClick(object s, MouseButtonEventArgs e)
    {
        var pressed = _rightPressRow;
        _rightPressRow = null;
        if (_railExpanded) return;
        if (RowAt(e.OriginalSource) is not { App: { } a } row || row != pressed) return;
        if (a.IsControlPanel) return;   // a search result only: not pinned, and no file to show or run as administrator
        var m = new ContextMenu();
        m.Items.Add(IsPinned(a.Path)
            ? MenuItemFor("Unpin from Start", () => RemoveTile(AppTiles().First(t => t.App.Path.Equals(a.Path, StringComparison.OrdinalIgnoreCase))))
            : MenuItemFor("Pin to Start", () => AddTile(a)));
        if (TaskbarPinEntry(a) is { } tp) m.Items.Add(tp);
        m.Items.Add(new Separator());
        if (!a.IsStore)
        {
            m.Items.Add(MenuItemFor("Run as administrator", () => RunAsAdmin(a)));
            m.Items.Add(MenuItemFor("Open file location", () => OpenLocation(a)));
            m.Items.Add(MenuItemFor("Properties", () => ShowProperties(a)));
            m.Items.Add(new Separator());
        }
        m.Items.Add(MenuItemFor("Uninstall", () => OpenSettings("ms-settings:appsfeatures")));
        OpenPopup(m);
    }

    void RunAsAdmin(AppEntry a)
    {
        Hide();
        Launcher.Item(a.Path, verb: "runas");   // the UAC prompt names the program and its publisher
    }

    void ShowProperties(AppEntry a)
    {
        Hide();
        Launcher.Item(a.Path, verb: "properties");
    }

    void OpenLocation(AppEntry a)
    {
        Hide();
        Launcher.ShowInFolder(a.Path);
    }

    // ---------- tiles: groups, drag and drop ----------

    Tile TileOf(object sender) => (Tile)((FrameworkElement)sender).DataContext;
    TileGroup? GroupOf(Tile t) => _groups.FirstOrDefault(g => g.Tiles.Contains(t));
    /// <summary>Every app tile, the ones inside folders included (folder tiles themselves are not apps).</summary>
    IEnumerable<Tile> AppTiles() => _groups.SelectMany(g => g.Tiles).SelectMany(t => t.IsFolder ? t.Folder!.Tiles : (IEnumerable<Tile>)new[] { t });
    /// <summary>The folder tile a tile is inside, or null.</summary>
    Tile? FolderTileOf(Tile child) => _groups.SelectMany(g => g.Tiles).FirstOrDefault(t => t.IsFolder && t.Folder!.Tiles.Contains(child));
    bool IsPinned(string path) => AppTiles().Any(t => t.App.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    void AddTile(AppEntry a)
    {
        if (_groups.Count == 0) _groups.Add(new TileGroup());
        _groups[0].Tiles.Add(new Tile { App = a, Size = "M" });
        SaveTiles();
    }

    void RemoveTile(Tile t)
    {
        if (GroupOf(t) is { } g)
        {
            if (g.OpenFolder == t) CloseFolder(g);
            g.Tiles.Remove(t);   // a folder tile goes with everything in it
            if (g.Tiles.Count == 0) _groups.Remove(g);
        }
        else if (FolderTileOf(t) is { } f) TakeOut(t, f);
        SaveTiles();
    }

    // ---------- folder tiles (Windows 10: drop a tile onto another and they share one tile) ----------

    /// <summary>Opens a folder tile (its tiles show in a band below its row), or closes it; only one is open at a time.</summary>
    void ToggleTileFolder(Tile folderTile)
    {
        var g = GroupOf(folderTile);
        if (g == null) return;
        bool open = g.OpenFolder != folderTile;
        foreach (var other in _groups) CloseFolder(other);
        if (open) { g.OpenFolder = folderTile; folderTile.IsOpen = true; }
    }

    static void CloseFolder(TileGroup g)
    {
        if (g.OpenFolder == null) return;
        g.OpenFolder.IsOpen = false;
        g.OpenFolder = null;
    }

    /// <summary>Takes a tile out of its folder. A folder left with one tile becomes that tile again; an empty one goes.</summary>
    void TakeOut(Tile child, Tile folderTile)
    {
        var tiles = folderTile.Folder!.Tiles;
        tiles.Remove(child);
        if (tiles.Count > 1 || GroupOf(folderTile) is not { } g) return;
        CloseFolder(g);
        int i = g.Tiles.IndexOf(folderTile);
        if (tiles.Count == 1) { var last = tiles[0]; tiles.Clear(); g.Tiles[i] = last; }
        else g.Tiles.RemoveAt(i);
    }

    /// <summary>Drops <paramref name="tile"/> onto <paramref name="target"/>: into it if it is a folder, else both become a new folder in the target's place.</summary>
    void JoinFolder(Tile target, Tile tile)
    {
        if (target.IsFolder) { target.Folder!.Tiles.Add(tile); return; }
        if (GroupOf(target) is not { } g) return;
        var folder = new TileFolder();
        folder.Tiles.Add(target);
        folder.Tiles.Add(tile);
        g.Tiles[g.Tiles.IndexOf(target)] = new Tile { App = Tile.FolderPlaceholder, Folder = folder, Size = target.Size };
    }

    /// <summary>The collection a tile sits in: its group's, or its folder's.</summary>
    IList<Tile>? HomeOf(Tile t) => (IList<Tile>?)GroupOf(t)?.Tiles ?? FolderTileOf(t)?.Folder!.Tiles;

    /// <summary>"Pin to taskbar" / "Unpin from taskbar" for apps that start a real executable, and for Store / packaged
    /// apps (pinned by their app id, which survives their updates).</summary>
    MenuItem? TaskbarPinEntry(AppEntry a)
    {
        var exe = a.IsStore ? (Launcher.IsLaunchable(a.Path) ? a.Path : null) : a.TargetExe();
        if (exe == null) return null;
        bool pinned = _state.TaskbarPins.Contains(exe, StringComparer.OrdinalIgnoreCase);
        return MenuItemFor(pinned ? "Unpin from taskbar" : "Pin to taskbar", () =>
        {
            if (pinned) _state.UnpinFromTaskbar(exe); else _state.PinToTaskbar(exe, a.IsShortcut ? a.Path : null);
            _state.Save();   // the taskbar notices on its next refresh
        });
    }

    void OnGroupNameLostFocus(object s, RoutedEventArgs e) => SaveTiles();

    // ---------- moving a whole group by its handle ----------

    TileGroup? _movingGroup;

    void OnGroupHandleDown(object s, MouseButtonEventArgs e)
    {
        if (_drag || _pressed != null || (s as FrameworkElement)?.DataContext is not TileGroup g) return;
        e.Handled = true;              // not a click on the name box
        _movingGroup = g;
        g.IsMoving = true;
        Mouse.Capture(Root, CaptureMode.Element);   // last: taking capture re-sends a move, which must find the move set up
    }

    /// <summary>
    /// The group swaps places with a neighbour once the pointer passes that neighbour's middle. After a swap the pointer is
    /// on the other side of the neighbour's new middle, so groups of different heights cannot bounce back and forth.
    /// </summary>
    void MoveGroup(Point inGroups)
    {
        var g = _movingGroup!;
        int i = _groups.IndexOf(g);
        (double Top, double Mid) Span(int index)
        {
            if (Groups.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement c) return (double.NaN, double.NaN);
            double top = c.TranslatePoint(new Point(0, 0), Groups).Y;
            return (top, top + c.ActualHeight / 2);
        }
        if (i + 1 < _groups.Count && inGroups.Y > Span(i + 1).Mid) _groups.Move(i, i + 1);
        else if (i > 0 && inGroups.Y < Span(i - 1).Mid) _groups.Move(i, i - 1);
        UpdateAutoScroll(Mouse.GetPosition(Root));   // near the top or bottom edge the tile area scrolls
    }

    void EndGroupMove()
    {
        var g = _movingGroup;
        _movingGroup = null;           // first: releasing capture re-sends a move, which must find no move in progress
        _autoScroll?.Stop();
        if (g != null) g.IsMoving = false;
        if (Mouse.Captured == Root) Mouse.Capture(null);
        if (g != null) SaveTiles();
    }

    void OnTileDown(object s, MouseButtonEventArgs e)
    {
        _pressedEl = (FrameworkElement)s;
        _pressed = TileOf(s);
        _downPos = e.GetPosition(Root);
        _grab = e.GetPosition(_pressedEl);
        Mouse.Capture(Root, CaptureMode.SubTree);   // keep receiving moves even outside the tile
    }

    /// <summary>A press on a list row: remembered, so that only a release on that same row acts on it (OnAppClick), and so that moving the mouse can turn it into a drag.</summary>
    void OnAppDown(object s, MouseButtonEventArgs e)
    {
        _pressRow = RowAt(e.OriginalSource);
        // A Control Panel entry cannot be pinned, so it cannot be dragged to the tiles either.
        _listApp = _pressRow?.App is { IsControlPanel: false } app ? app : null;
        _downPos = e.GetPosition(Root);
    }

    bool Moved(Point pt) =>
        Math.Abs(pt.X - _downPos.X) >= SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(pt.Y - _downPos.Y) >= SystemParameters.MinimumVerticalDragDistance;

    void OnRootMove(object s, MouseEventArgs e)
    {
        var pt = e.GetPosition(Root);
        if (_movingGroup != null)
        {
            if (e.LeftButton != MouseButtonState.Pressed) EndGroupMove(); else MoveGroup(e.GetPosition(Groups));
            return;
        }
        if (!_drag)
        {
            if (_pressed != null)
            {
                if (e.LeftButton != MouseButtonState.Pressed) { Release(); return; }
                if (!Moved(pt)) return;
                BeginDrag();
            }
            else if (_listApp != null)
            {
                if (e.LeftButton != MouseButtonState.Pressed) { _listApp = null; return; }
                if (!Moved(pt)) return;
                BeginAppDrag();
            }
            else return;
        }
        UpdateDrag(pt);
    }

    void OnRootUp(object s, MouseButtonEventArgs e)
    {
        if (_movingGroup != null) { EndGroupMove(); return; }
        _listApp = null;
        _pressRow = null;   // the press is over, wherever it was let go (a drag's drop included)
        if (_drag) { EndDrag(); return; }
        if (_pressed == null) return;

        var tile = _pressed; var el = _pressedEl; var pt = e.GetPosition(Root);
        Release();
        // A plain click launches (a folder tile opens or closes), as long as the button came up over the tile it went down on.
        if (el != null && new Rect(el.TranslatePoint(new Point(), Root), el.RenderSize).Contains(pt))
        {
            if (tile.IsFolder) ToggleTileFolder(tile); else LaunchApp(tile.App);
        }
    }

    void Release()
    {
        _pressed = null; _pressedEl = null;   // first: letting go of the mouse re-sends a move, which must find nothing pressed
        if (Mouse.Captured == Root) Mouse.Capture(null);
    }

    void BeginDrag()
    {
        _dragFolderTile = FolderTileOf(_pressed!);   // a tile dragged out of an open folder leaves it once it reaches the group
        StartDrag(_pressed!, GroupOf(_pressed!));
    }

    /// <summary>A list row is being dragged: an existing tile for that app moves; otherwise a new medium tile is born.</summary>
    void BeginAppDrag()
    {
        var app = _listApp!; _listApp = null;
        var existing = AppTiles().FirstOrDefault(t => t.App.Path.Equals(app.Path, StringComparison.OrdinalIgnoreCase));
        Tile tile; TileGroup? from = null;
        if (existing != null) { tile = existing; from = GroupOf(existing); _dragFolderTile = FolderTileOf(existing); }
        else { tile = new Tile { App = app, Size = "M" }; _appDrag = true; }
        _grab = new Point(tile.Width / 2, tile.Height / 2);   // the ghost hangs centred under the cursor
        StartDrag(tile, from);
    }

    void StartDrag(Tile tile, TileGroup? from)
    {
        if (tile.IsFolder && from != null && from.OpenFolder == tile) CloseFolder(from);   // a folder travels closed
        _dragTile = tile;
        _dragGroup = from;
        _ghost = BuildGhost(tile);
        Canvas.SetLeft(_ghost, _downPos.X - _grab.X);
        Canvas.SetTop(_ghost, _downPos.Y - _grab.Y);
        DragCanvas.Children.Add(_ghost);
        tile.IsDragging = true;
        _lastShuffle = DateTime.MinValue;
        foreach (var g in _groups) g.ShowZone = true;
        EndZone.BeginAnimation(HeightProperty, new DoubleAnimation(46, TimeSpan.FromMilliseconds(180)));
        EndZoneRect.Opacity = 1;

        // Last, once everything above is in place: taking capture can re-dispatch a mouse move synchronously,
        // and that move must find a complete drag to work with.
        _drag = true;
        Mouse.Capture(Root, CaptureMode.Element);   // nothing else gets mouse-over while something is being dragged
    }

    /// <summary>A full-strength copy of the tile that travels with the cursor; the tile's own slot is an empty gap.</summary>
    Border BuildGhost(Tile tile)
    {
        var body = new Grid();
        if (tile.IsFolder)
        {
            // A folder: its small icons, as on the tile.
            var icons = new WrapPanel { Width = tile.PreviewWidth, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                                        Margin = tile.Size == "S" ? new Thickness(0) : new Thickness(5, 5, 0, 0) };
            foreach (var icon in tile.Preview)
                icons.Children.Add(new Image { Source = icon, Width = tile.PreviewIcon, Height = tile.PreviewIcon, Margin = new Thickness(3) });
            body.Children.Add(icons);
        }
        else body.Children.Add(new Image
        {
            Source = tile.Icon, Width = tile.IconSize, Height = tile.IconSize,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = tile.ShowLabel ? new Thickness(0, 0, 0, 14) : new Thickness(0),
        });
        if (tile.ShowLabel)
            body.Children.Add(new TextBlock
            {
                Text = tile.Name, Foreground = (Brush)FindResource("TileFg"), FontSize = 12, Margin = new Thickness(8, 0, 6, 6),
                VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis,
            });
        return new Border
        {
            Width = tile.Width, Height = tile.Height, Background = (Brush)FindResource("TileBrush"),
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(2), Child = body, IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5, Color = Colors.Black },
        };
    }

    /// <summary>The size most tiles in <paramref name="g"/> use (medium when empty or tied), for a tile joining it.</summary>
    static string DominantSize(TileGroup g) =>
        g.Tiles.GroupBy(t => t.Size).OrderByDescending(x => x.Count()).ThenBy(x => x.Key == "M" ? 0 : 1)
               .Select(x => x.Key).FirstOrDefault() ?? "M";

    /// <summary>Swaps the dragged (new) tile for one of another size, keeping the ghost centred under the cursor.</summary>
    Tile Resized(Tile tile, string size)
    {
        if (tile.Size == size) return tile;
        var t = tile.WithSize(size);
        t.IsDragging = true;
        _dragTile = t;
        if (_ghost != null) DragCanvas.Children.Remove(_ghost);
        _ghost = BuildGhost(t);
        DragCanvas.Children.Add(_ghost);
        _grab = new Point(t.Width / 2, t.Height / 2);
        Canvas.SetLeft(_ghost, _lastPt.X - _grab.X);
        Canvas.SetTop(_ghost, _lastPt.Y - _grab.Y);
        return t;
    }

    /// <summary>Where the ghost's centre is, in the Start menu's coordinates, for a cursor at <paramref name="pt"/>.</summary>
    Point GhostCentre(Point pt) => new(pt.X - _grab.X + _dragTile!.Width / 2, pt.Y - _grab.Y + _dragTile.Height / 2);

    void UpdateDrag(Point pt)
    {
        if (_ghost == null || _dragTile == null) return;
        // The whole window must stay captured for the drag: if anything took the mouse (the list under the ghost
        // started highlighting rows and caught the release), take it back - but only while the button is still held.
        // (Releasing capture at the drop re-sends a move; re-taking it then left the window holding the mouse, and
        // the Start menu and taskbar stopped responding to clicks.) Capturing re-sends this move.
        if (Mouse.Captured != Root && Mouse.LeftButton == MouseButtonState.Pressed)
        {
            Mouse.Capture(Root, CaptureMode.Element);
            if (Mouse.Captured == Root) return;
        }
        _lastPt = pt;
        Canvas.SetLeft(_ghost, pt.X - _grab.X);
        Canvas.SetTop(_ghost, pt.Y - _grab.Y);

        UpdateAutoScroll(pt);

        // Everything below goes by where the ghost is, not where the cursor happens to hold it.
        var centre = GhostCentre(pt);
        var p = Root.TranslatePoint(centre, TilesArea);
        _overTiles = p.X >= 0 && p.Y >= 0 && p.X <= TilesArea.ActualWidth && p.Y <= TilesArea.ActualHeight;
        var lp = Root.TranslatePoint(centre, Apps);
        _overList = !_overTiles && !_appDrag && lp.X >= 0 && lp.Y >= 0 && lp.X <= Apps.ActualWidth && lp.Y <= Apps.ActualHeight;
        _ghost.Opacity = _overList ? 0.55 : 1;   // a pinned tile held over the list fades: letting go unpins it
        if (!_overTiles)
        {
            SetZone(null, false);
            ClearFolderTarget();
            // A new pin carried back out of the tile area leaves the group it had joined.
            if (_appDrag && _dragGroup != null && _dragTile != null) { _dragGroup.Tiles.Remove(_dragTile); _dragGroup = null; }
            return;
        }

        TileGroup? group = null, zone = null;
        bool zoneEnd = false, overBand = false;
        for (var d = VisualTreeHelper.HitTest(TilesArea, p)?.VisualHit; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is FrameworkElement fe)
                switch (fe.Tag as string)
                {
                    case "zone": zone ??= fe.DataContext as TileGroup; break;
                    case "zoneEnd": zoneEnd = true; break;
                    case "group": group ??= fe.DataContext as TileGroup; break;
                    case "band": overBand = true; break;
                }

        if (zone != null || zoneEnd) { ClearFolderTarget(); SetZone(zone, zoneEnd); return; }
        if (overBand) { ClearFolderTarget(); SetZone(null, false); return; }   // over an open folder's tiles: nothing moves
        // Anywhere in the empty part of the tile area below the last group starts a new group there, as in
        // Windows 10, not just the dotted slot itself.
        if (group == null && p.Y > Groups.TranslatePoint(new Point(0, Groups.ActualHeight), TilesArea).Y) { ClearFolderTarget(); SetZone(null, true); return; }
        SetZone(null, false);
        if (group == null) { ClearFolderTarget(); return; }
        // A tile carried out of a folder leaves it as soon as it reaches the group's tiles; the layout settles first.
        if (_dragFolderTile != null && _dragTile != null && FolderTileOf(_dragTile) == _dragFolderTile)
        {
            TakeOut(_dragTile, _dragFolderTile);
            _dragFolderTile = null;
            _lastShuffle = DateTime.Now;
            RetryShuffleLater();
            return;
        }
        Shuffle(group, centre);
    }

    // ----- dropping a tile onto another makes a folder -----

    Tile? _dragFolderTile;      // the folder the dragged tile came out of (until it leaves it)
    Tile? _folderTarget;        // the tile the dragged one is resting on
    DispatcherTimer? _folderDwell;

    /// <summary>The dragged tile rests on the middle of <paramref name="target"/>: after a moment the target lights up, and
    /// letting go then puts both in one folder (or the dragged tile into the target folder).</summary>
    void HoverFolderTarget(Tile target)
    {
        if (_folderTarget == target) return;
        ClearFolderTarget();
        _folderTarget = target;
        if (_folderDwell == null)
        {
            _folderDwell = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _folderDwell.Tick += (_, _) => { _folderDwell.Stop(); if (_drag && _folderTarget != null) _folderTarget.IsFolderTarget = true; };
        }
        _folderDwell.Stop();
        _folderDwell.Start();
    }

    void ClearFolderTarget()
    {
        _folderDwell?.Stop();
        if (_folderTarget != null) _folderTarget.IsFolderTarget = false;
        _folderTarget = null;
    }

    /// <summary>Takes the dragged tile out of wherever it is: its group, or the folder it was dragged out of.</summary>
    void Detach(Tile tile)
    {
        if (GroupOf(tile) is { } g) g.Tiles.Remove(tile);
        else if (FolderTileOf(tile) is { } f) TakeOut(tile, f);
    }

    // ----- scrolling the tiles while dragging: with many groups the place to drop may be out of view -----

    DispatcherTimer? _autoScroll;
    double _scrollStep;

    /// <summary>Near the top or bottom edge of the tile area the tiles scroll (faster the closer the cursor is).</summary>
    void UpdateAutoScroll(Point cursor)
    {
        const double edge = 56;
        var c = Root.TranslatePoint(cursor, TilesArea);
        double h = TilesArea.ActualHeight;
        bool inColumn = c.X >= 0 && c.X <= TilesArea.ActualWidth;
        double step = !inColumn ? 0 : c.Y < edge ? -(edge - Math.Max(c.Y, 0)) : c.Y > h - edge ? Math.Min(c.Y, h) - (h - edge) : 0;
        _scrollStep = step * 0.35;   // up to ~20 px every 30 ms
        if (_scrollStep == 0) { _autoScroll?.Stop(); return; }
        if (_autoScroll == null)
        {
            _autoScroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _autoScroll.Tick += (_, _) =>
            {
                if (!_drag && _movingGroup == null) { _autoScroll!.Stop(); return; }
                double before = TilesArea.VerticalOffset;
                TilesArea.ScrollToVerticalOffset(before + _scrollStep);
                TilesArea.UpdateLayout();
                if (TilesArea.VerticalOffset == before) { _autoScroll!.Stop(); return; }   // at the end already
                if (_drag) UpdateDrag(_lastPt); else MoveGroup(Mouse.GetPosition(Groups));
            };
        }
        if (!_autoScroll.IsEnabled) _autoScroll.Start();
    }

    /// <summary>The wheel scrolls the tiles during a drag too (the mouse is captured, so it would otherwise do nothing).</summary>
    void OnRootWheel(object s, MouseWheelEventArgs e)
    {
        if (!_drag) return;
        TilesArea.ScrollToVerticalOffset(TilesArea.VerticalOffset - e.Delta * 0.6);
        TilesArea.UpdateLayout();
        UpdateDrag(_lastPt);
        e.Handled = true;
    }

    void SetZone(TileGroup? g, bool end)
    {
        foreach (var grp in _groups) grp.ZoneActive = grp == g;
        EndZoneRect.Fill = end ? (Brush)FindResource("Hover") : Brushes.Transparent;
        _zoneGroup = g; _zoneEnd = end;
    }

    /// <summary>
    /// Moves the dragged tile to the slot under the ghost's centre within <paramref name="group"/>; the others slide
    /// aside. A swap needs the centre well inside another tile's slot (a dead band around every edge), and swaps are
    /// spaced out so each slide can finish: a slow drag never flickers back and forth.
    /// </summary>
    void Shuffle(TileGroup group, Point centre)
    {
        var tile = _dragTile!;
        var panel = group.Panel;
        if (panel == null || panel.Count != group.Tiles.Count) return;   // layout hasn't caught up yet

        const double band = 10;
        var q = Root.TranslatePoint(centre, panel);
        int from = group.Tiles.IndexOf(tile);   // -1 when the tile is coming from another group
        int nearest = 0; bool exact = false, after = false;
        if (group.Tiles.Count > 0)
        {
            double best = double.MaxValue;
            for (int i = 0; i < panel.Count; i++)
            {
                var r = panel.RectOf(i);
                if (i == from ? r.Contains(q) : Within(r, q, band)) { nearest = i; exact = true; break; }
                double dx = Math.Max(Math.Max(r.Left - q.X, 0), q.X - r.Right), dy = Math.Max(Math.Max(r.Top - q.Y, 0), q.Y - r.Bottom);
                if (dx * dx + dy * dy < best) { best = dx * dx + dy * dy; nearest = i; }
            }
        }

        // Resting on the middle of another tile (well away from its edges) does not move anything: letting go there
        // makes a folder, as in Windows 10. Near a tile's edges the tiles make way as before. Folders do not nest.
        if (exact && nearest != from && !tile.IsFolder)
        {
            var r = panel.RectOf(nearest);
            if (Within(r, q, Math.Min(r.Width, r.Height) * 0.3)) { HoverFolderTarget(group.Tiles[nearest]); return; }
        }
        ClearFolderTarget();

        if ((DateTime.Now - _lastShuffle).TotalMilliseconds < 140) { RetryShuffleLater(); return; }
        if (group.Tiles.Count > 0)
        {
            if (!exact)
            {
                var r = panel.RectOf(nearest);
                if (Within(r, q, -band)) return;   // on a slot's edge or in the gap beside it: hold still
                after = q.Y > r.Bottom || (q.Y >= r.Top && q.X > r.Right);
            }
            if (nearest == from) return;   // hovering its own slot
        }

        // Over a tile: go before it while the ghost's centre is left of the tile's midpoint, after it once past.
        // That stays stable whatever the two sizes are, because after a swap the centre is over its own slot.
        if (exact) { var r = panel.RectOf(nearest); after = q.X > r.Left + r.Width / 2; }
        int p0 = nearest + (after ? 1 : 0);
        if (from >= 0)
        {
            int final = from < p0 ? p0 - 1 : p0;
            if (final == from) return;
            group.Tiles.Move(from, final);
        }
        else
        {
            _dragGroup?.Tiles.Remove(tile);
            if (_appDrag) tile = Resized(tile, DominantSize(group));   // a new pin takes the size its group uses
            group.Tiles.Insert(Math.Min(p0, group.Tiles.Count), tile);
            _dragGroup = group;
        }
        _lastShuffle = DateTime.Now;
    }

    /// <summary>The mouse may be resting when the cooldown ends, so look at where the ghost is once more then.</summary>
    void RetryShuffleLater()
    {
        _shuffleRetry ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _shuffleRetry.Tick -= OnShuffleRetry; _shuffleRetry.Tick += OnShuffleRetry;
        _shuffleRetry.Stop(); _shuffleRetry.Start();
    }

    void OnShuffleRetry(object? s, EventArgs e)
    {
        _shuffleRetry!.Stop();
        if (_drag) UpdateDrag(_lastPt);
    }

    /// <summary>True when <paramref name="p"/> lies inside <paramref name="r"/> shrunk by <paramref name="inset"/> on every side.</summary>
    static bool Within(Rect r, Point p, double inset) =>
        p.X >= r.Left + inset && p.X <= r.Right - inset && p.Y >= r.Top + inset && p.Y <= r.Bottom - inset;

    void EndDrag()
    {
        var tile = _dragTile!; var ghost = _ghost!;
        void FadeGhost()
        {
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
            fade.Completed += (_, _) => DragCanvas.Children.Remove(ghost);
            ghost.BeginAnimation(OpacityProperty, fade);
        }
        if (_folderTarget is { IsFolderTarget: true } target && target != _dragFolderTile && target != tile)
        {
            // Let go on a lit tile: both go into one folder (or the tile into that folder).
            ClearFolderTarget();
            Detach(tile);
            tile.IsDragging = false;
            if (GroupOf(target) != null) JoinFolder(target, tile);
            EndDragVisuals();
            SaveTiles();
            FadeGhost();
            return;
        }
        ClearFolderTarget();
        if (_overList)
        {
            // Dropped on the app list: unpin. The ghost fades out where it was let go.
            Detach(tile);
            EndDragVisuals();
            SaveTiles();   // now, not after the fade: the menu may close before an animation ends
            FadeGhost();
            return;
        }
        if (_zoneGroup != null || _zoneEnd)
        {
            Detach(tile);
            var ng = new TileGroup();
            ng.Tiles.Add(tile);
            _groups.Insert(_zoneEnd ? _groups.Count : _groups.IndexOf(_zoneGroup!), ng);
        }
        else if (_appDrag && _overTiles && GroupOf(tile) == null)
        {
            // Dropped on the tile area but on no group (there may be none yet): start one with it.
            var ng = new TileGroup();
            ng.Tiles.Add(tile);
            _groups.Add(ng);
        }
        EndDragVisuals();

        // Glide the ghost into the tile's final slot, then reveal the real tile.
        _landing.Add((tile, ghost));
        Dispatcher.BeginInvoke(() =>
        {
            UpdateLayout();
            var slot = _groups.Select(g => g.Panel).Where(pn => pn != null)
                              .SelectMany(pn => pn!.Children.Cast<FrameworkElement>()).FirstOrDefault(c => c.DataContext == tile);
            if (slot == null) { FinishDrag(tile, ghost); return; }
            var dest = slot.TranslatePoint(new Point(), Root);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(170);
            var ay = new DoubleAnimation(Canvas.GetTop(ghost), dest.Y, dur) { EasingFunction = ease };
            ay.Completed += (_, _) => FinishDrag(tile, ghost);
            ghost.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(Canvas.GetLeft(ghost), dest.X, dur) { EasingFunction = ease });
            ghost.BeginAnimation(Canvas.TopProperty, ay);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Common teardown: capture, drop slots, empty groups.</summary>
    void EndDragVisuals()
    {
        // The drag is over BEFORE the mouse is let go: releasing capture re-sends a mouse move, which must not find
        // a drag still in progress.
        _drag = false;
        _shuffleRetry?.Stop();
        _autoScroll?.Stop();
        ClearFolderTarget();
        Release();
        _dragTile = null; _dragGroup = null; _ghost = null; _appDrag = false; _overTiles = false; _overList = false; _listApp = null;
        _dragFolderTile = null;
        _dragEndedAt = DateTime.Now;
        SetZone(null, false);
        foreach (var g in _groups) g.ShowZone = false;
        EndZone.BeginAnimation(HeightProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(150)));
        EndZoneRect.Opacity = 0;
        foreach (var g in _groups.Where(g => g.Tiles.Count == 0).ToList()) _groups.Remove(g);
    }

    void FinishDrag(Tile tile, UIElement ghost)
    {
        if (_landing.RemoveAll(l => l.Tile == tile && l.Ghost == ghost) == 0 && !DragCanvas.Children.Contains(ghost)) return;   // done already
        DragCanvas.Children.Remove(ghost);
        tile.IsDragging = false;
        SaveTiles();
    }

    void CancelDrag()
    {
        var tile = _dragTile; var ghost = _ghost;
        if (_appDrag && tile != null) GroupOf(tile)?.Tiles.Remove(tile);   // an unfinished new pin is simply dropped
        EndDragVisuals();
        if (ghost != null) DragCanvas.Children.Remove(ghost);
        if (tile != null) tile.IsDragging = false;
        SaveTiles();
    }

    void OnTileRightClick(object s, MouseButtonEventArgs e)
    {
        var t = TileOf(s);
        var m = new ContextMenu();
        m.Items.Add(MenuItemFor(t.IsFolder ? "Unpin folder from Start" : "Unpin from Start", () => RemoveTile(t)));
        if (!t.IsFolder && TaskbarPinEntry(t.App) is { } tp) m.Items.Add(tp);
        var resize = new MenuItem { Header = "Resize" };
        foreach (var (label, code) in new[] { ("Small", "S"), ("Medium", "M"), ("Wide", "W"), ("Large", "L") })
        {
            var mi = MenuItemFor(label, () =>
            {
                // In its group or inside a folder; a folder tile keeps its contents (and stays open if it was).
                if (HomeOf(t) is not { } home) return;
                int i = home.IndexOf(t);
                if (i < 0) return;
                var resized = t.WithSize(code);
                var g = GroupOf(t);
                bool wasOpen = g?.OpenFolder == t;
                if (wasOpen) CloseFolder(g!);
                home[i] = resized;
                if (wasOpen) ToggleTileFolder(resized);
                SaveTiles();
            });
            mi.IsChecked = t.Size == code;
            resize.Items.Add(mi);
        }
        m.Items.Add(resize);
        if (t.IsFolder) { OpenPopup(m); e.Handled = true; return; }   // nothing below applies to a folder
        m.Items.Add(new Separator());
        if (!t.App.IsStore)
        {
            m.Items.Add(MenuItemFor("Run as administrator", () => RunAsAdmin(t.App)));
            m.Items.Add(MenuItemFor("Open file location", () => OpenLocation(t.App)));
            m.Items.Add(MenuItemFor("Properties", () => ShowProperties(t.App)));
            m.Items.Add(new Separator());
        }
        m.Items.Add(MenuItemFor("Uninstall", () => OpenSettings("ms-settings:appsfeatures")));
        OpenPopup(m);
        e.Handled = true;
    }
}

