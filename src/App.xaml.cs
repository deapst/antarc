using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Antarc;

public partial class App : Application
{
    public List<string> StartArgs = [];
    public string PipeName = "";

    public static Library Library = null!;
    public static readonly Stack<List<string>> ClosedWindows = new();
    static Task<CoreWebView2Environment>? engine;
    FileSystemWatcher? watcher;
    DispatcherTimer? shortcutsChanged;

    /// <summary>The shared web engine, started once in the background.</summary>
    public static Task<CoreWebView2Environment> Engine => engine ??= StartEngineAsync();

    static async Task<CoreWebView2Environment> StartEngineAsync()
    {
        await Task.Run(Ublock.Prepare);
        return await CoreWebView2Environment.CreateAsync(null, Store.PathOf("engine"), new CoreWebView2EnvironmentOptions
        {
            AreBrowserExtensionsEnabled = true,
            ScrollBarStyle = CoreWebView2ScrollbarStyle.FluentOverlay,
            Language = System.Globalization.CultureInfo.CurrentUICulture.Name
        });
    }

    public static void ResetEngine() { engine = null; Blocker.Reset(); }

    public static bool IsDark { get; private set; }
    public static event Action? ThemeChanged;
    /// <summary>Something on the Settings page was changed, from any window.</summary>
    public static event Action? SettingsChanged;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) => { Log(x.Exception.ToString()); x.Handled = Windows.OfType<BrowserWindow>().Any(w => w.IsLoaded); };
        Directory.CreateDirectory(Store.Dir);
        Settings.Load();
        Session.Load(Settings.Current.ReopenTabs);
        tabsChanged.Tick += (_, _) => SaveTabs();
        ApplyTheme();
        _ = Engine;
        var library = Task.Run(() => new Library());
        Shortcuts.TidyFile();
        var problems = Shortcuts.Load();
        Library = library.GetAwaiter().GetResult();

        Updater.Changed += () => { foreach (var w in Windows.OfType<BrowserWindow>()) w.ShowUpdate(); };
        Updater.Start();
        Open(StartArgs);
        if (StartArgs.Contains("--updated")) Dispatcher.BeginInvoke(() => (MainWindow as BrowserWindow)?.Toast($"Updated to Antarc {Updater.Current}"), DispatcherPriority.ApplicationIdle);
        if (problems.Count > 0) (MainWindow as BrowserWindow)?.Toast(problems[0]);

        SystemEvents.UserPreferenceChanged += (_, x) => { if (x.Category == UserPreferenceCategory.General) Dispatcher.BeginInvoke(ApplyTheme); };
        WatchShortcuts();
        _ = Task.Run(Listen);
        _ = Task.Run(Ublock.KeepFreshAsync);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Library.Flush();
        Settings.Save();
        base.OnExit(e);
    }

    void Open(List<string> args)
    {
        var isPrivate = args.Contains("--private");
        var urls = args.Where(a => !a.StartsWith("--")).Select(a => File.Exists(a) ? new Uri(Path.GetFullPath(a)).AbsoluteUri : Address.Resolve(a)?.Url)
            .OfType<string>().ToList();
        var window = Windows.OfType<BrowserWindow>().Where(w => w.IsPrivate == isPrivate).OrderByDescending(w => w.LastUsed).FirstOrDefault();
        if (window != null && urls.Count > 0)
        {
            foreach (var u in urls) window.NewTab(u);
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        }
        else
        {
            window = isPrivate ? new BrowserWindow(true, urls) : NewWindow(urls);
            window.Show();
        }
        window.Activate();
    }

    // ---- Open tabs, kept in case of a crash ----

    static readonly DispatcherTimer tabsChanged = new() { Interval = TimeSpan.FromSeconds(1) };
    static List<SavedWindow>? quitting;

    static List<BrowserWindow> NormalWindows => Current.Windows.OfType<BrowserWindow>().Where(w => !w.IsPrivate).OrderBy(w => w.LastUsed).ToList();

    /// <summary>A normal window that isn't shown yet. The first one brings back last time's tabs if Settings says so.</summary>
    public static BrowserWindow NewWindow(List<string> urls)
    {
        var saved = NormalWindows.Count == 0 ? Session.TakeForStart(Settings.Current.ReopenTabs) : [];
        foreach (var w in saved.SkipLast(1)) new BrowserWindow(false, [], w).Show();
        return new BrowserWindow(false, urls, saved.LastOrDefault());
    }

    /// <summary>Saves the open tabs within a second. Until a normal window opens, last time's tabs stay as they are.</summary>
    public static void TabsChanged() { if (!tabsChanged.IsEnabled) tabsChanged.Start(); }

    static void SaveTabs()
    {
        tabsChanged.Stop();
        if (NormalWindows is { Count: > 0 } open) Session.Save(open.Select(w => w.Snapshot()), false, Settings.Current.ReopenTabs);
    }

    public static void WindowClosed(BrowserWindow window, SavedWindow tabs)
    {
        if (NormalWindows.Any(w => w != window)) { TabsChanged(); return; }
        tabsChanged.Stop();
        Session.Save(quitting ?? [tabs], true, Settings.Current.ReopenTabs);
        if (Settings.Current.ReopenTabs && Current.Windows.OfType<BrowserWindow>().Any(w => w != window)) Session.Keep(quitting ?? [tabs]);
    }

    /// <summary>Closes every window, and remembers them all rather than just the last one to go.</summary>
    public static void Quit()
    {
        quitting = NormalWindows.Select(w => w.Snapshot()).ToList();
        foreach (var w in Current.Windows.OfType<BrowserWindow>().ToList()) w.Close();
        quitting = null; // a window may have stayed open to finish a download
    }

    /// <summary>Closes Antarc and hands over to the installer, which opens it again. False if it couldn't start.</summary>
    public static bool QuitToUpdate()
    {
        System.Diagnostics.Process setup;
        // It waits for Antarc to close. Started first, so Antarc stays open if Windows blocks it.
        try { setup = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updater.File, "/update") { UseShellExecute = false })!; }
        catch (System.ComponentModel.Win32Exception e) { Log("The update didn't start: " + e.Message); return false; }
        using (setup)
        {
            Session.Updating = true;
            Quit();
            if (!Current.Windows.OfType<BrowserWindow>().Any()) return true;
            setup.Kill(); // you kept a window open to finish a download
            Session.Updating = false;
            TabsChanged();
            return true;
        }
    }

    /// <summary>The tabs waiting to be reopened were taken or turned down.</summary>
    public static void OfferChanged()
    {
        foreach (var w in NormalWindows) w.FillBlank();
        TabsChanged();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        SaveTabs();
        Session.Freeze();
        // Still here a while later: another app, or you, stopped the shutdown.
        var after = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        after.Tick += (_, _) => { after.Stop(); Session.Unfreeze(); TabsChanged(); };
        after.Start();
        base.OnSessionEnding(e);
    }

    async Task Listen()
    {
        while (true)
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                using var slow = new CancellationTokenSource(TimeSpan.FromSeconds(5)); // nobody may keep the line busy
                var args = await JsonSerializer.DeserializeAsync<List<string?>>(pipe, cancellationToken: slow.Token);
                if (args != null) _ = Dispatcher.BeginInvoke(() => Open(args.OfType<string>().ToList()));
            }
            catch (Exception e) when (e is IOException or JsonException or OperationCanceledException or UnauthorizedAccessException) { await Task.Delay(200); }
    }

    void WatchShortcuts()
    {
        shortcutsChanged = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        shortcutsChanged.Tick += (_, _) =>
        {
            shortcutsChanged.Stop();
            var problems = Shortcuts.Load();
            foreach (var w in Windows.OfType<BrowserWindow>()) w.ShortcutsChanged();
            var window = Windows.OfType<BrowserWindow>().OrderByDescending(w => w.LastUsed).FirstOrDefault();
            window?.Toast(problems.Count > 0 ? problems[0] : "Shortcuts updated");
        };
        watcher = new FileSystemWatcher(Store.Dir, "shortcuts.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
        void Changed(object _, FileSystemEventArgs x) => Dispatcher.BeginInvoke(() => { shortcutsChanged.Stop(); shortcutsChanged.Start(); });
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Renamed += Changed;
        watcher.EnableRaisingEvents = true;
    }

    void ApplyTheme()
    {
        var systemDark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        var theme = Themes.MakeGlass(systemDark, Settings.Current.Glass, Glass.SeeThrough);
        IsDark = theme.Dark;
        theme.Fill(Resources);
        ThemeChanged?.Invoke();
    }

    static readonly DispatcherTimer glassSave = new() { Interval = TimeSpan.FromMilliseconds(400) };

    /// <summary>Shows a change to Liquid glass at once and saves it when you stop changing things.</summary>
    public static void SetGlass(GlassOptions options)
    {
        if (Settings.Current.Glass == options) return;
        Settings.Current.Glass = options;
        ((App)Current).ApplyTheme();
        glassSave.Stop();
        glassSave.Tick -= SaveGlass;
        glassSave.Tick += SaveGlass;
        glassSave.Start();
    }

    /// <summary>Every window shows the right star.</summary>
    public static void BookmarksChanged() { foreach (var w in Current.Windows.OfType<BrowserWindow>()) w.ShowBookmark(); }

    static void SaveGlass(object? sender, EventArgs e) { glassSave.Stop(); SaveSettings(); }

    public static void SaveSettings()
    {
        Settings.Save();
        SettingsChanged?.Invoke();
    }

    public static void Log(string text)
    {
        try { File.AppendAllText(Store.PathOf("log.txt"), $"{DateTime.Now:s} {text}\n"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
