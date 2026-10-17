using System.ComponentModel;
using System.Net.Quic;
using System.Net.Sockets;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Discovery;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;
using VirtualKey = Windows.System.VirtualKey;

namespace Quadrant.Client;

/// <summary>
/// The shell: hosts on the local network, recent hosts, connecting (with PIN pairing for a new host), choosing
/// monitors, settings, and the running session's statistics. Each stream shows in its own window, which
/// <see cref="RemoteSession"/> opens. It also turns hosting on this PC on and off, and shows the host's ports,
/// addresses and pairing PIN.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly ClientSettings _settings = ClientSettings.Load();
    private readonly DispatcherQueueTimer _statsTimer;
    private readonly HostBrowser _browser = new();
    private readonly LocalAgent _agent = new();
    private readonly DispatcherQueueTimer _hostTimer;
    private int _refreshQueued;
    private RemoteSession? _session;
    private HostStatus? _hostStatus;
    private bool _updatingSwitch;
    private bool _stoppingHost;
    private string _addresses = "";
    private long _addressesAt;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 720));
        MbpsBox.Value = _settings.MaxMbps;
        FecBox.Value = _settings.FecPercent;
        NameBox.Text = _settings.ClientName;
        _statsTimer = DispatcherQueue.CreateTimer();
        _statsTimer.Interval = TimeSpan.FromSeconds(1);
        _statsTimer.Tick += (_, _) => UpdateStats();
        Closed += OnClosed;
        _browser.Found += _ => QueueRefresh();
        _browser.Lost += _ => QueueRefresh();
        RefreshHosts();

        _hostTimer = DispatcherQueue.CreateTimer();
        _hostTimer.Interval = TimeSpan.FromSeconds(1);
        _hostTimer.Tick += (_, _) => UpdateHosting();
        _hostTimer.Start();
        if (_settings.Hosting && _agent.Check().State == HostingState.Off)
            StartHost();

        UpdateHosting();
    }

    private async void OnHostingToggled(object sender, RoutedEventArgs e)
    {
        if (_updatingSwitch)
            return;

        _settings.Hosting = HostingSwitch.IsOn;
        _settings.Save();
        if (HostingSwitch.IsOn)
        {
            StartHost();
        }
        else
        {
            _stoppingHost = true;
            HostingSwitch.IsEnabled = false;
            HostState.Text = "Stopping the host...";
            await _agent.StopAsync(_hostStatus);
            _stoppingHost = false;
        }

        UpdateHosting();
    }

    private void OnPairClick(object sender, RoutedEventArgs e)
    {
        if (_hostStatus is { } status)
            LocalAgent.AllowPairing(status);
    }

    private void StartHost()
    {
        try
        {
            _agent.Start(_settings.AgentPath);
        }
        catch (Exception e) when (e is FileNotFoundException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            _settings.Hosting = false;
            _settings.Save();
            Show(InfoBarSeverity.Error, $"Could not start the host: {e.Message}");
        }
    }

    /// <summary>Shows whether this PC hosts, on which ports and addresses, and the pairing PIN; once a second.</summary>
    private void UpdateHosting()
    {
        if (_stoppingHost)
            return;

        if (_agent.TakeFailure() is { } failure)
        {
            _settings.Hosting = false;
            _settings.Save();
            Show(InfoBarSeverity.Error, $"{failure} The full log is {LocalAgent.LogFile}.");
        }

        var (state, status) = _agent.Check();
        if (status?.Fingerprint != _hostStatus?.Fingerprint)
            QueueRefresh();

        _hostStatus = status;
        _updatingSwitch = true;
        HostingSwitch.IsOn = state != HostingState.Off;
        HostingSwitch.IsEnabled = state != HostingState.Elsewhere;
        _updatingSwitch = false;

        HostState.Text = state switch
        {
            HostingState.Running => Describe(status!),
            HostingState.Starting => "Starting the host...",
            HostingState.Elsewhere => "A Quadrant host started by the Quadrant service, or with another data folder, is running on this PC. Its ports and PIN are in its console or log.",
            _ => "Not hosting. Turn this on to stream this PC's monitors to another PC while Quadrant is open.",
        };
        HostAddresses.Text = status is null ? "" : Addresses(status.ControlPort);
        PairButton.Visibility = status is { Pin: null } ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string Describe(HostStatus status)
    {
        var text = new StringBuilder($"Hosting as {status.HostName} on UDP {status.ControlPort} (control) and {status.MediaPort} (media).");
        if (status.Client is { } client)
            text.Append($" {client} is connected.");

        text.AppendLine();
        text.AppendLine(status.Pin is { } pin
            ? $"Pairing PIN: {pin}. A PC connecting for the first time asks for it."
            : $"{status.PairedClients} paired PC(s); pairing is closed.");
        text.Append("Other PCs connect to one of these addresses:");
        return text.ToString();
    }

    /// <summary>This PC's addresses with the host's port, refreshed every few seconds.</summary>
    private string Addresses(int port)
    {
        if (Environment.TickCount64 - _addressesAt > 5000)
        {
            _addresses = string.Join(Environment.NewLine, LocalHost.Addresses().Select(a => $"{$"{a.Address}:{port}",-22} {a.Adapter}"));
            _addressesAt = Environment.TickCount64;
        }

        return _addresses;
    }

    private void OnConnectClick(object sender, RoutedEventArgs e) => _ = ConnectAsync(AddressBox.Text.Trim());

    private void OnAddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
            _ = ConnectAsync(AddressBox.Text.Trim());
    }

    private void OnConnectRecentClick(object sender, RoutedEventArgs e)
    {
        if (SelectedHost() is { } host)
        {
            // A paired host found on the network is reached at its current address, which may have changed.
            _ = ConnectAsync(Nearby(host)?.Address ?? host.Address, rememberAs: host.Address);
        }
        else if (SelectedNearby() is { } nearby)
        {
            _ = ConnectAsync(nearby.Address);
        }
    }

    private void OnHostDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OnConnectRecentClick(sender, e);

    private void OnHostSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HostsList.SelectedItem is not null)
            NearbyList.SelectedItem = null;

        UpdateButtons();
    }

    private void OnNearbySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NearbyList.SelectedItem is not null)
            HostsList.SelectedItem = null;

        UpdateButtons();
    }

    private void OnForgetClick(object sender, RoutedEventArgs e)
    {
        if (SelectedHost() is not { } host)
            return;

        // Forgetting also removes the pairing, so the next connection asks for a PIN again.
        RemoteSession.PairedHosts(SessionOptions()).Remove(host.Fingerprint);
        _settings.Hosts.Remove(host);
        _settings.Save();
        RefreshHosts();
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e) => _session?.Disconnect();

    private void OnClosed(object sender, WindowEventArgs args)
    {
        SaveSettings();
        _hostTimer.Stop();
        _agent.StopOwned();
        _browser.Dispose();
        _session?.Disconnect("The app closed.");
    }

    /// <param name="rememberAs">The address to keep in the recent list, when it differs from the one used now.</param>
    private async Task ConnectAsync(string address, string? rememberAs = null)
    {
        if (address.Length == 0 || _session is not null || Busy.IsActive)
            return;

        SaveSettings();
        Message.IsOpen = false;
        SetBusy(true);
        var options = SessionOptions();
        RemoteSession? session = null;
        try
        {
            try
            {
                session = await Task.Run(() => RemoteSession.ConnectAsync(address, options, pin: null));
            }
            catch (PairingRequiredException)
            {
                SetBusy(false);
                if (await AskPinAsync(address) is not { } pin)
                    return;

                SetBusy(true);
                session = await Task.Run(() => RemoteSession.ConnectAsync(address, options, pin));
            }

            SetBusy(false);
            _settings.Remember(rememberAs ?? address, session.HostName, session.HostFingerprint);
            _settings.Save();
            RefreshHosts();
            if (await PickMonitorsAsync(session) is not { } monitors)
                return;

            _session = session;
            SessionTitle.Text = $"{session.HostName} at {session.RemoteEndPoint}{(session.Paired ? ", paired just now" : "")}";
            SessionStats.Text = "Starting...";
            SessionPanel.Visibility = Visibility.Visible;
            UpdateButtons();
            _statsTimer.Start();
            var running = session;
            var reason = await Task.Run(() => running.RunAsync(monitors));
            Show(InfoBarSeverity.Informational, reason);
        }
        catch (Exception e) when (e is ControlProtocolException or QuicException or SocketException or IOException or NotSupportedException or PlatformNotSupportedException)
        {
            Show(InfoBarSeverity.Error, $"Could not connect to {address}: {e.Message}");
        }
        finally
        {
            _statsTimer.Stop();
            _session = null;
            SessionPanel.Visibility = Visibility.Collapsed;
            SetBusy(false);
            if (session is not null)
                await Task.Run(async () => await session.DisposeAsync());
        }
    }

    private async Task<int?> AskPinAsync(string address)
    {
        var pinBox = new TextBox { PlaceholderText = "123456", MaxLength = 7 };
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Pair with this host",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"{address} has not paired with this computer. Enter the PIN the host shows, under This PC in Quadrant on the host (or in the agent's console or log).", TextWrapping = TextWrapping.Wrap },
                    pinBox,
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

            pinBox.Header = "The PIN is six digits.";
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
                Content = $"{monitor.DisplayName}: {monitor.Mode}{(monitor.IsPrimary ? ", primary" : "")}",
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

    private void RefreshHosts()
    {
        var selectedHost = SelectedHost()?.Fingerprint;
        var selectedNearby = SelectedNearby()?.Instance;
        var nearby = _browser.Hosts;
        HostsList.Items.Clear();
        foreach (var host in _settings.Hosts)
        {
            var online = nearby.FirstOrDefault(h => h.Fingerprint == host.Fingerprint);
            var detail = online is null
                ? $"{host.Address}, last connected {host.LastConnected.LocalDateTime:g}"
                : $"On this network at {online.Address}";
            HostsList.Items.Add(Item(host, host.Name, detail));
            if (host.Fingerprint == selectedHost)
                HostsList.SelectedIndex = HostsList.Items.Count - 1;
        }

        NearbyList.Items.Clear();
        foreach (var host in nearby.OrderBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            // Paired hosts show under Recent hosts, and this PC's own host is not one to connect to.
            if (_settings.Hosts.Any(h => h.Fingerprint == host.Fingerprint) || host.Fingerprint == _hostStatus?.Fingerprint)
                continue;

            var detail = host.Version != ControlMessage.ProtocolVersion
                ? $"{host.Address}, runs a different version of Quadrant"
                : $"{host.Address}, {(host.PairingOpen ? "ready to pair" : "pairing is closed on the host")}";
            NearbyList.Items.Add(Item(host, host.Name, detail));
            if (host.Instance == selectedNearby)
                NearbyList.SelectedIndex = NearbyList.Items.Count - 1;
        }

        NoHosts.Visibility = _settings.Hosts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoNearby.Visibility = NearbyList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private static ListViewItem Item(object tag, string title, string detail) => new()
    {
        Tag = tag,
        Content = new StackPanel
        {
            Padding = new Thickness(0, 6, 0, 6),
            Children =
            {
                new TextBlock { Text = title, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
                new TextBlock { Text = detail, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] },
            },
        },
    };

    private DiscoveredHost? Nearby(RecentHost host) => _browser.Hosts.FirstOrDefault(h => h.Fingerprint == host.Fingerprint);

    private RecentHost? SelectedHost() => (HostsList.SelectedItem as ListViewItem)?.Tag as RecentHost;

    private DiscoveredHost? SelectedNearby() => (NearbyList.SelectedItem as ListViewItem)?.Tag as DiscoveredHost;

    private void UpdateButtons()
    {
        var idle = _session is null && !Busy.IsActive;
        ConnectButton.IsEnabled = idle;
        ConnectRecentButton.IsEnabled = idle && (SelectedHost() is not null || SelectedNearby() is not null);
        ForgetButton.IsEnabled = idle && SelectedHost() is not null;
    }

    private void SetBusy(bool busy)
    {
        Busy.IsActive = busy;
        UpdateButtons();
    }

    private void Show(InfoBarSeverity severity, string text)
    {
        Message.Severity = severity;
        Message.Message = text;
        Message.IsOpen = true;
    }
}
