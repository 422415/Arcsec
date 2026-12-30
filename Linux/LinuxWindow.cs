using System.Net.NetworkInformation;
using Gtk;

namespace Arcsec;

internal sealed class LinuxWindow
{
    private static readonly string VideoSetting = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "arcsec", "video-mode");
    private readonly ApplicationWindow window;
    private readonly Stack pages = Stack.New();
    private readonly Label address = Text("", "address");
    private readonly Label status = Text("", "note");
    private readonly Entry viewer = Field("Viewer’s local IP address", "192.168.1.20");
    private readonly Entry host = Field("Host’s local IP address", "192.168.1.10");
    private readonly Entry code = Field("One-time code", "Paste the code from the host");
    private readonly DropDown network = DropDown.NewFromStrings([]);
    private readonly CheckButton software = CheckButton.NewWithLabel("Use software video");
    private readonly Label request = Text("", "heading");
    private readonly Box navigation, invitation, decision, shareForm, connectForm, sessionInfo;
    private readonly Button stop;
    private string[] addresses = [];
    private string? invitationCode;
    private TaskCompletionSource<bool>? approval;
    private CancellationTokenSource? active;
    private bool closing;

    internal static int Run()
    {
        using var application = Gtk.Application.New("org.arcsec.Linux", (Gio.ApplicationFlags)0);
        LinuxWindow? current = null;
        application.OnActivate += (_, _) => {
            current ??= new LinuxWindow(application);
            current.window.Present();
        };
        return application.Run([]);
    }

    private LinuxWindow(Gtk.Application application)
    {
        window = ApplicationWindow.New(application);
        window.SetTitle("Arcsec");
        window.SetDefaultSize(870, 590);
        var css = CssProvider.New();
        css.LoadFromData(Styles, -1);
        StyleContext.AddProviderForDisplay(window.GetDisplay(), css, 600);

        var icon = Image.NewFromFile(Path.Combine(AppContext.BaseDirectory, "arcsec.svg"));
        icon.SetPixelSize(44);
        navigation = Column(5);
        var spacer = Column(0);
        spacer.SetVexpand(true);
        address.SetSelectable(true);
        var side = Column(28, Row(icon, Text("Arcsec", "brand")), navigation, spacer,
            Column(6, Text("This PC", "caption"), address),
            Text("Linux  " + typeof(LinuxWindow).Assembly.GetName().Version!.ToString(3), "caption"));
        side.AddCssClass("rail");
        side.SetSizeRequest(182, -1);

        shareForm = Card(Text("Invite a viewer", "heading"),
            Text("Enter the viewer’s address on your local network. You’ll approve the connection and choose a screen before sharing.", "note"),
            Text("Viewer’s local IP address"), viewer,
            ActionButton("Create invitation", () => Start(false), "primary"));
        invitation = Card(Text("Invitation ready", "heading"),
            Text("Send your local IP address and the code privately. The code expires in two minutes and works once.", "note"),
            ActionButton("Copy code", () => {
                if (invitationCode is null) return;
                window.GetClipboard().SetText(invitationCode);
                Message("Code copied. Waiting for the viewer to connect…");
            }, "primary"));
        decision = Card(request, Text("Approve and select a screen within 30 seconds. The viewer can’t control this PC.", "note"),
            Row(ActionButton("Choose screen", () => Decide(true), "primary"), ActionButton("Decline", () => Decide(false))));
        invitation.SetVisible(false);
        decision.SetVisible(false);
        sessionInfo = Card(Text("View only", "heading"),
            Text("Only the screen you choose is visible to the viewer. Use Stop to end the session at any time.", "note"));
        sessionInfo.SetVisible(false);
        AddPage("Share this PC", "Let someone view one screen on this network.", shareForm, invitation, decision, sessionInfo);

        code.SetVisibility(false);
        connectForm = Card(Text("Join a session", "heading"), Text("Host’s local IP address"), host,
            Text("One-time code"), code, ActionButton("Connect", () => Start(true), "primary"));
        AddPage("Connect", "View a computer on this network with its owner’s approval.", connectForm);
        viewer.OnActivate += (_, _) => Start(false);
        host.OnActivate += (_, _) => code.GrabFocus();
        code.OnActivate += (_, _) => Start(true);

        network.SetHexpand(true);
        network.SetTooltipText("Local address for screen sharing");
        network.OnNotify += (_, args) => {
            if (args.Pspec.GetName() == "selected") UpdateAddress();
        };
        RefreshNetwork();
        try { software.SetActive(File.Exists(VideoSetting) && File.ReadAllText(VideoSetting).Trim() == "software"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Message("Couldn’t read video settings.", true); }
        software.OnToggled += (_, _) => SaveVideoMode();
        AddPage("Settings", "Preferences for this Linux computer.",
            Card(Text("Video", "heading"), software,
                Text("Arcsec uses VA-API hardware acceleration by default. Choose software if your graphics driver doesn’t support H.264. Sharing supports up to 1080p at 60 fps.", "note")),
            Card(Text("Local network", "heading"),
                Text("Choose the address viewers will use to reach this PC.", "note"),
                Row(network, ActionButton("Refresh", RefreshNetwork))));
        stop = ActionButton("Stop", Cancel, "stop");
        stop.SetVisible(false);
        status.SetHexpand(true);
        status.SetSelectable(true);
        pages.SetVexpand(true);
        pages.SetVhomogeneous(false);
        var scroll = ScrolledWindow.New();
        scroll.SetVexpand(true);
        scroll.SetPolicy(PolicyType.Never, PolicyType.Automatic);
        scroll.SetChild(pages);
        var content = Column(16, scroll, Row(status, stop));
        content.SetHexpand(true);
        content.AddCssClass("body");
        window.SetChild(Row(side, content, gap: 0));
        window.OnCloseRequest += (_, _) => {
            if (active is null) return false;
            closing = true;
            Cancel();
            return true;
        };
    }

    private void AddPage(string title, string summary, params Widget[] controls)
    {
        pages.AddNamed(Column(16, [Column(6, Text(title, "title"), Text(summary, "note")), ..controls]), title);
        var tab = ToggleButton.NewWithLabel(title);
        if (navigation.GetFirstChild() is ToggleButton first) tab.SetGroup(first);
        tab.OnToggled += (_, _) => {
            if (!tab.GetActive()) return;
            pages.SetVisibleChildName(title);
            code.SetText("");
            Message("");
        };
        navigation.Append(tab);
        if (navigation.GetFirstChild() == tab) tab.SetActive(true);
    }

    private string LocalAddress => network.GetSelected() < addresses.Length ? addresses[network.GetSelected()] : "";
    private void UpdateAddress() => address.SetText(LocalAddress == "" ? "No local address" : LocalAddress);

    private void RefreshNetwork()
    {
        string previous = LocalAddress;
        addresses = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => n.GetIPProperties()).OrderByDescending(p => p.GatewayAddresses.Count > 0)
            .SelectMany(p => p.UnicastAddresses).Select(a => a.Address).Where(LanAddress.IsPrivate)
            .Distinct().Select(ip => ip.ToString()).ToArray();
        network.SetModel(StringList.New(addresses.Length == 0 ? ["No local address"] : addresses));
        network.SetSelected((uint)Math.Max(0, Array.IndexOf(addresses, previous)));
        network.SetSensitive(addresses.Length > 1);
        UpdateAddress();
    }

    private void SaveVideoMode()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(VideoSetting)!);
            File.WriteAllText(VideoSetting, software.GetActive() ? "software" : "hardware");
            Message("Video settings saved.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Message("Couldn’t save this preference. It applies until you close Arcsec.", true);
        }
    }

    private void Start(bool viewing)
    {
        if (active is not null) return;
        string local = LocalAddress;
        if (local == "") { Message("Join a private network, then refresh the address in Settings.", true); return; }
        string remote = (viewing ? host : viewer).GetText().Trim();
        if (remote == local) { Message("Enter the address of the other computer.", true); return; }
        try { LanAddress.Parse(remote); }
        catch (FormatException e) { Message(e.Message, true); return; }
        string? secret = viewing ? code.GetText() : null;
        var session = active = new CancellationTokenSource();
        navigation.SetSensitive(false);
        if (viewing) connectForm.SetSensitive(false);
        else shareForm.SetVisible(false);
        stop.SetVisible(true);
        Message(viewing ? "Connecting to the host…" : "Preparing invitation…");

        void Post(Action callback) => GLib.Functions.IdleAdd(0, () => {
            if (active == session && !session.IsCancellationRequested) callback();
            return false;
        });
        var stream = new LinuxStream(software.GetActive(), session,
            (peer, value) => Post(() => {
                invitationCode = value;
                invitation.SetVisible(true);
                Message($"Waiting for {peer} to connect…");
            }),
            (peer, token) => {
                var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Post(() => {
                    invitationCode = null;
                    invitation.SetVisible(false);
                    approval = answer;
                    request.SetText($"Let {peer} view a screen?");
                    decision.SetVisible(true);
                    Message("");
                });
                return answer.Task.WaitAsync(token);
            }, text => Post(() => Message(text)));
        _ = Task.Run(async () => {
            string? error;
            try { error = await stream.RunAsync(viewing ? remote : local, viewing ? null : remote, secret); }
            catch (Exception e) { error = e.Message; }
            GLib.Functions.IdleAdd(0, () => {
                active = null;
                approval = null;
                invitationCode = null;
                session.Dispose();
                if (closing) { window.Close(); return false; }
                invitation.SetVisible(false);
                decision.SetVisible(false);
                sessionInfo.SetVisible(false);
                stop.SetVisible(false);
                navigation.SetSensitive(true);
                shareForm.SetVisible(true);
                connectForm.SetSensitive(true);
                code.SetText("");
                Message(error ?? "Session ended.", error is not null);
                return false;
            });
        });
    }

    private void Decide(bool allow)
    {
        decision.SetVisible(false);
        sessionInfo.SetVisible(allow);
        approval?.TrySetResult(allow);
    }

    private void Cancel()
    {
        Message("Stopping…");
        active?.Cancel();
    }

    private void Message(string value, bool error = false)
    {
        if (error) status.AddCssClass("error"); else status.RemoveCssClass("error");
        status.SetText(value);
    }

    private static Label Text(string value, string style = "field")
    {
        var label = Label.New(value);
        label.SetXalign(0);
        label.SetWrap(true);
        label.SetMaxWidthChars(61);
        label.AddCssClass(style);
        return label;
    }

    private static Entry Field(string name, string example)
    {
        var entry = Entry.New();
        entry.SetTooltipText(name);
        entry.SetPlaceholderText(example);
        entry.SetMaxLength(80);
        return entry;
    }

    private static Button ActionButton(string text, Action action, string style = "normal")
    {
        var button = Button.NewWithLabel(text);
        button.SetHalign(Align.Start);
        button.AddCssClass(style);
        button.OnClicked += (_, _) => action();
        return button;
    }

    private static Box Row(Widget first, Widget second, int gap = 12)
    {
        var row = Box.New(Orientation.Horizontal, gap);
        row.Append(first);
        row.Append(second);
        return row;
    }

    private static Box Column(int gap, params Widget[] children)
    {
        var column = Box.New(Orientation.Vertical, gap);
        foreach (var child in children) column.Append(child);
        return column;
    }

    private static Box Card(params Widget[] children)
    {
        var box = Column(12, children);
        box.AddCssClass("panel");
        return box;
    }

    private const string Styles = """
        .rail { background: #0f1d2b; padding: 26px 16px; }
        .rail .brand { color: white; font-size: 21px; font-weight: bold; }
        .rail .caption { color: #a3b7cb; padding-left: 12px; font-size: 13px; }
        .rail .address { color: white; padding-left: 12px; font-size: 15px; }
        .rail button { background: transparent; color: #d0dceb; font-size: 15px; border: 0; box-shadow: none;
          font-weight: bold; border-radius: 9px; padding: 13px; text-shadow: none; }
        .rail button:hover { background: #1b3445; }
        .rail button:checked { background: #20414e; color: #66e3cd; }
        .body { background: #f3f7fa; color: #0f1d2b; padding: 32px; font-size: 15px; }
        .body .title { font-size: 27px; font-weight: bold; }
        .body .heading { font-size: 18px; font-weight: bold; }
        .body .note { color: #4d6077; }
        .body .error { color: #a9313c; }
        .body .panel { background: white; padding: 21px; border: 1px solid #d3dde6; border-radius: 14px; }
        .body entry, .body dropdown button, .body button.normal, .body button.stop, .body button.primary {
          background: #fff; color: #0f1d2b; min-height: 28px; padding: 7px 14px; border: 1px solid #b9cad7;
          border-radius: 8px; text-shadow: none; box-shadow: none; }
        .body button.stop { color: #a9313c; }
        .body button.primary { background: #006a5c; color: white; font-weight: bold; border-color: #006a5c; }
        .body button.normal:hover, .body button.stop:hover { background: #edf5f6; }
        .body button.primary:hover { background: #005448; }
        .body entry:focus-within { border-color: #006a5c; }
        .body button:disabled, .body entry:disabled { opacity: 0.56; }
        """;
}
