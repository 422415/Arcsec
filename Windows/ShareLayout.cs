using System.Drawing.Drawing2D;

namespace Arcsec;

internal sealed partial class ShareWindow
{
    private static readonly Color Ink = Color.FromArgb(15, 29, 43);
    private static readonly Color Muted = Color.FromArgb(77, 96, 119);
    private static readonly Color Accent = Color.FromArgb(0, 106, 92);
    private static readonly Color Paper = Color.FromArgb(243, 247, 250);
    private static readonly Color Border = Color.FromArgb(211, 221, 230);
    private static readonly Color Mint = Color.FromArgb(102, 227, 205);
    private const int RailWidth = 207;
    private readonly TableLayoutPanel rail = Stack();
    private readonly Button shareNav = new NavigationButton("Share this PC", false);
    private readonly Button connectNav = new NavigationButton("Connect", true);
    private readonly TableLayoutPanel hostManual = Stack();
    private readonly TableLayoutPanel viewerManual = Stack();
    private readonly TableLayoutPanel viewerWelcome = Stack();
    private readonly Panel viewerScroll = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly TableLayoutPanel viewerLayout = new() { ColumnCount = 1, AutoSizeMode = AutoSizeMode.GrowAndShrink };

    private void BuildLayout()
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        Font = new Font("Segoe UI", 10F);
        ForeColor = Ink;
        BackColor = Paper;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? Icon;
        ClientSize = new Size(932, 620);
        MinimumSize = new Size(780, 528);
        StartPosition = FormStartPosition.CenterScreen;

