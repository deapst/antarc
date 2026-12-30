using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Antarc;

/// <summary>One tab and its page.</summary>
public sealed class Tab : INotifyPropertyChanged
{
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

    // Microsoft's control closes the whole window as soon as one page in it calls window.close(), as sign-in pop-ups do. Here
    // that may only close the tab, and there is no setting for it, so the control's own handler is taken off. A test checks
    // that the list of handlers can still be found under this name.
    public static readonly System.Reflection.FieldInfo? CloseHandlers = typeof(CoreWebView2).GetField("privateWindowCloseRequested",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    // Tells the browser whether the page used a shortcut itself, so Ctrl+B still makes text bold in an editor.
    const string KeyScript = """
        (() => {
          const host = window.chrome && window.chrome.webview;
          if (!host) return;
          const post = host.postMessage.bind(host);
          window.addEventListener('keydown', e => {
            if (!e.isTrusted || !(e.ctrlKey || e.altKey || e.key.length > 1)) return;
            const t = e.composedPath()[0];
            const formats = t && t.isContentEditable && e.ctrlKey && !e.shiftKey && !e.altKey && 'biu'.includes(e.key.toLowerCase());
            setTimeout(() => post(e.defaultPrevented || formats ? 'antarc-key:used' : 'antarc-key:free'));
          }, true);
          // Alt+letter keys that belong to the browser mustn't also press the page's own access key. The engine drops the key
          // press but not the letter, so those access keys are set aside while Alt is down. Alt+Shift still reaches them.
          let aside = [];
          const restore = () => { for (const [el, key] of aside) if (!el.hasAttribute('accesskey')) el.setAttribute('accesskey', key); aside = []; };
          window.addEventListener('keydown', e => {
            if (!e.isTrusted) return;
            if (e.key === 'Shift') restore();
            else if (e.key === 'Alt' && !e.shiftKey && !aside.length)
              for (const el of document.querySelectorAll('[accesskey]')) {
                const key = el.getAttribute('accesskey');
                if (key && 'ALT_LETTERS'.includes(key.toLowerCase())) { aside.push([el, key]); el.removeAttribute('accesskey'); }
              }
          }, true);
          window.addEventListener('keyup', e => { if (e.key === 'Alt') restore(); }, true);
          window.addEventListener('blur', restore);
          const click = e => { if (e.isTrusted && (e.button === 1 || e.button === 0 && e.ctrlKey && !e.shiftKey)) post('antarc-click:behind'); };
          window.addEventListener('click', click, true);
          window.addEventListener('auxclick', click, true);
        })();
        """;

    public readonly BrowserWindow Owner;
    public readonly Tab? Opener;
    public WebView2 View { get; private set; }
    public CoreWebView2? Core => View.CoreWebView2;
    /// <summary>Completes when the page engine for this tab is ready.</summary>
    public Task Ready { get => ready ??= StartAsync(); private set => ready = value; }
    Task? ready;
    public DateTime LastActive = DateTime.UtcNow;
    public bool Closed { get; private set; }
    readonly List<CoreWebView2DownloadOperation> downloads = [];

    string? pending, retryUrl, iconHost, iconData;
    string title = "New tab";
    ImageSource? icon;
    bool isActive, isLoading, isAudible, isMuted, isCompact, lowMemory;

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Something the bar shows has changed.</summary>
    public event Action<Tab>? Changed;

    void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }

    public string Title { get => title; private set => Set(ref title, value, nameof(Title)); }
    public ImageSource? Icon { get => icon; private set => Set(ref icon, value, nameof(Icon)); }
    public bool IsActive { get => isActive; set => Set(ref isActive, value, nameof(IsActive)); }
    public bool IsLoading { get => isLoading; private set => Set(ref isLoading, value, nameof(IsLoading)); }
    public bool IsAudible { get => isAudible; private set => Set(ref isAudible, value, nameof(IsAudible)); }
    public bool IsMuted { get => isMuted; private set => Set(ref isMuted, value, nameof(IsMuted)); }
    public bool IsCompact { get => isCompact; set => Set(ref isCompact, value, nameof(IsCompact)); }

    // Sites whose certificate was wrong. Someone who goes there anyway should keep seeing that it isn't secure.
    static readonly HashSet<string> normalBad = [], privateBad = [];
    HashSet<string> BadCertificates => Owner.IsPrivate ? privateBad : normalBad;
    public bool HasBadCertificate => BadCertificates.Count > 0 && Uri.TryCreate(Url, UriKind.Absolute, out var u) && BadCertificates.Contains(u.Authority);

