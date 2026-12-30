using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Antarc;

public partial class BrowserWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // These always belong to the browser, so a page can't trap you. Every other shortcut goes to the page first.
    static readonly HashSet<string> Reserved =
    [
        "newTab", "closeTab", "reopenTab", "nextTab", "previousTab", "lastTab", "tab1", "tab2", "tab3", "tab4", "tab5", "tab6", "tab7", "tab8",
        "newWindow", "privateWindow", "closeWindow", "reopenWindow", "quit", "fullscreen", "hideBar"
    ];

    public readonly bool IsPrivate;
    public DateTime LastUsed { get; private set; } = DateTime.UtcNow;
    readonly ObservableCollection<Tab> tabs = [];
    readonly Stack<(string Url, int Index)> closedTabs = new();
    Tab? active, previous;

    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    readonly DispatcherTimer answerTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer memoryTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    string? waitingCommand; // sent to the page, waiting to hear whether the page used it
    Tab? waitingTab;

    bool barHidden, barPeek, fullscreen, pageFullscreen;
    WindowState stateBefore;
    WindowChrome? chromeBefore;
    bool fitQueued;
    readonly System.Windows.Media.Effects.Effect? dropShadow;

    public BrowserWindow(bool isPrivate, List<string> urls, SavedWindow? saved = null)
    {
        IsPrivate = isPrivate;
        InitializeComponent();
        Width = Math.Max(MinWidth, Math.Min(Settings.Current.Width, SystemParameters.WorkArea.Width));
        Height = Math.Max(MinHeight, Math.Min(Settings.Current.Height, SystemParameters.WorkArea.Height));
        WindowStartupLocation = Application.Current.Windows.Count <= 1 ? WindowStartupLocation.CenterScreen : WindowStartupLocation.Manual;
        if (Settings.Current.Maximized) WindowState = WindowState.Maximized;

        TabStrip.ItemsSource = tabs;
        FillBlank();
        UpdateToolTips();

        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ToastPopup.IsOpen = false; };
        answerTimer.Tick += (_, _) => PageAnswered(waitingTab, false); // no answer: PDFs and error pages can't reply
        memoryTimer.Tick += (_, _) =>
        {
            foreach (var t in tabs) if (!t.IsActive && !t.IsAudible && DateTime.UtcNow - t.LastActive > TimeSpan.FromMinutes(5)) t.SetLowMemory(true);
        };
        memoryTimer.Start();

        Root.LayoutUpdated += (_, _) => { if (!fitQueued) { fitQueued = true; Dispatcher.BeginInvoke(() => { fitQueued = false; FitWindow(); }, DispatcherPriority.Loaded); } };
        StateChanged += (_, _) => FitWindow();
        LocationChanged += (_, _) => { ToastPopup.IsOpen = false; CloseDrop(); };
        Activated += (_, _) => { LastUsed = DateTime.UtcNow; if (Prefs.Visibility == Visibility.Visible) FillDefault(); }; // you may be back from Windows' settings
        Deactivated += (_, _) => CloseDrop();
        App.ThemeChanged += ApplyTheme;
        App.SettingsChanged += ApplySettings;
        AddressFrame.SizeChanged += (_, _) => UpdateAddress();
        dropShadow = DropSheet.Effect;
        DropList.Opened += (_, _) => { BlankText.Opacity = 0; DressSheet(DropSheet, Border.BackgroundProperty); };
        DropList.Closed += (_, _) => BlankText.Opacity = 1;
        SourceInitialized += (_, _) =>
        {
            ApplyFrameColor();
            ApplyGlass();
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!.AddHook((IntPtr h, int message, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (message == 0x47) Dispatcher.BeginInvoke(FitWindow, DispatcherPriority.Loaded); // WM_WINDOWPOSCHANGED: the frame may have changed size
                return IntPtr.Zero;
            });
        };

        ShowUpdate();
        if (!IsPrivate) tabs.CollectionChanged += (_, _) => App.TabsChanged();
        if (saved != null) AddSaved(saved, urls.Count == 0);
        else if (urls.Count == 0) NewTab();
        for (var i = 0; i < urls.Count; i++) NewTab(urls[i], i > 0);
    }

    void ApplyFrameColor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dark = App.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
        UpdateAddress();
    }

    static bool IsGlass => Glass.SeeThrough;

    int glassState = -1;

    void ApplyGlass()
    {
        var state = !IsGlass ? Glass.Solid : Settings.Current.Glass.Blur ? Glass.Blurred : Glass.Clear;
        if (state == glassState) return; // moving a slider only changes colours
        glassState = state;
        Glass.Set(this, state);
        if (IsGlass) Background = Brushes.Transparent; else SetResourceReference(BackgroundProperty, "Frame");
        // The blur fills the whole list window, so there's no room for a drawn shadow around it.
        DropSheet.Margin = IsGlass ? new Thickness(0) : new Thickness(0, 0, 12, 14);
        DropSheet.Effect = IsGlass ? null : dropShadow;
    }

    /// <summary>
    /// Menus and the address list are the same glass as the window. Over a website or other text they are frosted instead,
    /// and never clearer than designed, because text over text can't be read.
    /// </summary>
    void DressSheet(FrameworkElement sheet, DependencyProperty background)
    {
        if (!IsGlass) return;
        var website = active is { Started: true } && !Covered;
        var text = Covered ? (FrameworkElement)(Prefs.Visibility == Visibility.Visible ? Prefs : Help).Content : BlankText;
        var over = !website && Overlap(sheet, text);
        if (over && !Covered) { BlankText.Opacity = 0; over = false; } // the hints on an empty tab step aside
        var frosted = website || over;
        sheet.SetResourceReference(background, frosted ? "Sheet" : "Frame");
        Glass.Set(sheet, frosted || Settings.Current.Glass.Blur ? Glass.Blurred : Glass.Clear, true);
    }

    static bool Overlap(FrameworkElement a, FrameworkElement b)
    {
        static Rect Place(FrameworkElement e) => new(e.PointToScreen(new Point()), e.PointToScreen(new Point(e.ActualWidth, e.ActualHeight)));
        return PresentationSource.FromVisual(a) != null && PresentationSource.FromVisual(b) != null && Place(a).IntersectsWith(Place(b));
    }

    void ApplyTheme()
    {
        ApplyFrameColor();
        ApplyGlass();
        foreach (var t in tabs) t.ApplyColorScheme();
    }

    public void ShowBookmark() => UpdateBar();

    // ---- Updates of Antarc itself ----

    public void ShowUpdate()
    {
        var step = Updater.Step;
        UpdateButton.Visibility = step == UpdateStep.None ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.Content = step switch { UpdateStep.Available => "Update available", UpdateStep.Downloading => $"Downloading {Updater.Percent}%", _ => "Restart to update" };
        UpdateButton.ToolTip = step switch
        {
            UpdateStep.Available => Updater.CanInstall ? $"Download Antarc {Updater.Found}" : $"Get Antarc {Updater.Found}",
            UpdateStep.Ready => "Closes Antarc, updates it and opens your tabs again",
            _ => null
        };
        UpdateCheck.Content = step switch { UpdateStep.None => "Check for updates", UpdateStep.Available => "Download update", UpdateStep.Downloading => "Downloading...", _ => "Restart to update" };
        UpdateCheck.IsEnabled = step != UpdateStep.Downloading;
        UpdateNote.Text = step switch
        {
            UpdateStep.None => $"You have Antarc {Updater.Current}. Antarc looks for a new version every day.",
            UpdateStep.Available => $"Antarc {Updater.Found} is available. You have {Updater.Current}.",
            UpdateStep.Downloading => $"Downloading Antarc {Updater.Found}: {Updater.Percent}%",
            _ => $"Antarc {Updater.Found} is ready. Antarc closes, updates and opens your tabs again."
        };
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Updater.Step == UpdateStep.None) { Toast(await Updater.CheckAsync() ? $"Antarc {Updater.Found} is available" : "You have the newest version"); return; }
            if (Updater.Step == UpdateStep.Downloading) return;
            if (!Updater.CanInstall) { CloseCover(); NewTab(Updater.Page); return; }
            if (Updater.Step == UpdateStep.Available) { await Updater.DownloadAsync(); return; }
        }
        catch (Exception x) when (Updater.IsOffline(x)) { Toast("Couldn't reach GitHub. Check your internet connection and try again."); return; }
        catch (Exception x) when (x is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException) { App.Log("The update failed: " + x.Message); Toast("The update couldn't be downloaded. Try again later."); return; }

        if (!Updater.StillGood()) { Toast("The download was damaged. Download it again."); return; }
        if (Application.Current.Windows.OfType<BrowserWindow>().Any(w => w.IsPrivate) && !Confirm("Updating closes your private windows, and they won't open again. Update now?")) return;
        if (App.QuitToUpdate()) return;
        Toast("Windows blocked the update. Get it from this page instead.");
        CloseCover();
        NewTab(Updater.Page);
    }

    void ApplySettings()
    {
        UpdateBar();
        foreach (var t in tabs) t.ApplyPasswords();
        FillBlank();
        if (Prefs.Visibility == Visibility.Visible) FillPrefs();
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect4 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect4 Monitor, Work; public int Flags; }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [StructLayout(LayoutKind.Sequential)] struct Pixel { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out Rect4 rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref Pixel point);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    // The content should exactly fill what you can see. Windows hangs a maximised window over the screen edges, and WPF
    // shifts the content of a window with a custom frame, so measure where it really is and correct the difference.
    void FitWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || WindowState == WindowState.Minimized) return;
        var max = WindowState == WindowState.Maximized && chromeBefore == null;
        MaxButton.Content = max ? "\uE923" : "\uE922";
        if (PresentationSource.FromVisual(Root)?.CompositionTarget is not { } target) return;

        GetClientRect(hwnd, out var want);
        var at = new Pixel();
        ClientToScreen(hwnd, ref at);
        (want.Left, want.Top, want.Right, want.Bottom) = (at.X, at.Y, at.X + want.Right, at.Y + want.Bottom);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (max && GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info))
            (want.Left, want.Top, want.Right, want.Bottom) = (Math.Max(want.Left, info.Work.Left), Math.Max(want.Top, info.Work.Top), Math.Min(want.Right, info.Work.Right), Math.Min(want.Bottom, info.Work.Bottom));

        // Measured from the parent, which our own margin never moves, so this can't chase itself.
        if (VisualTreeHelper.GetParent(Root) is not FrameworkElement { ActualWidth: > 0 } frame) return;
        var start = frame.PointToScreen(new Point(0, 0));
        var end = frame.PointToScreen(new Point(frame.ActualWidth, frame.ActualHeight));
        var (x, y) = (target.TransformFromDevice.M11, target.TransformFromDevice.M22);
        var margin = new Thickness(Math.Round((want.Left - start.X) * x), Math.Round((want.Top - start.Y) * y),
            Math.Round((end.X - want.Right) * x), Math.Round((end.Y - want.Bottom) * y));
        if (margin != Root.Margin) Root.Margin = margin;
    }

    // ---- Tabs ----

    public Tab NewTab(string? url = null, bool background = false, Tab? opener = null, int? at = null)
    {
        var tab = Listen(new Tab(this, opener));
        var index = at ?? tabs.Count;
        if (at == null && opener != null && tabs.IndexOf(opener) is >= 0 and var i)
            for (index = i + 1; index < tabs.Count && tabs[index].Opener == opener;) index++;
        tabs.Insert(Math.Clamp(index, 0, tabs.Count), tab);
        if (url != null) tab.Go(url);
        else if (opener != null) tab.ExpectPage();
        if (!background || active == null) Select(tab);
        return tab;
    }

    Tab Listen(Tab tab)
    {
        tab.Changed += t => { t.RememberUrl(); if (t == active) UpdateBar(); if (!IsPrivate) App.TabsChanged(); };
        return tab;
    }

    void AddSaved(SavedWindow saved, bool select)
    {
        var first = tabs.Count;
        foreach (var t in saved.Tabs) tabs.Add(Listen(new Tab(this, null, t)));
        if (select) Select(tabs[first + saved.Active]);
    }

    public SavedWindow Snapshot()
    {
        var kept = tabs.Where(t => t.Page != null).ToList();
        return new(kept.Select(t => t.Save()).OfType<SavedTab>().ToList(), active == null ? 0 : Math.Max(0, kept.IndexOf(active)));
    }

    /// <summary>Reopens the tabs left from last time: the last window here, and any others in windows of their own.</summary>
    void ReopenLast()
    {
        var saved = Session.Take();
        if (saved.Count == 0) return;
        var empty = active is { Page: null, IsLoading: false } ? active : null;
        foreach (var w in saved.SkipLast(1)) new BrowserWindow(false, [], w).Show();
        AddSaved(saved[^1], true);
        if (empty != null) CloseTab(empty);
        Activate();
        App.OfferChanged();
    }

    bool CanReopenLast => !IsPrivate && Session.Waiting.Count > 0;

    public void Select(Tab tab)
    {
        if (tab == active) { if (!tab.Started) FocusAddress(); return; }
        CloseCover();
        CloseFind();
        if (active != null)
        {
            active.IsActive = false;
            active.LastActive = DateTime.UtcNow;
            active.View.Visibility = Visibility.Hidden;
            active.LeaveFullscreen();
            previous = active;
        }
        active = tab;
        if (pageFullscreen != tab.IsFullscreen) PageFullscreen(tab, tab.IsFullscreen); // another page must never stay without its address
        tab.IsActive = true;
        tab.Wake();
        tab.SetLowMemory(false);
        if (!IsPrivate) App.TabsChanged();
        ShowPage();
        UpdateBar();
        Dispatcher.BeginInvoke(() => (VisualTreeHelper.GetChildrenCount(TabStrip) > 0 ? FindPanel(TabStrip) : null)?.Reveal(tabs.IndexOf(tab)), DispatcherPriority.Loaded);
        if (tab.Started || tab.IsLoading) { CloseDrop(); FocusPage(); }
        else FocusAddress();
    }

    static TabPanel? FindPanel(DependencyObject o)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
        {
            var c = VisualTreeHelper.GetChild(o, i);
            if (c is TabPanel p || (p = FindPanel(c)!) != null) return p;
        }
        return null;
    }

    /// <summary>Settings or the list of shortcuts is showing over the page.</summary>
    bool Covered => Help.Visibility == Visibility.Visible || Prefs.Visibility == Visibility.Visible;

    void ShowPage()
    {
        if (active == null) return;
        var show = active.Started && !Covered;
        active.View.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        Blank.Visibility = active.Started || Covered ? Visibility.Collapsed : Visibility.Visible;
        if (Blank.Visibility == Visibility.Visible && !active.IsLoading && CanReopenLast) Session.Seen = true;
    }

    public void TabStarted(Tab tab)
    {
        if (tab != active) return;
        ShowPage();
        if (!Box.IsKeyboardFocused && !FindBox.IsKeyboardFocused && IsActive) FocusPage();
    }

    void FocusPage()
    {
        if (Covered) Keyboard.Focus(Help.Visibility == Visibility.Visible ? Help : Prefs);
        else if (active is { Started: true }) active.View.Focus();
        else Keyboard.Focus(Pages);
    }

    public void CloseTab(Tab tab, bool ask = true)
    {
        if (tab.Closed) return; // its window has gone already
        var index = tabs.IndexOf(tab);
        if (index < 0) return;
        if (ask && tab.HasDownloads && !Confirm("A download from this tab is still running. Close the tab and cancel it?")) return;
        if (tab.Page is { } url) closedTabs.Push((url, index));
        if (tabs.Count == 1) { tab.RememberUrl(); Close(); return; }

        if (tab == active)
            Select(tab.Opener is { Closed: false } o && tabs.Contains(o) && (index + 1 >= tabs.Count || tabs[index + 1].Opener != o) ? o
                : index + 1 < tabs.Count ? tabs[index + 1] : tabs[index - 1]);
        if (previous == tab) previous = null;
        tabs.Remove(tab);
        tab.Close();
    }

    void MoveTab(int to)
    {
        if (active == null) return;
        var from = tabs.IndexOf(active);
        to = Math.Clamp(to, 0, tabs.Count - 1);
        if (from != to) tabs.Move(from, to);
        FindPanel(TabStrip)?.Reveal(to);
    }

    void Step(int by) { if (active != null) Select(tabs[(tabs.IndexOf(active) + by + tabs.Count) % tabs.Count]); }

    Point dragStart;
    Tab? dragging;

    static Tab TabOf(object sender) => (Tab)((FrameworkElement)sender).DataContext;

    void Tab_Down(object sender, MouseButtonEventArgs e)
    {
        dragging = TabOf(sender);
        dragStart = e.GetPosition(TabStrip);
        Select(dragging);
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    void Tab_Move(object sender, MouseEventArgs e)
    {
        if (dragging == null || e.LeftButton != MouseButtonState.Pressed) return;
        var x = e.GetPosition(TabStrip).X;
        if (Math.Abs(x - dragStart.X) < 6) return;
        var width = ((FrameworkElement)sender).ActualWidth + 2;
        var from = tabs.IndexOf(dragging);
        var left = ((UIElement)sender).TranslatePoint(new Point(0, 0), TabStrip).X;
        var to = x < left ? from - 1 : x > left + width ? from + 1 : from;
        if (to != from && to >= 0 && to < tabs.Count) tabs.Move(from, to);
    }

    void Tab_Up(object sender, MouseButtonEventArgs e) { dragging = null; ((UIElement)sender).ReleaseMouseCapture(); }

    void Tab_AnyDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
       
        CloseTab(TabOf(sender));
        e.Handled = true;
    }

    void Tab_Menu(object sender, MouseButtonEventArgs e)
    {
        var tab = TabOf(sender);
        var menu = NewMenu();
        Item(menu, "Reload", "", () => { if (tab.Asleep) tab.Wake(); else tab.Core?.Reload(); });
        Item(menu, "Duplicate", "", () => Duplicate(tab));
        Item(menu, tab.IsMuted ? "Unmute" : "Mute", "", () => ToggleMute(tab));
        menu.Items.Add(new Separator());
        Item(menu, "Close", "", () => CloseTab(tab));
        Item(menu, "Close other tabs", "", () => CloseOthers(tab));
        Item(menu, "Reopen closed tab", Shortcuts.FirstKey("reopenTab"), () => Run("reopenTab"), closedTabs.Count > 0);
        OpenMenu(menu);
        e.Handled = true;
    }

    void TabClose_Click(object sender, RoutedEventArgs e) => CloseTab(TabOf(sender));
    void TabSound_Click(object sender, RoutedEventArgs e) => ToggleMute(TabOf(sender));
    static void ToggleMute(Tab tab) { if (tab.Core is { } c) c.IsMuted = !c.IsMuted; }
    void Duplicate(Tab tab) { if (tab.Page is { } url) NewTab(url, false, tab); else NewTab(); }

    void CloseOthers(Tab keep)
    {
        if (keep != active) Select(keep); // first, so closing the others doesn't load their neighbours
        foreach (var t in tabs.Where(t => t != keep).ToList()) CloseTab(t);
    }

    // ---- The bar ----

    void UpdateBar()
    {
        if (active == null) return;
        BackButton.IsEnabled = active.Core?.CanGoBack == true;
        ForwardButton.IsEnabled = active.Core?.CanGoForward == true;
        ReloadButton.Content = active.IsLoading ? "\uE711" : "\uE72C";
        ReloadButton.Tag = active.IsLoading ? "stop" : "reload";
        AutomationNames();
        var marked = Settings.Current.Bookmarks && active.Page is { } here && App.Library.IsBookmarked(here);
        StarButton.Visibility = Settings.Current.Bookmarks && active.Page != null ? Visibility.Visible : Visibility.Collapsed;
        StarButton.Content = marked ? "\uE735" : "\uE734";
        StarButton.SetResourceReference(ForegroundProperty, marked ? "Accent" : "Muted");
        var starText = marked ? "Remove this bookmark" : "Bookmark this page";
        StarButton.ToolTip = $"{starText}   {Shortcuts.FirstKey("bookmark")}";
        System.Windows.Automation.AutomationProperties.SetName(StarButton, starText);
        ShieldButton.Visibility = active.Started ? Visibility.Visible : Visibility.Collapsed;
        SearchIcon.Visibility = active.Started ? Visibility.Collapsed : Visibility.Visible;
        ShieldOff.Visibility = Settings.Current.AdBlock ? Visibility.Collapsed : Visibility.Visible;
        ShieldIcon.SetResourceReference(ForegroundProperty, Settings.Current.AdBlock ? "Accent" : "Muted");
        ShieldButton.ToolTip = $"Ad blocking is {(Settings.Current.AdBlock ? "on" : "off")}   {Shortcuts.FirstKey("adBlock")}";
        Title = active.Started ? $"{active.Title} - Antarc{(IsPrivate ? " (Private)" : "")}" : IsPrivate ? "Antarc (Private)" : "Antarc";
        UpdateAddress();
    }

    void AutomationNames() => System.Windows.Automation.AutomationProperties.SetName(ReloadButton, active?.IsLoading == true ? "Stop loading" : "Reload");

    void UpdateAddress()
    {
        if (active == null || Box.IsKeyboardFocused) return;
        var url = active.Url == "about:blank" && !active.Started ? "" : active.Url; // a page can write its own text on about:blank
        SetBox(url);
        Box.Opacity = 0;
        var (warning, host, rest) = Address.Pretty(url, active.HasBadCertificate);
        host = FitHost(warning, host);
        Shown.Inlines.Clear();
        if (warning.Length > 0) Shown.Inlines.Add(new Run(warning) { Foreground = (Brush)FindResource("Warn") });
        Shown.Inlines.Add(new Run(host));
        if (rest.Length > 0) Shown.Inlines.Add(new Run(rest) { Foreground = (Brush)FindResource("Muted") });
        Shown.Visibility = Visibility.Visible;
        Hint.Visibility = url.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Cuts a long name at the start. The end says whose site it is, and "accounts.google.com.something.evil.com" is counting on you not seeing it.</summary>
    string FitHost(string warning, string host)
    {
        if (AddressFrame.ActualWidth == 0) return host;
        var room = AddressFrame.ActualWidth - 32 - (StarButton.Visibility == Visibility.Visible ? 33 : 0) - 14;
        var probe = new TextBlock { FontSize = Shown.FontSize, FontFamily = Shown.FontFamily };
        double Width(string s) { probe.Text = warning + s; probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); return probe.DesiredSize.Width; }
        if (Width(host) <= room) return host;
        var (low, high) = (1, host.Length); // the most characters from the end that fit
        while (low < high) { var mid = (low + high + 1) / 2; if (Width("…" + host[^mid..]) <= room) low = mid; else high = mid - 1; }
        return "…" + host[^low..];
    }

    public void PageFullscreen(Tab tab, bool on)
    {
        if (tab != active && on) return;
        pageFullscreen = on;
        ApplyFullscreen();
        // Said by Antarc, so a page can't quietly fill the screen with a fake browser or Windows sign-in.
        if (on) Dispatcher.BeginInvoke(() => { if (pageFullscreen) Toast($"{Address.Pretty(tab.Url).Host} is full screen. Press Esc to leave."); }, DispatcherPriority.ApplicationIdle);
    }

    void ApplyFullscreen()
    {
        var on = fullscreen || pageFullscreen;
        if (on && chromeBefore == null)
        {
            stateBefore = WindowState;
            chromeBefore = WindowChrome.GetWindowChrome(this);
            WindowChrome.SetWindowChrome(this, null);
            WindowState = WindowState.Normal; // so maximising again covers the taskbar too
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else if (!on && chromeBefore != null)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = WindowState.Normal;
            WindowChrome.SetWindowChrome(this, chromeBefore);
            chromeBefore = null;
            WindowState = stateBefore;
        }
        FitWindow();
        ApplyBar();
    }

    void ApplyBar()
    {
        const double full = 84; // 44 for the tabs, 40 for the toolbar
        var hidden = (barHidden || fullscreen || pageFullscreen) && !barPeek && !Box.IsKeyboardFocused;
        Bar.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        Edge.Visibility = hidden ? Visibility.Visible : Visibility.Collapsed;
        BarRow.Height = new GridLength(!hidden ? full : pageFullscreen ? 0 : 3); // a thin edge brings the bar back
        if (WindowChrome.GetWindowChrome(this) is { IsFrozen: false } chrome) chrome.CaptionHeight = hidden ? 0 : full;
    }

    void Edge_Enter(object sender, MouseEventArgs e) { if (Bar.Visibility != Visibility.Visible) { barPeek = true; ApplyBar(); } }
    void Bar_Leave(object sender, MouseEventArgs e) { if (barPeek && !Bar.IsMouseOver) { barPeek = false; ApplyBar(); } }

    // ---- Address box and its list ----

    bool settingBox;
    string typed = "";

    void SetBox(string text) { settingBox = true; Box.Text = text; settingBox = false; }

    void FocusAddress(string? text = null)
    {
        barPeek = true;
        ApplyBar();
        Dispatcher.BeginInvoke(() =>
        {
            Activate();
            Box.Focus();
            Keyboard.Focus(Box);
            barPeek = false;
            if (text != null) { Box.Text = text; Box.CaretIndex = text.Length; ShowRows(text); }
            else Box.SelectAll();
        }, DispatcherPriority.Input);
    }

    void Address_Down(object sender, MouseButtonEventArgs e)
    {
        if (Box.IsKeyboardFocused || ShieldButton.IsMouseOver || StarButton.IsMouseOver) return;
        FocusAddress();
        e.Handled = true;
    }

    void Box_Focused(object sender, KeyboardFocusChangedEventArgs e)
    {
        Box.Opacity = 1;
        Shown.Visibility = Visibility.Collapsed;
        AddressRing.Visibility = Visibility.Visible;
        Hint.Visibility = Box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        typed = Box.Text;
    }

    void Box_Unfocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        CloseDrop();
        AddressRing.Visibility = Visibility.Collapsed;
        UpdateAddress();
        ApplyBar();
    }

    void Box_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Hint == null) return;
        if (Box.IsKeyboardFocused) Hint.Visibility = Box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (settingBox || !Box.IsKeyboardFocused) return;
        var text = Box.Text;
        var addedOne = text.Length == typed.Length + 1 && text.StartsWith(typed) || typed.Length > 0 && text.Length == 1;
        typed = text;
        if (addedOne && Box.CaretIndex == text.Length && App.Library.CompleteHost(text) is { } host && host.Length > text.Length)
        {
            SetBox(text + host[text.Length..]);
            Box.Select(text.Length, host.Length - text.Length);
        }
        ShowRows(text);
    }

    List<Row> RowsFor(string text)
    {
        if (text.Length > 0 && (text.Length == 1 || text[1] == ' '))
        {
            var rest = text[1..].Trim();
            switch (text[0])
            {
                case '^': return App.Library.FindHistory(rest, 500).Select(v => new Row(RowKind.History, v.Title.Length > 0 ? v.Title : Short(v.Url), $"{Short(v.Url)}   {When(v.Last)}", v.Url)).ToList();
                case '%': return TabRows(rest).ToList();
                case '*' when Settings.Current.Bookmarks: return App.Library.FindBookmarks(rest).Select(b => new Row(RowKind.Bookmark, b.Title.Length > 0 ? b.Title : Short(b.Url), Short(b.Url), b.Url)).ToList();
            }
        }
        var rows = new List<Row>();
        if (Address.Resolve(Box.Text) is not { } go) return rows;
        rows.Add(go.IsSearch ? new(RowKind.Search, Box.Text.Trim().TrimStart('?').Trim(), "Google Search", go.Url) : new(RowKind.Site, Box.Text.Trim(), "Open site", go.Url, null, go.AssumedHttps));
        if (text.Trim().Length > 1) rows.AddRange(TabRows(text).Where(r => r.Tab != active).Take(2));
        foreach (var s in App.Library.Suggest(text, 7))
            if (s.Url.TrimEnd('/') != go.Url.TrimEnd('/') && rows.All(r => r.Url != s.Url))
                rows.Add(new(s.Bookmarked ? RowKind.Bookmark : RowKind.History, s.Title.Length > 0 ? s.Title : Short(s.Url), Short(s.Url), s.Url));
        return rows;
    }

    IEnumerable<Row> TabRows(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tabs.Where(t => t.Page != null && words.All(w => t.Title.Contains(w, StringComparison.CurrentCultureIgnoreCase) || t.Url.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.IsActive ? DateTime.MinValue : t.LastActive).Select(t => new Row(RowKind.Tab, t.Title, "Switch to tab", t.Url, t));
    }

    static string Short(string url) { var (_, host, rest) = Address.Pretty(url); return Uri.UnescapeDataString(host + rest); }

    static string When(DateTime utc)
    {
        var t = utc.ToLocalTime();
        return t.Date == DateTime.Today ? t.ToString("t") : t.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : t.ToString("d");
    }

    void ShowRows(string text)
    {
        var rows = RowsFor(text);
        List.ItemsSource = rows;
        List.SelectedIndex = rows.Count > 0 ? 0 : -1;
        if (rows.Count > 0) List.ScrollIntoView(rows[0]);
        var listMode = text.Length > 0 && (text[0] is '^' or '%' || text[0] == '*' && Settings.Current.Bookmarks) && (text.Length == 1 || text[1] == ' ');
        DropNote.Text = !listMode ? "" : rows.Count > 0 ? text[0] == '%' ? "" : "Shift+Delete removes the selected line." :
            text.Length > 2 ? "Nothing matches." : text[0] switch
            {
                '^' => "No history yet.",
                '*' => $"No bookmarks yet. {Shortcuts.FirstKey("bookmark")} bookmarks the page you're on.",
                _ => "No pages are open."
            };
        DropNote.Visibility = DropNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ((FrameworkElement)DropList.Child).Width = AddressFrame.ActualWidth + DropSheet.Margin.Right;
        DropList.IsOpen = rows.Count > 0 || listMode;
    }

    void CloseDrop() => DropList.IsOpen = false;

    void Box_KeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Down or Key.Up when Keyboard.Modifiers == ModifierKeys.None:
                if (!DropList.IsOpen) ShowRows(Box.Text);
                else if (List.Items.Count > 0)
                {
                    List.SelectedIndex = (List.SelectedIndex + (key == Key.Down ? 1 : -1) + List.Items.Count) % List.Items.Count;
                    List.ScrollIntoView(List.SelectedItem);
                }
                e.Handled = true;
                break;
            case Key.Enter:
                var newTab = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
                if (Keyboard.Modifiers == ModifierKeys.Control && Box.Text.Trim() is { Length: > 0 } word && !word.Contains(' ') && !word.Contains('.'))
                    Open(new Row(RowKind.Site, "", "", $"https://www.{word}.com/"), false);
                else if (DropList.IsOpen && List.SelectedItem is Row row) Open(row, newTab);
                else if (Address.Resolve(Box.Text) is { } go) Open(new Row(RowKind.Site, "", "", go.Url, null, go.AssumedHttps), newTab);
                e.Handled = true;
                break;
            case Key.Escape:
                if (DropList.IsOpen) CloseDrop();
                else if (active != null) { SetBox(active.Url); FocusPage(); }
                e.Handled = true;
                break;
            case Key.Delete when Keyboard.Modifiers == ModifierKeys.Shift && DropList.IsOpen && List.SelectedItem is Row { CanRemove: true } r:
                Remove(r);
                e.Handled = true;
                break;
        }
    }

    void Open(Row row, bool newTab)
    {
        CloseDrop();
        if (row.Tab is { Closed: false } open) { FocusPageAfter(() => Select(open)); return; }
        if (newTab && active?.Started == true) { FocusPageAfter(() => NewTab(row.Url)); return; }
        var tab = active!;
        CloseCover();
        FocusPageAfter(() => tab.Go(row.Url, row.AssumedHttps));
    }

    // Leaves the address box first, so it shows the new address instead of keeping the typed text.
    void FocusPageAfter(Action act) { FocusPage(); act(); FocusPage(); }

    void Remove(Row row)
    {
        var at = List.SelectedIndex;
        if (row.Kind == RowKind.Bookmark) { App.Library.RemoveBookmark(row.Url); App.BookmarksChanged(); } else App.Library.RemoveVisit(row.Url);
        ShowRows(typed);
        List.SelectedIndex = Math.Min(Math.Max(at, 0), List.Items.Count - 1);
    }

    void List_Down(object sender, MouseButtonEventArgs e) { if (e.ChangedButton != MouseButton.Left) { if (RowAt(e) is { } r && e.ChangedButton == MouseButton.Middle) { NewTab(r.Url, true); } e.Handled = true; } }
    void List_Up(object sender, MouseButtonEventArgs e) { if (RowAt(e) is { } r && !InButton(e.OriginalSource)) Open(r, Keyboard.Modifiers == ModifierKeys.Control); }
    static Row? RowAt(MouseButtonEventArgs e) => (e.OriginalSource as FrameworkElement)?.DataContext as Row ?? (e.OriginalSource as FrameworkContentElement)?.DataContext as Row;
    static bool InButton(object source)
    {
        for (var o = source as DependencyObject; o != null; o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o)) if (o is Button) return true;
        return false;
    }
    void RowRemove_Click(object sender, RoutedEventArgs e) { if (((FrameworkElement)sender).DataContext is Row r) { List.SelectedItem = r; Remove(r); } }

    // ---- Shortcuts ----

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var id = Shortcuts.Find(new Chord(Keyboard.Modifiers, key));
        if (id == null) return;

        if (Keyboard.FocusedElement is TextBox)
        {
            if (key == Key.Escape && !HomeBox.IsKeyboardFocused || id is "moveTabStart" or "moveTabEnd") return; // editing keys
        }
        else if (active != null && e.OriginalSource == active.View)
        {
            if (id == "stop") { if (active.IsLoading || FindBar.Visibility == Visibility.Visible) Later(id); return; } // pages use Esc too
            // Alt and a letter would also press a link or button on pages with their own Alt keys, and after Ctrl+L you
            // start typing at once, so the browser takes those without asking the page.
            var mine = Reserved.Contains(id) || Keyboard.Modifiers == ModifierKeys.Alt && key is >= Key.A and <= Key.Z || id == "address" && key == Key.L;
            if (!mine)
            {
                (waitingCommand, waitingTab) = (id, active);
                answerTimer.Stop();
                answerTimer.Start();
                return;
            }
        }
        e.Handled = true;
        Later(id);
    }

    /// <summary>The page has had its chance with a shortcut. Runs it if the page didn't use it.</summary>
    public void PageAnswered(Tab? tab, bool used)
    {
        if (waitingCommand is not { } id || tab != waitingTab) return;
        answerTimer.Stop();
        waitingCommand = null;
        if (!used) Later(id);
    }

    void Later(string id) => Dispatcher.BeginInvoke(() => Run(id));

    void Command_Click(object sender, RoutedEventArgs e) => Run((string)((FrameworkElement)sender).Tag);

    public async void Run(string id)
    {
        try { await RunAsync(id); }
        catch (Exception e) { App.Log($"{id}: {e}"); Toast("That didn't work. Try again."); }
    }

    async Task RunAsync(string id)
    {
        if (active is not { Closed: false } tab) return;
        var core = tab.Core;
        switch (id)
        {
            case "address": FocusAddress(); break;
            case "back": if (core?.CanGoBack == true) core.GoBack(); break;
            case "forward": if (core?.CanGoForward == true) core.GoForward(); break;
            case "reload": if (tab.Started) core?.Reload(); break;
            case "hardReload": if (tab.Started && core != null) await core.CallDevToolsProtocolMethodAsync("Page.reload", """{"ignoreCache":true}"""); break;
            case "stop":
                if (Covered) CloseCover();
                else if (FindBar.Visibility == Visibility.Visible) { CloseFind(); FocusPage(); }
                else core?.Stop();
                break;
            case "home": tab.Go(Address.Resolve(Settings.Current.Home)?.Url ?? "https://www.google.com/"); FocusPage(); break;
            case "up": if (Address.Up(tab.Url) is { } up) tab.Go(up); break;
            case "openFile":
                var pick = new Microsoft.Win32.OpenFileDialog { Filter = "Web pages, PDFs and images|*.html;*.htm;*.pdf;*.svg;*.png;*.jpg;*.jpeg;*.gif;*.webp;*.txt|All files|*.*" };
                if (pick.ShowDialog(this) == true) { tab.Go(new Uri(pick.FileName).AbsoluteUri); FocusPage(); }
                break;

            case "newTab": NewTab(); break;
            case "closeTab": CloseTab(tab); break;
            case "reopenTab": if (closedTabs.TryPop(out var c)) NewTab(c.Url, at: c.Index); else if (CanReopenLast) ReopenLast(); else Toast("No closed tabs to reopen."); break;
            case "nextTab": Step(1); break;
            case "previousTab": Step(-1); break;
            case "tab1" or "tab2" or "tab3" or "tab4" or "tab5" or "tab6" or "tab7" or "tab8":
                if (id[3] - '1' < tabs.Count) Select(tabs[id[3] - '1']);
                break;
            case "lastTab": Select(tabs[^1]); break;
            case "moveTabLeft": MoveTab(tabs.IndexOf(tab) - 1); break;
            case "moveTabRight": MoveTab(tabs.IndexOf(tab) + 1); break;
            case "moveTabStart": MoveTab(0); break;
            case "moveTabEnd": MoveTab(tabs.Count - 1); break;
            case "mute": ToggleMute(tab); Toast(core?.IsMuted == true ? "Tab muted" : "Tab unmuted"); break;
            case "searchTabs": FocusAddress("% "); break;
            case "recentTab": if (previous is { Closed: false } p && tabs.Contains(p)) Select(p); break;
            case "duplicateTab": Duplicate(tab); break;
            case "closeOthers": CloseOthers(tab); break;

            case "newWindow": App.NewWindow([]).Show(); break;
            case "privateWindow": new BrowserWindow(true, []).Show(); break;
            case "openPrivately": if (tab.Started) new BrowserWindow(true, [tab.Url]).Show(); break;
            case "closeWindow": Close(); break;
            case "reopenWindow": if (App.ClosedWindows.TryPop(out var urls)) new BrowserWindow(false, urls).Show(); else if (CanReopenLast) ReopenLast(); else Toast("No closed windows to reopen."); break;
            case "fullscreen": if (pageFullscreen) { tab.LeaveFullscreen(); break; } fullscreen = !fullscreen; ApplyFullscreen(); break;
            case "hideBar":
                barHidden = !barHidden;
                ApplyBar();
                if (barHidden) Toast($"Bar hidden. {Shortcuts.FirstKey("hideBar")} brings it back.");
                break;
            case "quit": App.Quit(); break;

            case "find": OpenFind(); break;
            case "findNext": if (FindBar.Visibility != Visibility.Visible) OpenFind(); else core?.Find.FindNext(); break;
            case "findPrevious": if (FindBar.Visibility != Visibility.Visible) OpenFind(); else core?.Find.FindPrevious(); break;
            case "zoomIn": Zoom(tab, 1); break;
            case "zoomOut": Zoom(tab, -1); break;
            case "zoomReset": Zoom(tab, 0); break;
            case "print": if (tab.Started) core?.ShowPrintUI(CoreWebView2PrintDialogKind.Browser); break;
            case "savePage": if (tab.Started && core != null) await core.ShowSaveAsUIAsync(); break;
            case "screenshot":
                if (!tab.Started || core == null) break;
                using (var data = new MemoryStream())
                {
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, data);
                    data.Position = 0;
                    Clipboard.SetImage(BitmapFrame.Create(data, BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
                }
                Toast("Screenshot copied");
                break;
            case "pictureInPicture":
                if (!tab.Started || core == null) break;
                var result = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", """
                    {"userGesture":true,"awaitPromise":true,"returnByValue":true,"expression":"(async()=>{if(document.pictureInPictureElement){await document.exitPictureInPicture();return 1}const v=[...document.querySelectorAll('video')].filter(v=>v.readyState>0).sort((a,b)=>b.clientWidth*b.clientHeight-a.clientWidth*a.clientHeight)[0];if(!v)return 0;await v.requestPictureInPicture();return 1})()"}
                    """);
                if (!result.Contains("\"value\":1")) Toast("There's no video to pop out on this page.");
                break;
            case "copyAddress": if (tab.Started) { Clipboard.SetText(tab.Url); Toast("Address copied"); } break;
            case "pasteAndGo": if (Address.Resolve(Clipboard.GetText().ReplaceLineEndings(" ")) is { } go) { FocusPageAfter(() => tab.Go(go.Url, go.AssumedHttps)); } break;

            case "bookmark":
                if (tab.Page is not { } page) { Toast("Open a page first, then bookmark it."); break; }
                if (App.Library.IsBookmarked(page)) { App.Library.RemoveBookmark(page); Toast("Bookmark removed"); }
                else { App.Library.AddBookmark(page, tab.Title); Toast("Bookmarked"); }
                App.BookmarksChanged();
                break;
            case "bookmarkAll":
                var open = tabs.Where(t => t.Page != null).ToList();
                foreach (var t in open) App.Library.AddBookmark(t.Page!, t.Title);
                Toast(open.Count == 1 ? "1 tab bookmarked" : $"{open.Count} tabs bookmarked");
                App.BookmarksChanged();
                break;
            case "bookmarks": FocusAddress("* "); break;
            case "history": FocusAddress("^ "); break;
            case "clearData": await ClearDataAsync(core); break;
            case "clearPasswords": await ClearPasswordsAsync(); break;
            case "makeDefault": MakeDefault(); break;
            case "downloads":
                if (core == null || !tab.Started) { Toast("Open a page first, then try again to see downloads."); break; }
                if (core.IsDefaultDownloadDialogOpen) core.CloseDefaultDownloadDialog(); else core.OpenDefaultDownloadDialog();
                break;
            case "adBlock":
                await Blocker.SetEnabledAsync(!Settings.Current.AdBlock);
                App.SaveSettings();
                Toast(Settings.Current.AdBlock ? "Ad blocking is on" : "Ad blocking is off");
                if (tab.Started) core?.Reload();
                break;
            case "blockOptions": OpenUblock(); break;
            case "updateUblock": await UpdateUblockAsync(); break;

            case "settings": if (Prefs.Visibility == Visibility.Visible) CloseCover(); else { FillPrefs(); OpenCover(Prefs); } break;
            case "help": if (Help.Visibility == Visibility.Visible) CloseCover(); else { FillHelp(); OpenCover(Help); } break;
            case "editShortcuts": EditShortcuts(); break;
            case "devTools": if (tab.Started) core?.OpenDevToolsWindow(); break;
            case "viewSource": if (tab.Url.StartsWith("http")) NewTab("view-source:" + tab.Url, false, tab); break;
            case "taskManager": core?.OpenTaskManagerWindow(); break;
        }
    }

    static readonly double[] ZoomSteps = [0.3, 0.5, 0.67, 0.8, 0.9, 1, 1.1, 1.2, 1.33, 1.5, 1.7, 2, 2.4, 3, 4, 5];

    void Zoom(Tab tab, int by)
    {
        if (!tab.Started) return;
        var now = tab.View.ZoomFactor;
        tab.View.ZoomFactor = by switch
        {
            0 => 1,
            > 0 => ZoomSteps.FirstOrDefault(z => z > now + 0.01, ZoomSteps[^1]),
            _ => ZoomSteps.LastOrDefault(z => z < now - 0.01, ZoomSteps[0])
        };
        Toast($"{tab.View.ZoomFactor:P0}");
    }

    async Task ClearDataAsync(CoreWebView2? core)
    {
        if (!Confirm(IsPrivate
                ? "Clear this private session? You'll be signed out of sites open in private windows."
                : "Clear all history, cookies, saved form entries and cached files?\n\nYou'll be signed out of websites. " + (Settings.Current.Bookmarks ? "Bookmarks, downloaded files and saved passwords stay." : "Downloaded files and saved passwords stay."))) return;
        foreach (var w in Application.Current.Windows.OfType<BrowserWindow>()) if (w.IsPrivate == IsPrivate) w.closedTabs.Clear();
        if (!IsPrivate)
        {
            App.Library.ClearHistory();
            App.ClosedWindows.Clear();
            Session.Take();
            App.OfferChanged();
            foreach (var old in new[] { "history.json.damaged", "tabs.json.damaged" }) try { File.Delete(Store.PathOf(old)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (core == null && active != null) { await active.Ready; core = active.Core; }
        if (core != null)
        {
            // Everything except passwords, which have a button of their own.
            await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite | CoreWebView2BrowsingDataKinds.DiskCache | CoreWebView2BrowsingDataKinds.DownloadHistory
                | CoreWebView2BrowsingDataKinds.GeneralAutofill | CoreWebView2BrowsingDataKinds.BrowsingHistory | CoreWebView2BrowsingDataKinds.Settings);
            active?.ApplyPasswords(); // it's one of the engine's settings
        }
        Toast("Browsing data cleared");
    }

    async Task ClearPasswordsAsync()
    {
        // Private windows have a store of their own, so ask a normal one.
        var window = IsPrivate ? Application.Current.Windows.OfType<BrowserWindow>().FirstOrDefault(w => !w.IsPrivate) : this;
        if (window?.active is not { } tab) { Toast("Open a normal window first, then try again."); return; }
        if (!Confirm("Delete all passwords saved in Antarc?\n\nThis can't be undone. Your accounts on websites aren't affected.")) return;
        await tab.Ready;
        if (tab.Core is not { } core) return;
        await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.PasswordAutosave);
        Toast("Saved passwords deleted");
    }

    // ---- Default browser ----

    static bool NewWindows => Environment.OSVersion.Version.Build >= 22000;

    void FillDefault()
    {
        var yes = DefaultBrowser.IsDefault;
        DefaultButton.Visibility = yes ? Visibility.Collapsed : Visibility.Visible;
        DefaultNote.Text = yes ? "Antarc is your default browser. Links in other apps open here."
            : NewWindows ? "Windows asks you to confirm: choose \"Set default\" at the top of the page that opens." : "Windows asks you to confirm: choose Antarc under \"Web browser\" on the page that opens.";
    }

    void MakeDefault()
    {
        try
        {
            DefaultBrowser.Register(Environment.ProcessPath!);
            Process.Start(new ProcessStartInfo(NewWindows ? "ms-settings:defaultapps?registeredAppUser=Antarc" : "ms-settings:defaultapps") { UseShellExecute = true });
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            App.Log(e.ToString());
            Toast("Couldn't open Windows' settings. Go to Settings > Apps > Default apps and choose Antarc.");
        }
    }

    async Task UpdateUblockAsync()
    {
        Toast("Checking for a new uBlock");
        try
        {
            await Ublock.UpdateAsync();
            Settings.Current.UblockChecked = DateTime.UtcNow;
            App.SaveSettings();
            Toast(Ublock.Next is { } next ? $"uBlock {next} starts the next time you open Antarc" : "uBlock is up to date");
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            App.Log(e.ToString());
            Toast("Couldn't check for a new uBlock. The one you have still works.");
        }
    }

    /// <summary>uBlock's options only work in a normal window, because the engine doesn't run extensions in private ones.</summary>
    void OpenUblock()
    {
        if (Blocker.OptionsPage is not { } page)
        {
            if (!IsPrivate || !Settings.Current.AdBlock) { Toast(Settings.Current.AdBlock ? "uBlock is still starting. Try again in a moment." : "Turn on ad blocking to see uBlock's options."); return; }
            Toast("Open a page in a normal window first, then try again.");
            return;
        }
        var window = IsPrivate ? Application.Current.Windows.OfType<BrowserWindow>().Where(w => !w.IsPrivate).OrderByDescending(w => w.LastUsed).FirstOrDefault() : this;
        if (window == null) { window = App.NewWindow([page]); window.Show(); window.Activate(); return; }
        window.CloseCover();
        window.NewTab(page);
        window.Activate();
    }

    bool Confirm(string question) =>
        MessageBox.Show(this, question, "Antarc", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    static void EditShortcuts()
    {
        if (!File.Exists(Store.PathOf("shortcuts.json"))) Store.WriteText("shortcuts.json", Shortcuts.DefaultFile());
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { ArgumentList = { Store.PathOf("shortcuts.json") } });
    }

    public void ShortcutsChanged()
    {
        FillBlank();
        UpdateToolTips();
        if (Help.Visibility == Visibility.Visible) FillHelp();
        if (Prefs.Visibility == Visibility.Visible) FillPrefs();
        UpdateBar();
    }

    void UpdateToolTips()
    {
        foreach (var b in new[] { BackButton, ForwardButton, ReloadButton })
        {
            var c = Shortcuts.All.First(c => c.Id == (string)b.Tag);
            b.ToolTip = $"{c.Text}   {Shortcuts.FirstKey(c.Id)}";
        }
    }

    // ---- Find in page ----

    string findTerm = "";
    CoreWebView2Find? finder;

    void OpenFind()
    {
        if (active is not { Started: true } || Covered) return;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus();
        Keyboard.Focus(FindBox);
        FindBox.SelectAll();
        if (FindBox.Text.Length > 0) StartFind();
    }

    void CloseFind()
    {
        if (FindBar.Visibility != Visibility.Visible) return;
        FindBar.Visibility = Visibility.Collapsed;
        StopFind();
    }

    void StopFind()
    {
        if (finder != null)
        {
            finder.MatchCountChanged -= ShowCount;
            finder.ActiveMatchIndexChanged -= ShowCount;
            try { finder.Stop(); } catch (Exception e) when (e is InvalidOperationException or COMException) { }
            finder = null;
        }
        FindCount.Text = "";
    }

    async void StartFind()
    {
        StopFind();
        findTerm = FindBox.Text;
        if (findTerm.Length == 0 || active?.Core is not { } core) return;
        var options = core.Environment.CreateFindOptions();
        options.FindTerm = findTerm;
        options.SuppressDefaultFindDialog = true;
        options.ShouldHighlightAllMatches = true;
        finder = core.Find;
        finder.MatchCountChanged += ShowCount;
        finder.ActiveMatchIndexChanged += ShowCount;
        try { await finder.StartAsync(options); ShowCount(null, null!); }
        catch (Exception e) when (e is InvalidOperationException or COMException) { }
    }

    void ShowCount(object? sender, object e)
    {
        if (finder == null) return;
        var count = finder.MatchCount;
        FindCount.Text = count <= 0 ? "No matches" : $"{Math.Max(1, finder.ActiveMatchIndex)} of {count}";
    }

    void Find_TextChanged(object sender, TextChangedEventArgs e) => StartFind();

    void Find_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { if (Keyboard.Modifiers == ModifierKeys.Shift) finder?.FindPrevious(); else finder?.FindNext(); e.Handled = true; }
        else if (e.Key == Key.Escape) { CloseFind(); FocusPage(); e.Handled = true; }
    }

    void FindClose_Click(object sender, RoutedEventArgs e) { CloseFind(); FocusPage(); }

    // ---- Menu, help and messages ----

    ContextMenu NewMenu()
    {
        var menu = new ContextMenu { PlacementTarget = this };
        menu.Resources.MergedDictionaries.Add(new ResourceDictionary());
        menu.Opened += (_, _) => DressSheet(menu, BackgroundProperty);
        menu.Closed += (_, _) => BlankText.Opacity = 1;
        return menu;
    }

    void Item(ContextMenu menu, string text, string keys, Action act, bool enabled = true, bool isChecked = false)
    {
        var item = new MenuItem { Header = text, InputGestureText = keys, IsEnabled = enabled, IsChecked = isChecked };
        item.Click += (_, _) => { menu.Tag = "picked"; Dispatcher.BeginInvoke(() => { FocusPage(); act(); }); };
        menu.Items.Add(item);
    }

    // The page holds the keyboard, so take it back first. Otherwise Esc and the arrow keys would never reach the menu.
    void OpenMenu(ContextMenu menu)
    {
        Keyboard.Focus(Pages);
        menu.Closed += (_, _) => { if (menu.Tag == null && IsActive) FocusPage(); };
        menu.IsOpen = true;
        menu.Focus();
    }

    void Menu_Click(object sender, RoutedEventArgs e)
    {
        var menu = NewMenu();
        void Add(string text, string id, bool isChecked = false) => Item(menu, text, Shortcuts.FirstKey(id), () => Run(id), true, isChecked);
        Add("New window", "newWindow");
        Add("New private window", "privateWindow");
        menu.Items.Add(new Separator());
        if (Settings.Current.Bookmarks) Add("Bookmarks", "bookmarks");
        Add("History", "history");
        Add("Downloads", "downloads");
        Add("Clear browsing data", "clearData");
        menu.Items.Add(new Separator());
        Add("Find in page", "find");
        Add("Print", "print");
        Add("Full screen", "fullscreen");
        Add("Hide the bar", "hideBar", barHidden);
        menu.Items.Add(new Separator());
        Add("Block ads and trackers", "adBlock", Settings.Current.AdBlock);
        Add("uBlock options", "blockOptions");
        menu.Items.Add(new Separator());
        Add("Settings", "settings");
        Add("Keyboard shortcuts", "help");
        Add("Quit", "quit");
        menu.PlacementTarget = MenuButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom; // its right edge lines up with the button's
        menu.CustomPopupPlacementCallback = (size, button, _) => [new(new Point(button.Width - size.Width, button.Height + 4), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal)];
        OpenMenu(menu);
    }

    public void FillBlank()
    {
        BlankText.Children.Clear();
        TextBlock Line(string text, double size, string color, double top = 0)
        {
            var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
            t.SetResourceReference(ForegroundProperty, color);
            BlankText.Children.Add(t);
            return t;
        }
        if (IsPrivate)
        {
            Line("Private window", 24, "Ink").FontWeight = FontWeights.SemiBold;
            Line("Antarc forgets your history, cookies and sign-ins from here once you close all private windows. " + (Settings.Current.Bookmarks ? "Bookmarks and downloaded files are kept." : "Downloaded files are kept."), 14, "Ink", 10).LineHeight = 21;
            Line("Websites, your employer or school, and your internet provider can still see what you visit.", 14, "Muted", 10).LineHeight = 21;
            return;
        }
        if (CanReopenLast) BlankText.Children.Add(Offer());
        foreach (var id in new[] { "address", "searchTabs", "history", "bookmarks", "settings", "help" }.Where(id => Shortcuts.Available.Any(c => c.Id == id)))
        {
            var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var keys = new TextBlock { Text = Shortcuts.FirstKey(id), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 18, 0) };
            keys.SetResourceReference(ForegroundProperty, "Ink");
            var text = new TextBlock { Text = Shortcuts.All.First(c => c.Id == id).Text };
            text.SetResourceReference(ForegroundProperty, "Muted");
            Grid.SetColumn(text, 1);
            row.Children.Add(keys);
            row.Children.Add(text);
            BlankText.Children.Add(row);
        }
    }

    /// <summary>A button that brings back last time's tabs, and a cross to turn it down.</summary>
    StackPanel Offer()
    {
        var count = Session.WaitingTabs;
        var text = count == 1 ? "Reopen 1 tab from last time" : $"Reopen {count} tabs from last time";
        var open = new Button { Style = (Style)FindResource("TextButton"), Content = text };
        open.Click += (_, _) => ReopenLast();
        var no = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE711", FontSize = 11, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Forget these tabs" };
        System.Windows.Automation.AutomationProperties.SetName(no, "Forget these tabs");
        no.Click += (_, _) => { Session.Take(); App.OfferChanged(); };
        return new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 22), Children = { open, no } };
    }

    void OpenCover(ScrollViewer cover)
    {
        CloseFind();
        CloseDrop();
        Help.Visibility = Prefs.Visibility = Visibility.Collapsed;
        cover.Visibility = Visibility.Visible;
        ShowPage();
        cover.ScrollToTop();
        cover.Focus();
        Keyboard.Focus(cover);
    }

    void CloseCover()
    {
        if (!Covered) return;
        if (HomeBox.IsKeyboardFocused) SaveHome();
        Help.Visibility = Prefs.Visibility = Visibility.Collapsed;
        ShowPage();
        FocusPage();
    }

    // ---- Settings ----

    void FillPrefs()
    {
        FillGlass();
        if (!HomeBox.IsKeyboardFocused) HomeBox.Text = Settings.Current.Home;
        HomeNote.Text = Shortcuts.FirstKey("home") is { Length: > 0 } key ? $"{key} opens it." : "";
        fillingPrefs = true;
        AdSwitch.IsChecked = Settings.Current.AdBlock;
        PopupSwitch.IsChecked = Settings.Current.BlockPopups;
        TabsSwitch.IsChecked = Settings.Current.ReopenTabs;
        BookmarkSwitch.IsChecked = Settings.Current.Bookmarks;
        BookmarkNote.Text = Settings.Current.Bookmarks ? $"{Shortcuts.FirstKey("bookmark")} or the star in the address bar saves a page. {Shortcuts.FirstKey("bookmarks")} lists them. Turning this off hides them but keeps them saved."
            : "Adds a star to the address bar, a list in the menu, and suggestions as you type.";
        PasswordSwitch.IsChecked = Settings.Current.SavePasswords;
        FillDefault();
        ShowUpdate();
        fillingPrefs = false;
        FilterNote.Text = $"uBlock Origin Lite {Ublock.Installed}. "
            + (Ublock.Next is { } next ? $"Version {next} starts the next time you open Antarc." : "Antarc looks for a new version every day.")
            + "\nPrivate windows use its lists, but may show empty boxes where ads were.";
    }

    /// <summary>Fills a panel with choices the first time, then marks the current one.</summary>
    void Choices(Panel panel, string style, IEnumerable<(string Id, string Name)> choices, Func<string, object> content, string current, Action<string> pick)
    {
        if (panel.Children.Count == 0)
            foreach (var (id, name) in choices)
            {
                var choice = new RadioButton { Style = (Style)FindResource(style), GroupName = panel.Name, Tag = id, Content = content(id), ToolTip = style == "Swatch" ? name : null };
                System.Windows.Automation.AutomationProperties.SetName(choice, name);
                choice.Checked += (_, _) => pick(id);
                // The arrow keys pick a choice as they move, as in any group of choices.
                choice.GotKeyboardFocus += (_, _) =>
                {
                    if (new[] { Key.Left, Key.Right, Key.Up, Key.Down }.Any(Keyboard.IsKeyDown)) choice.IsChecked = true;
                    else if (Keyboard.IsKeyDown(Key.Tab)) panel.Children.OfType<RadioButton>().First(c => c.IsChecked == true).Focus();
                };
                panel.Children.Add(choice);
            }
        foreach (RadioButton c in panel.Children) c.IsChecked = (string)c.Tag == current;
    }

    void FillGlass()
    {
        GlassHint.Text = !Glass.Supported ? "Seeing through the window needs Windows 11."
            : !Glass.Allowed ? "To see through the window, turn on Transparency effects in Windows: Settings > Personalization > Colors." : "";
        GlassHint.Visibility = GlassHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var g = Settings.Current.Glass;
        Choices(GlassShade, "Choice", [("windows", "Match Windows"), ("dark", "Dark glass"), ("light", "Light glass")], id => id == "windows" ? "Match Windows" : id == "dark" ? "Dark" : "Light", g.Shade is "dark" or "light" ? g.Shade : "windows", id => ChangeGlass(Settings.Current.Glass with { Shade = id }));
        Choices(GlassTint, "Swatch", Themes.Tints.Select(t => (t.Id, t.Name)), id => Theme.Brush(Themes.Tints.First(t => t.Id == id).Swatch), Themes.Tints.Any(t => t.Id == g.Tint) ? g.Tint : "none", id => ChangeGlass(Settings.Current.Glass with { Tint = id }));
        fillingGlass = true;
        GlassBlur.IsChecked = g.Blur;
        (GlassClear.Value, GlassShine.Value, GlassRound.Value) = (g.Clearness, g.Shine, g.Roundness);
        fillingGlass = false;
        GlassNote.Text = !g.Blur ? "Without blur, text can be hard to read over busy windows." : g.Clearness > 50 ? $"This clear, text can be hard to read over {(App.IsDark ? "bright" : "dark")} windows." : "";
        GlassReset.Visibility = g == new GlassOptions() ? Visibility.Hidden : Visibility.Visible;
    }

    bool fillingGlass;

    void ChangeGlass(GlassOptions options)
    {
        if (fillingGlass || options == Settings.Current.Glass) return;
        App.SetGlass(options);
        FillGlass();
    }

    void Glass_Slid(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsInitialized || fillingGlass) return;
        var to = (int)Math.Round(e.NewValue);
        var g = Settings.Current.Glass;
        ChangeGlass(sender == GlassClear ? g with { Clearness = to } : sender == GlassShine ? g with { Shine = to } : g with { Roundness = to });
    }

    void GlassBlur_Changed(object sender, RoutedEventArgs e) => ChangeGlass(Settings.Current.Glass with { Blur = GlassBlur.IsChecked == true });

    void GlassReset_Click(object sender, RoutedEventArgs e)
    {
        ChangeGlass(new GlassOptions());
        GlassClear.Focus(); // the button has just gone
    }

    void Switch_Changed(object sender, RoutedEventArgs e)
    {
        if (fillingPrefs) return;
        if (sender == AdSwitch) { if (AdSwitch.IsChecked != Settings.Current.AdBlock) Run("adBlock"); }
        else if (sender == BookmarkSwitch) { Settings.Current.Bookmarks = BookmarkSwitch.IsChecked == true; App.SaveSettings(); }
        else if (sender == PasswordSwitch) { Settings.Current.SavePasswords = PasswordSwitch.IsChecked == true; App.SaveSettings(); }
        else if (sender == TabsSwitch) { Settings.Current.ReopenTabs = TabsSwitch.IsChecked == true; App.SaveSettings(); }
        else { Settings.Current.BlockPopups = PopupSwitch.IsChecked == true; App.SaveSettings(); }
    }

    bool fillingPrefs;

    void SaveHome()
    {
        var home = Address.Resolve(HomeBox.Text) is { IsSearch: false } go ? go.Url : null;
        if (home == null) Toast(HomeBox.Text.Trim().Length == 0 ? "Type an address for your home page." : "That isn't an address. Your home page hasn't changed.");
        else if (home != Settings.Current.Home) { Settings.Current.Home = home; App.SaveSettings(); Toast("Home page saved"); }
        HomeBox.Text = Settings.Current.Home;
    }

    void Home_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SaveHome(); HomeBox.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.Escape) { HomeBox.Text = Settings.Current.Home; Keyboard.Focus(Prefs); e.Handled = true; }
    }

    void Home_Focused(object sender, KeyboardFocusChangedEventArgs e) => HomeFrame.SetResourceReference(Border.BorderBrushProperty, "Accent");

    void Home_Unfocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        HomeFrame.SetResourceReference(Border.BorderBrushProperty, "Rim");
        if (HomeBox.Text != Settings.Current.Home) SaveHome();
    }

    void FillHelp()
    {
        HelpGrid.Children.Clear();
        HelpGrid.ColumnDefinitions.Clear();
        // Two columns of roughly equal height, or one when the window is narrow.
        var columns = ActualWidth > 860 ? 2 : 1;
        var stacks = new StackPanel[columns];
        for (var i = 0; i < columns; i++)
        {
            HelpGrid.ColumnDefinitions.Add(new ColumnDefinition());
            stacks[i] = new StackPanel { Margin = new Thickness(0, 0, i < columns - 1 ? 48 : 0, 0) };
            Grid.SetColumn(stacks[i], i);
            HelpGrid.Children.Add(stacks[i]);
        }
        var heights = new int[columns];
        foreach (var group in Shortcuts.Available.GroupBy(c => c.Group))
        {
            var at = Array.IndexOf(heights, heights.Min());
            stacks[at].Children.Add(new TextBlock { Text = group.Key, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, heights[at] == 0 ? 0 : 22, 0, 6) });
            heights[at] += group.Count() + 2;
            foreach (var c in group)
            {
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var keys = new TextBlock { Text = string.Join("  or  ", Shortcuts.KeysFor(c.Id).DefaultIfEmpty("None")), TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap, MaxWidth = 250, Margin = new Thickness(16, 0, 0, 0) };
                keys.SetResourceReference(ForegroundProperty, "Muted");
                DockPanel.SetDock(keys, Dock.Right);
                row.Children.Add(keys);
                row.Children.Add(new TextBlock { Text = c.Text, TextWrapping = TextWrapping.Wrap });
                stacks[at].Children.Add(row);
            }
        }
        var tips = new TextBlock { Margin = new Thickness(0, 24, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        tips.SetResourceReference(ForegroundProperty, "Muted");
        tips.Text = "In the address bar: Alt+Enter opens in a new tab, Ctrl+Enter adds www. and .com, and Shift+Delete removes a suggestion. " +
                    (Settings.Current.Bookmarks ? "Start with ^ for history, * for bookmarks, % for open tabs, or ? to force a search." : "Start with ^ for history, % for open tabs, or ? to force a search.");
        stacks[^1].Children.Add(tips);
    }

    void CoverClose_Click(object sender, RoutedEventArgs e) => CloseCover();
    void EditShortcuts_Click(object sender, RoutedEventArgs e) => EditShortcuts();

    public void Toast(string text)
    {
        ToastText.Text = text;
        ToastPopup.IsOpen = false;
        ToastPopup.VerticalOffset = Pages.ActualHeight / 2 - 48;
        ToastPopup.IsOpen = IsLoaded && WindowState != WindowState.Minimized;
        toastTimer.Stop();
        toastTimer.Start();
    }

    // ---- Window ----

    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    SavedWindow leaving = new([], 0);

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (tabs.Any(t => t.HasDownloads) && !Confirm("A download is still running. Close the window and cancel it?")) e.Cancel = true;
        else if (!IsPrivate && chromeBefore == null)
        {
            Settings.Current.Maximized = WindowState == WindowState.Maximized;
            if (RestoreBounds is { IsEmpty: false } r) (Settings.Current.Width, Settings.Current.Height) = (r.Width, r.Height);
        }
        base.OnClosing(e);
        if (!e.Cancel) leaving = Snapshot(); // the pages can't be asked any more once the window has closed
    }

    protected override void OnClosed(EventArgs e)
    {
        toastTimer.Stop();
        answerTimer.Stop();
        memoryTimer.Stop();
        App.ThemeChanged -= ApplyTheme;
        App.SettingsChanged -= ApplySettings;
        if (!IsPrivate)
        {
            if (leaving.Tabs.Count > 0) App.ClosedWindows.Push(leaving.Tabs.Select(t => t.Url).ToList());
            App.WindowClosed(this, leaving);
        }
        foreach (var t in tabs) t.Close();
        base.OnClosed(e);
    }
}
