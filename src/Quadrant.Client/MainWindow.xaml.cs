using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Quic;
using System.Net.Sockets;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Quadrant.Interop;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Discovery;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;
using Windows.ApplicationModel.DataTransfer;
using VirtualKey = Windows.System.VirtualKey;

namespace Quadrant.Client;

/// <summary>
/// The shell. Connect lists the hosts this PC paired with and the ones on the local network, connects (asking for the
/// PIN a new host shows), chooses monitors and shows the running session; each stream shows in its own window, which
/// <see cref="RemoteSession"/> opens. Share this PC turns hosting on and off and shows how to reach this PC; while
/// another PC pairs with it, every page shows the PIN to enter there. Settings holds the stream settings.
/// </summary>
public sealed partial class MainWindow : Window
{
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    private readonly ClientSettings _settings = ClientSettings.Load();
    private readonly DispatcherQueueTimer _statsTimer;
    private readonly HostBrowser _browser = new();
    private readonly DispatcherQueueTimer _hostTimer;
    private readonly ObservableCollection<HostEntry> _hosts = [];
    private readonly bool _ready;
    private int _refreshQueued;
    private RemoteSession? _session;
    private IHostControl _host;
    private HostView _view = new(HostingState.Off, null);
    private PairingAttempt? _shownAttempt;
    private bool _updatingSwitch;
    private bool _changingHost;
    private bool _serviceBusy;
    private bool _refreshing;
    private string _addresses = "";
    private long _addressesAt;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        var scale = Win32.Scale(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1100 * scale), (int)(760 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(640 * scale);
            presenter.PreferredMinimumHeight = (int)(480 * scale);
        }

        MbpsBox.Value = _settings.MaxMbps;
        FecBox.Value = _settings.FecPercent;
        NameBox.Text = _settings.ClientName;
        HostsRepeater.ItemsSource = _hosts;
        _statsTimer = DispatcherQueue.CreateTimer();
        _statsTimer.Interval = TimeSpan.FromSeconds(1);
        _statsTimer.Tick += (_, _) => UpdateStats();
        Closed += OnClosed;
        _browser.Found += _ => QueueRefresh();
        _browser.Lost += _ => QueueRefresh();
        RefreshHosts();

        _host = ServiceHost.IsInstalled() ? new ServiceHost() : new LocalAgent(_settings);
        try
        {
            _host.Resume();
        }
        catch (Exception e) when (IsHostError(e))
        {
            Show(InfoBarSeverity.Error, $"Could not start sharing this PC: {e.Message}");
        }

        _hostTimer = DispatcherQueue.CreateTimer();
        _hostTimer.Interval = TimeSpan.FromSeconds(1);
        _hostTimer.Tick += (_, _) => _ = RefreshHostingAsync();
        _hostTimer.Start();
        _ = RefreshHostingAsync();
        _ = CheckServiceUpdateAsync();
        _ready = true;
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var page = args.IsSettingsSelected ? "Settings" : (args.SelectedItem as NavigationViewItem)?.Tag as string;
        ConnectPage.Visibility = page == "Connect" ? Visibility.Visible : Visibility.Collapsed;
        HostPage.Visibility = page == "Host" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnHostingToggled(object sender, RoutedEventArgs e)
    {
        if (!_updatingSwitch)
            await SetHostingAsync(HostingSwitch.IsOn);
    }