    /// <summary>A video or page in this tab fills the screen.</summary>
    public bool IsFullscreen => !Closed && Started && Core?.ContainsFullScreenElement == true;
    public void LeaveFullscreen() { if (IsFullscreen) _ = Core!.ExecuteScriptAsync("document.exitFullscreen()"); }

    /// <summary>False while the tab is still an empty new tab.</summary>
    public bool Started { get; private set; }
    /// <summary>The address to show: where you are, or where you just asked to go.</summary>
    public string Url => pending ?? (Started ? Core?.Source ?? "" : "");
    public bool HasDownloads => downloads.Any(d => d.State == CoreWebView2DownloadState.InProgress);

    /// <summary>The address worth keeping when this tab closes, or null for an empty tab.</summary>
    public string? Page
    {
        get
        {
            string url;
            try { url = Url; } catch (Exception e) when (e is COMException or InvalidOperationException) { url = lastUrl; } // the engine has stopped
            return url.Length > 0 && url != "about:blank" ? url : null;
        }
    }

    /// <summary>Reopened from last time but not loaded yet. It loads when you first go to it, so many tabs don't slow the start.</summary>
    public bool Asleep { get; private set; }

    public Tab(BrowserWindow owner, Tab? opener, SavedTab? saved = null)
    {
        (Owner, Opener) = (owner, opener);
        View = CreateView();
        if (saved == null) { Ready = StartAsync(); return; }
        Asleep = true;
        pending = saved.Url;
        title = saved.Title is { Length: > 0 } t ? t : Address.Pretty(saved.Url).Host;
        if (saved.Icon == null) return;
        try { SetIcon(Convert.FromBase64String(saved.Icon), saved.Url); } catch (Exception) { } // a broken icon is never worth an error
    }

    public void Wake()
    {
        if (!Asleep) return;
        Asleep = false;
        var name = Title;
        Go(pending!);
        Title = name;
    }

    public SavedTab? Save() => Page is { } url ? new(url, Title, iconData) : null;

    WebView2 CreateView()
    {
        var v = new WebView2 { Visibility = Visibility.Hidden };
        Owner.Pages.Children.Insert(0, v);
        return v;
    }

    async Task StartAsync()
    {
        var env = await App.Engine;
        if (Closed) return;
        var options = env.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = Owner.IsPrivate;
        await View.EnsureCoreWebView2Async(env, options);
        if (Closed || Core is not { } core) return;
        foreach (var h in (CloseHandlers?.GetValue(core) as EventHandler<object>)?.GetInvocationList() ?? [])
            if (h.Method.DeclaringType?.Assembly == typeof(WebView2).Assembly) core.WindowCloseRequested -= (EventHandler<object>)h;

        core.Settings.AreBrowserAcceleratorKeysEnabled = false; // every shortcut comes from Shortcuts
        ApplyPasswords();
        core.Settings.AreHostObjectsAllowed = false;
        ApplyColorScheme();

        core.NavigationStarting += (_, _) => { IsLoading = true; Notify(); };
        core.SourceChanged += (_, e) =>
        {
            pending = null;
            if (!e.IsNewDocument && Started) Record();
            Notify();
        };
        core.ContentLoading += (_, _) => Show();
        core.HistoryChanged += (_, _) => Notify();
        core.DocumentTitleChanged += (_, _) =>
        {
            if (!Started) return;
            Title = core.DocumentTitle is { Length: > 0 } t ? t : core.Source;
            if (!Owner.IsPrivate) App.Library.SetTitle(core.Source, Title);
            Notify();
        };
        core.NavigationCompleted += OnCompleted;
        core.FaviconChanged += async (_, _) => await LoadIconAsync(core);
        core.IsDocumentPlayingAudioChanged += (_, _) => IsAudible = core.IsDocumentPlayingAudio;
        core.IsMutedChanged += (_, _) => IsMuted = core.IsMuted;
        core.ContainsFullScreenElementChanged += (_, _) => Owner.PageFullscreen(this, core.ContainsFullScreenElement);
        core.WindowCloseRequested += (_, _) => Owner.Dispatcher.BeginInvoke(() => Owner.CloseTab(this, false));
        core.NewWindowRequested += OnNewWindow;
        core.ServerCertificateErrorDetected += (_, e) => { if (Uri.TryCreate(e.RequestUri, UriKind.Absolute, out var u)) BadCertificates.Add(u.Authority); };
        core.ProcessFailed += OnProcessFailed;
        core.DownloadStarting += (_, e) =>
        {
            downloads.RemoveAll(d => d.State != CoreWebView2DownloadState.InProgress);
            downloads.Add(e.DownloadOperation);
            if (!Started) { Title = "Download"; Show(); } // a link that only downloads: show where it went
            IsLoading = false;
            Notify();
        };
        core.WebMessageReceived += (_, e) => OnMessage(e);
        core.FrameCreated += (_, e) => Watch(e.Frame);
        core.ContextMenuRequested += OnContextMenu;

        await core.AddScriptToExecuteOnDocumentCreatedAsync(KeyScript.Replace("ALT_LETTERS", Shortcuts.AltLetters));
        if (!expecting || !Owner.IsPrivate) await Blocker.AttachAsync(core, Owner.IsPrivate); // a pop-up in a private window: see OnNewWindow
    }