        rail.Dock = DockStyle.Fill;
        rail.AutoSize = false;
        rail.Width = RailWidth;
        rail.BackColor = Ink;
        rail.Padding = new Padding(16, 26, 16, 22);
        var brand = LabelOf("Arcsec", Color.White);
        brand.Font = new Font("Segoe UI", 17, FontStyle.Bold);
        brand.Margin = new Padding(7, 1, 0, 0);
        var mark = new Panel { Width = 38, Height = 38, Margin = Padding.Empty };
        mark.Paint += (_, e) => e.Graphics.DrawIcon(Icon!, mark.ClientRectangle);
        var logo = Row(mark, brand);
        logo.Margin = new Padding(5, 1, 0, 39);
        var muted = Color.FromArgb(163, 183, 203);
        var address = LabelOf("", muted);
        var pc = LabelOf(Environment.MachineName, Color.White);
        pc.Font = new Font(Font, FontStyle.Bold);
        var device = LabelOf("THIS PC", Mint);
        device.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);
        adapter.SelectedIndexChanged += (_, _) => address.Text = adapter.SelectedItem?.ToString() ?? "No LAN address";
        AddRows(rail, logo, shareNav, connectNav);
        rail.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rail.RowCount++;
        var version = LabelOf("Arcsec " + Application.ProductVersion.Split('+')[0], muted);
        version.Font = new Font("Segoe UI", 9F);
        version.Margin = new Padding(2, 18, 0, 0);
        var identity = Stack(device, pc, address, version);
        identity.Padding = new Padding(10, 0, 0, 0);
        AddRows(rail, identity);
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, rail.Width));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.Controls.Add(rail, 0, 0);
        body.Controls.Add(tabs, 1, 0);
        Controls.Add(body);

        tabs.TabPages.Add(BuildHost());
        tabs.TabPages.Add(BuildViewer());
        tabs.Selecting += (_, e) => e.Cancel = operation is not null;
        tabs.SelectedIndexChanged += (_, _) => {
            SelectNavigation();
            UpdateDefaultAction();
            UpdateDiscovery();
        };
        shareNav.Click += (_, _) => tabs.SelectedIndex = 0;
        connectNav.Click += (_, _) => tabs.SelectedIndex = 1;
        expireComputers.Tick += (_, _) => ExpireComputers();
        SelectNavigation();
        ResumeLayout();
    }

    private void SelectNavigation()
    {
        foreach (var button in new[] { shareNav, connectNav })
        {
            bool selected = button == (tabs.SelectedIndex == 0 ? shareNav : connectNav);
            button.BackColor = selected ? Color.FromArgb(32, 65, 78) : Ink;
            button.ForeColor = selected ? Mint : Color.FromArgb(208, 220, 235);
        }
    }

    private TabPage BuildHost()
    {
        var page = Page("Share this PC");
        var refresh = TextButton("Refresh addresses");
        refresh.Click += (_, _) => RefreshAdapters();
        var network = Stack(Field("Network address", adapter, 215), refresh);
        video.FormattingEnabled = true;
        video.Format += (_, e) => {
            if (e.ListItem is not VideoProfile profile || !profile.UseGpu) return;
            var kind = profile.Scroll ? "Fast scrolling" : profile.MixedText ? "Text and video" :
                profile.Hevc444 ? "Sharp text" : "Compatible";
            string resolution = profile.Height == 2160 ? "4K" : $"{profile.Height}p";
            e.Value = $"{kind}   ·   {resolution} at {profile.FramesPerSecond} fps";
        };
        var quality = Stack(Field("Windows quality", video, 350), autoVideo,
            Field("Android quality", androidVideo, 350), androidAuto);
        var summary = LabelOf("", Muted);
        void ShowQuality()
        {
            static string Target(VideoProfile profile) =>
                $"{(profile.Height == 2160 ? "4K" : profile.Height + "p")} · {profile.FramesPerSecond} fps";
            var desktop = (VideoProfile)video.SelectedItem!;
            summary.Text = androidVideo.SelectedItem is VideoProfile phone
                ? $"Windows  {Target(desktop)}      Android  {Target(phone)}"
                : $"Windows and Android  {Target(desktop)}";
        }
        video.SelectedIndexChanged += (_, _) => ShowQuality();
        androidVideo.SelectedIndexChanged += (_, _) => ShowQuality();
        ShowQuality();
        var display = Field("Screen to share", captureDisplay, 350);
        var choices = Stack();
        pairedViewerStatus.Font = pairedHostStatus.Font = new Font(Font, FontStyle.Bold);
        pairedViewerStatus.ForeColor = pairedHostStatus.ForeColor = Ink;
        FillCard(choices, display, keepDisplayAwake, Rule(), pairedViewerStatus, hostHint,
            Row(startNearby, waitForViewer, startInternet, forgetViewer));
        var preferences = Stack();
        FillCard(preferences, Disclosure("Video quality", quality), summary, quality, Rule(),
            Disclosure("Network settings", network), network);
        FillCard(hostManual, LabelOf("Create a private invitation for a device on your network.", Muted),
            Field("Viewer’s IPv4 address", viewerIp, 265), Row(create, pairViewer));
        AddRows(hostSetup, choices, Row(inviteInternet, Disclosure("Use an invitation code", hostManual)), hostManual, preferences);

        BuildComparison(true);
        AddRows(invitationPanel, Field("Invitation code", invitationCode, 330), Row(copy), copyStatus);
        viewingApproval = Row(allow, decline);
        controlPanel = Stack(controlStatus, Row(allowControl, revokeControl));
        var virtualHint = LabelOf("Other screens return 10 seconds after disconnect.", Muted);
        virtualScreen.VisibleChanged += (_, _) => virtualHint.Visible = virtualScreen.Visible;
        virtualHint.Visible = false;
        var details = Stack(hostVideoStatus, deliveryStatus);
        var showDetails = Disclosure("Connection details", details);
        showDetails.Visible = false;
        controlPanel.VisibleChanged += (_, _) => showDetails.Visible = controlPanel.Visible;
        var permissions = Heading("Saved viewer access");
        autoAccess.VisibleChanged += (_, _) => permissions.Visible = autoAccess.Visible;
        permissions.Visible = false;
        FillCard(hostSession, nearbyWait, invitationPanel, viewingApproval, hostCompare,
            permissions, autoAccess, autoControl, virtualScreen, virtualHint, Row(copyInternet), controlPanel,
            showDetails, details, Rule(), Row(stop, stopAndForget));
        stop.ForeColor = Color.FromArgb(169, 49, 60);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var intro = Intro("Manage who can view and control your desktop.");
        hostSession.VisibleChanged += (_, _) => intro.Visible = !hostSession.Visible;
        hostStatus.ForeColor = Ink;
        scroll.Controls.Add(Stack(Title("Share this PC"), intro, hostStatus, hostSetup, hostSession));
        page.Controls.Add(scroll);
        return page;
    }

    private TabPage BuildViewer()
    {
        var page = Page("Connect");
        AddRows(viewerWelcome, Title("Connect to a PC"), Intro("View and control another computer on your local network."));
        var preferred = Stack();
        AddRows(nearbyPanel, Heading("Nearby PCs"),
            LabelOf("On the other PC, choose Share this PC, then Start pairing.", Muted),
            Field("Choose a PC or enter its IP address", computers, 350), searchStatus, Row(joinNearby));
        var savedHelp = LabelOf("Keep Arcsec open and sharing on the saved PC.", Muted);
        pairedHostStatus.VisibleChanged += (_, _) => savedHelp.Visible = pairedHostStatus.Visible;
        savedHelp.Visible = false;
        FillCard(preferred, nearbyPanel, pairedHostStatus, savedHelp, Row(connectPaired, forgetHost));
        FillCard(viewerManual, Field("Sharing PC’s IPv4 address", hostIp, 250),
            Field("Invitation code", receivedCode, 350), Row(connect, pairHost));
        var advanced = Stack(directVideo, lowLatencyPreview, instantCursor);
        var preferences = Stack();
        FillCard(preferences, Disclosure("Display settings", advanced), advanced);
        AddRows(viewerSetup, preferred, Disclosure("Use an invitation code", viewerManual), viewerManual, preferences);
        computers.TextChanged += (_, _) => joinNearby.Enabled = computers.Text.Trim().Length > 0;
        joinNearby.Enabled = false;
        BuildComparison(false);

        var statusBar = new TableLayoutPanel { AutoSize = true, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var details = Stack(viewerVideoStatus);
        var showDetails = Disclosure("Details", details);
        showDetails.Visible = false;
        viewerVideoStatus.TextChanged += (_, _) => showDetails.Visible = viewerVideoStatus.Text.Length > 0;
        viewStatus.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        statusBar.Controls.Add(viewStatus, 0, 0);
        statusBar.Controls.Add(showDetails, 1, 0);
        statusBar.Controls.Add(fullView, 2, 0);
        statusBar.Controls.Add(disconnect, 3, 0);

        viewerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRows(viewerLayout, viewerWelcome, statusBar, viewerSetup, viewerCompare, details);
        viewerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        viewerLayout.Controls.Add(preview, 0, viewerLayout.RowCount++);
        viewerScroll.Controls.Add(viewerLayout);
        page.Controls.Add(viewerScroll);
        return page;
    }

    private static TabPage Page(string name) => new(name) { BackColor = Paper, Padding = new Padding(30, 24, 30, 18) };

    private Button Disclosure(string text, Control content)
    {
        var button = TextButton("▸   " + text);
        button.AccessibleName = text;
        content.Visible = false;
        button.Click += (_, _) => {
            content.Visible = !content.Visible;
            button.Text = (content.Visible ? "▾   " : "▸   ") + text;
            UpdateDefaultAction();
            if (content.Visible)
                for (var parent = content.Parent; parent is not null; parent = parent.Parent)
                    if (parent is ScrollableControl { AutoScroll: true } scroll)
                    {
                        scroll.ScrollControlIntoView(content);
                        break;
                    }
        };
        return button;
    }

    private static Button TextButton(string text)
    {
        var button = new Button {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Accent,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(0, 39),
            Font = new Font("Segoe UI Semibold", 10F), Padding = new Padding(1, 0, 5, 0),
            TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 3, 0, 3), Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(228, 241, 240);
        return button;
    }

    private static Panel Rule() => new() { Height = 1, Margin = new Padding(2, 13, 2, 12), BackColor = Border };

    private static void FillCard(TableLayoutPanel panel, params Control[] controls)
    {
        panel.BackColor = Color.White;
        panel.Paint += (_, e) => {
            var bounds = new RectangleF(.5f, .5f, panel.Width - 1, panel.Height - 1);
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            float radius = 16 * panel.DeviceDpi / 96f;
            var corners = new SizeF(radius, radius);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var background = new SolidBrush(Paper);
            using var border = new Pen(Border);
            e.Graphics.FillRectangle(background, panel.ClientRectangle);
            e.Graphics.FillRoundedRectangle(Brushes.White, bounds, corners);
            e.Graphics.DrawRoundedRectangle(border, bounds, corners);
        };
        panel.Padding = new Padding(20, 14, 20, 14);
        panel.Margin = new Padding(0, 12, 0, 6);
        AddRows(panel, controls);
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true,
            Margin = new Padding(0, 5, 0, 4)
        };
        row.Controls.AddRange(controls);
        return row;
    }

    private static FlowLayoutPanel Field(string caption, Control control, int width)
    {
        var field = new FlowLayoutPanel {
            AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0, 4, 0, 7)
        };
        control.Width = width;
        control.AccessibleName = caption;
        var label = LabelOf(caption, Ink);
        label.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
        field.Controls.Add(label);
        field.Controls.Add(control);
        return field;
    }

    private static Label LabelOf(string text, Color color)
    {
        var label = new Label {
            Text = text, ForeColor = color, AutoSize = true, UseMnemonic = false, Margin = new Padding(2, 3, 2, 4)
        };
        if (text.Length == 0)
        {
            label.Visible = false;
            label.TextChanged += (_, _) => label.Visible = label.Text.Length != 0;
        }
        return label;
    }

    private static Label Title(string text) => new() {
        Text = text, AutoSize = true, Font = new Font("Segoe UI", 22, FontStyle.Bold), ForeColor = Ink,
        Margin = new Padding(0, 0, 0, 2)
    };

    private static Label Intro(string text) => new() {
        Text = text, AutoSize = true, ForeColor = Muted, Margin = new Padding(2, 0, 0, 12)
    };

    private static Label Heading(string text) => new() {
        Text = text, AutoSize = true, Font = new Font("Segoe UI", 14F, FontStyle.Bold), ForeColor = Ink,
        Margin = new Padding(0, 4, 0, 4)
    };

    private static Label NumberLabel() => new() {
        AutoSize = true, Font = new Font("Consolas", 26, FontStyle.Bold), ForeColor = Accent,
        Margin = new Padding(0, 12, 0, 12)
    };

    private sealed class PageTabs : TabControl
    {
        public PageTabs()
        {
            Appearance = TabAppearance.FlatButtons;
            SizeMode = TabSizeMode.Fixed;
            ItemSize = new Size(0, 1);
            TabStop = false;
        }
        public override Rectangle DisplayRectangle => ClientRectangle;
    }

    private sealed class NavigationButton : Button
    {
        private readonly bool connect;

        public NavigationButton(string label, bool connect)
        {
            Text = label;
            this.connect = connect;
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold);
            Height = 46;
            Margin = new Padding(0, 3, 0, 3);
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            float scale = DeviceDpi / 96f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Ink);
            var fill = Enabled && ClientRectangle.Contains(PointToClient(MousePosition)) ?
                Color.FromArgb(43, 77, 91) : BackColor;
            using var brush = new SolidBrush(fill);
            g.FillRoundedRectangle(brush, ClientRectangle, new SizeF(8 * scale, 8 * scale));
            using var pen = new Pen(ForeColor, 1.6F * scale) { LineJoin = LineJoin.Round };
            float x = 16 * scale, y = Height / 2f;
            if (connect)
            {
                g.DrawRectangle(pen, x, y - 8 * scale, 18 * scale, 13 * scale);
                g.DrawLine(pen, x + 9 * scale, y + 5 * scale, x + 9 * scale, y + 8 * scale);
                g.DrawLine(pen, x + 4 * scale, y + 8 * scale, x + 14 * scale, y + 8 * scale);
            }
            else
            {
                g.DrawLines(pen, new PointF[] { new(x, y), new(x, y + 8*scale), new(x+18*scale,y+8*scale), new(x+18*scale,y) });
                g.DrawLine(pen, x + 9*scale, y + 3*scale, x + 9*scale, y - 9*scale);
                g.DrawLines(pen, new PointF[] { new(x+4*scale,y-4*scale),new(x+9*scale,y-9*scale),new(x+14*scale,y-4*scale) });
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle((int)(45 * scale), 0, Width - (int)(45 * scale), Height),
                ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4), ForeColor, fill);
        }
    }

    private sealed class ActionButton : Button
    {
        private readonly bool primary;

        public ActionButton(string label, bool primary)
        {
            this.primary = primary;
            Text = label;
            Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            MinimumSize = new Size(94, 39);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = primary ? Accent : Color.White;
            ForeColor = primary ? Color.White : Ink;
            Padding = new Padding(13, 3, 13, 3);
            Margin = new Padding(2, 3, 8, 3);
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Paper);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool hot = Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
            var bg = !Enabled ? Border : !hot ? BackColor : primary ? Color.FromArgb(0, 86, 76) : Paper;
            using var brush = new SolidBrush(bg);
            using var outline = new Pen(primary ? bg : Border);
            var rect = new RectangleF(.5f, .5f, Width - 1, Height - 1);
            var radius = new SizeF(7 * DeviceDpi / 96f, 7 * DeviceDpi / 96f);
            g.FillRoundedRectangle(brush, rect, radius);
            g.DrawRoundedRectangle(outline, rect, radius);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? ForeColor : Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4), ForeColor, bg);
        }
    }
}
