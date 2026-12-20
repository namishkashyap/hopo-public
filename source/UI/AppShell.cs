using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Lantoss.UI;

internal interface IPage
{
    FrameworkElement View
    {
        get;
    }
    void Refresh();
}
/// <summary>
/// Owns navigation, semantic theme resources and engine lifetime. Engine events can arrive off-thread: marshal UI updates through Ui rather than touching WPF controls directly.
/// </summary>
internal sealed class AppShell : IDisposable
{
    public static AppShell Current { get; private set; } = null!;
    public Window Window
    {
        get;
    }
    public MetadataStore Store
    {
        get;
    }
    public TransferEngine Engine
    {
        get;
    }
    public List<SelectionItem> Selection { get; } = [];
    public string Search => Find<TextBox>("SearchBox").Text.Trim();
    public string? SelectedPeerKey
    {
        get; set;
    }
    public string CurrentPage { get; private set; } = "Home";
    public Dialogs Dialogs
    {
        get;
    }
    public PrivateFirewallSetup Firewall
    {
        get;
    }
    public WindowsIntegration? Integration
    {
        get;
    }
    private readonly ExplorerSharing explorerSharing;
    private bool exitRequested, trayNoticeShown;
    private readonly Identity identity;
    private readonly bool preview;
    public bool Preview => preview;
    private readonly Dictionary<string, Button> navigation = [];
    private readonly Dictionary<string, (string Icon, string Label, string Detail, bool Share)> navigationIcons = [];
    private readonly Forms.NotifyIcon? notifications;
    private readonly System.Drawing.Icon? trayIcon;
    private IPage? page;
    private bool selecting, disposed, closing, allowClose;
    private bool sharingStoppedManually;
    private string networkSignature = "";
    private bool checkingNetwork;
    private readonly DispatcherTimer networkTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    // Transfers, discovery and phones report many times a second; the page catches up at most four times a second.
    private readonly DispatcherTimer later = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private ShortcutWatcher? shortcut;
    public AppShell(MetadataStore store, Identity identity, bool preview)
    {
        Store = store;
        this.identity = identity;
        this.preview = preview;
        using Stream xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Lantoss.Shell.xaml") ?? throw new InvalidDataException("The app shell is missing.");
        Window = (Window)XamlReader.Load(xaml);
        Current = this;
        Motion.Register();
        // The design sizes its glows to the window: 125% × 135%, hanging 40% and 55% off opposite corners.
        ((FrameworkElement)Window.Content).SizeChanged += (_, e) =>
        {
            foreach ((string name, bool top) in new[] { ("GlowTop", true), ("GlowBottom", false) })
            {
                System.Windows.Shapes.Ellipse glow = Find<System.Windows.Shapes.Ellipse>(name);
                (glow.Width, glow.Height) = (e.NewSize.Width * 1.25, e.NewSize.Height * 1.35);
                glow.Margin = top ? new(-0.4 * e.NewSize.Width, -0.55 * e.NewSize.Height, 0, 0) : new(0, 0, -0.4 * e.NewSize.Width, -0.55 * e.NewSize.Height);
            }
        };
        Window.Loaded += (_, _) => { Motion.Drift(Find<System.Windows.Shapes.Ellipse>("GlowTop"), -0.14, 0.1, 0.95, 60); Motion.Drift(Find<System.Windows.Shapes.Ellipse>("GlowBottom"), 0.18, 0.12, 1.1, 68); };
        Engine = new(store, identity, allowLoopback: preview)
        {
            // The window never waits for the phone page's web server to start.
            BrowserInBackground = !preview
        };
        Dialogs = new(this);
        Firewall = new(this);
        explorerSharing = new(this);
        if (!preview)
            Integration = new();
        using (Stream icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("Lantoss.ico")!)
            Window.Icon = BitmapFrame.Create(icon, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (!preview)
        {
            WindowsIntegration.ProcessIdentity(AdminApp);
            UpdateShortcut();
            Window.SourceInitialized += (_, _) => WindowsIntegration.Taskbar(new System.Windows.Interop.WindowInteropHelper(Window).Handle, Environment.ProcessPath ?? "", AdminApp);
            Window.MinWidth = Math.Min(1000, Math.Max(760, SystemParameters.WorkArea.Width - 20));
            Window.MinHeight = Math.Min(720, Math.Max(520, SystemParameters.WorkArea.Height - 20));
            Window.Width = Math.Min(Window.Width, SystemParameters.WorkArea.Width - 20);
            Window.Height = Math.Min(900, SystemParameters.WorkArea.Height - 20);
        }
        if (preview)
            Find<TextBlock>("ModeBadge").Text = "PREVIEW";
        Engine.ApprovePair = Dialogs.CompareAsync;
        Engine.ApproveReceive = (request, token) => { Ui(() => NotifyIncoming(request)); return Dialogs.ReceiveAsync(request, token); };
        later.Tick += (_, _) => { later.Stop(); page?.Refresh(); };
        Engine.Status += message => Ui(() => Tell(message));
        Engine.PeersChanged += () => Ui(() => { RefreshExplorerMenu(); if (CurrentPage is "Home" or "Devices" or "Send" or "Shared Spaces" or "Drop folders") Later(); });
        Engine.Browser.Changed += () => Ui(() => { if (CurrentPage is "Phone & browser" or "Shared Spaces" or "Devices" or "Home" or "Send") Later(); if (!preview && Engine.Running && FirewallPorts() != firewallPorts) { firewallPorts = FirewallPorts(); _ = Firewall.EnsureAsync(); } });
        Engine.Browser.ApprovalRequested += device => Ui(() => NotifyWaiting(device));
        Engine.Transfers.Changed += record => Ui(() => { if (CurrentPage is "Home" or "Transfers" or "History") Later(); });
        Engine.Transfers.PersistenceFailed += _ => Ui(() => Tell("History could not be saved. Check free space and permissions in the app's local metadata folder."));
        Store.SaveFailed += error => Ui(() => Tell("Changes could not be saved: " + error.Message + " They stay in memory and are saved again with the next change."));
        // Nothing on a hidden or minimised window is seen, so its endless animations pause until it shows again.
        Window.IsVisibleChanged += (_, _) => Motion.Pause(!Window.IsVisible || Window.WindowState == WindowState.Minimized);
        Window.StateChanged += (_, _) => Motion.Pause(!Window.IsVisible || Window.WindowState == WindowState.Minimized);
        // hopo can start hidden in the tray; the animations start moving when the window is first shown.
        Motion.Pause(!Window.IsVisible);
        Engine.Completed += record => Ui(() =>
        {
            if (notifications != null && Store.Preferences.Notifications)
            {
                notifications.BalloonTipTitle = record.Transport.Contains("HTTP", StringComparison.Ordinal) ? record.Direction == "Received" ? "Browser files saved" : "Files sent to browser" : record.Direction == "Received" ? "Files received and verified" : "Transfer verified";
                notifications.BalloonTipText = $"{Format.Count(record.FileCount, "file")} · {record.PeerName}";
                notifications.ShowBalloonTip(5000);
            }
        });
        if (!preview)
        {
            using Stream iconStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Lantoss.ico")!;
            using System.Drawing.Icon asset = new(iconStream);
            trayIcon = (System.Drawing.Icon)asset.Clone();
            notifications = new Forms.NotifyIcon { Icon = trayIcon, Text = "hopo — local file sharing", Visible = true };
            notifications.DoubleClick += (_, _) => ShowWindow();
            notifications.BalloonTipClicked += (_, _) => Ui(ShowWindow);
            Forms.ContextMenuStrip tray = new();
            tray.Items.Add("Open hopo", null, (_, _) => Ui(ShowWindow));
            tray.Items.Add("Start sharing server", null, (_, _) => Ui(() => { try { if (!Engine.Running) ToggleReceiving(); } catch (Exception error) { Error(error); } }));
            tray.Items.Add("Stop sharing server", null, (_, _) => Ui(() => { if (Engine.Running) ToggleReceiving(); }));
            tray.Items.Add(new Forms.ToolStripSeparator());
            tray.Items.Add("Exit hopo", null, (_, _) => Ui(() => { exitRequested = true; Window.Close(); }));
            notifications.ContextMenuStrip = tray;
            RefreshExplorerMenu();
        }
        // The menu mirrors the design: Share actions first, with a subtitle and amber tile, then Manage pages. Home is the hopo mark.
        (string Group, string Name, string Label, string Detail, string Icon)[] items = [("", "Home", "Home", "", "home"), ("Share", "Send", "Send files", "To a PC or phone on your network", "send"),
            ("Share", "Phone & browser", "Phone & browser", "Scan a QR code, no app needed", "phone"), ("Manage", "Transfers", "Transfers", "", "transfer"), ("Manage", "Devices", "Devices", "", "devices"), ("Manage", "Past connections", "Past connections", "Devices that are offline now", "history"),
            ("Manage", "History", "History", "", "history"), ("Manage", "Settings", "Settings", "", "settings")];
        StackPanel menu = Find<StackPanel>("Navigation");
        foreach ((string group, string name, string label, string detail, string icon) in items)
        {
            if (group.Length > 0 && !menu.Children.OfType<TextBlock>().Any(heading => heading.Text == group.ToUpperInvariant()))
            {
                if (menu.Children.Count > 0)
                {
                    Border divider = new()
                    {
                        Height = 1,
                        Margin = new(10, 8, 10, 8)
                    };
                    divider.SetResourceReference(Border.BackgroundProperty, "GlassBorder");
                    menu.Children.Add(divider);
                }
                menu.Children.Add(C.Eyebrow(group, new(10, 6, 10, 6)));
            }
            Button button = new()
            {
                Style = (Style)Window.FindResource("Plain"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new(10, 6, 10, 6),
                MinHeight = detail.Length > 0 ? 52 : 46,
                Margin = new(0, 0, 0, 2)
            };
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            button.Click += (_, _) => { try { Navigate(name); } catch (Exception e) { Error(e); } };
            navigationIcons[name] = (icon, label, detail, group == "Share");
            button.Content = NavigationContent(name, false);
            Motion.Row(button, navigation.Count);
            navigation.Add(name, button);
            menu.Children.Add(button);
        }
        Find<Button>("HomeLink").Click += (_, _) => Navigate("Home");
        Find<Button>("MenuButton").Click += (_, _) => ShowMenu(true);
        Find<Button>("CloseMenu").Click += (_, _) => ShowMenu(false);
        Find<Button>("MenuScrim").Click += (_, _) => ShowMenu(false);
        Window.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape && Find<Grid>("MenuLayer").Visibility == Visibility.Visible) { ShowMenu(false); e.Handled = true; } };
        // Typing is batched with the other refreshes, so a long list is not rebuilt for every key.
        Find<TextBox>("SearchBox").TextChanged += (_, _) => Later();
        Find<Button>("ReceiveToggle").Click += (_, _) => { try { ToggleReceiving(); } catch (Exception e) { Error(e); } };
        Find<Button>("OpenBrowser").Click += (_, _) => OpenBrowser();
        Window.Closing += OnClosing;
        if (!preview)
        {
            networkTimer.Tick += (_, _) => RecoverNetwork();
            SystemEvents.UserPreferenceChanged += SystemThemeChanged;
            Window.Loaded += (_, _) =>
            {
                networkTimer.Start();
                if (!Store.Preferences.StartReceivingOnOpen || Engine.Running)
                    return;
                try
                {
                    ToggleReceiving();
                }
                catch (Exception error) { Tell("Nearby connection could not start. " + TransferEngine.HumanError(error)); }
            };
        }
        Find<ComboBox>("AppearanceSelector").ItemsSource = Appearance.Modes;
        ApplyTheme(store.Preferences.Theme);
        Find<ComboBox>("AppearanceSelector").SelectionChanged += (_, _) =>
        {
            if (Find<ComboBox>("AppearanceSelector").SelectedItem is string mode && mode != Store.Preferences.Theme)
                try
                {
                    SetAppearance(mode);
                }
                catch (Exception error) { ApplyTheme(Store.Preferences.Theme); Error(error); }
        };
        UpdateStatus();
        // Every launch starts in user mode; hopo Admin (hopoAdmin.exe) opens in admin mode. Previews render the admin view.
        SetMode(AdminApp || preview, false);
        Version? version = Assembly.GetEntryAssembly()?.GetName().Version;
        Find<TextBlock>("VersionText").Text = "No account. No cloud. · hopo" + (version == null ? "" : $" {version.Major}.{version.Minor}.{version.Build}") + " · by Namish Kashyap";
        if (!preview)
            Window.Title = AdminApp ? "hopo Admin" : "hopo Users";
        if (store.RecoveryNotice != null)
            Tell(store.RecoveryNotice);
    }
    public void ShowWindow()
    {
        Window.Show();
        Window.WindowState = WindowState.Normal;
        Window.Activate();
    }
    public void AcceptLaunch(LaunchRequest request)
    {
        // The other app is starting on the same data: hand over to it (it waits for this one to close).
        if (!preview && request.Kind is "admin" or "activate" && (request.Kind == "admin") != AdminApp)
        {
            HandOver(request.Kind == "admin");
            return;
        }
        explorerSharing.Accept(request.Kind == "admin" ? request with
        {
            Kind = "activate"
        } : request);
    }
    /// <summary>"hopo Admin" is its own executable (hopoAdmin.exe); <c>--admin</c> runs hopoUsers.exe as the admin app only in Debug builds.</summary>
    public static bool AdminApp { get; } = string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, "hopoAdmin", StringComparison.OrdinalIgnoreCase) || DevelopmentAdmin;