    /// <summary>Asks websites that have a dark version to match the theme.</summary>
    public void ApplyColorScheme()
    {
        if (Core is not { } c) return;
        var want = App.IsDark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
        if (c.Profile.PreferredColorScheme != want) c.Profile.PreferredColorScheme = want;
    }

    public void ApplyPasswords()
    {
        if (Core is { } c) c.Settings.IsPasswordAutosaveEnabled = Settings.Current.SavePasswords && !Owner.IsPrivate;
    }

    void Watch(CoreWebView2Frame frame)
    {
        frame.WebMessageReceived += (_, e) => OnMessage(e);
        frame.FrameCreated += (_, e) => Watch(e.Frame);
    }

    void OnMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        string text;
        try { text = e.TryGetWebMessageAsString(); } catch (ArgumentException) { return; }
        if (text == "antarc-key:used") Owner.PageAnswered(this, true);
        else if (text == "antarc-key:free") Owner.PageAnswered(this, false);
        else if (text == "antarc-click:behind") behindClick = DateTime.UtcNow;
    }

    void Notify() => Changed?.Invoke(this);

    void Show()
    {
        if (Started) return;
        Started = true;
        Owner.TabStarted(this);
        Notify();
    }

    public async void Go(string url, bool assumedHttps = false)
    {
        pending = url;
        // Never for a site that has worked over https before: then someone on the network may be blocking it on purpose.
        retryUrl = assumedHttps && !App.Library.KnowsHttps(url) ? "http" + url[5..] : null;
        if (!Started) Title = Address.Pretty(url).Host;
        IsLoading = true;
        Notify();
        try
        {
            await Ready;
            if (Closed) return;
            Core!.Navigate(url);
        }
        catch (ArgumentException)
        {
            pending = null;
            IsLoading = false;
            Notify();
            Owner.Toast("That address isn't valid.");
        }
        catch (Exception e) when (e is WebView2RuntimeNotFoundException or COMException or InvalidOperationException)
        {
            if (Closed) return;
            App.Log(e.ToString());
            pending = null;
            IsLoading = false;
            Notify();
            Owner.Toast("The web engine could not start. Restart Antarc, or reinstall the Microsoft Edge WebView2 Runtime.");
        }
    }

    void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        var retry = retryUrl;
        retryUrl = null;
        // Old sites without https: try plain http once when https can't be reached at all.
        if (!e.IsSuccess && retry != null && e.WebErrorStatus is CoreWebView2WebErrorStatus.CannotConnect or CoreWebView2WebErrorStatus.ConnectionReset
            or CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.Timeout or CoreWebView2WebErrorStatus.ServerUnreachable)
        {
            Go(retry);
            return;
        }
        pending = null;
        IsLoading = false;
        if (e.IsSuccess) Record();
        Notify();
    }

    void Record()
    {
        if (!Owner.IsPrivate && Core is { } c) App.Library.AddVisit(c.Source, c.DocumentTitle ?? "");
    }

    async Task LoadIconAsync(CoreWebView2 core)
    {
        try
        {
            var host = core.Source;
            if (string.IsNullOrEmpty(core.FaviconUri)) { if (iconHost != host) (Icon, iconData) = (null, null); return; }
            using var data = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (data == null || Closed) return;
            var copy = new MemoryStream();
            await data.CopyToAsync(copy);
            if (copy.Length == 0) { (Icon, iconData) = (null, null); return; }
            SetIcon(copy.ToArray(), host);
        }
        catch (Exception) { (Icon, iconData) = (null, null); } // a broken icon is never worth an error
    }

    void SetIcon(byte[] png, string page)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 32;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        iconData = png.Length <= 16384 ? Convert.ToBase64String(png) : null;
        (Icon, iconHost) = (image, page);
    }

    async void OnNewWindow(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (!e.IsUserInitiated && Settings.Current.BlockPopups)
        {
            Owner.Toast("Pop-up blocked");
            return;
        }
        var deferral = e.GetDeferral();
        try
        {
            // Ctrl+click and middle click open behind the current tab, like Firefox. The page reports the click on a
            // separate channel, so give that a moment to arrive.
            if (!WantsBehind()) await Task.Delay(20);
            var background = WantsBehind();
            if (Closed) return;
            var tab = Owner.NewTab(null, background, this);
            await tab.Ready;
            if (tab.Closed) return;
            e.NewWindow = tab.Core;
            if (Owner.IsPrivate) await Blocker.AttachAsync(tab.Core!, true); // the engine only honours this once the page has its window
        }
        catch (Exception x) { App.Log(x.ToString()); }
        finally { deferral.Complete(); }
    }

    /// <summary>Marks a tab that a page is about to fill.</summary>
    public void ExpectPage() { expecting = true; Title = "Loading"; IsLoading = true; }
    bool expecting;

    DateTime behindClick;
    bool WantsBehind() => DateTime.UtcNow - behindClick < TimeSpan.FromSeconds(1) || GetAsyncKeyState(0x11) < 0 && GetAsyncKeyState(0x10) >= 0;

    void OnContextMenu(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        var core = Core!;
        void Add(string label, Action act)
        {
            var item = core.Environment.CreateContextMenuItem(label, null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (_, _) => Owner.Dispatcher.BeginInvoke(act);
            e.MenuItems.Insert(0, item);
        }
        var target = e.ContextMenuTarget;
        if (target.HasLinkUri && target.LinkUri.StartsWith("http"))
        {
            var link = target.LinkUri;
            for (var i = e.MenuItems.Count - 1; i >= 0; i--) if (e.MenuItems[i].Name == "openLinkInNewWindow") e.MenuItems.RemoveAt(i);
            if (!Owner.IsPrivate) Add("Open link in private window", () => new BrowserWindow(true, [link]).Show());
            Add("Open link in new tab", () => Owner.NewTab(link, true, this));
        }
        else if (target.HasSelection && target.SelectionText.Trim() is { Length: > 0 and < 500 } words)
            Add("Search Google for selection", () => Owner.NewTab(Address.SearchUrl(words), false, this));
    }

    void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        App.Log($"Process failed: {e.ProcessFailedKind} {e.Reason}");
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
        {
            IsLoading = false;
            Owner.Toast($"\"{Title}\" crashed. Reload it to continue.");
        }
        else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            Owner.Dispatcher.BeginInvoke(Revive);
    }

    static WebView2? resetFor;

    /// <summary>Rebuilds the tab after the whole engine stopped.</summary>
    void Revive()
    {
        if (Closed) return;
        var url = lastUrl;
        if (resetFor == null)
        {
            App.ResetEngine();
            resetFor = View;
            Owner.Dispatcher.BeginInvoke(() => resetFor = null, System.Windows.Threading.DispatcherPriority.Background);
        }
        Owner.Pages.Children.Remove(View);
        try { View.Dispose(); } catch (Exception) { }
        Started = false;
        IsLoading = false;
        View = CreateView();
        Ready = StartAsync();
        Owner.TabStarted(this);
        if (url.Length > 0) Go(url);
    }

    string lastUrl = "";
    /// <summary>Remembers the address in case the engine stops and can no longer be asked.</summary>
    public void RememberUrl() { if (Started && Url.Length > 0) lastUrl = Url; }

    public void SetLowMemory(bool low)
    {
        if (low == lowMemory || Core is not { } c) return;
        lowMemory = low;
        c.MemoryUsageTargetLevel = low ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
    }

    public void Close()
    {
        if (Closed) return;
        Closed = true;
        Owner.Pages.Children.Remove(View);
        View.Dispose();
    }
}
