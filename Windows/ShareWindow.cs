using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Diagnostics;
using Microsoft.Win32;

namespace Arcsec;

internal sealed partial class ShareWindow : Form
{
    private readonly PageTabs tabs = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly ComboBox video = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox androidVideo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox androidAuto = new() { Text = "Adjust Android quality to the connection", AutoSize = true, Checked = true };
    private readonly ComboBox captureDisplay = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private sealed record MonitorChoice(string Name, string Label, Size Size)
    {
        public override string ToString() => Label;
    }
    private readonly CheckBox autoVideo = new() { Text = "Adjust quality to the connection", AutoSize = true, Checked = true };
    private readonly CheckBox keepDisplayAwake = new() { Text = "Keep the shared display awake", AutoSize = true };
    private SharedDisplayPower? displayPower;
    private readonly ComboBox adapter = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox viewerIp = new() { PlaceholderText = "192.168.1.21" };
    private readonly TextBox hostIp = new() { PlaceholderText = "192.168.1.20" };
    private readonly TextBox receivedCode = new() { UseSystemPasswordChar = true, MaxLength = 64 };
    private readonly TextBox invitationCode = new() { ReadOnly = true, UseSystemPasswordChar = true };
    private readonly Label hostStatus = LabelOf("", Muted);
    private readonly Label viewStatus = LabelOf("", Muted);
    private readonly Button create = ButtonOf("Create invitation", primary: true);
    private readonly Button stop = ButtonOf("Stop sharing");
    private readonly Button stopAndForget = TextButton("Stop and forget viewer");
    private readonly Button allow = ButtonOf("Allow viewing", primary: true);
    private readonly Button decline = ButtonOf("Decline");
    private readonly Button copy = ButtonOf("Copy invitation code");
    private readonly Button connect = ButtonOf("Join once", primary: true);
    private readonly Button disconnect = ButtonOf("Disconnect");
    private readonly VideoDevice viewerDevice = new();
    private readonly Button pairViewer = ButtonOf("Pair by code");
    private readonly Button waitForViewer = ButtonOf("Start sharing", primary: true);
    private readonly Button startInternet = ButtonOf("Enable Internet");
    private readonly Button inviteInternet = TextButton("Invite over Internet");
    private readonly Button copyInternet = ButtonOf("Copy Internet setup code");
    private string? internetCode;
    private readonly Button forgetViewer = TextButton("Forget viewer");
    private readonly Button pairHost = ButtonOf("Pair by code");
    private readonly Button connectPaired = ButtonOf("Connect", primary: true);
    private readonly Button forgetHost = TextButton("Forget PC");
    private readonly CheckBox autoAccess = new() { Text = "Automatically allow viewing", AutoSize = true };
    private readonly CheckBox autoControl = new() { Text = "Allow keyboard and mouse automatically", AutoSize = true, Enabled = false };
    private readonly CheckBox virtualScreen = new() {
        Text = "Use a virtual screen (turns off other displays)", AutoSize = true, Enabled = false
    };
    private readonly System.Windows.Forms.Timer restoreDelay = new() { Interval = 10_000 };
    private bool switchingDisplay;
    private nint temporaryDisplay;
    private readonly Button allowControl = ButtonOf("Allow keyboard and mouse");
    private readonly Button revokeControl = ButtonOf("Revoke control");
    private readonly Label hostVideoStatus = LabelOf(string.Empty, Muted);
    private readonly Label deliveryStatus = LabelOf(string.Empty, Muted);
    private readonly CheckBox directVideo = new() { Text = "Display video directly on the GPU", AutoSize = true, Checked = true };
    private readonly CheckBox lowLatencyPreview = new() { Text = "Reduce display latency", AutoSize = true };
    private readonly CheckBox instantCursor = new() { Text = "Show the local cursor immediately", AutoSize = true };
    private readonly CheckBox minimizeToTray = new() { Text = "Minimize to the notification area", AutoSize = true, Checked = true };
    private readonly Button fullView = ButtonOf("Full screen   F11");
    private readonly Label viewerVideoStatus = LabelOf(string.Empty, Muted);
    private readonly Label controlStatus = LabelOf(string.Empty, Muted);
    private readonly Label copyStatus = LabelOf(string.Empty, Muted);
    private readonly Label pairedViewerStatus = LabelOf(string.Empty, Muted);
    private readonly Label pairedHostStatus = LabelOf(string.Empty, Muted);
    private readonly TableLayoutPanel hostSetup = Stack();
    private readonly TableLayoutPanel hostSession = Stack();
    private readonly TableLayoutPanel invitationPanel = Stack();
    private readonly TableLayoutPanel viewerSetup = Stack();
    private FlowLayoutPanel viewingApproval = null!;
    private TableLayoutPanel controlPanel = null!;
    private readonly PreviewSurface preview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Ink };
    private readonly TableLayoutPanel body = new() { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
    private sealed record WindowedView(TableLayoutPanel Layout, Rectangle Bounds, FormWindowState State);
    private WindowedView? windowed;
    private CancellationTokenSource? operation;
    private TaskCompletionSource<bool>? approval;
    private InputGrant? hostInput;
    private CancellationTokenSource? trustedConnection;
    private bool automaticallyAdmitted;
    private bool loadingAccess = true;
    private bool resumeOnUnlock;
    private bool closing;
    private readonly NotifyIcon tray = new();
    private FormWindowState restoreState = FormWindowState.Normal;

    public ShareWindow()
    {
        Text = ApplicationTitle;
        RefreshCaptureDisplays();
        captureDisplay.DropDown += (_, _) => RefreshCaptureDisplays();
        captureDisplay.SelectionChangeCommitted += (_, _) => RefreshWakeChoice();
        BuildLayout();
        tray.Icon = Icon;
        tray.Text = Text;
        TextChanged += (_, _) => tray.Text = Text;
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Open Arcsec", null, (_, _) => RestoreFromTray());
        tray.ContextMenuStrip.Items.Add("Exit Arcsec", null, (_, _) => Close());
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
        tray.BalloonTipClicked += (_, _) => RestoreFromTray();
        Resize += (_, _) => {
            if (closing || !Visible || tray.Visible) return;
            if (WindowState != FormWindowState.Minimized)
            {
                restoreState = WindowState;
                return;
            }
            if (!minimizeToTray.Checked) return;
            tray.Visible = true;
            Hide();
        };
        Shown += async (_, _) => {
            SelectNavigation();
            RefreshAdapters();
            RefreshPairedDevices();
            if (hasHost && !hasViewer) tabs.SelectedIndex = 1;
            try
            {
                var access = PairedDevices.ReadAccess();
                autoAccess.Checked = access.View;
                autoControl.Checked = access.Control;
                LoadPreferences();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                hostStatus.Text = e.Message;
                return;
            }
            finally { loadingAccess = false; }
            if (hasViewer && autoAccess.Checked) await StartSavedHostAsync();
        };
        FormClosing += (_, args) => {
            closing = true;
            StopDiscovery();
            StopSession();
            // Keep the UI thread available through the display restoration.
            if (switchingDisplay) args.Cancel = true;
        };
        FormClosed += (_, _) => {
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            SystemEvents.SessionSwitch -= SessionChanged;
            restoreDelay.Dispose();
            expireComputers.Dispose();
            viewerDevice.Dispose();
        };
        SystemEvents.SessionSwitch += SessionChanged;

        startNearby.Click += async (_, _) => await HostAsync(remember: true, nearby: true);
        joinNearby.Click += async (_, _) => await JoinNearbyAsync();
        create.Click += async (_, _) => await HostAsync();
        connect.Click += async (_, _) => await ViewAsync();
        pairViewer.Click += async (_, _) => await HostAsync(remember: true);
        waitForViewer.Click += async (_, _) => await HostAsync(wait: true);
        startInternet.Click += async (_, _) => {
            bool enabled = PairedDevices.InternetEnabled;
            string prompt = enabled
                ? "Disable Internet for the saved viewer? Its current setup code will stop working."
                : "Allow your saved viewer to connect over the Internet whenever sharing is on?\n\n" +
                  "Arcsec remembers this setting. Viewing and keyboard permissions still apply. " +
                  "Stop sharing or lock Windows to end access. Disable Internet to revoke the setup code.\n\n" +
                  "iroh publishes the PC’s relay location. Relays can see addresses and traffic volume. " +
                  "Direct video uses Cloudflare STUN. Desktop and input stay encrypted.";
            if (MessageBox.Show(this, prompt, enabled ? "Disable Internet" : "Enable Internet",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            try
            {
                if (enabled) PairedDevices.DisableInternet();
                else PairedDevices.EnableInternet();
                RefreshPairedDevices();
                if (!enabled) await HostAsync(wait: true);
                else hostStatus.Text = "Internet disabled. Start sharing to use the LAN.";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
            { hostStatus.Text = e.Message; }
        };
        copyInternet.Click += (_, _) => {
            if (internetCode is null) return;
            try { Clipboard.SetText(internetCode); copyInternet.Text = "Copied Internet setup code"; }
            catch (System.Runtime.InteropServices.ExternalException) { copyInternet.Text = "Clipboard busy. Try again"; }
        };
        inviteInternet.Click += async (_, _) => {
            if (captureDisplay.SelectedItem is not MonitorChoice) return;
            if (MessageBox.Show(this,
                $"Allow one Android viewer to see {SharedScreen} over the Internet?\n\n" +
                "Anyone with the invitation can start viewing within 15 minutes without further approval. " +
                "Send it privately. No device is saved and keyboard and mouse access stays off.\n\n" +
                "iroh relays can see addresses and traffic volume. Direct video uses Cloudflare STUN " +
                "and shares connection addresses with the viewer. The session ends on disconnect, " +
                "when you stop sharing or when Windows locks.",
                "One-time Internet invitation", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) == DialogResult.OK)
                await HostAsync(internet: true);
        };
        pairHost.Click += async (_, _) => await ViewAsync(remember: true);
        connectPaired.Click += async (_, _) => await ViewAsync(saved: true);
        forgetViewer.Click += (_, _) => ForgetDevice(PairedDevices.Viewer, "viewer", hostStatus);
        forgetHost.Click += (_, _) => ForgetDevice(PairedDevices.Host, "host", viewStatus);
        restoreDelay.Tick += (_, _) => EndReconnectWindow();
        virtualScreen.CheckedChanged += (_, _) => {
            if (!virtualScreen.Checked) EndReconnectWindow();
        };
        autoAccess.CheckedChanged += (_, _) => {
            autoControl.Enabled = autoAccess.Checked;
            virtualScreen.Enabled = autoAccess.Checked && !automaticallyAdmitted;
            if (!autoAccess.Checked) virtualScreen.Checked = false;
            if (!autoAccess.Checked) autoControl.Checked = false;
            if (!autoAccess.Checked && automaticallyAdmitted)
            {
                hostInput?.Revoke();
                trustedConnection?.Cancel();
            }
            SaveAccess();
        };
        autoControl.CheckedChanged += (_, _) => {
            if (!autoControl.Checked && automaticallyAdmitted && hostInput is { Permission: not 0 })
                RevokeControl();
            SaveAccess();
        };
        directVideo.CheckedChanged += (_, _) => lowLatencyPreview.Enabled = directVideo.Enabled && directVideo.Checked;
        stop.Click += (_, _) => { resumeOnUnlock = false; StopSession(); };
        stopAndForget.Click += (_, _) => ForgetDevice(PairedDevices.Viewer, "viewer", hostStatus, endSharing: true);
        disconnect.Click += (_, _) => StopSession();
        fullView.Click += (_, _) => EnterFullView();
        ClientSizeChanged += (_, _) => SizeFullView();
        allowControl.Click += (_, _) => {
            if (hostInput is not { } grant) return;
            grant.Allow();
            allowControl.Enabled = allowControl.Visible = false;
            revokeControl.Enabled = revokeControl.Visible = grant.Permission != 0;
            controlStatus.Text = revokeControl.Enabled ? "Keyboard and mouse control is active." : "Control is unavailable for this session.";
        };
        revokeControl.Click += (_, _) => RevokeControl();
        preview.EndFocus = () => {
            preview.Capture = false;
            disconnect.Focus();
        };
        allow.Click += (_, _) => approval?.TrySetResult(true);
        decline.Click += (_, _) => approval?.TrySetResult(false);
        copy.Click += (_, _) => {
            if (invitationCode.TextLength == 0) return;
            try
            {
                Clipboard.SetText(invitationCode.Text);
                copyStatus.Text = "Invitation copied.";
            }
            catch (System.Runtime.InteropServices.ExternalException) { copyStatus.Text = "Clipboard busy. Try copying again."; }
        };
        SetHostControls(false);
        SetViewerControls(false);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = restoreState;
        Activate();
        tray.Visible = false;
    }

    private void SaveAccess()
    {
        if (loadingAccess) return;
        try { PairedDevices.SaveAccess(autoAccess.Checked, autoControl.Checked); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            StopSession();
            MessageBox.Show(this, $"Could not save access settings. Sharing stopped. {e.Message}",
                ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task StartSavedHostAsync()
    {
        if (operation is not null || closing) return;
        var saved = ReadPairedDevice(PairedDevices.Viewer);
        if (saved is null) return;
        var local = LanInterface.Available().Where(n => n.Contains(saved.Address)).MaxBy(n => n.PrefixLength);
        if (local is null)
        {
            if (PairedDevices.InternetEnabled) await HostAsync(wait: true);
            else hostStatus.Text = "Join the saved device’s network, then click Start sharing.";
            return;
        }
        adapter.SelectedItem = local.Address;
        if (local.Address.Equals(adapter.SelectedItem)) await HostAsync(wait: true);
    }

    private void RevokeControl()
    {
        hostInput?.Revoke();
        // Reconnecting must not silently restore a revoked grant.
        if (trustedConnection is not null) autoControl.Checked = false;
        revokeControl.Enabled = revokeControl.Visible = false;
        controlStatus.Text = "Control revoked. Screen sharing continues.";
    }

    private const string ApplicationTitle = "Arcsec";

    private void RefreshCaptureDisplays()
    {
        var previous = captureDisplay.SelectedItem as MonitorChoice;
        // Bind the primary choice to its output just like any other display.
        // A later change of primary must not redirect a running share.
        var choices = new List<MonitorChoice>();
        foreach (var screen in Screen.AllScreens.OrderByDescending(s => s.Primary))
        {
            var label = screen.Primary ? "Main display" : $"Display {screen.DeviceName.Split("DISPLAY").Last()}";
            choices.Add(new(screen.DeviceName, $"{label} · {screen.Bounds.Width} × {screen.Bounds.Height}", screen.Bounds.Size));
        }
        captureDisplay.BeginUpdate();
        try
        {
            captureDisplay.Items.Clear();
            captureDisplay.Items.AddRange(choices.ToArray());
            captureDisplay.SelectedIndex = previous is null && choices.Count != 0
                ? 0 : choices.FindIndex(c => c.Name == previous?.Name);
        }
        finally { captureDisplay.EndUpdate(); }
        RefreshWakeChoice();
    }

    private void RefreshWakeChoice()
    {
        if (mode.SelectedItem is StreamMode.Recommended) SelectTargets();
        var target = captureDisplay.SelectedItem is MonitorChoice choice ? SharedDisplayPower.EligibleTarget(choice.Name) : null;
        if (!Equals(keepDisplayAwake.Tag, target)) keepDisplayAwake.Checked = false;
        keepDisplayAwake.Tag = target;
        keepDisplayAwake.Visible = target.HasValue;
    }

    private string SharedScreen => ((MonitorChoice)captureDisplay.SelectedItem!).Label;

    private async Task HostAsync(bool remember = false, bool wait = false, bool nearby = false, bool internet = false)
    {
        if (operation is not null) return;
        if (captureDisplay.SelectedItem is not MonitorChoice selectedDisplay)
        {
            hostStatus.Text = "Select an available display to share.";
            return;
        }
        bool internetInvite = internet;
        bool savedInternet = wait && PairedDevices.InternetEnabled;
        var local = adapter.SelectedItem as IPAddress;
        if (local is null && !internetInvite && !savedInternet)
        {
            hostStatus.Text = "No private IPv4 address is available. Join your LAN and refresh.";
            adapter.Focus();
            return;
        }

        var selectedNetwork = local is not null && (nearby || wait || remember)
            ? LanInterface.Available().FirstOrDefault(n => n.Address.Equals(local)) : null;
        var network = nearby ? selectedNetwork : null;
        if (nearby && network is null)
        {
            hostStatus.Text = "Your network changed. Refresh addresses in Settings under General.";
            return;
        }
        IPAddress? remote;
        PairedDevice? paired = null;
        PairedDevice? enrolled = null;
        using var activity = new CancellationTokenSource();
        using var changes = wait || remember ? new FileSystemWatcher { SynchronizingObject = this } : null;
        PairedDevice? WatchViewer() => PairedDevices.Viewer.Watch(changes!, () => {
            if (ReferenceEquals(operation, activity)) StopSession();
        });
        try
        {
            if (wait) paired = WatchViewer();
            if (remember && PairedDevices.Viewer.Read() is not null)
                throw new InvalidOperationException("Forget your saved viewer before pairing a different PC.");
            remote = nearby || internetInvite ? null : wait ? paired?.Address ?? throw new InvalidOperationException("Pair a viewer first.")
                : LanAddress.Parse(viewerIp.Text);
        }
        catch (Exception error) when (error is FormatException or IOException or InvalidOperationException or UnauthorizedAccessException
            or ArgumentException or System.ComponentModel.Win32Exception)
        {
            hostStatus.Text = error.Message;
            if (!wait) viewerIp.Focus();
            return;
        }

        operation = activity;
        SetHostControls(true);
        var profile = (VideoProfile)video.SelectedItem!;
        bool adaptive = autoVideo.Checked;
        var lan = internetInvite || local is null ? null : new TcpListener(local, Session.Port);
        void Listen()
        {
            if (lan is not null)
            {
                lan.Server.ExclusiveAddressUse = true;
                lan.Start(backlog: 2);
            }
            stopAndForget.Visible = wait;
            autoAccess.Visible = autoControl.Visible = wait || remember;
            virtualScreen.Visible = wait && profile.UseGpu && NativeVideo.CanCreateTemporaryDisplay();
        }
        try
        {
            using var identity = remember || wait ? PairedDevices.OpenIdentity() : null;
            using var initialInvitation = wait ? null : internetInvite ? Invitation.CreateInternet() : new Invitation(identity);
            var invitation = initialInvitation;
            var device = identity is null ? null : new DeviceAccess(identity, paired?.Fingerprint,
                remember ? fingerprint => {
                    PairedDevices.Viewer.Save(remote!, fingerprint);
                    enrolled = new PairedDevice(remote!, fingerprint);
                } : null);
            var comparison = network is null ? null : new NearbyPairing(network.PrefixLength,
                (peer, digits, token) => {
                    remote = peer;
                    return ConfirmNumbersAsync(peer, digits, host: true, token);
                });
            Listen();
            await using var relay = savedInternet || internetInvite ? new InternetRelay() : null;
            if (relay is not null)
            {
                hostStatus.Text = "Starting Internet access…";
                await relay.StartAsync(internetInvite ? RandomNumberGenerator.GetBytes(48) : PairedDevices.InternetSecret(paired!));
                activity.Token.ThrowIfCancellationRequested();
                if (savedInternet)
                {
                    internetCode = relay.Code;
                    copyInternet.Visible = true;
                }
            }

            if (network is not null)
            {
                hostStatus.Text = $"Select {Environment.MachineName} in Arcsec on your phone or PC.";
                nearbyWait.Text = $"Visible for 2 minutes on {local}. You’ll confirm a number before sharing.";
                nearbyWait.Visible = true;
                AnswerDiscovery(network);
            }
            else if (invitation is not null)
            {
                invitationCode.Text = internetInvite ? $"{relay!.Code}#{invitation.Code}" : invitation.Code;
                invitationPanel.Visible = copy.Enabled = true;
                hostStatus.Text = internetInvite
                    ? "Send this code privately. Choose Internet invitation on Android.\nView only · Expires in 15 minutes"
                    : $"Waiting for {remote} · Host address {local} · Invitation expires in 2 minutes";
            }
            using var captureDevice = new VideoDevice();
            do
            {
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(activity.Token);
                if (wait || remember) trustedConnection = connection;
                if (wait)
                {
                    hostStatus.Text = savedInternet
                        ? $"Internet enabled · {SharedScreen}\n" + (lan is null
                            ? "On your phone, tap Internet under Saved PCs."
                            : "Use Local network at home or Internet when away.")
                        : restoreDelay.Enabled
                        ? "Waiting for the saved viewer · Restoring displays in 10 s unless the viewer reconnects"
                        : $"Ready for the saved viewer on your local network · {SharedScreen}";
                }

                var input = new WindowsInput(selectedDisplay.Name);
                var grant = new InputGrant(input.Apply, input.Release, active => input.LocalCursor = active);
                hostInput = internetInvite ? null : grant;
                try
                {
                    var listener = lan ?? relay!.Listener;
                    TcpClient? accepted = null;
                    if (savedInternet)
                        (listener, accepted) = await relay!.AcceptAsync(lan, connection.Token);
                    using (accepted)
                    {
                        bool viaInternet = listener == relay?.Listener;
                        await RunHostConnectionAsync(listener, remote, invitation, device, profile, adaptive, selectedDisplay.Name,
                            input, grant, captureDevice, wait, remember, activity, connection.Token, comparison, viaInternet,
                            accepted, viaInternet ? null : relay?.Ticket, selectedNetwork?.PrefixLength ?? 0);
                    }
                }
                catch (Exception error) when ((wait || enrolled is not null) && !activity.IsCancellationRequested
                    && (error is OperationCanceledException or IOException || (savedInternet && error is TimeoutException)))
                {
                    // Closing a viewer, expiring its approval, or switching off automatic access
                    // ends this connection. The listener stays open for the next paired request.
                }
                finally
                {
                    trustedConnection = null;
                    grant.Revoke();
                    hostInput = null;
                    approval = null;
                    // Keep only the output and its power request for a quick
                    // reconnect. The next connection gets a new grant, TLS
                    // handshake, capture session and authenticated decision.
                    bool reuse = automaticallyAdmitted && temporaryDisplay != 0 && displayPower is not null
                        && autoAccess.Checked && !connection.IsCancellationRequested;
                    automaticallyAdmitted = false;
                    if (reuse) restoreDelay.Start();
                    else
                    {
                        int error = RestoreDisplays();
                        if (error != 0) throw new System.ComponentModel.Win32Exception(error,
                            $"Could not restore the previous display layout (Windows error {error}).");
                    }
                    if (!closing)
                    {
                        viewingApproval.Visible = controlPanel.Visible = false;
                        allow.Enabled = decline.Enabled = allowControl.Enabled = revokeControl.Enabled = false;
                        revokeControl.Visible = false;
                        virtualScreen.Enabled = autoAccess.Checked;
                        hostVideoStatus.Text = deliveryStatus.Text = string.Empty;
                        Text = ApplicationTitle;
                    }
                }
                // Pairing consumes the invitation and closes its listener. Only the
                // device actually enrolled in this session may request another view.
                if (!wait && enrolled is not null && !activity.IsCancellationRequested && !closing)
                {
                    var saved = WatchViewer();
                    if (saved is null || !saved.Address.Equals(enrolled.Address)
                        || !CryptographicOperations.FixedTimeEquals(saved.Fingerprint, enrolled.Fingerprint))
                        throw new InvalidOperationException("The saved viewer changed. Sharing stopped.");
                    invitation = null;
                    comparison = null;
                    device = new DeviceAccess(identity!, saved.Fingerprint);
                    remember = false;
                    wait = true;
                    Listen();
                }
            }
            while (wait && !activity.IsCancellationRequested);

            if (!closing) hostStatus.Text = activity.IsCancellationRequested ? "Sharing stopped."
                : remember && PairedDevices.Viewer.Read() is not null ? "PC saved. Click Start sharing to accept a new request."
                : "Sharing ended.";
        }
        catch (OperationCanceledException)
        {
            if (!closing)
                hostStatus.Text = activity.IsCancellationRequested ? "Sharing stopped." : "Invitation or connection timed out.";
        }
        catch (IOException error)
        {
            if (!closing) hostStatus.Text = remember && ReadPairedDevice(PairedDevices.Viewer) is not null
                ? "PC saved. Click Start sharing to accept a new request."
                : $"Connection closed. {error.Message}";
        }
        catch (Exception error) when (error is SocketException or AuthenticationException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException
            or CryptographicException or InvalidDataException or UnauthorizedAccessException or TimeoutException)
        {
            if (!closing) hostStatus.Text = error is SocketException
                ? "The LAN listener could not continue. Check the selected address and host policy."
                : error.Message;
        }
        finally
        {
            StopDiscovery();
            lan?.Stop();
            int error = RestoreDisplays();
            if (error != 0 && !closing)
                hostStatus.Text = $"Could not restore the previous display layout (Windows error {error}).";
            operation = null;
            if (closing && !IsDisposed && IsHandleCreated) Close();
            if (!closing)
            {
                invitationCode.Clear();
                SetHostControls(false);
                RefreshPairedDevices();
            }
        }
    }

    private async Task RunHostConnectionAsync(TcpListener listener, IPAddress? remote, Invitation? invitation,
        DeviceAccess? device, VideoProfile profile, bool adaptive, string? displayName, WindowsInput input,
        InputGrant grant, VideoDevice captureDevice, bool wait, bool remember,
        CancellationTokenSource activity, CancellationToken token, NearbyPairing? nearby, bool internet,
        TcpClient? accepted, byte[]? internetTicket, int savedLanPrefix)
    {
        IProgress<string> status = new Progress<string>(message => {
            if (!closing && ReferenceEquals(operation, activity) && !viewingApproval.Visible && !controlPanel.Visible)
                hostStatus.Text = message;
        });
        IProgress<string> videoStatus = new Progress<string>(message => {
            if (!closing && !token.IsCancellationRequested && ReferenceEquals(operation, activity) && controlPanel.Visible)
                hostVideoStatus.Text = message;
        });
        IProgress<string> delivery = new Progress<string>(message => {
            if (!closing && !token.IsCancellationRequested && ReferenceEquals(operation, activity) && controlPanel.Visible)
                deliveryStatus.Text = message;
        });
        var phone = AndroidProfile;
        bool phoneAdaptive = phone is null ? adaptive : androidAuto.Checked;
        await Task.Run(async () =>
        {
            using var capture = new HostVideo(profile, adaptive, videoStatus.Report, token, displayName, input, grant, captureDevice, internet);
            using var pacing = profile.UseGpu || phone is not null ? FramePacingTimer.TryCreate() : null;
            long lastReport = 0;
            int framesSent = 0;
            bool internetInvite = invitation is { IsInternet: true };
            Task<bool> Approve(IPAddress peer, CancellationToken decision, bool requested) =>
                RequestApprovalAsync(internet ? "via Internet" : peer.ToString(),
                    grant, input, requested ? phone ?? profile : profile, wait, remember, decision,
                    nearby is not null, internetInvite, requested);
            await Session.ShareAsync(listener, remote, invitation,
                (peer, decision) => Approve(peer, decision, false),
                capture.Capture, token, status.Report, internetInvite ? null : grant, profile.FramesPerSecond,
                capture.RequestJpeg, capture.FrameRate, measured => {
                    capture.Observe(measured);
                    var now = Stopwatch.GetTimestamp();
                    if (lastReport == 0) { lastReport = now; return; }
                    framesSent++;
                    var interval = Stopwatch.GetElapsedTime(lastReport, now);
                    if (interval < TimeSpan.FromSeconds(1)) return;

                    var rate = framesSent / interval.TotalSeconds;
                    lastReport = now;
                    framesSent = 0;
                    delivery.Report(measured.ReceiptTime is { } receipt
                        ? $"{rate:0.0} fps sent · Frame receipt ~{receipt.TotalMilliseconds:0} ms · {measured.PendingFrames} pending"
                        : $"{rate:0.0} fps sent");
                }, waitForFrame: pacing is null ? null : pacing.WaitAsync, device: device,
                waitForSource: _ => new(capture.WaitForSource()), setHevc444: capture.SetHevc444,
                allowLargeHevc444: capture.AllowLargeHevc444, nearby: nearby, setHevc420: capture.SetHevc420,
                confirmUnchanged: capture.ConfirmUnchanged, stillText: capture.StillText, internet: internet,
                requestKeyFrame: capture.RequestKeyFrame, stageLatest: internet ? capture.StageLatest : null,
                submitScrollFrame: capture.SubmitScrollFrame, setLocalVideo: capture.SetLocalVideo,
                readCaret: input.ReadCaret, acceptedClient: accepted, internetTicket: internetTicket, savedLanPrefix: savedLanPrefix,
                skippedIdle: () => capture.SkippedIdle,
                approveVirtualScreen: (peer, decision) => Approve(peer, decision, true),
                bindMedia: internet ? InternetRelay.arcsec_media : null,
                setAndroidVideo: (height60, height120, targetHeight, targetFps) =>
                    capture.SetAndroidVideo((phone ?? profile).ForAndroid(height60, height120,
                        targetHeight, targetFps, limitToProfile: phone is not null), phoneAdaptive));
        });
    }

    private async Task<bool> RequestApprovalAsync(string peer, InputGrant grant, WindowsInput input, VideoProfile profile, bool paired, bool remember,
        CancellationToken token, bool numbersMatched, bool internetInvite, bool requestedVirtual)
    {
        if (internetInvite)
        {
            // Creating this invitation already authorized a single view of the selected screen.
            await InvokeAsync(() => {
                token.ThrowIfCancellationRequested();
                DesktopCapture.RequireInteractiveDesktop();
                invitationCode.Clear();
                invitationPanel.Visible = copy.Enabled = false;
                ShowLiveShare(peer, false);
                allowControl.Enabled = allowControl.Visible = false;
            }, token);
            return true;
        }
        void StartApprovedView()
        {
            input.SelectDisplay();
            bool control = remember && autoAccess.Checked && autoControl.Checked;
            automaticallyAdmitted = remember && autoAccess.Checked;
            if (control) grant.Allow();
            ShowLiveShare(peer, control);
        }
        if (numbersMatched)
        {
            await InvokeAsync(() => {
                token.ThrowIfCancellationRequested();
                hostCompare.Visible = false;
                StartApprovedView();
            }, token);
            return true;
        }
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool useVirtual = false;
        string? virtualName = null;
        bool automatic = await InvokeAsync(() => {
            token.ThrowIfCancellationRequested();
            // A phone may change outputs only with automatic control of
            // this PC. A failed request never shares a physical screen.
            if (requestedVirtual && (!paired || !autoAccess.Checked || !autoControl.Checked || !profile.UseGpu))
            {
                decision.SetResult(false);
                return false;
            }
            if (paired && autoAccess.Checked)
            {
                DesktopCapture.RequireInteractiveDesktop();
                restoreDelay.Stop();
                automaticallyAdmitted = true;
                virtualScreen.Enabled = false;
                useVirtual = virtualScreen.Checked || requestedVirtual;
                // A normal connection inside the reconnect grace period
                // must release a phone-requested output before capture.
                if (!useVirtual && switchingDisplay)
                {
                    int error = RestoreDisplays();
                    if (error != 0) throw new System.ComponentModel.Win32Exception(error,
                        $"Could not restore the previous display layout (Windows error {error}).");
                }
                switchingDisplay = useVirtual;
                if (useVirtual) virtualName = displayPower?.Output.Name;
                if (useVirtual) hostStatus.Text = "Preparing the temporary display…";
                return true;
            }
            approval = decision;
            invitationCode.Clear();
            copy.Enabled = false;
            invitationPanel.Visible = false;
            viewingApproval.Visible = true;
            allow.Text = remember ? "Pair and share" : "Allow viewing";
            hostStatus.Text = remember ? $"Pair viewer {peer} and share {SharedScreen}?"
                : $"{(paired ? "Paired viewer" : "Viewer")} {peer} is asking to view {SharedScreen}.";
            allow.Enabled = decline.Enabled = true;
            if (tray.Visible)
                tray.ShowBalloonTip(10000, "Arcsec viewing request", "Open Arcsec to allow or decline.", ToolTipIcon.Info);
            return false;
        }, token);
        if (automatic)
        {
            // This runs on the session worker after the peer is authenticated.
            // A failed setup must never fall through to physical-screen capture.
            if (useVirtual && virtualName is null)
            {
                token.ThrowIfCancellationRequested();
                var name = new System.Text.StringBuilder(64);
                int rc = NativeVideo.LanCreateTemporaryDisplay(profile.Width, profile.Height,
                    profile.FramesPerSecond, name, name.Capacity, out temporaryDisplay);
                if (rc != 0 && requestedVirtual) return false;
                if (rc != 0) throw new System.ComponentModel.Win32Exception(rc,
                    $"Could not start the temporary {profile.Width} × {profile.Height} display (Windows error {rc}).");
                virtualName = name.ToString();
            }
            await InvokeAsync(() => {
                token.ThrowIfCancellationRequested();
                DesktopCapture.RequireInteractiveDesktop();
                if (!autoAccess.Checked || (requestedVirtual && !autoControl.Checked))
                    throw new OperationCanceledException(token);
                SharedDisplayPower.Target? target = null;
                if (virtualName is not null)
                {
                    target = SharedDisplayPower.EligibleTarget(virtualName)
                        ?? throw new InvalidOperationException("The temporary screen is no longer the sole display.");
                    if (displayPower is not null && displayPower.Output != target)
                        throw new InvalidOperationException("The temporary display changed during reconnect.");
                }
                input.SelectDisplay(virtualName);
                if (autoControl.Checked) grant.Allow();
                ShowLiveShare(peer, autoControl.Checked, target);
            }, token);
            return true;
        }

        bool accepted = await decision.Task.WaitAsync(token);
        await InvokeAsync(() => {
            approval = null;
            allow.Enabled = decline.Enabled = false;
            viewingApproval.Visible = false;
            if (accepted)
            {
                StartApprovedView();
            }
            else
                hostStatus.Text = "Request declined.";
        }, token);
        return accepted;
    }

    private void ShowLiveShare(string peer, bool automaticControl, SharedDisplayPower.Target? temporary = null)
    {
        if (temporary is { } screen)
            displayPower ??= new SharedDisplayPower(Handle, screen, () => {
                hostInput?.Revoke();
                operation?.Cancel();
            });
        else if (keepDisplayAwake.Checked && keepDisplayAwake.Tag is SharedDisplayPower.Target target)
            displayPower = new SharedDisplayPower(Handle, target);
        string shared = temporary is null ? SharedScreen : $"temporary display {temporary.Value.Name}";
        hostStatus.Text = $"LIVE · Sharing {shared} · Viewer {peer}";
        Text = $"{ApplicationTitle} · LIVE";
        controlStatus.Text = automaticControl ? "Paired viewer has automatic keyboard and mouse access." : "View-only session.";
        controlPanel.Visible = true;
        allowControl.Enabled = allowControl.Visible = !automaticControl;
        revokeControl.Enabled = revokeControl.Visible = automaticControl;
    }

    private async Task ViewAsync(bool remember = false, bool saved = false, IPAddress? nearbyHost = null)
    {
        if (operation is not null) return;
        IPAddress host;
        PairedDevice? paired = null;
        try
        {
            paired = saved ? PairedDevices.Host.Read() : null;
            if (remember && PairedDevices.Host.Read() is not null)
                throw new InvalidOperationException("Forget your saved PC before pairing a different one.");
            host = nearbyHost ?? (saved ? paired?.Address ?? throw new InvalidOperationException("Pair with a host first.")
                : LanAddress.Parse(hostIp.Text));
        }
        catch (Exception error) when (error is FormatException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            viewStatus.Text = error.Message;
            hostIp.Focus();
            return;
        }

        Pairing? pairing;
        var comparison = nearbyHost is null ? null : ViewerComparison(host);
        if (nearbyHost is not null && comparison is null) return;
        try { pairing = saved || nearbyHost is not null ? null : Pairing.Parse(receivedCode.Text); }
        catch (FormatException error)
        {
            viewStatus.Text = error.Message;
            receivedCode.Focus();
            return;
        }

        using (pairing)
        using (var activity = new CancellationTokenSource())
        {
            StopDiscovery();
            receivedCode.Clear();
            operation = activity;
            SetViewerControls(true);
            // Direct presentation can advance independently of UI input.
            // Only the UI thread can renew this second freshness check.
            var controlPreview = new PreviewFreshness();
            var input = new ViewerInputQueue(controlPreview);
            var pending = new LatestFrame<PreviewUpdate>();
            var freshness = new PreviewFreshness();
            preview.SetFreshness(freshness);
            preview.SetInstantCursor(instantCursor.Checked);
            bool paused = false;
            void ShowPermission()
            {
                viewStatus.Text = preview.Permission == 0 ? $"LIVE · Viewing {host}"
                    : paused ? "Control paused · Waiting for a fresh preview"
                    : "Control allowed · Click the preview to control. Press F12 to release.";
            }
            using var inputSafety = new System.Windows.Forms.Timer { Interval = 100 };
            inputSafety.Tick += (_, _) => {
                if (closing || activity.IsCancellationRequested || preview.Permission == 0) return;
                bool stale = !freshness.IsFresh;
                bool missed = !controlPreview.IsFresh;
                if (missed || (stale && !paused))
                {
                    preview.ResetMouseCapture();
                    if (!input.ReleaseAfterStall(preview.Permission))
                    {
                        activity.Cancel();
                        return;
                    }
                }
                // Discard the old gesture before allowing new input. Image
                // freshness is enforced separately by the preview surface.
                controlPreview.MarkDisplayed();
                if (stale == paused && !missed) return;
                paused = stale;
                preview.RefreshLocalCursor();
                ShowPermission();
            };
            inputSafety.Start();
            nint previewWindow = directVideo.Checked ? preview.BeginDirectPreview() : 0;
            bool lowLatency = previewWindow != 0 && lowLatencyPreview.Checked;
            viewerVideoStatus.Text = string.Empty;
            IProgress<string> videoStatus = new Progress<string>(message => {
                if (!closing && ReferenceEquals(operation, activity))
                    viewerVideoStatus.Text = message;
            });
            preview.Send = item => {
                if (!input.TryWrite(item))
                    activity.Cancel();
            };
            var stage = ViewStage.Connecting;
            IPAddress? source = null;
            viewStatus.Text = $"Connecting to {host}…";
            try
            {
                await Task.Run(async () => {
                    using var identity = remember || saved ? PairedDevices.OpenIdentity() : null;
                    var device = identity is null ? null : new DeviceAccess(identity, paired?.Fingerprint,
                        remember ? fingerprint => PairedDevices.Host.Save(host, fingerprint) : null);
                    using var playback = new ViewerVideo(previewWindow, lowLatency, () => preview.UsesLocalCursor, kind => {
                        if (!input.TryWrite(new ControlInput(0, new RemoteInput(kind))) && kind is InputKind.RequestJpeg or InputKind.RequestH264)
                            activity.Cancel();
                    }, videoStatus.Report, viewerDevice);
                    var lastSize = Size.Empty;
                    await Session.ViewAsync(host, pairing,
                        approved: () => {
                            _ = InvokeAsync(() => {
                                if (!closing && ReferenceEquals(operation, activity))
                                {
                                    viewerCompare.Visible = false;
                                    preview.Visible = fullView.Visible = true;
                                    viewStatus.Text = remember ? $"PC paired · Viewing {host}" : $"LIVE · Viewing {host}";
                                }
                            }, activity.Token);
                        },
                        frame: frame => {
                            var result = playback.Decode(frame);
                            if (result.Picture is { } picture)
                            {
                                lastSize = Size.Empty;
                                QueuePreview(pending, picture, activity);
                            }
                            else if (!result.DirectSize.IsEmpty)
                            {
                                freshness.MarkDisplayed();
                                if (result.DirectSize != lastSize)
                                {
                                    // A recovered GPU preview must supersede any queued bitmap.
                                    lastSize = result.DirectSize;
                                    QueuePreview(pending, new PreviewUpdate(lastSize), activity);
                                }
                            }
                            return ValueTask.CompletedTask;
                        },
                        stop: activity.Token,
                        progress: (next, local) => {
                            stage = next;
                            source = local;
                            if (next == ViewStage.Pairing && comparison is null)
                                _ = InvokeAsync(() => {
                                    if (!closing && ReferenceEquals(operation, activity))
                                        viewStatus.Text = "Encrypted connection established. Waiting for host approval…";
                                }, activity.Token);
                        },
                        input: input.ReadAllAsync(activity.Token),
                        permissionsChanged: permission => {
                            _ = InvokeAsync(() => {
                                if (closing || !ReferenceEquals(operation, activity)) return;
                                if (permission != 0) controlPreview.MarkDisplayed();
                                preview.Permission = permission;
                                if (permission == 0)
                                    preview.ResetMouseCapture();
                                paused = permission != 0 && !freshness.IsFresh;
                                ShowPermission();
                            }, activity.Token);
                        },
                        videoReceived: count => playback.Receipt(count, input), device: device,
                        supportsHevc444: playback.PrepareHevc444(), supportsLargeHevc444: true, supportsMixedText: true,
                        supportsLargeMixedText: true, supportsScroll: playback.SupportsScroll(),
                        unchanged: (count, detail) => playback.Confirm(count, detail, freshness, input, ConfirmBitmap), nearby: comparison);

                    void ConfirmBitmap(uint revision, ReadOnlyMemory<byte> detail)
                    {
                        void Apply()
                        {
                            if (!closing && ReferenceEquals(operation, activity))
                                preview.ConfirmBitmap(revision, detail.Span);
                        }
                        // A repair borrows decoder scratch space until the callback returns.
                        if (detail.IsEmpty) _ = InvokeAsync(Apply, activity.Token);
                        else Invoke(Apply);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                if (!closing)
                    viewStatus.Text = activity.IsCancellationRequested ? "Disconnected." : stage switch {
                        ViewStage.Connecting => $"Connection to {host}:{Session.Port} timed out.",
                        ViewStage.Securing => "The TLS handshake timed out. Check the host status.",
                        ViewStage.Pairing => comparison is null ? "The host did not approve the invitation in time."
                            : "Pairing timed out. Click Start pairing on the other PC and try again.",
                        _ => "The host stopped sending screen frames."
                    };
            }
            catch (AuthenticationException)
            {
                if (!closing) viewStatus.Text = saved ? "The paired connection could not be verified. Check that the host is waiting for this viewer."
                    : "Host verification or TLS negotiation failed. Check the host status and create a fresh invitation.";
            }
            catch (InvalidOperationException error) { if (!closing) viewStatus.Text = error.Message; }
            catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException)
            {
                if (!closing) viewStatus.Text = error.Message;
            }
            catch (Exception error) when (error is IOException or SocketException or ArgumentException
                or InvalidDataException or System.Runtime.InteropServices.ExternalException)
            {
                if (!closing)
                    viewStatus.Text = stage switch {
                        ViewStage.Connecting => $"Could not connect to {host}:{Session.Port}. Check that the host is listening.",
                        ViewStage.Securing => $"Connection closed before TLS completed (viewer IP: {source}). Check the host status.",
                        ViewStage.Pairing => "Connection closed before approval. Check the invitation and the host status.",
                        _ when error is ArgumentException or InvalidDataException or System.Runtime.InteropServices.ExternalException
                            => "The viewer could not decode the screen preview.",
                        _ => "The connection ended after approval. Check the host status."
                    };
            }
            finally
            {
                inputSafety.Stop();
                preview.Send = null;
                preview.Permission = 0;
                preview.SetFreshness(null);
                pending.Dispose();
                operation = null;
                if (!closing)
                {
                    ExitFullView();
                    preview.ResetMouseCapture();
                    preview.ShowFrame(null);
                    viewerVideoStatus.Text = string.Empty;
                    SetViewerControls(false);
                    RefreshPairedDevices();
                }
            }
        }
    }

    private void QueuePreview(LatestFrame<PreviewUpdate> pending, PreviewUpdate picture, CancellationTokenSource activity)
    {
        if (!pending.Publish(picture)) return;
        try
        {
            preview.BeginInvoke(() => {
                if (pending.Take() is not { } latest) return;
                if (closing || activity.IsCancellationRequested || !ReferenceEquals(operation, activity))
                    latest.Dispose();
                else
                {
                    preview.ShowFrame(latest);
                    SizeFullView();
                }
            });
        }
        catch (InvalidOperationException) when (activity.IsCancellationRequested)
        {
            pending.Dispose();
        }
    }

    private void SetHostControls(bool busy)
    {
        comparisonDecision = null;
        stopAndForget.Visible = false;
        hostSetup.Visible = !busy;
        hostSession.Visible = busy;
        copyInternet.Visible = false;
        copyInternet.Text = "Copy Internet setup code";
        internetCode = null;
        hostCompare.Visible = nearbyWait.Visible = false;
        shareNav.Enabled = connectNav.Enabled = settingsNav.Enabled = !busy;
        autoAccess.Visible = autoControl.Visible = false;
        virtualScreen.Checked = virtualScreen.Visible = false;
        invitationPanel.Visible = viewingApproval.Visible = controlPanel.Visible = false;
        create.Enabled = viewerIp.Enabled = captureDisplay.Enabled = keepDisplayAwake.Enabled = !busy;
        stop.Enabled = busy;
        allow.Enabled = decline.Enabled = copy.Enabled = allowControl.Enabled = revokeControl.Enabled = false;
        revokeControl.Visible = false;
        copyStatus.Text = string.Empty;
        controlStatus.Text = string.Empty;
        deliveryStatus.Text = string.Empty;
        hostVideoStatus.Text = string.Empty;
        UpdateDefaultAction();
    }

    private void StopSession()
    {
        hostInput?.Revoke();
        operation?.Cancel();
        ReleaseDisplayPower();
    }

    private void EndReconnectWindow()
    {
        if (!restoreDelay.Enabled) return;
        restoreDelay.Stop();
        // Interrupt only the pending accept. Its finally block restores the
        // layout before binding the next request to the original display.
        trustedConnection?.Cancel();
    }

    private int RestoreDisplays()
    {
        restoreDelay.Stop();
        ReleaseDisplayPower();
        if (!switchingDisplay) return 0;
        int result = NativeVideo.LanCloseTemporaryDisplay(temporaryDisplay);
        temporaryDisplay = 0;
        switchingDisplay = false;
        return result;
    }

    private void ReleaseDisplayPower()
    {
        var active = displayPower;
        displayPower = null;
        active?.Dispose();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (windowed is not null && (keyData & Keys.KeyCode) == Keys.F12)
        {
            ExitFullView();
            return true;
        }
        // Keep F11 available to an application under remote control.
        if (keyData == Keys.F11 && preview.Visible && (!preview.Focused || preview.Permission == 0))
        {
            if (windowed is null) EnterFullView();
            else ExitFullView();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void EnterFullView()
    {
        if (windowed is not null || preview.PictureSize.IsEmpty || preview.Parent is not TableLayoutPanel layout) return;
        var screen = Screen.FromControl(this).Bounds;
        var saved = new WindowedView(layout, WindowState == FormWindowState.Normal ? Bounds : RestoreBounds, WindowState);
        // Preserve the preview HWND used by the live swap chain.
        preview.Dock = DockStyle.None;
        Controls.Add(preview);
        body.Hide();
        BackColor = Color.Black;
        WindowState = FormWindowState.Normal;
        FormBorderStyle = FormBorderStyle.None;
        Bounds = screen;
        windowed = saved;
        SizeFullView();
    }

    private void SizeFullView()
    {
        if (windowed is null || WindowState == FormWindowState.Minimized) return;
        var size = preview.PictureSize;
        // Keep all content visible on a smaller screen. On larger screens
        // center the native pixels and keep input outside the picture local.
        if (size.IsEmpty || size.Width > ClientSize.Width || size.Height > ClientSize.Height) size = ClientSize;
        preview.Bounds = new Rectangle((ClientSize.Width - size.Width) / 2, (ClientSize.Height - size.Height) / 2,
            size.Width, size.Height);
    }

    private void ExitFullView()
    {
        if (windowed is not { } saved) return;
        windowed = null;
        WindowState = FormWindowState.Normal;
        FormBorderStyle = FormBorderStyle.Sizable;
        Bounds = saved.Bounds;
        BackColor = Paper;
        preview.Dock = DockStyle.Fill;
        saved.Layout.Controls.Add(preview, 0, saved.Layout.RowCount - 1);
        body.Show();
        WindowState = saved.State;
        disconnect.Focus();
    }

    private void SetViewerControls(bool busy)
    {
        comparisonDecision = null;
        fullView.Visible = preview.Visible = viewerCompare.Visible = false;
        viewerSetup.Visible = !busy;
        rail.Visible = !busy;
        body.ColumnStyles[0].Width = busy ? 0 : LogicalToDeviceUnits(RailWidth);
        viewerLayout.AutoSize = !busy;
        viewerLayout.Dock = busy ? DockStyle.Fill : DockStyle.Top;
        viewerScroll.AutoScroll = !busy;
        viewerWelcome.Visible = !busy;
        connect.Enabled = hostIp.Enabled = receivedCode.Enabled = directVideo.Enabled = !busy;
        lowLatencyPreview.Enabled = !busy && directVideo.Checked;
        instantCursor.Enabled = !busy;
        disconnect.Enabled = disconnect.Visible = busy;
        UpdateDefaultAction();
    }

    private void UpdateDefaultAction()
    {
        AcceptButton = operation is not null || tabs.SelectedIndex == 2 ? null : tabs.SelectedIndex == 0
            ? hostManual.Visible ? create : hasViewer ? waitForViewer : startNearby
            : viewerManual.Visible ? connect : hasHost ? connectPaired : joinNearby;
    }

    private void RefreshPairedDevices()
    {
        hasViewer = RefreshPairedDevice(PairedDevices.Viewer, pairedViewerStatus, pairViewer, waitForViewer, forgetViewer);
        hasHost = RefreshPairedDevice(PairedDevices.Host, pairedHostStatus, pairHost, connectPaired, forgetHost);
        startNearby.Visible = !hasViewer;
        startInternet.Visible = hasViewer;
        startInternet.Text = PairedDevices.InternetEnabled ? "Disable Internet" : "Enable Internet";
        nearbyPanel.Visible = !hasHost;
        hostHint.Text = hasViewer
            ? PairedDevices.InternetEnabled ? "Available over the Internet and your local network when sharing." : "Available on your local network when sharing."
            : "Pair a phone or PC nearby, or invite someone to view once.";
        UpdateDefaultAction();
        UpdateDiscovery();
    }

    private static bool RefreshPairedDevice(PairedDevices store, Label status, Button pair, Button use, Button forget)
    {
        try
        {
            var peer = store.Read();
            status.Visible = peer is not null;
            status.Text = peer is null ? string.Empty : store == PairedDevices.Viewer
                ? $"Saved viewer · Paired at {peer.Address}" : $"Saved device · {peer.Address}";
            pair.Visible = peer is null;
            use.Visible = forget.Visible = peer is not null;
            return peer is not null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            status.Text = error.Message;
            status.Visible = forget.Visible = true;
            pair.Visible = use.Visible = false;
            return true;
        }
    }

    private static PairedDevice? ReadPairedDevice(PairedDevices store)
    {
        try { return store.Read(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private void ForgetDevice(PairedDevices store, string role, Label status, bool endSharing = false)
    {
        var current = operation;
        if ((current is not null) != endSharing) return;
        string action = endSharing ? "Stop sharing and forget" : "Forget";
        if (MessageBox.Show(this, $"{action} the paired {role}? A new pairing code will be required.",
            ApplicationTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK
            || !ReferenceEquals(operation, current))
            return;
        if (endSharing) StopSession();
        try
        {
            store.Forget();
            status.Text = $"Paired {role} forgotten.";
            RefreshPairedDevices();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = error.Message;
            if (endSharing) MessageBox.Show(this, $"Sharing stopped. Could not forget the viewer. {error.Message}",
                ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SessionChanged(object? sender, SessionSwitchEventArgs eventArgs)
    {
        if (eventArgs.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            if (!closing && IsHandleCreated)
                _ = InvokeAsync(() => {
                    resumeOnUnlock = trustedConnection is not null && autoAccess.Checked && ReadPairedDevice(PairedDevices.Viewer) is not null;
                    StopSession();
                });
        }
        else if (eventArgs.Reason == SessionSwitchReason.SessionUnlock && !closing && IsHandleCreated)
            _ = InvokeAsync(async _ => {
                if (!resumeOnUnlock) return;
                resumeOnUnlock = false;
                await StartSavedHostAsync();
            });
    }

    private void RefreshAdapters()
    {
        if (operation is not null) return;
        var selected = adapter.SelectedItem;
        adapter.Items.Clear();
        foreach (var network in LanInterface.Available()) adapter.Items.Add(network.Address);
        if (adapter.Items.Count > 0)
            adapter.SelectedIndex = selected is null || !adapter.Items.Contains(selected) ? 0 : adapter.Items.IndexOf(selected);
    }

    private static TableLayoutPanel Stack(params Control[] controls)
    {
        var panel = new TableLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            ColumnCount = 1, Margin = Padding.Empty
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRows(panel, controls);
        return panel;
    }

    private static void AddRows(TableLayoutPanel panel, params Control[] controls)
    {
        foreach (var control in controls)
        {
            int row = panel.RowCount;
            panel.RowCount++;
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            panel.Controls.Add(control, 0, row);
        }
    }

    private static Button ButtonOf(string text, bool primary = false) => new ActionButton(text, primary);
}