    private async void OnPairClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _host.AllowPairingAsync();
        }
        catch (HostServiceException ex)
        {
            Show(InfoBarSeverity.Error, $"Could not allow pairing: {ex.Message}");
        }

        await RefreshHostingAsync();
    }

    private async Task SetHostingAsync(bool hosting)
    {
        _changingHost = true;
        HostingSwitch.IsEnabled = false;
        HostingCard.Description = hosting ? "Starting..." : "Stopping...";
        try
        {
            await _host.SetHostingAsync(hosting);
        }
        catch (Exception e) when (IsHostError(e))
        {
            Show(InfoBarSeverity.Error, $"Could not turn sharing {(hosting ? "on" : "off")}: {e.Message}");
        }
        finally
        {
            _changingHost = false;
        }

        await RefreshHostingAsync();
    }

    private static bool IsHostError(Exception e) => e is HostServiceException or Win32Exception or TimeoutException or IOException or UnauthorizedAccessException;

    private async void OnInstallServiceClick(object sender, RoutedEventArgs e)
    {
        var allowCtrlAltDel = new CheckBox { Content = "Let other PCs press Ctrl+Alt+Del (turns on the Windows policy that allows services to)", IsChecked = true };
        var content = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Wrapped("Windows asks for an administrator next. The service installs to Program Files and shares this PC as SYSTEM, so your other PCs can answer UAC prompts and the lock screen."),
                Wrapped("It is a new host to your other PCs, so each one pairs with it once."),
                allowCtrlAltDel,
            },
        };
        if (!await ConfirmAsync("Install the Quadrant service?", content, "Install", ContentDialogButton.Primary))
            return;

        var hosting = _view.State is HostingState.Starting or HostingState.Running;
        if (!await RunServiceSetupAsync("Installing the Quadrant service...", () => ServiceHost.InstallAsync(allowCtrlAltDel.IsChecked == true), "install"))
            return;

        // Both hosts listen on the same ports, so this app's own agent stops before the service's starts.
        await SwitchHostAsync(new ServiceHost(), hosting);
        Show(InfoBarSeverity.Success, "The Quadrant service is installed. Your other PCs pair with it once, since it is a new host to them.");
    }

    private async void OnUpdateServiceClick(object sender, RoutedEventArgs e)
    {
        if (!await RunServiceSetupAsync("Updating the Quadrant service...", () => ServiceHost.InstallAsync(allowCtrlAltDel: false), "update"))
            return;

        UpdateServiceCard.Visibility = Visibility.Collapsed;
        Show(InfoBarSeverity.Success, "The Quadrant service is up to date.");
    }

    private async void OnRemoveServiceClick(object sender, RoutedEventArgs e)
    {
        var content = Wrapped("This PC is then shared only while Quadrant is open, and your other PCs cannot answer UAC prompts or the lock screen. Its pairings stay, for if you install it again.");
        if (!await ConfirmAsync("Remove the Quadrant service?", content, "Remove", ContentDialogButton.Close))
            return;

        var hosting = _view.State is HostingState.Starting or HostingState.Running;
        if (!await RunServiceSetupAsync("Removing the Quadrant service...", ServiceHost.UninstallAsync, "remove"))
            return;

        await SwitchHostAsync(new LocalAgent(_settings), hosting);
        Show(InfoBarSeverity.Success, "The Quadrant service is removed.");
    }

    /// <summary>Hands sharing over to <paramref name="next"/>, stopping the current host first and turning the next on when <paramref name="hosting"/>.</summary>
    private async Task SwitchHostAsync(IHostControl next, bool hosting)
    {
        if (!_host.IsService)
            await SetHostingAsync(false);

        _host = next;
        if (hosting)
            await SetHostingAsync(true);
        else
            await RefreshHostingAsync();
    }

    /// <summary>Runs the service's install or uninstall as an administrator; false when it failed or the user declined.</summary>
    private async Task<bool> RunServiceSetupAsync(string busy, Func<Task<int?>> setup, string action)
    {
        _serviceBusy = true;
        ShowHosting(_view);
        Show(InfoBarSeverity.Informational, busy);
        try
        {
            switch (await setup())
            {
                case 0:
                    Message.IsOpen = false;
                    return true;
                case null:
                    Message.IsOpen = false;
                    return false;
                default:
                    Show(InfoBarSeverity.Error, $"Could not {action} the Quadrant service. Why is in install.log in {HostService.LogDirectory}, which administrators can read.");
                    return false;
            }
        }
        catch (Win32Exception e)
        {
            Show(InfoBarSeverity.Error, $"Could not {action} the Quadrant service: {e.Message}");
            return false;
        }
        finally
        {
            _serviceBusy = false;
            ShowHosting(_view);
        }
    }

    /// <summary>Offers to update the service when the app's Host folder has another build of it.</summary>
    private async Task CheckServiceUpdateAsync()
    {
        var update = _host.IsService && await Task.Run(ServiceHost.NeedsUpdate);
        UpdateServiceCard.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Asks the host for its state, then shows it; once a second, and after every change.</summary>
    private async Task RefreshHostingAsync()
    {
        if (_refreshing)
            return;

        _refreshing = true;
        HostView view;
        try
        {
            view = await _host.CheckAsync();
        }
        finally
        {
            _refreshing = false;
        }

        if (!_changingHost)
            ShowHosting(view);
    }

    /// <summary>Shows whether this PC hosts, how to reach it, and the PIN while another PC pairs.</summary>
    private void ShowHosting(HostView view)
    {
        if (view.Failure is { } failure)
            Show(InfoBarSeverity.Error, failure);

        var service = _host.IsService;
        var status = view.Status;
        if (status?.Fingerprint != _view.Status?.Fingerprint)
            QueueRefresh();

        _view = view;
        _updatingSwitch = true;
        HostingSwitch.IsOn = view.State is HostingState.Starting or HostingState.Running;
        HostingSwitch.IsEnabled = view.State is not (HostingState.Elsewhere or HostingState.Unavailable) && !_serviceBusy;
        _updatingSwitch = false;
        InstallServiceButton.IsEnabled = UpdateServiceButton.IsEnabled = RemoveServiceButton.IsEnabled = !_serviceBusy;

        HostBadge.Visibility = view.State == HostingState.Running ? Visibility.Visible : Visibility.Collapsed;
        HostingCard.Description = view.Detail ?? view.State switch
        {
            HostingState.Running when status!.Client is { } client => $"On. {client} is streaming this PC.",
            HostingState.Running when service => "On. Other PCs can connect, also at UAC prompts and the lock screen.",
            HostingState.Running => "On. Other PCs can connect while Quadrant is open here.",
            HostingState.Starting => "Starting...",
            HostingState.Elsewhere => "A Quadrant host started by hand, with another data folder, is sharing this PC. Its PIN and addresses are in its log.",
            _ when service => "Off. Turn this on, and your other PCs can connect, even while Quadrant is closed.",
            _ => "Off. Turn this on, and your other PCs can connect while Quadrant is open here.",
        };
        HostSubtitle.Text = service
            ? "Let your other PCs stream this PC's monitors, with keyboard and mouse, through the Quadrant service."
            : "Let your other PCs stream this PC's monitors, with keyboard and mouse, while Quadrant is open here.";
        InstallServiceCard.Visibility = service ? Visibility.Collapsed : Visibility.Visible;
        ServiceSection.Visibility = service ? Visibility.Visible : Visibility.Collapsed;
        HostDetails.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        if (status is not null)
            ShowHostDetails(status);

        ShowPairingAttempt(status?.Pairing);
    }

    private void ShowHostDetails(HostStatus status)
    {
        DetailsExpander.Header = status.HostName;
        HostClientText.Text = status.Client is { } client ? $"{client} is connected" : "Waiting for a PC to connect";
        HostPortsText.Text = $"UDP {status.ControlPort} (control) and {status.MediaPort} (media)";
        PairingCard.Header = status.PairingOpen ? "Pairing is on" : "Pairing is off";
        PairingCard.Description = status.PairingOpen
            ? "Connect from the new PC. This PC then shows a PIN to enter there."
            : $"{PairedCount(status.PairedClients)} paired with this one. Allow pairing to add another; it turns off again once one pairs.";
        PairButton.Visibility = status.PairingOpen ? Visibility.Collapsed : Visibility.Visible;
        UpdateAddresses(status.ControlPort);
    }

    private static string PairedCount(int count) => count switch
    {
        0 => "No PCs are",
        1 => "1 PC is",
        _ => $"{count} PCs are",
    };

    /// <summary>This PC's addresses, local network first, refreshed every few seconds; the port shows when it is not the default.</summary>
    private void UpdateAddresses(int port)
    {
        if (Environment.TickCount64 - _addressesAt < 5000)
            return;

        _addressesAt = Environment.TickCount64;
        var addresses = LocalHost.Addresses()
            .Select(a => (Text: port == QuicSettings.DefaultPort ? a.Address.ToString() : $"{a.Address}:{port}", a.Adapter))
            .ToList();
        var key = string.Join('\n', addresses);
        if (key == _addresses)
            return;

        _addresses = key;
        AddressList.Children.Clear();
        foreach (var (text, adapter) in addresses)
            AddressList.Children.Add(AddressRow(text, adapter));

        if (addresses.Count == 0)
            AddressList.Children.Add(new TextBlock { Text = "This PC has no network connection." });
    }

    private static StackPanel AddressRow(string address, string adapter)
    {
        var copy = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(6), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(copy, "Copy");
        AutomationProperties.SetName(copy, $"Copy {address}");
        copy.Click += (_, _) => Copy(address);
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = address, FontFamily = Mono, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center },
                copy,
                new TextBlock { Text = adapter, Style = Resource<Style>("CaptionTextBlockStyle"), Foreground = Resource<Brush>("TextFillColorTertiaryBrush"), VerticalAlignment = VerticalAlignment.Center },
            },
        };
    }

    /// <summary>Shows the PIN over every page while another PC pairs, and flashes the taskbar button when one starts.</summary>
    private void ShowPairingAttempt(PairingAttempt? attempt)
    {
        if (attempt == _shownAttempt)
            return;

        _shownAttempt = attempt;
        PairingBanner.Visibility = attempt is null ? Visibility.Collapsed : Visibility.Visible;
        if (attempt is null)
            return;

        PairingBannerTitle.Text = $"{attempt.ClientName} wants to connect to this PC";
        PairingBannerText.Text = $"Enter this PIN on {attempt.ClientName} to pair. If you did not try to connect from there, ignore it.";
        PairingPin.Text = $"{attempt.Pin[..3]} {attempt.Pin[3..]}";
        Win32.Flash(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
    }

    private void OnConnectClick(object sender, RoutedEventArgs e) => _ = ConnectAsync(AddressBox.Text.Trim());

    private void OnAddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
            _ = ConnectAsync(AddressBox.Text.Trim());
    }

    private void OnCardConnectClick(object sender, RoutedEventArgs e)
    {
        if (Entry(sender) is { } entry)
            Connect(entry);
    }

    private void OnCardDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Entry(sender) is { CanConnect: true } entry)
            Connect(entry);
    }

    private void OnCardMoreClick(object sender, RoutedEventArgs e)
    {
        if (Entry(sender) is not { } entry)
            return;

        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = "Copy address", Icon = new FontIcon { Glyph = "" } };
        copy.Click += (_, _) => Copy(entry.Address);
        menu.Items.Add(copy);
        if (entry.Recent is { } recent)
        {
            var forget = new MenuFlyoutItem { Text = "Forget", Icon = new FontIcon { Glyph = "" } };
            forget.Click += (_, _) => _ = ForgetAsync(recent);
            menu.Items.Add(forget);
        }

        menu.ShowAt((FrameworkElement)sender);
    }

    /// <summary>ItemsRepeater sets no DataContext for an x:Bind template, so each card's controls carry their entry in Tag.</summary>
    private static HostEntry? Entry(object sender) => (sender as FrameworkElement)?.Tag as HostEntry;

    /// <summary>A paired host found on the network is reached at its current address, which may have changed.</summary>
    private void Connect(HostEntry entry) => _ = ConnectAsync(entry.Address, entry.Name, rememberAs: entry.Recent?.Address);

    private async Task ForgetAsync(RecentHost host)
    {
        if (!await ConfirmAsync($"Forget {host.Name}?", Wrapped("Connecting to it again will need a new PIN from it."), "Forget", ContentDialogButton.Close))
            return;

        // Forgetting also removes the pairing, so the next connection asks for a PIN again.
        RemoteSession.PairedHosts(SessionOptions()).Remove(host.Fingerprint);
        _settings.Hosts.Remove(host);
        _settings.Save();
        RefreshHosts();
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e) => _session?.Disconnect();

    private void OnSettingChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_ready)
            SaveSettings();
    }

    private void OnNameLostFocus(object sender, RoutedEventArgs e) => SaveSettings();

    private void OnClosed(object sender, WindowEventArgs args)
    {
        SaveSettings();
        _hostTimer.Stop();
        _host.Close();
        _browser.Dispose();
        _session?.Disconnect("The app closed.");
    }

    /// <param name="name">The host's name, when known.</param>
    /// <param name="rememberAs">The address to keep in the recent list, when it differs from the one used now.</param>
    private async Task ConnectAsync(string address, string? name = null, string? rememberAs = null)
    {
        if (address.Length == 0 || _session is not null || Busy.IsActive)
            return;

        SaveSettings();
        Message.IsOpen = false;
        var label = name ?? address;
        SetBusy($"Connecting to {label}...");
        var options = SessionOptions();
        var askPin = new PinPrompt(_ => AskPinFromAnyThreadAsync(label));
        RemoteSession? session = null;
        try
        {
            session = await Task.Run(() => RemoteSession.ConnectAsync(address, options, askPin));
            SetBusy(null);
            _settings.Remember(rememberAs ?? address, session.HostName, session.HostFingerprint);
            _settings.Save();
            RefreshHosts();
            if (await PickMonitorsAsync(session) is not { } monitors)
                return;

            _session = session;
            SessionTitle.Text = $"Streaming from {session.HostName}";
            var detail = $"{session.RemoteEndPoint}{(session.Paired ? " · paired just now" : "")}";
            SessionDetail.Text = detail;
            session.ConnectionChanged += lost => DispatcherQueue.TryEnqueue(() =>
            {
                SessionTitle.Text = lost is null ? $"Streaming from {session.HostName}" : $"Reconnecting to {session.HostName}...";
                SessionDetail.Text = lost ?? detail;
            });
            SessionStats.Text = "Starting...";
            SessionPanel.Visibility = Visibility.Visible;
            UpdateButtons();
            _statsTimer.Start();
            var running = session;
            var reason = await Task.Run(() => running.RunAsync(monitors));
            Show(InfoBarSeverity.Informational, reason);
        }
        catch (PairingCanceledException)
        {
        }
        catch (Exception e) when (e is ControlProtocolException or QuicException or SocketException or IOException or NotSupportedException or PlatformNotSupportedException)
        {
            Show(InfoBarSeverity.Error, $"Could not connect to {label}: {e.Message}");
        }
        finally
        {
            _statsTimer.Stop();
            _session = null;
            SessionPanel.Visibility = Visibility.Collapsed;
            SetBusy(null);
            if (session is not null)
                await Task.Run(async () => await session.DisposeAsync());
        }
    }

    /// <summary>Asks for the PIN on the window's thread while the connection waits on another.</summary>
    private Task<int?> AskPinFromAnyThreadAsync(string label)
    {
        var result = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                ConnectingText.Text = $"Pairing with {label}...";
                result.SetResult(await AskPinAsync(label));
            }
            catch (Exception e)
            {
                result.SetException(e);
            }
        });
        if (!queued)
            result.SetResult(null);

        return result.Task;
    }

    private async Task<int?> AskPinAsync(string label)
    {
        var pinBox = new TextBox
        {
            PlaceholderText = "000 000",
            MaxLength = 7,
            FontFamily = Mono,
            FontSize = 28,
            TextAlignment = TextAlignment.Center,
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } },
        };
        AutomationProperties.SetName(pinBox, "PIN");
        var error = new TextBlock { Text = "The PIN is six digits.", Foreground = Resource<Brush>("SystemFillColorCriticalBrush"), Visibility = Visibility.Collapsed };
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Pair with {label}",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"{label} now shows a PIN. Enter it here to pair this PC with it; you only do this once.", TextWrapping = TextWrapping.Wrap },
                    pinBox,
                    error,
                },
            },
            PrimaryButtonText = "Pair",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        while (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (PinPairing.TryParse(pinBox.Text, out var pin))
                return pin;

            error.Visibility = Visibility.Visible;
        }

        return null;
    }

    private async Task<List<string>?> PickMonitorsAsync(RemoteSession session)
    {
        var boxes = new List<(CheckBox Box, MonitorInfo Monitor)>();
        var list = new StackPanel { Spacing = 4 };
        foreach (var monitor in session.Monitors)
        {
            var box = new CheckBox
            {
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = monitor.DisplayName + (monitor.IsPrimary ? " (primary)" : "") },
                        new TextBlock { Text = monitor.Mode, Style = Resource<Style>("CaptionTextBlockStyle"), Foreground = Resource<Brush>("TextFillColorSecondaryBrush") },
                    },
                },
                IsChecked = true,
            };
            boxes.Add((box, monitor));
            list.Children.Add(box);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Monitors on {session.HostName}",
            Content = new StackPanel { Spacing = 12, Children = { new TextBlock { Text = "Each one opens in its own window.", TextWrapping = TextWrapping.Wrap }, list } },
            PrimaryButtonText = "Stream",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        while (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Monitor.Id).ToList();
            if (chosen.Count > 0)
                return chosen;
        }

        return null;
    }

    private void UpdateStats()
    {
        if (_session is not { } session)
            return;

        var text = new StringBuilder();
        foreach (var view in session.Views)
        {
            var s = view.Latest;
            var started = view.Started;
            text.Append($"{started.MonitorId}  {started.Width}x{started.Height}  {s.FramesPerSecond,4:F0} fps");
            if (session.Clock.Synced)
                text.Append($"  {s.HostPresentToShownP50 / 1000.0:F1} ms (p99 {s.HostPresentToShownP99 / 1000.0:F1})");

            text.AppendLine($"  decode {s.DecodeP50 / 1000.0:F2} ms");
        }

        text.Append($"Round trip {session.Clock.RoundTripMicros / 1000.0:F2} ms");
        SessionStats.Text = text.ToString();
    }

    private RemoteSessionOptions SessionOptions() => new()
    {
        ClientName = _settings.ClientName,
        MaxMbps = _settings.MaxMbps,
        FecPercent = _settings.FecPercent,
    };

    private void SaveSettings()
    {
        if (!double.IsNaN(MbpsBox.Value))
            _settings.MaxMbps = Math.Clamp(MbpsBox.Value, 2, 1000);

        if (!double.IsNaN(FecBox.Value))
            _settings.FecPercent = (byte)Math.Clamp(FecBox.Value, 0, 50);

        if (!string.IsNullOrWhiteSpace(NameBox.Text))
            _settings.ClientName = NameBox.Text.Trim();

        _settings.Save();
    }

    /// <summary>Refreshes the lists once for any number of discovery events that arrive together; any thread.</summary>
    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0)
            return;

        DispatcherQueue.TryEnqueue(() =>
        {
            Volatile.Write(ref _refreshQueued, 0);
            RefreshHosts();
        });
    }

    /// <summary>Paired hosts first, in the order last connected, then the others on this network; this PC's own host is left out.</summary>
    private void RefreshHosts()
    {
        var nearby = _browser.Hosts;
        var entries = _settings.Hosts.Select(h => HostEntry.Paired(h, nearby.FirstOrDefault(n => n.Fingerprint == h.Fingerprint))).ToList();
        entries.AddRange(nearby
            .Where(n => n.Fingerprint != _view.Status?.Fingerprint && !_settings.Hosts.Any(h => h.Fingerprint == n.Fingerprint))
            .OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(HostEntry.Found));

        // Rebuilding the cards would move keyboard focus, so only a change rebuilds them.
        if (!entries.Select(e => e.Key).SequenceEqual(_hosts.Select(e => e.Key)))
        {
            _hosts.Clear();
            foreach (var entry in entries)
                _hosts.Add(entry);
        }

        NoHosts.Visibility = _hosts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateButtons()
    {
        var idle = _session is null && !Busy.IsActive;
        ConnectButton.IsEnabled = idle;
        HostsArea.IsEnabled = idle;
    }

    /// <summary>Shows what the app is waiting for, or nothing.</summary>
    private void SetBusy(string? waitingFor)
    {
        Busy.IsActive = waitingFor is not null;
        ConnectingPanel.Visibility = waitingFor is null ? Visibility.Collapsed : Visibility.Visible;
        ConnectingText.Text = waitingFor ?? "";
        UpdateButtons();
    }

    private void Show(InfoBarSeverity severity, string text)
    {
        Message.Severity = severity;
        Message.Message = text;
        Message.IsOpen = true;
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];

    private static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    /// <summary>Asks before doing something with a dialog of Primary and Cancel; true when the user chose Primary.</summary>
    private async Task<bool> ConfirmAsync(string title, UIElement content, string primary, ContentDialogButton defaultButton)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = defaultButton,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private static void Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
    }
}
