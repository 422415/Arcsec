namespace Arcsec;

internal sealed partial class ShareWindow
{
    private enum StreamMode { Recommended, Compatible, Text, Mixed, Scrolling, Software }
    private static readonly bool HasGpu = File.Exists(Path.Combine(AppContext.BaseDirectory, "ArcsecGpu.dll"));
    private static readonly bool HasTextCodec = HasGpu &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "aji-video", "aji_live_video.dll"));
    private readonly Panel settingsScroll = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly TableLayoutPanel videoSettings = Stack(), viewerSettings = Stack();
    private readonly ComboBox mode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox androidRate = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label modeHint = LabelOf("", Muted), windowsSummary = LabelOf("", Ink), androidSummary = LabelOf("", Ink);
    private readonly Label androidHint = LabelOf("", Muted);

    private static StreamMode ModeOf(VideoProfile p) => !p.UseGpu ? StreamMode.Software :
        p.Scroll ? StreamMode.Scrolling : p.MixedText ? StreamMode.Mixed :
        p.Hevc444 ? StreamMode.Text : StreamMode.Compatible;
    private static string Resolution(int height) => height == 2160 ? "4K" : $"{height}p";
    private static string Target(VideoProfile p) => $"{Resolution(p.Height)} at {p.FramesPerSecond} fps";
    private VideoProfile? AndroidProfile => androidVideo.SelectedItem is int height && androidRate.SelectedItem is int fps
        ? VideoProfile.AndroidChoices.Single(p => p.Height == height && p.FramesPerSecond == fps) : null;

    private void OpenSettings(Control group)
    {
        tabs.SelectedIndex = (int)Section.Settings;
        settingsScroll.AutoScrollPosition = Point.Empty;
        if (group != videoSettings) settingsScroll.ScrollControlIntoView(group);
    }

    private TabPage BuildSettings()
    {
        var page = Page("Settings");
        mode.FormattingEnabled = video.FormattingEnabled = androidVideo.FormattingEnabled = androidRate.FormattingEnabled = true;
        mode.Format += (_, e) => e.Value = e.ListItem switch {
            StreamMode.Compatible => "Standard video",
            StreamMode.Text => "Sharp text",
            StreamMode.Mixed => "Text and video",
            StreamMode.Scrolling => "Fast scrolling",
            StreamMode.Software => "Software only",
            _ => "Recommended"
        };
        mode.Items.Add(StreamMode.Recommended);
        if (HasGpu) mode.Items.Add(StreamMode.Compatible);
        if (HasTextCodec) mode.Items.AddRange([StreamMode.Text, StreamMode.Mixed, StreamMode.Scrolling]);
        mode.Items.Add(StreamMode.Software);
        video.Format += (_, e) => {
            if (e.ListItem is VideoProfile p) e.Value = Target(p);
        };
        androidVideo.Items.Add("Use Windows defaults");
        foreach (int height in VideoProfile.AndroidChoices.Select(p => p.Height).Distinct()) androidVideo.Items.Add(height);
        foreach (int fps in VideoProfile.AndroidChoices.Select(p => p.FramesPerSecond).Distinct()) androidRate.Items.Add(fps);
        androidVideo.Format += (_, e) => {
            if (e.ListItem is int height) e.Value = Resolution(height);
        };
        androidRate.Format += (_, e) => e.Value = $"{e.ListItem} fps";
        var windowsTargets = Row(Field("Streaming mode", mode, 205), Field("Stream target", video, 194));
        var phoneTargets = Row(Field("Resolution limit", androidVideo, 205), Field("Frame rate limit", androidRate, 194));
        windowsTargets.WrapContents = phoneTargets.WrapContents = false;
        FillCard(videoSettings, Heading("Windows video"), windowsTargets, modeHint, autoVideo);
        var phone = Stack();
        FillCard(phone, Heading("Android video"), phoneTargets, androidHint, androidAuto);
        FillCard(viewerSettings, Heading("Windows viewer"),
            LabelOf("These settings apply when you connect to another PC.", Muted), Rule(),
            directVideo, lowLatencyPreview, instantCursor);
        var general = Stack();
        var refresh = TextButton("Refresh addresses");
        refresh.Click += (_, _) => RefreshAdapters();
        FillCard(general, Heading("This PC"), minimizeToTray,
            LabelOf("When minimized, open Arcsec again from the taskbar tray icon.", Muted), Rule(),
            Field("Local network address", adapter, 235), refresh);
        var layout = Stack(Title("Settings"), Intro("Changes are saved automatically and apply to new connections."),
            videoSettings, phone, viewerSettings, general);
        settingsScroll.Controls.Add(layout);
        page.Controls.Add(settingsScroll);

        mode.SelectedIndex = androidVideo.SelectedIndex = 0;
        androidRate.SelectedItem = 60;
        SelectTargets();
        foreach (var combo in new[] { mode, video, androidVideo, androidRate })
            combo.SelectionChangeCommitted += (_, _) => {
                if (combo == mode) SelectTargets();
                else UpdateQuality();
                SavePreferences(combo == androidVideo || combo == androidRate);
            };
        foreach (var box in new[] { autoVideo, androidAuto, directVideo, lowLatencyPreview, instantCursor, minimizeToTray })
            box.Click += (_, _) => SavePreferences(box == androidAuto);
        return page;
    }

    private void SelectTargets(VideoProfile? selected = null)
    {
        var choice = (StreamMode)mode.SelectedItem!;
        selected ??= video.SelectedItem as VideoProfile;
        video.BeginUpdate();
        video.Items.Clear();
        if (choice == StreamMode.Recommended)
        {
            var recommended = HasTextCodec && captureDisplay.SelectedItem is MonitorChoice display
                ? VideoProfile.Desktop(display.Size.Width, display.Size.Height)
                : HasGpu ? VideoProfile.Choices.Single(p => ModeOf(p) == StreamMode.Compatible && p.FramesPerSecond == 60)
                    : VideoProfile.Choices.Single(p => !p.UseGpu && p.Height == 900);
            video.Items.Add(recommended);
        }
        else foreach (var profile in VideoProfile.Choices.Where(p => ModeOf(p) == choice)) video.Items.Add(profile);
        video.SelectedItem = video.Items.Cast<VideoProfile>()
            .OrderBy(p => Math.Abs(p.Height - (selected?.Height ?? 1080)))
            .ThenBy(p => Math.Abs(p.FramesPerSecond - (selected?.FramesPerSecond ?? 60))).First();
        video.EndUpdate();
        video.Enabled = video.Items.Count > 1;
        modeHint.Text = choice switch {
            StreamMode.Text => "Keep small lettering sharp on compatible HEVC desktops.",
            StreamMode.Mixed => "Preserve text detail around moving video.",
            StreamMode.Scrolling => "Optimize for scrolling through large pages on a 4K display.",
            StreamMode.Software => "Use a lower frame rate without GPU encoding. A separate Android target can still use the GPU.",
            StreamMode.Compatible => "Use H.264 for broad Windows compatibility.",
            _ when HasTextCodec => "Match the shared screen for desktop text, up to 4K at 60 fps.",
            _ when HasGpu => "Use hardware video with a software fallback.",
            _ => "Using software video. Install the GPU component for faster streaming."
        };
        UpdateQuality();
    }

    private void UpdateQuality()
    {
        var profile = (VideoProfile)video.SelectedItem!;
        var phone = AndroidProfile;
        androidAuto.Visible = androidRate.Parent!.Visible = phone is not null;
        androidHint.Text = phone is not null
            ? "These limits also apply when the phone requests a higher resolution or frame rate."
            : profile.UseGpu ? "Use Windows quality unless the phone requests its own stream settings."
                : "Choose a separate Android resolution to enable hardware video on the phone.";
        windowsSummary.Text = Target(profile);
        androidSummary.Text = phone is null ? "Use Windows defaults" : Target(phone);
    }

    private void LoadPreferences()
    {
        var desktop = PairedDevices.ReadDesktopSettings();
        if (desktop.Profile is { } saved && mode.Items.Contains(ModeOf(saved)))
        {
            mode.SelectedItem = ModeOf(saved);
            SelectTargets(saved);
        }
        autoVideo.Checked = desktop.Automatic;
        directVideo.Checked = desktop.Direct;
        lowLatencyPreview.Checked = desktop.LowLatency;
        instantCursor.Checked = desktop.LocalCursor;
        minimizeToTray.Checked = desktop.MinimizeToTray;
        var phone = PairedDevices.ReadAndroidQuality();
        if (phone.Profile is { } target)
        {
            androidVideo.SelectedItem = target.Height;
            androidRate.SelectedItem = target.FramesPerSecond;
        }
        androidAuto.Checked = phone.Automatic;
        UpdateQuality();
    }

    private void SavePreferences(bool phone)
    {
        try
        {
            if (phone) PairedDevices.SaveAndroidQuality(AndroidProfile, androidAuto.Checked);
            else PairedDevices.SaveDesktopSettings(new(
                mode.SelectedItem is StreamMode.Recommended ? null : (VideoProfile)video.SelectedItem!,
                autoVideo.Checked, directVideo.Checked, lowLatencyPreview.Checked, instantCursor.Checked, minimizeToTray.Checked));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, e.Message, "Couldn’t save settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