#if DEBUG
    private static bool DevelopmentAdmin => Environment.GetCommandLineArgs().Contains("--admin");
#else
    // Which installer a person has decides the app; a release hopoUsers.exe never becomes hopo Admin through a switch.
    private static bool DevelopmentAdmin => false;
#endif
    private void HandOver(bool toAdmin)
    {
        int running = Engine.Transfers.Records.Count(record => !record.Terminal);
        ShowWindow();
        if (running > 0 && MessageBox.Show(Window, "Close " + (AdminApp ? "hopo Admin" : "hopo") + " and open " + (toAdmin ? "hopo Admin" : "hopo") + "? " + running + (running == 1 ? " transfer stops." : " transfers stop."), Window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        exitRequested = true;
        Window.Close();
    }
    /// <summary>The admin app shows every page; the user app (plain "hopo") hides device management, folders, sync, history, the phone page and settings. Previews render the admin view.</summary>
    public bool Admin
    {
        get; private set;
    }
    public static readonly HashSet<string> AdminOnly = ["Devices", "Past connections", "Shared Spaces", "Sync", "History", "Phone & browser", "Settings"];
    public void SetMode(bool admin, bool announce = true)
    {
        Admin = admin;
        if (!preview)
            Find<TextBlock>("ModeBadge").Text = admin ? "ADMIN" : "USER";
        foreach ((string name, Button button) in navigation)
            button.Visibility = admin || !AdminOnly.Contains(name) ? Visibility.Visible : Visibility.Collapsed;
        Find<Button>("OpenBrowser").Visibility = admin ? Visibility.Visible : Visibility.Collapsed;
        Find<Grid>("MenuLayer").Visibility = Visibility.Collapsed;
        Navigate(AdminOnly.Contains(CurrentPage) && !admin ? "Home" : CurrentPage);
        if (announce)
            Tell(admin ? "hopo Admin: every page and setting is available." : "hopo: Home, Send files, Text & links and Transfers.");
    }
    private string? menuPeers;
    public void RefreshExplorerMenu()
    {
        if (preview || Integration == null)
            return;
        // The registry is rewritten only when the paired PCs listed in Explorer change, not on every device check.
        string now = string.Join("\n", Store.Peers.Where(p => p.Paired && !p.Blocked).Select(p => p.Fingerprint + "\t" + p.Name).Order(StringComparer.Ordinal));
        if (now == menuPeers)
            return;
        try
        {
            Integration.Refresh(Store.Peers);
            menuPeers = now;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Tell("Explorer integration needs attention: " + error.Message); }
    }
    public async Task PrepareExplorerShareAsync(IEnumerable<string> paths, string? peerKey)
    {
        if (selecting)
            throw new IOException("Finish the current file selection before sharing another Explorer batch.");
        string[] selected = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Peer? direct = Store.Peers.FirstOrDefault(peer => peer.Fingerprint == peerKey && peer.Paired && !peer.Blocked);
        if (direct != null)
        {
            // Choosing a named PC in Explorer is the sender's explicit send action.
            // Queue through the normal pinned-TLS/receiver-approval path; preserve any unsent draft.
            if (!Engine.Running && !preview)
                ToggleReceiving();
            _ = Engine.Send(direct, selected);
            Navigate("Transfers");
            Tell("Explorer transfer queued for " + direct.Name + ". The receiver must approve the files.");
            return;
        }
        // Keep existing draft files unless the user explicitly replaces them.
        if (Selection.Count > 0 && !preview && MessageBox.Show(Window, "Replace the current unsent file selection with the files selected in Explorer?", "Share with hopo", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _ = await Task.Run(() => FileCatalog.BuildAsync(selected, Guid.NewGuid().ToString("N"), false, default, null, []));
        if (!Engine.Running && !preview)
            ToggleReceiving();
        Selection.Clear();
        await AddSelectionsAsync(selected);
        Peer? target = Store.Peers.FirstOrDefault(peer => peer.Fingerprint == peerKey && peer.Paired && !peer.Blocked);
        SelectedPeerKey = target?.Fingerprint;
        Navigate("Send");
        Tell(target != null ? "Ready for " + target.Name + ". Review the files, then click Send securely." : peerKey == null ? "Files from Explorer are ready. Choose a PC and click Send securely." : "That PC is no longer paired or is blocked. Choose another connected PC.");
    }
    public T Find<T>(string name) where T : class => Window.FindName(name) as T ?? throw new InvalidDataException("Missing UI control: " + name);
    public void Ui(Action action)
    {
        if (!disposed && !Window.Dispatcher.HasShutdownStarted)
            Window.Dispatcher.BeginInvoke(action);
    }
    public void Tell(string message) => Find<TextBlock>("Feedback").Text = message;
    public void Error(Exception error)
    {
        Tell(TransferEngine.HumanError(error));
        if (!preview)
            MessageBox.Show(Window, TransferEngine.HumanError(error), "hopo", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private UIElement NavigationContent(string name, bool active)
    {
        (string icon, string label, string detail, bool share) = navigationIcons[name];
        Border tile = new()
        {
            Width = 36,
            Height = 36,
            CornerRadius = new(10),
            BorderThickness = new(1),
            Margin = new(0, 0, 14, 0),
            Child = C.Icon(icon, 18, share || active ? "Primary" : "Text")
        };
        tile.SetResourceReference(Border.BackgroundProperty, share || active ? "PrimarySoft" : "Glass");
        tile.SetResourceReference(Border.BorderBrushProperty, "GlassBorder");
        StackPanel text = C.Stack(C.Text(label, 13, "Text", active));
        text.VerticalAlignment = VerticalAlignment.Center;
        if (detail.Length > 0)
            text.Children.Add(C.Space(C.Text(detail, 11, "Muted"), 0, 1));
        DockPanel row = new();
        DockPanel.SetDock(tile, Dock.Left);
        row.Children.Add(tile);
        int running = name == "Transfers" ? Engine.Transfers.Records.Count(record => !record.Terminal) : 0;
        if (running > 0)
        {
            TextBlock count = C.Text(running + " active", 11, "Success", true);
            count.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
        }
        row.Children.Add(text);
        return row;
    }
    public void ShowMenu(bool open)
    {
        if (open)
            foreach ((string name, Button button) in navigation)
                button.Content = NavigationContent(name, name == CurrentPage);
        Find<Grid>("MenuLayer").Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open)
        {
            Find<Button>("MenuButton").Focus();
            return;
        }
        Motion.OpenMenu(Find<Button>("MenuScrim"), Find<Border>("MenuPanel"), Find<StackPanel>("Navigation").Children.OfType<UIElement>());
        navigation.Values.FirstOrDefault()?.Focus();
    }
    public void Navigate(string destination)
    {
        // User mode keeps to Home, Send, Text & links and Transfers; anything else falls back to Home.
        if (!Admin && AdminOnly.Contains(destination))
        {
            Tell(destination + " is for the admin. Open hopo Admin to use it.");
            destination = "Home";
        }
        CurrentPage = destination;
        page = null;
        Find<TextBox>("SearchBox").Text = "";
        Find<TextBlock>("PageTitle").Text = destination;
        Find<TextBox>("SearchBox").IsEnabled = destination is "Home" or "Send" or "Transfers" or "Devices" or "History" or "Shared Spaces" or "Text & links";
        Find<Grid>("SearchArea").Visibility = Find<TextBox>("SearchBox").IsEnabled && destination != "Home" ? Visibility.Visible : Visibility.Collapsed;
        Find<Grid>("MenuLayer").Visibility = Visibility.Collapsed;
        // Home is a full-window radar; other pages sit in the design's 1120 px column.
        Find<ContentControl>("PageContent").MaxWidth = destination == "Home" ? double.PositiveInfinity : 1120;
        Find<ContentControl>("PageContent").Margin = destination == "Home" ? new(0) : new(32, 40, 32, 40);
        foreach ((string name, Button button) in navigation)
        {
            button.SetResourceReference(Control.BackgroundProperty, name == destination ? "Glass" : "Transparent");
            button.Content = NavigationContent(name, name == destination);
        }
        page = destination switch
        {
            "Home" => new HomePage(this),
            "Send" => new SendPage(this),
            "Transfers" => new TransfersPage(this),
            "Devices" => new DevicesPage(this),
            "Past connections" => new PastConnectionsPage(this),
            "Phone & browser" => new PhoneBrowserPage(this),
            "History" => new HistoryPage(this),
            "Settings" => new SettingsPage(this),
            _ => new ComingSoonPage(this, destination)
        };
        Find<ContentControl>("PageContent").Content = page.View;
        Find<ScrollViewer>("PageScroll").ScrollToTop();
        page.Refresh();
        if (destination != "Home")
            Motion.Enter(page.View);
    }
    public void RefreshPage() => page?.Refresh();
    private void Later() => later.IsEnabled = true;
    // The firewall rules depend only on the ports; phone events that leave them unchanged do not re-check the rules.
    private string firewallPorts = "";
    private string FirewallPorts() => Engine.Port + ":" + (Engine.Browser.Running ? string.Join(",", Engine.Browser.Ports) : "");
    /// <summary>Starts, changes or stops the Explorer send shortcut to match the saved setting.</summary>
    public void UpdateShortcut()
    {
        string setting = Store.Preferences.SendShortcut;
        if (setting == SendShortcut.Off || preview)
        {
            shortcut?.Dispose();
            shortcut = null;
        }
        else if (shortcut != null)
            shortcut.Setting = setting;
        else
            shortcut = new(setting, explorer => Ui(() => SendRing.Open(this, explorer)), key => Ui(() => SendRing.Key(key)));
    }
    /// <summary>A short message in the status line and, when notifications are on, from the tray.</summary>
    public void Notice(string title, string text)
    {
        Tell(title + ". " + text);
        if (notifications == null || !Store.Preferences.Notifications)
            return;
        notifications.BalloonTipTitle = title;
        notifications.BalloonTipText = text;
        notifications.ShowBalloonTip(4000);
    }
    public async void OpenBrowser(string relative = "/")
    {
        try
        {
            if (!Store.Preferences.BrowserSharingEnabled)
                Store.SetPreferences(Store.Preferences with
                {
                    BrowserSharingEnabled = true
                });
            if (!Engine.Running && !Engine.Browser.Running)
                ToggleReceiving();
            else
                Engine.ApplySavedPreferences();
            await Engine.BrowserStarting;
            if (!Engine.Browser.Running)
                throw new IOException("Browser sharing could not start. Check the selected network in Settings.");
            Process.Start(new ProcessStartInfo(new Uri(new Uri(Engine.Browser.Url), relative).AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) { Error(error); }
    }
    public void ToggleReceiving()
    {
        if (Engine.Running)
        {
            sharingStoppedManually = true;
            Engine.Stop();
        }
        else
        {
            NetworkAdapter network = NetworkAdapter.Available().FirstOrDefault() ?? throw new IOException("Connect this PC to a private IPv4 Wi-Fi or Ethernet network, then try again.");
            StartReceiving(network);
        }
        UpdateStatus();
        page?.Refresh();
    }
    public void StartReceiving(NetworkAdapter network)
    {
        if (Engine.Running)
            throw new InvalidOperationException("Stop receiving before changing the network adapter.");
        try
        {
            Engine.Start(network);
        }
        catch (System.Net.Sockets.SocketException e) when (e.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse) { Engine.Start(network, 0); }
        Tell("Ready to connect. Open hopo on the other PC and click its name. If Windows asks, allow Private networks only.");
        UpdateStatus();
        sharingStoppedManually = false;
        networkSignature = string.Join(";", NetworkAdapter.Available().Select(adapter => adapter.Address + "/" + adapter.Mask).Order());
        if (!preview)
            _ = Firewall.EnsureAsync();
    }
    private async void RecoverNetwork()
    {
        if (disposed || closing || checkingNetwork || sharingStoppedManually || !Store.Preferences.StartReceivingOnOpen)
            return;
        checkingNetwork = true;
        try
        {
            // Listing network adapters can take a second on PCs with VPN or virtual adapters, so it never runs on the window.
            NetworkAdapter[] available = await Task.Run(NetworkAdapter.Available);
            if (disposed || closing || sharingStoppedManually)
                return;
            string signature = string.Join(";", available.Select(adapter => adapter.Address + "/" + adapter.Mask).Order());
            if (Engine.Running && signature != networkSignature)
            {
                bool lost = !available.Any(adapter => adapter.Address.Equals(Engine.Adapter?.Address));
                if (!lost && Engine.Transfers.Records.Any(record => !record.Terminal))
                    return;
                Engine.Stop();
                UpdateStatus();
            }
            if (!Engine.Running && available.Length > 0)
            {
                StartReceiving(available[0]);
                Tell("Network reconnected. Discovery and linked-folder sync resumed automatically.");
            }
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or InvalidOperationException or System.Net.NetworkInformation.NetworkInformationException) { Tell("Waiting for home-network access. " + TransferEngine.HumanError(error)); }
        finally { checkingNetwork = false; }
    }
    /// <summary>Raised as soon as a PC or browser asks to send, before the approval window, so a hidden or minimized app is noticed.</summary>
    private void NotifyWaiting(BrowserDevice device)
    {
        if (notifications == null || !Store.Preferences.Notifications)
            return;
        notifications.BalloonTipTitle = device.Label + " wants to connect";
        notifications.BalloonTipText = device.Address + ". Open hopo and choose Allow on Home.";
        notifications.BalloonTipIcon = Forms.ToolTipIcon.Info;
        notifications.ShowBalloonTip(10000);
    }
    private void NotifyIncoming(ReceiveRequest request)
    {
        if (notifications == null || !Store.Preferences.Notifications)
            return;
        notifications.BalloonTipTitle = request.PeerName + " wants to send you files";
        notifications.BalloonTipText = $"{Format.Count(request.Manifest.FileCount, "file")} · {Format.Bytes(request.Manifest.TotalBytes)}" + (request.Address.Length > 0 ? " · " + request.Address : "") + ". Click to review.";
        notifications.BalloonTipIcon = Forms.ToolTipIcon.Info;
        notifications.ShowBalloonTip(10000);
    }
    public void UpdateStatus()
    {
        Find<Button>("ReceiveToggle").Content = Engine.Running ? "Stop sharing" : "Start server";
        Find<TextBlock>("NetworkStatus").Text = Engine.Running ? "Receiving · " + Engine.Endpoint : "Receiving off";
        Find<System.Windows.Shapes.Ellipse>("NetworkDot").SetResourceReference(System.Windows.Shapes.Shape.FillProperty, Engine.Running ? "Mint" : "Muted");
        Find<TextBlock>("ThisDevice").Text = Store.Preferences.DeviceName;
        Find<ContentControl>("ThisAvatar").Content = C.Avatar(Store.Preferences.DeviceName, Profiles.Picture(Store), 36);
        _ = ShowStorageAsync(Store.Preferences.ReceiveFolder);
    }
    /// <summary>The receive drive is measured off the UI thread: a slow or disconnected drive would otherwise freeze the window.</summary>
    private async Task ShowStorageAsync(string folder)
    {
        (long Free, long Total)? space = await Task.Run<(long, long)?>(() =>
        {
            try
            {
                DriveInfo drive = new(Path.GetPathRoot(folder)!);
                return (drive.AvailableFreeSpace, drive.TotalSize);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        });
        if (space is (long free, long total) && total > 0)
        {
            Find<TextBlock>("StorageText").Text = $"{Format.Bytes(free)} free of {Format.Bytes(total)}";
            Find<ProgressBar>("StorageBar").Value = 100.0 * (total - free) / total;
        }
        else
        {
            Find<TextBlock>("StorageText").Text = "Receive drive unavailable";
            Find<ProgressBar>("StorageBar").Value = 0;
        }
    }
    public void PickFiles()
    {
        OpenFileDialog picker = new()
        {
            Title = "Choose files to send",
            Multiselect = true,
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window) == true)
            _ = AddSelectionsAsync(picker.FileNames);
    }
    public void PickFolders()
    {
        OpenFolderDialog picker = new()
        {
            Title = "Choose folders to send",
            Multiselect = true
        };
        if (picker.ShowDialog(Window) == true)
            _ = AddSelectionsAsync(picker.FolderNames);
    }
    public async Task AddSelectionsAsync(IEnumerable<string> paths, bool openSend = true)
    {
        if (selecting)
        {
            Tell("Wait for the current selection to finish scanning.");
            return;
        }
        selecting = true;
        try
        {
            string[] roots = Selection.Select(s => s.Path).Concat(paths).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (roots.Length > 256)
                throw new InvalidDataException("Select up to 256 top-level files or folders.");
            Tell("Checking selected files and folder contents…");
            List<string> leftOut = [];
            Manifest manifest = await Task.Run(() => FileCatalog.BuildAsync(roots, Guid.NewGuid().ToString("N"), false, default, null, leftOut));
            Selection.Clear();
            foreach (string root in roots)
            {
                string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                ManifestEntry[] entries = manifest.Entries.Where(e => e.SourcePath == root || e.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
                Selection.Add(new(root, Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)), entries.Sum(e => e.Size), entries.Count(e => !e.Directory), entries.Count(e => e.Directory)));
            }
            if (openSend)
                Navigate("Send");
            Tell($"{Format.Count(manifest.FileCount, "file")} and {Format.Count(manifest.FolderCount, "folder")} ready. Select a paired recipient." + LeftOut(leftOut));
        }
        catch (Exception error) { Error(error); }
        finally { selecting = false; }
    }
    /// <summary>Items that will not be sent, for the status line.</summary>
    public static string LeftOut(List<string> leftOut) => leftOut.Count == 0 ? "" : $" {leftOut.Count} {(leftOut.Count == 1 ? "item" : "items")} will not be sent: " + string.Join("; ", leftOut.Take(3)) + (leftOut.Count > 3 ? "; …" : "") + ".";
    public void SendSelected(Peer peer)
    {
        _ = Engine.Send(peer, Selection.Select(s => s.Path));
        // The sent files leave the Send list; files added next start a new list.
        Selection.Clear();
        Navigate("Transfers");
        Tell("Transfer queued. The recipient must approve before any file bytes are sent.");
    }
    public void Reveal(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        string full = Path.GetFullPath(path);
        if (!Directory.Exists(full) && !File.Exists(full))
            throw new FileNotFoundException("This location is no longer available.");
        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { full } });
    }
    public void OpenInbox()
    {
        FileCatalog.CheckSafeDirectory(Store.Preferences.ReceiveFolder);
        Directory.CreateDirectory(Store.Preferences.ReceiveFolder);
        Reveal(Store.Preferences.ReceiveFolder);
    }
    public string EffectiveTheme { get; private set; } = "Light";
    public void SetAppearance(string mode)
    {
        // Update only this preference so switching appearance cannot reset network or sync options.
        Store.SetPreferences(Store.Preferences with
        {
            Theme = mode
        });
        ApplyTheme(mode);
    }
    public void ApplyTheme(string mode)
    {
        bool dark = Appearance.IsDark(mode, () => (int?)Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) == 0);
        EffectiveTheme = dark ? "Dark" : "Light";
        // DynamicResource consumers update in place, preserving selections and active transfers.
        foreach ((string name, string color) in Appearance.Palette(dark))
            Window.Resources[name] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        Motion.Glass(Window.Resources, dark, ((SolidColorBrush)Window.Resources["GlassBorder"]).Color);
        Find<System.Windows.Shapes.Ellipse>("GlowTop").Fill = Glow(Appearance.Palette(dark)["GlowA"], dark ? 0.52 : 0.42);
        Find<System.Windows.Shapes.Ellipse>("GlowBottom").Fill = Glow(Appearance.Palette(dark)["GlowB"], dark ? 0.4 : 0.36);
        // A Windows contrast theme wins over the app's palette: every surface, text and accent uses the system's chosen colours, and the glows go.
        if (SystemParameters.HighContrast)
        {
            foreach ((string name, Brush brush) in new (string, Brush)[] { ("Background", SystemColors.WindowBrush), ("Surface", SystemColors.WindowBrush), ("Sidebar", SystemColors.WindowBrush), ("Glass", SystemColors.WindowBrush), ("Menu", SystemColors.WindowBrush), ("GlassHover", SystemColors.HighlightBrush), ("Text", SystemColors.WindowTextBrush), ("Muted", SystemColors.WindowTextBrush), ("Border", SystemColors.WindowTextBrush), ("GlassBorder", SystemColors.WindowTextBrush), ("Ring", SystemColors.WindowTextBrush), ("Primary", SystemColors.HighlightBrush), ("PrimarySoft", SystemColors.WindowBrush), ("Accent", SystemColors.HighlightBrush), ("AccentHover", SystemColors.HighlightBrush), ("OnAccent", SystemColors.HighlightTextBrush), ("Success", SystemColors.WindowTextBrush), ("SuccessSoft", SystemColors.WindowBrush), ("Danger", SystemColors.WindowTextBrush), ("DangerSoft", SystemColors.WindowBrush), ("Phone", SystemColors.HighlightBrush), ("PhoneSoft", SystemColors.WindowBrush), ("Mint", SystemColors.HighlightBrush), ("Scrim", SystemColors.WindowBrush) })
                Window.Resources[name] = brush;
            Find<System.Windows.Shapes.Ellipse>("GlowTop").Fill = Brushes.Transparent;
            Find<System.Windows.Shapes.Ellipse>("GlowBottom").Fill = Brushes.Transparent;
        }
        Find<ComboBox>("AppearanceSelector").SelectedItem = mode;
        Find<TextBlock>("AppearanceStatus").Text = mode == "System" ? "Following Windows · " + EffectiveTheme : EffectiveTheme + " appearance";
    }
    /// <summary>The design's glow: a radial gradient from the colour at <paramref name="alpha"/> to a third of it at 55%, then clear (no opacity mask, so drifting stays cheap).</summary>
    private static RadialGradientBrush Glow(string hex, double alpha)
    {
        Color color = (Color)ColorConverter.ConvertFromString(hex);
        RadialGradientBrush brush = new()
        {
            GradientStops = { new(Color.FromArgb((byte)(alpha * 255), color.R, color.G, color.B), 0), new(Color.FromArgb((byte)(alpha * 0.33 * 255), color.R, color.G, color.B), 0.55), new(Color.FromArgb(0, color.R, color.G, color.B), 1) }
        };
        brush.Freeze();
        return brush;
    }
    private void SystemThemeChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // Turning a contrast theme on or off also arrives here, whatever appearance is chosen.
        if (Store.Preferences.Theme == "System" || e.Category is UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color)
            Ui(() => ApplyTheme(Store.Preferences.Theme));
    }
    public void Render(string path, int width, int height)
    {
        FrameworkElement view = (FrameworkElement)Window.Content;
        view.SetResourceReference(Panel.BackgroundProperty, "Background");
        // Offscreen exports have no live window layout loop to invalidate old text sizes.
        static void InvalidateTree(DependencyObject node)
        {
            if (node is UIElement element)
            {
                element.InvalidateMeasure();
                element.InvalidateArrange();
            }
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
                InvalidateTree(VisualTreeHelper.GetChild(node, index));
        }
        InvalidateTree(view);
        view.Measure(new(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        RenderTargetBitmap bitmap = new(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream file = File.Create(path);
        encoder.Save(file);
    }
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose || preview)
        {
            Dispose();
            return;
        }
        if (!exitRequested && Store.Preferences.CloseToTray)
        {
            e.Cancel = true;
            Window.Hide();
            if (!trayNoticeShown && notifications != null)
            {
                trayNoticeShown = true;
                notifications.BalloonTipTitle = "hopo is still running";
                notifications.BalloonTipText = "Receiving and sync continue in the tray. Use Exit hopo to stop the server.";
                notifications.ShowBalloonTip(4000);
            }
            return;
        }
        if (closing)
        {
            e.Cancel = true;
            return;
        }
        if (!preview && Engine.Transfers.Records.Any(r => !r.Terminal) && MessageBox.Show(Window, "Stop active transfers and close hopo? Files already verified and saved will stay on disk.", "Close hopo", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        e.Cancel = true;
        closing = true;
        Window.IsEnabled = false;
        Tell("Closing connections and saving transfer history…");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        try
        {
            await Engine.ShutdownAsync(timeout.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
        finally { allowClose = true; Dispose(); Window.Close(); }
    }
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        networkTimer.Stop();
        later.Stop();
        shortcut?.Dispose();
        if (!preview)
            SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
        Engine.Dispose();
        notifications?.Dispose();
        trayIcon?.Dispose();
        identity.Dispose();
    }
}
