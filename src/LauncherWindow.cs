using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

[ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ITaskbarList
{
    void HrInit();
    void AddTab(IntPtr hwnd);
    void DeleteTab(IntPtr hwnd);
    void ActivateTab(IntPtr hwnd);
    void SetActiveAlt(IntPtr hwnd);
}

// Full-bleed stage container that lets 8px border resize hit-tests bubble up to the chromeless LauncherWindow.
sealed class StagePanel : Panel
{
    readonly LauncherWindow owner;
    public StagePanel(LauncherWindow owner)
    {
        this.owner = owner;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0084 && owner != null && !owner.IsFullscreen && !owner.ParkedInTray) {
            int lp = m.LParam.ToInt32();
            Point screen = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
            if (owner.HitResizeGrip(screen) != 0) {
                m.Result = new IntPtr(-1); // HTTRANSPARENT -> forward to parent Form
                return;
            }
        }
        base.WndProc(ref m);
    }
}

sealed class LauncherWindow : Form
{
    readonly Color ink = Theme.Text;
    readonly Color muted = Theme.Muted;
    readonly AnimatedDarkTip darkTip = new AnimatedDarkTip();
    readonly PillDockForm pillDock;
    readonly CornerHudForm cornerHud;
    readonly TakeoverBannerForm takeoverBanner;
    readonly TakeoverFrameForm takeoverFrame;
    readonly DockPopoverForm hostPopover, sessionPopover;
    readonly TableLayoutPanel hostBody, pairingSection, sessionBody;
    readonly StatusLabel sessionTitle, hostTitle;
    readonly Label sessionDetail, hostDetail, noticeLabel;
    readonly AnnexButton desktop, stageAction, reconnect, startHost, settings, endSession, copyAddress, copySettings, refreshHosts, browseHost, repairButton, pairingToggle;
    readonly AnnexButton res720, res1080, res1440;
    readonly ComboBox hostChoice;
    readonly ContextMenuStrip vendors;
    readonly TextBox address, settingsAddress;
    readonly PairingSteps pairingHelp;
    readonly Label placeholderTitle, placeholderBody;
    readonly StagePanel workspace;
    readonly Panel placeholder;
    readonly Timer hudTimer = new Timer { Interval = 50 };

    HostSnapshot host = new HostSnapshot(HostState.Waiting, "Attach the Annex desktop to check its streaming host.", 0);
    ViewerInputMode inputMode = ViewerInputMode.ViewOnly;
    bool connected, connecting, busy, ending, showPairingHelp, setupReady = true, orphanedSession;
    bool hasSelection, localOnlyHost, parkedInTray, parkedFullscreen, isFullscreen, pinnedOnTop;
    bool ctrlAltLatch, f11Latch;
    int hudAlpha;
    long revealUntilTick;
    double aspectRatio = 16.0 / 9.0;
    int guestWidth = 1920, guestHeight = 1080;
    Rectangle parkedBounds, windowedBounds;
    int savedExStyle;
    string hostName;
    string currentNotice = "";
    Control viewer;

    public event EventHandler ConnectRequested, ReconnectRequested, StartHostRequested, SettingsRequested, EndSessionRequested, GuideRequested, MinimizeRequested;
    public event EventHandler RefreshHostsRequested, BrowseHostRequested, OpenAppRequested;
    public event Action<string> HostSelected, InstallRequested;
    public event Action<int, int> ResolutionSelected;

    public bool Preview { get; private set; }
    public bool LabelPreview = true;
    public ViewerInputMode InputMode { get { return inputMode; } }
    public bool IsFullscreen { get { return isFullscreen; } }
    public bool PinnedOnTop { get { return pinnedOnTop; } }
    public bool LocalOnlyHost { get { return localOnlyHost; } }
    public bool ParkedInTray { get { return parkedInTray; } }
    public string NoticeText { get { return currentNotice; } }

    public LauncherWindow(bool preview)
    {
        Preview = preview;
        hasSelection = preview;
        hostName = preview ? "Sunshine" : "host";
        Text = preview ? "Annex - Preview" : "Annex";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5f);
        ForeColor = ink;
        BackColor = Color.FromArgb(10, 12, 16);
        FormBorderStyle = FormBorderStyle.None;
        ClientSize = new Size(960, 540);
        MinimumSize = new Size(480, 270);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        Theme.DarkChrome(this);
        HandleCreated += delegate { if (!Theme.HighContrast) HudWin32.SetCornerPreference(Handle, !isFullscreen); };

        // ---- 16:9 Pure Desktop Stage ----
        workspace = new StagePanel(this) {
            Name = "DesktopWorkspace",
            AccessibleName = "Annex desktop workspace",
            Dock = DockStyle.Fill,
            BackColor = Theme.HighContrast ? SystemColors.Window : Color.FromArgb(10, 12, 16),
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        Controls.Add(workspace);

        placeholder = new Panel { Dock = DockStyle.Fill, Padding = new Padding(36), BackColor = workspace.BackColor };
        var center = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = workspace.BackColor };
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        center.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        var stageStack = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, ColumnCount = 1, BackColor = workspace.BackColor };
        stageStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var stageMark = new LogoMark { Size = new Size(40, 40), Anchor = AnchorStyles.None, Margin = new Padding(0, 0, 0, 12) };
        placeholderTitle = new Label {
            Text = "Annex desktop", AutoSize = true, Font = new Font("Segoe UI Semibold", 18f, FontStyle.Bold),
            ForeColor = ink, BackColor = Color.Transparent, Anchor = AnchorStyles.None,
            TextAlign = ContentAlignment.MiddleCenter, Margin = new Padding(0, 0, 0, 8), UseMnemonic = false
        };
        placeholderBody = new Label {
            Text = "Isolated second Windows desktop.", AutoSize = true, Font = new Font("Segoe UI", 9.8f),
            ForeColor = muted, BackColor = Color.Transparent, Anchor = AnchorStyles.None,
            TextAlign = ContentAlignment.MiddleCenter, Margin = new Padding(0, 0, 0, 16), UseMnemonic = false
        };
        stageAction = new AnnexButton {
            Text = "Start desktop", AccessibleName = "Start desktop (stage)", Kind = ButtonKind.Primary,
            AutoSize = true, MinimumSize = new Size(148, 38), Padding = new Padding(18, 4, 18, 4),
            Anchor = AnchorStyles.None, Margin = Padding.Empty
        };
        stageAction.Click += delegate {
            if (!setupReady) Raise(GuideRequested);
            else Raise(ConnectRequested);
        };
        stageStack.Controls.Add(stageMark, 0, 0);
        stageStack.Controls.Add(placeholderTitle, 0, 1);
        stageStack.Controls.Add(placeholderBody, 0, 2);
        stageStack.Controls.Add(stageAction, 0, 3);
        center.Controls.Add(stageStack, 0, 1);
        placeholder.Controls.Add(center);
        workspace.Controls.Add(placeholder);

        Action fitStage = delegate {
            int maxW = Math.Max(220, Math.Min(520, placeholder.ClientSize.Width - 72));
            placeholderTitle.MaximumSize = new Size(maxW, 0);
            placeholderBody.MaximumSize = new Size(maxW, 0);
        };
        placeholder.Resize += delegate { fitStage(); };
        Shown += delegate {
            fitStage();
            PulseHud(2400);
            hudTimer.Start();
            SyncOverlays();
        };

        foreach (Control dragSurface in new Control[] { workspace, placeholder, center, stageStack, stageMark, placeholderTitle, placeholderBody }) {
            dragSurface.MouseDown += OnStageMouseDown;
        }

        // ---- Owned Layered HUD Overlays ----
        var proxyHost = new Panel { Size = new Size(1, 1), Location = new Point(-200, -200), TabStop = false };
        Controls.Add(proxyHost);
        pillDock = new PillDockForm(darkTip, proxyHost, OnPrimaryHudClick,
            (s, e) => Raise(OpenAppRequested),
            (s, e) => ToggleHostPopover(),
            (s, e) => ToggleSessionPopover(),
            (s, e) => ToggleFullscreen());
        cornerHud = new CornerHudForm(darkTip, proxyHost,
            (s, e) => SetPinnedOnTop(!pinnedOnTop),
            (s, e) => Raise(MinimizeRequested),
            (s, e) => Close());
        takeoverBanner = new TakeoverBannerForm();
        takeoverBanner.ReleaseRequested += delegate { SetInputMode(ViewerInputMode.ViewOnly); };
        takeoverFrame = new TakeoverFrameForm();

        // ---- Owned Streaming Host Popover ----
        hostPopover = new DockPopoverForm();
        hostBody = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = Padding.Empty, BackColor = Theme.Card };
        hostBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        hostPopover.Controls.Add(hostBody);

        var hostHeader = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Margin = new Padding(0, 0, 0, 8), BackColor = Theme.Card };
        hostHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        hostHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        hostTitle = new StatusLabel { Text = "Waiting for desktop", Font = new Font("Segoe UI Semibold", 12f), ForeColor = ink, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 0) };
        var closeHostPop = new AnnexButton { Text = "×", AccessibleName = "Close host panel", Kind = ButtonKind.Ghost, Size = new Size(28, 28), Margin = Padding.Empty };
        closeHostPop.Click += delegate { hostPopover.Hide(); SyncOverlays(); };
        hostHeader.Controls.Add(hostTitle, 0, 0);
        hostHeader.Controls.Add(closeHostPop, 1, 0);
        AddRow(hostBody, hostHeader);

        hostChoice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, AccessibleName = "Streaming host installation", Margin = new Padding(0, 0, 0, 10) };
        if (!Theme.HighContrast) {
            hostChoice.BackColor = Theme.Surface; hostChoice.ForeColor = Theme.Text;
            hostChoice.DrawMode = DrawMode.OwnerDrawFixed; hostChoice.ItemHeight = 26; Theme.DarkCombo(hostChoice);
            hostChoice.DrawItem += (s, e) => {
                bool sel = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
                using (var fill = new SolidBrush(sel ? Theme.SurfaceHover : Theme.Surface)) e.Graphics.FillRectangle(fill, e.Bounds);
                if (e.Index >= 0) TextRenderer.DrawText(e.Graphics, hostChoice.Items[e.Index].ToString(), e.Font, Rectangle.Inflate(e.Bounds, -8, 0), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
        }
        hostChoice.DropDown += delegate { hostPopover.SuppressAutoClose = true; };
        hostChoice.DropDownClosed += delegate { hostPopover.SuppressAutoClose = false; };
        hostChoice.SelectionChangeCommitted += delegate {
            var choice = hostChoice.SelectedItem as HostChoice;
            if (choice != null && HostSelected != null) HostSelected(choice.Id);
        };
        AddRow(hostBody, hostChoice);

        startHost = MakeButton("Start Sunshine", ButtonKind.Primary, (s, e) => Raise(StartHostRequested));
        settings = MakeButton("Open Sunshine settings", ButtonKind.Primary, (s, e) => Raise(SettingsRequested));
        hostDetail = MakeLabel(host.Message, 8.8f, FontStyle.Regular, muted, 0, 10);
        AddRow(hostBody, startHost);
        AddRow(hostBody, settings);
        AddRow(hostBody, hostDetail);

        address = new TextBox { ReadOnly = true, Text = "Available when host is running", Width = 180, AccessibleName = "Client pairing address" };
        copyAddress = MakeButton("Copy address", ButtonKind.Secondary, (s, e) => {
            if (!HostConfiguration.IsValidPort(host.BasePort)) return;
            try { Clipboard.SetText(address.Text); SetNotice("Pairing address copied."); }
            catch (Exception) { SetNotice("Clipboard is busy. Select and copy the address manually."); }
        });
        copyAddress.Dock = DockStyle.None; copyAddress.MinimumSize = new Size(118, 32);

        settingsAddress = new TextBox { ReadOnly = true, Text = "Available when Sunshine is running", Width = 180, AccessibleName = "Sunshine web UI URL" };
        copySettings = MakeButton("Copy settings URL", ButtonKind.Secondary, (s, e) => {
            string url = LauncherPolicy.SettingsUrl(host);
            if (!connected || url == null) return;
            try { Clipboard.SetText(url); SetNotice(LauncherPolicy.SettingsFeedback(true)); }
            catch (Exception) { SetNotice("Clipboard is busy. Select and copy the Host web UI URL manually."); }
        });
        copySettings.Dock = DockStyle.None; copySettings.MinimumSize = new Size(118, 32);

        pairingSection = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, ColumnCount = 3, RowCount = 4, Margin = new Padding(0, 2, 0, 6), BackColor = Theme.Card };
        pairingSection.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pairingSection.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pairingSection.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int r = 0; r < 4; r++) pairingSection.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var clientLbl = MakeLabel("Client", 8.8f, FontStyle.Bold, muted, 7, 0); clientLbl.MinimumSize = new Size(58, 0);
        var webLbl = MakeLabel("Web UI", 8.8f, FontStyle.Bold, muted, 7, 0); webLbl.MinimumSize = new Size(58, 0);
        var addrField = new FieldBox(address) { Dock = DockStyle.Fill, Margin = new Padding(6, 0, 6, 6) };
        var webField = new FieldBox(settingsAddress) { Dock = DockStyle.Fill, Margin = new Padding(6, 0, 6, 6) };
        copyAddress.Margin = copySettings.Margin = new Padding(0, 0, 0, 6);
        pairingSection.Controls.Add(clientLbl, 0, 0); pairingSection.Controls.Add(addrField, 1, 0); pairingSection.Controls.Add(copyAddress, 2, 0);
        pairingSection.Controls.Add(webLbl, 0, 1); pairingSection.Controls.Add(webField, 1, 1); pairingSection.Controls.Add(copySettings, 2, 1);

        pairingHelp = new PairingSteps { Dock = DockStyle.Top, Margin = new Padding(0, 6, 0, 4), Visible = false, Font = new Font("Segoe UI", 8.8f), BackColor = Theme.Card };
        pairingToggle = MakeButton("Show pairing steps", ButtonKind.Ghost, null);
        pairingToggle.Name = "PairingSteps"; pairingToggle.Dock = DockStyle.None; pairingToggle.MinimumSize = new Size(0, 28); pairingToggle.Margin = new Padding(0, 0, 0, 2);
        pairingToggle.Click += delegate {
            showPairingHelp = !showPairingHelp;
            pairingHelp.Visible = showPairingHelp;
            pairingToggle.Text = showPairingHelp ? "Hide pairing steps" : "Show pairing steps";
            pairingToggle.AccessibleName = pairingToggle.Text;
            FitHostPopover();
            if (hostPopover.Visible) PositionPopover(hostPopover, 2);
        };
        pairingSection.Controls.Add(pairingToggle, 0, 2); pairingSection.SetColumnSpan(pairingToggle, 3);
        pairingSection.Controls.Add(pairingHelp, 0, 3); pairingSection.SetColumnSpan(pairingHelp, 3);
        AddRow(hostBody, pairingSection);

        AddRow(hostBody, new Panel { Height = 1, Dock = DockStyle.Top, BackColor = Theme.Border, Margin = new Padding(0, 4, 0, 6) });
        var hostTools = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty, BackColor = Theme.Card };
        for (int c = 0; c < 3; c++) hostTools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        refreshHosts = MakeTool("Refresh", "Refresh hosts", (s, e) => Raise(RefreshHostsRequested));
        browseHost = MakeTool("Browse", "Browse host", (s, e) => { hostPopover.Hide(); Raise(BrowseHostRequested); });
        var installBtn = MakeTool("Install", "Install a host...", null);
        vendors = new ContextMenuStrip { Renderer = Theme.MenuRenderer(), BackColor = Theme.Surface, ForeColor = Theme.Text };
        vendors.Opening += delegate { hostPopover.SuppressAutoClose = true; };
        vendors.Closed += delegate { hostPopover.SuppressAutoClose = false; };
        vendors.Items.Add("Sunshine (download and set up)", null, (s, e) => { hostPopover.Hide(); if (InstallRequested != null) InstallRequested("Sunshine"); });
        vendors.Items.Add("Apollo (open download page)", null, (s, e) => { hostPopover.Hide(); if (InstallRequested != null) InstallRequested("Apollo"); });
        installBtn.Click += delegate { vendors.Show(installBtn, new Point(0, installBtn.Height)); };
        foreach (AnnexButton t in new[] { refreshHosts, browseHost, installBtn }) { t.Dock = DockStyle.Fill; t.AutoSize = false; t.Height = 30; t.Margin = new Padding(1, 0, 1, 0); }
        hostTools.Controls.Add(refreshHosts, 0, 0); hostTools.Controls.Add(browseHost, 1, 0); hostTools.Controls.Add(installBtn, 2, 0);
        AddRow(hostBody, hostTools);

        // ---- Owned Session & Display Popover ----
        sessionPopover = new DockPopoverForm();
        sessionBody = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = Padding.Empty, BackColor = Theme.Card };
        sessionBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sessionPopover.Controls.Add(sessionBody);

        sessionTitle = new StatusLabel { Text = "Not connected", Font = new Font("Segoe UI Semibold", 11.5f), ForeColor = ink, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 4) };
        sessionDetail = MakeLabel("", 8.6f, FontStyle.Regular, muted, 0, 6);
        noticeLabel = MakeLabel("", 8.4f, FontStyle.Regular, Theme.Faint, 0, 8);
        AddRow(sessionBody, sessionTitle);
        AddRow(sessionBody, sessionDetail);
        AddRow(sessionBody, noticeLabel);

        var resHeader = MakeLabel("GUEST RESOLUTION", 7.5f, FontStyle.Bold, Theme.Faint, 2, 6);
        AddRow(sessionBody, resHeader);
        var resGrid = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 10), BackColor = Theme.Card };
        for (int c = 0; c < 3; c++) resGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        res720 = MakeTool("720p", "1280x720 guest resolution", delegate { ChooseResolution(1280, 720); });
        res1080 = MakeTool("1080p", "1920x1080 guest resolution", delegate { ChooseResolution(1920, 1080); });
        res1440 = MakeTool("1440p", "2560x1440 guest resolution", delegate { ChooseResolution(2560, 1440); });
        foreach (AnnexButton rb in new[] { res720, res1080, res1440 }) { rb.Dock = DockStyle.Fill; rb.AutoSize = false; rb.Height = 30; rb.Margin = new Padding(2, 0, 2, 0); }
        resGrid.Controls.Add(res720, 0, 0); resGrid.Controls.Add(res1080, 1, 0); resGrid.Controls.Add(res1440, 2, 0);
        AddRow(sessionBody, resGrid);

        AddRow(sessionBody, new Panel { Height = 1, Dock = DockStyle.Top, BackColor = Theme.Border, Margin = new Padding(0, 0, 0, 8) });
        desktop = MakeButton("Start desktop", ButtonKind.Secondary, (s, e) => { sessionPopover.Hide(); Raise(ConnectRequested); });
        reconnect = MakeButton("Reconnect", ButtonKind.Secondary, (s, e) => { sessionPopover.Hide(); Raise(ReconnectRequested); });
        repairButton = MakeButton("Setup / repair", ButtonKind.Ghost, (s, e) => { sessionPopover.Hide(); Raise(GuideRequested); });
        endSession = MakeButton("End session...", ButtonKind.Danger, (s, e) => { sessionPopover.Hide(); Raise(EndSessionRequested); });
        endSession.Margin = Padding.Empty;
        AddRow(sessionBody, desktop);
        AddRow(sessionBody, reconnect);
        AddRow(sessionBody, repairButton);
        AddRow(sessionBody, endSession);

        // Register all owned forms so WinForms tracks z-order, disposal, and OwnedForms enumeration.
        AddOwnedForm(takeoverFrame);
        AddOwnedForm(takeoverBanner);
        AddOwnedForm(pillDock);
        AddOwnedForm(cornerHud);
        AddOwnedForm(hostPopover);
        AddOwnedForm(sessionPopover);

        hostPopover.VisibleChanged += delegate { SyncOverlays(); };
        sessionPopover.VisibleChanged += delegate { SyncOverlays(); };
        Move += delegate { SyncOverlays(); };
        Resize += delegate { SyncOverlays(); };
        Activated += delegate { PulseHud(1400); SyncOverlays(); };
        Deactivate += delegate { OnLauncherDeactivate(); };
        FormClosing += delegate {
            hudTimer.Stop();
            vendors.Close();
            darkTip.HideTip();
            HideAllOverlays(true);
        };
        hudTimer.Tick += OnHudTimerTick;

        PopulateDefaultHostChoices();
        SetDisplayResolution(1920, 1080);
        SetHost(host);
        UpdateActions();
    }

    static void AddRow(TableLayoutPanel panel, Control control)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(control, 0, row);
    }

    Label MakeLabel(string text, float size, FontStyle style, Color color, int top, int bottom)
    {
        return new Label {
            Text = text, AutoSize = true, MaximumSize = new Size(340, 0),
            Font = new Font("Segoe UI", size, style), ForeColor = color,
            BackColor = Color.Transparent, Margin = new Padding(0, top, 0, bottom), UseMnemonic = false
        };
    }

    static AnnexButton MakeButton(string text, ButtonKind kind, EventHandler action)
    {
        var b = new AnnexButton {
            Text = text, Kind = kind, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 34), Dock = DockStyle.Top, Padding = new Padding(12, 2, 12, 2),
            Margin = new Padding(0, 0, 0, 6), AccessibleName = text.Replace("&", "")
        };
        if (action != null) b.Click += action;
        return b;
    }

    static AnnexButton MakeTool(string text, string accessibleName, EventHandler action)
    {
        var b = new AnnexButton {
            Text = text, Kind = ButtonKind.Ghost, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 28), Padding = new Padding(8, 1, 8, 1), Margin = new Padding(0, 0, 2, 2),
            AccessibleName = accessibleName
        };
        if (action != null) b.Click += action;
        return b;
    }

    static string ShortLocation(string path)
    {
        try {
            string dir = Path.GetDirectoryName(path);
            string[] skip = { "sunshine", "apollo", "vibepollo", "bin" };
            while (Path.GetDirectoryName(dir) != null && Array.IndexOf(skip, Path.GetFileName(dir).ToLowerInvariant()) >= 0) dir = Path.GetDirectoryName(dir);
            string name = Path.GetFileName(dir);
            return string.IsNullOrEmpty(name) ? dir : name;
        } catch (ArgumentException) { return path; }
    }

    void Raise(EventHandler action) { if (action != null) action(this, EventArgs.Empty); }

    void OnPrimaryHudClick(object sender, EventArgs e)
    {
        if (!setupReady) { Raise(GuideRequested); return; }
        if (!connected) { Raise(ConnectRequested); return; }
        ToggleTakeover();
    }

    public void ToggleTakeover()
    {
        SetInputMode(inputMode == ViewerInputMode.Takeover ? ViewerInputMode.ViewOnly : ViewerInputMode.Takeover);
    }

    public void SetInputMode(ViewerInputMode mode)
    {
        if (mode == ViewerInputMode.Takeover && (!connected || ending || parkedInTray))
            mode = ViewerInputMode.ViewOnly;
        if (inputMode == mode) {
            ApplyViewerInputState();
            return;
        }
        inputMode = mode;
        ApplyViewerInputState();
        if (inputMode == ViewerInputMode.Takeover) {
            hostPopover.Hide();
            sessionPopover.Hide();
            Activate();
            if (viewer != null && viewer.Visible) viewer.Focus();
        } else {
            ActiveControl = null;
            PulseHud(1600);
        }
        UpdateActions();
        SyncOverlays();
    }

    void ApplyViewerInputState()
    {
        if (viewer != null) {
            bool allowInput = connected && inputMode == ViewerInputMode.Takeover && !parkedInTray;
            if (viewer.Enabled != allowInput) viewer.Enabled = allowInput;
        }
    }

    public void SetPinnedOnTop(bool value)
    {
        if (pinnedOnTop == value) return;
        pinnedOnTop = value;
        TopMost = value;
        cornerHud.Pinned = value;
        SyncOverlays();
    }

    public void ToggleFullscreen() { SetFullscreen(!isFullscreen); }

    public void SetFullscreen(bool value)
    {
        if (isFullscreen == value || parkedInTray) return;
        isFullscreen = value;
        if (isFullscreen) {
            windowedBounds = Bounds;
            if (IsHandleCreated && !Theme.HighContrast) HudWin32.SetCornerPreference(Handle, false);
            Screen monitor = IsHandleCreated ? Screen.FromHandle(Handle) : Screen.PrimaryScreen;
            Bounds = monitor.Bounds;
        } else {
            if (IsHandleCreated && !Theme.HighContrast) HudWin32.SetCornerPreference(Handle, true);
            if (windowedBounds.Width >= MinimumSize.Width && windowedBounds.Height >= MinimumSize.Height)
                Bounds = windowedBounds;
        }
        takeoverFrame.RoundedCorners = !isFullscreen;
        PulseHud(1600);
        UpdateActions();
        SyncOverlays();
    }

    public void SetDisplayResolution(int width, int height)
    {
        if (width >= 200 && height >= 200) {
            guestWidth = width;
            guestHeight = height;
            aspectRatio = (double)width / height;
        }
        res720.Kind = (guestWidth == 1280 && guestHeight == 720) ? ButtonKind.Primary : ButtonKind.Secondary;
        res1080.Kind = (guestWidth == 1920 && guestHeight == 1080) ? ButtonKind.Primary : ButtonKind.Secondary;
        res1440.Kind = (guestWidth == 2560 && guestHeight == 1440) ? ButtonKind.Primary : ButtonKind.Secondary;
        FitSessionPopover();
    }

    void ChooseResolution(int width, int height)
    {
        SetDisplayResolution(width, height);
        sessionPopover.Hide();
        if (ResolutionSelected != null) ResolutionSelected(width, height);
    }

    void ToggleHostPopover()
    {
        if (hostPopover.Visible) { hostPopover.Hide(); SyncOverlays(); return; }
        sessionPopover.Hide();
        FitHostPopover();
        SyncOverlays();
        PositionPopover(hostPopover, 2);
    }

    void ToggleSessionPopover()
    {
        if (sessionPopover.Visible) { sessionPopover.Hide(); SyncOverlays(); return; }
        hostPopover.Hide();
        FitSessionPopover();
        SyncOverlays();
        PositionPopover(sessionPopover, 3);
    }

    void PositionPopover(DockPopoverForm pop, int slotIndex)
    {
        Point anchor;
        if (pillDock.IsHandleCreated && pillDock.Visible) anchor = pillDock.SlotAnchorScreen(slotIndex);
        else anchor = new Point(Left + Width / 2, Bottom - (int)(62 * DeviceDpi / 96f));
        pop.ShowAbove(anchor, Bounds);
    }

    void FitHostPopover()
    {
        float s = DeviceDpi / 96f;
        int w = (int)Math.Round((showPairingHelp && !localOnlyHost ? 540 : 390) * s);
        int innerW = w - hostPopover.Padding.Horizontal;
        hostDetail.MaximumSize = new Size(innerW - 4, 0);
        hostBody.Width = innerW;
        if (pairingHelp.Visible) pairingHelp.Width = innerW;
        hostBody.PerformLayout();
        int h = hostBody.PreferredSize.Height + hostPopover.Padding.Vertical;
        hostPopover.ClientSize = new Size(w, Math.Max((int)(96 * s), h));
    }

    void FitSessionPopover()
    {
        float s = DeviceDpi / 96f;
        int w = (int)Math.Round(288 * s);
        int innerW = w - sessionPopover.Padding.Horizontal;
        sessionDetail.MaximumSize = new Size(innerW - 4, 0);
        noticeLabel.MaximumSize = new Size(innerW - 4, 0);
        sessionBody.Width = innerW;
        sessionBody.PerformLayout();
        int h = sessionBody.PreferredSize.Height + sessionPopover.Padding.Vertical;
        sessionPopover.ClientSize = new Size(w, Math.Max((int)(140 * s), h));
    }

    string HostChipLabel()
    {
        if (localOnlyHost) return "No host";
        if (hasSelection && !string.IsNullOrEmpty(hostName) && hostName != "host") return hostName;
        return "Host";
    }

    Color HostChipDotColor()
    {
        if (localOnlyHost) return Theme.Faint;
        return host.State == HostState.Running ? Theme.Good
            : host.State == HostState.Error || host.State == HostState.Unavailable ? Theme.Bad
            : host.State == HostState.Starting || host.State == HostState.Checking || host.State == HostState.Unknown ? Theme.Warn
            : Theme.Faint;
    }

    void UpdateActions()
    {
        if (!connected && inputMode == ViewerInputMode.Takeover) {
            inputMode = ViewerInputMode.ViewOnly;
            ApplyViewerInputState();
        }
        desktop.Enabled = setupReady && !ending;
        desktop.Text = connected ? "Show desktop" : "Start desktop";
        desktop.AccessibleName = desktop.Text;
        desktop.Kind = connected ? ButtonKind.Secondary : ButtonKind.Primary;

        stageAction.Visible = !connected && !connecting && !ending;
        stageAction.Enabled = !ending;
        stageAction.Text = setupReady ? "Start desktop" : "Setup / repair";

        reconnect.Enabled = connected && !ending;
        endSession.Enabled = (connected || orphanedSession) && !ending && !Preview;
        res720.Enabled = res1080.Enabled = res1440.Enabled = !ending;

        bool showHostControls = !localOnlyHost;
        startHost.Visible = showHostControls && hasSelection && host.State != HostState.Running && host.State != HostState.Waiting && host.State != HostState.Checking;
        startHost.Enabled = showHostControls && hasSelection && !busy && !ending && LauncherPolicy.CanStartHost(host, connected);
        settings.Visible = showHostControls && host.State == HostState.Running;
        settings.Enabled = showHostControls && connected && !busy && !ending && LauncherPolicy.SettingsUrl(host) != null;
        hostDetail.Visible = showHostControls && !string.IsNullOrEmpty(hostDetail.Text);
        pairingSection.Visible = showHostControls;

        copyAddress.Enabled = showHostControls && connected && !ending && host.State == HostState.Running && HostConfiguration.IsValidPort(host.BasePort);
        copySettings.Enabled = showHostControls && connected && !ending && LauncherPolicy.SettingsUrl(host) != null;
        refreshHosts.Enabled = browseHost.Enabled = connected && !busy && !ending;
        hostChoice.Enabled = !busy && !ending;

        pillDock.ConfigureState(connected, setupReady, busy, ending, inputMode,
            HostChipLabel(), HostChipDotColor(), hostPopover.Visible, sessionPopover.Visible, isFullscreen);

        if (hostPopover.Visible) FitHostPopover();
        if (sessionPopover.Visible) FitSessionPopover();
        if (IsHandleCreated && Visible) SyncOverlays();
    }

    public void SetBusy(bool value) { busy = value; UpdateActions(); }
    public void SetEnding(bool value) { ending = value; if (value) SetInputMode(ViewerInputMode.ViewOnly); UpdateActions(); }
    public void SetOrphanedSession(bool value) { if (orphanedSession == value) return; orphanedSession = value; UpdateActions(); }

    public void SetNotice(string message)
    {
        currentNotice = Preview && LabelPreview && !string.IsNullOrEmpty(message) ? "Preview mode - " + message : (message ?? "");
        noticeLabel.Text = currentNotice;
        noticeLabel.Visible = !string.IsNullOrEmpty(currentNotice);
        if (sessionPopover.Visible) FitSessionPopover();
    }

    public void SetSession(string title, string detail, bool attached, bool ready)
    {
        connected = attached;
        setupReady = ready;
        connecting = !attached && (title.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase) || title.StartsWith("Reconnecting", StringComparison.OrdinalIgnoreCase) || title.StartsWith("Signing out", StringComparison.OrdinalIgnoreCase));
        sessionTitle.Text = title;
        sessionTitle.DotColor = attached ? Theme.Good : ready ? Theme.Faint : Theme.Warn;
        sessionDetail.Text = detail ?? "";
        sessionDetail.Visible = !string.IsNullOrEmpty(detail);
        ApplyViewerInputState();
        UpdateActions();
    }

    public void SetHost(HostSnapshot value)
    {
        host = value;
        if (localOnlyHost) {
            hostTitle.Text = "Local desktop only";
            hostTitle.DotColor = Theme.Faint;
            hostDetail.Text = "";
        } else {
            hostTitle.Text = value.State == HostState.Running ? hostName + " running"
                : value.State == HostState.Stopped ? hostName + " is off"
                : value.State == HostState.Missing ? "No host detected"
                : value.State == HostState.Unavailable ? "Helper unavailable"
                : value.State == HostState.Starting ? "Starting " + hostName
                : value.State == HostState.Checking ? "Checking " + hostName
                : value.State == HostState.Error ? "Needs attention"
                : value.State == HostState.Unknown ? "Status unknown"
                : "Waiting for desktop";
            hostTitle.DotColor = HostChipDotColor();
            hostDetail.Text = value.Message.Length > 230 ? value.Message.Substring(0, 227) + "..." : value.Message;
            hostDetail.AccessibleDescription = value.Message;
        }
        address.Text = value.State == HostState.Running && HostConfiguration.IsValidPort(value.BasePort) ? (Preview ? "gaming-pc" : Environment.MachineName) + ":" + value.BasePort : "Available when host is running";
        settingsAddress.Text = LauncherPolicy.SettingsUrl(value) ?? "Available when host is running";
        pairingHelp.Text = LauncherPolicy.PairingInstructions(Preview ? "gaming-pc" : Environment.MachineName, value, hostName == "No host" ? "Sunshine" : hostName);
        UpdateActions();
    }

    sealed class HostChoice { public string Id, Text; public override string ToString() { return Text; } }

    void PopulateDefaultHostChoices()
    {
        hostChoice.BeginUpdate();
        hostChoice.Items.Clear();
        var none = new HostChoice { Id = HostSelection.NoneId, Text = "No host (local desktop only)" };
        hostChoice.Items.Add(none);
        hostChoice.EndUpdate();
    }

    public void SetDiscovery(AgentReply reply)
    {
        localOnlyHost = reply.SelectionId == HostSelection.NoneId;
        hasSelection = !localOnlyHost && !string.IsNullOrEmpty(reply.SelectionId);
        hostName = localOnlyHost ? "No host" : "host";

        hostChoice.BeginUpdate();
        hostChoice.Items.Clear();
        var noneChoice = new HostChoice { Id = HostSelection.NoneId, Text = "No host (local desktop only)" };
        hostChoice.Items.Add(noneChoice);
        if (localOnlyHost) hostChoice.SelectedItem = noneChoice;

        foreach (AgentHost item in reply.Hosts ?? new AgentHost[0]) {
            if (item.Name == "VibePollo" && item.Id != reply.SelectionId) continue;
            var choice = new HostChoice { Id = item.Id, Text = item.Name + " — " + ShortLocation(item.Path) };
            hostChoice.Items.Add(choice);
            if (!localOnlyHost && item.Id == reply.SelectionId) {
                hostChoice.SelectedItem = choice;
                hostName = item.Name;
            }
        }
        hostChoice.Visible = true;
        hostChoice.EndUpdate();

        string targetName = localOnlyHost || hostName == "No host" ? "host" : hostName;
        startHost.Text = "Start " + targetName;
        startHost.AccessibleName = startHost.Text;
        settings.Text = "Open " + targetName + " settings";
        settings.AccessibleName = settings.Text;
        settingsAddress.AccessibleName = targetName == "host" ? "Host web UI URL" : targetName + " web UI URL";
        SetHost(reply.Status);
        if (!string.IsNullOrEmpty(reply.Diagnostic)) SetNotice(reply.Diagnostic);
    }

    public void ShowGuidance(string title, string body)
    {
        placeholderTitle.Text = title;
        placeholderBody.Text = body;
        placeholder.Visible = true;
        placeholder.BringToFront();
        UpdateActions();
    }

    public void AttachViewer(Control control)
    {
        viewer = control;
        viewer.Dock = DockStyle.Fill;
        viewer.BackColor = Color.Black;
        ApplyViewerInputState();
        workspace.Controls.Add(viewer);
        placeholder.BringToFront();
    }

    public void DetachViewer(Control control)
    {
        if (control == null) return;
        workspace.Controls.Remove(control);
        if (Object.ReferenceEquals(viewer, control)) viewer = null;
        SetInputMode(ViewerInputMode.ViewOnly);
        placeholder.Visible = true;
        placeholder.BringToFront();
    }

    public void RevealViewer()
    {
        if (viewer != null) {
            ApplyViewerInputState();
            viewer.BringToFront();
            placeholder.Visible = false;
        }
    }

    void PulseHud(int durationMs)
    {
        long target = unchecked((uint)Environment.TickCount) + durationMs;
        if (target > revealUntilTick) revealUntilTick = target;
    }

    bool ShouldDisplayChrome()
    {
        if (!IsHandleCreated || !Visible || parkedInTray || WindowState == FormWindowState.Minimized) return false;
        if (Left < -10000 || Top < -10000) return false;
        if (hostPopover.Visible || sessionPopover.Visible || vendors.Visible) return true;
        Point cursor = Cursor.Position;
        Rectangle outer = Rectangle.Inflate(Bounds, 6, 6);
        if (!outer.Contains(cursor)) {
            return unchecked((uint)Environment.TickCount) < revealUntilTick && IsProcessForeground();
        }
        if (inputMode != ViewerInputMode.Takeover) return true;
        float s = DeviceDpi / 96f;
        int topBand = (int)(54 * s), bottomBand = (int)(66 * s);
        if (cursor.Y <= Top + topBand) return true;
        if (cursor.Y >= Bottom - bottomBand) return true;
        return unchecked((uint)Environment.TickCount) < revealUntilTick;
    }

    void OnHudTimerTick(object sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        PollGlobalHotkeys();
        int targetAlpha = ShouldDisplayChrome() ? 255 : 0;
        if (hudAlpha != targetAlpha) {
            hudAlpha = targetAlpha > hudAlpha ? Math.Min(255, hudAlpha + 85) : Math.Max(0, hudAlpha - 65);
            SyncOverlays();
        } else if (inputMode == ViewerInputMode.Takeover && (!takeoverFrame.Visible || takeoverFrame.Bounds != Bounds)) {
            SyncOverlays();
        }
    }

    void PollGlobalHotkeys()
    {
        if (!Visible || parkedInTray || !IsProcessForeground()) {
            ctrlAltLatch = false;
            f11Latch = false;
            return;
        }
        bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
        bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
        bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
        bool ctrlAltNow = ctrl && alt && !shift;
        if (ctrlAltNow && !ctrlAltLatch && inputMode == ViewerInputMode.Takeover) {
            ctrlAltLatch = true;
            SetInputMode(ViewerInputMode.ViewOnly);
        } else if (!ctrlAltNow) {
            ctrlAltLatch = false;
        }

        bool f11Now = (GetAsyncKeyState(0x7A) & 0x8000) != 0;
        if (f11Now && !f11Latch && !ctrl && !alt && !shift) {
            f11Latch = true;
            ToggleFullscreen();
        } else if (!f11Now) {
            f11Latch = false;
        }
    }

    bool IsProcessForeground()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        uint pid;
        GetWindowThreadProcessId(fg, out pid);
        return pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
    }

    void OnLauncherDeactivate()
    {
        if (inputMode != ViewerInputMode.Takeover) return;
        if (!IsHandleCreated) { SetInputMode(ViewerInputMode.ViewOnly); return; }
        BeginInvoke(new Action(delegate {
            if (!IsDisposed && inputMode == ViewerInputMode.Takeover && !IsProcessForeground())
                SetInputMode(ViewerInputMode.ViewOnly);
        }));
    }

    void HideAllOverlays(bool includePopovers)
    {
        pillDock.HideOverlay();
        cornerHud.HideOverlay();
        takeoverBanner.HideOverlay();
        takeoverFrame.HideOverlay();
        darkTip.HideTip();
        if (includePopovers) {
            if (hostPopover.Visible) hostPopover.Hide();
            if (sessionPopover.Visible) sessionPopover.Hide();
        }
    }

    void SyncOverlays()
    {
        if (!IsHandleCreated || !Visible || parkedInTray || WindowState == FormWindowState.Minimized || Left < -10000 || Top < -10000) {
            HideAllOverlays(false);
            return;
        }
        float s = DeviceDpi / 96f;
        if (connected && inputMode == ViewerInputMode.Takeover) {
            takeoverFrame.RoundedCorners = !isFullscreen;
            takeoverFrame.ShowOverlay(Bounds, 255);
            Size bannerSz = takeoverBanner.DesiredSize(s);
            int bx = Left + (Width - bannerSz.Width) / 2;
            int by = Top + (int)Math.Round(10 * s);
            takeoverBanner.ShowOverlay(new Rectangle(bx, by, bannerSz.Width, bannerSz.Height), 245);
        } else {
            takeoverFrame.HideOverlay();
            takeoverBanner.HideOverlay();
        }

        byte alpha = (byte)((hostPopover.Visible || sessionPopover.Visible) ? 255 : hudAlpha);
        if (alpha > 0) {
            Size dockSz = pillDock.MeasureDock(s);
            int dx = Left + (Width - dockSz.Width) / 2;
            int dy = Bottom - dockSz.Height - (int)Math.Round(14 * s);
            pillDock.ShowOverlay(new Rectangle(dx, dy, dockSz.Width, dockSz.Height), alpha);

            Size cornerSz = cornerHud.DesiredSize(s);
            int cx = Right - cornerSz.Width - (int)Math.Round(12 * s);
            int cy = Top + (int)Math.Round(12 * s);
            cornerHud.ShowOverlay(new Rectangle(cx, cy, cornerSz.Width, cornerSz.Height), alpha);
        } else {
            pillDock.HideOverlay();
            cornerHud.HideOverlay();
        }
    }

    public Bitmap CaptureCompositeBitmap(bool showHud, bool showTakeover)
    {
        Application.DoEvents();
        float s = DeviceDpi / 96f;
        var bmp = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppArgb);
        DrawToBitmap(bmp, new Rectangle(Point.Empty, ClientSize));
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (showTakeover) {
                takeoverFrame.RoundedCorners = !isFullscreen;
                takeoverFrame.PaintComposite(g, Point.Empty, ClientSize, s);
                Size bsz = takeoverBanner.DesiredSize(s);
                takeoverBanner.PaintComposite(g, new Point((ClientSize.Width - bsz.Width) / 2, (int)Math.Round(10 * s)), bsz, s);
            }
            if (showHud) {
                Size dsz = pillDock.MeasureDock(s);
                Point dockOrigin = new Point((ClientSize.Width - dsz.Width) / 2, ClientSize.Height - dsz.Height - (int)Math.Round(14 * s));
                pillDock.PaintComposite(g, dockOrigin, dsz, s);
                Size csz = cornerHud.DesiredSize(s);
                cornerHud.PaintComposite(g, new Point(ClientSize.Width - csz.Width - (int)Math.Round(12 * s), (int)Math.Round(12 * s)), csz, s);

                if (hostPopover.Visible) CompositeChildForm(g, hostPopover, dockOrigin.Y - hostPopover.Height - (int)Math.Round(10 * s));
                if (sessionPopover.Visible) CompositeChildForm(g, sessionPopover, dockOrigin.Y - sessionPopover.Height - (int)Math.Round(10 * s));
            }
        }
        return bmp;
    }

    void CompositeChildForm(Graphics g, Form pop, int localTop)
    {
        using (var sub = new Bitmap(pop.Width, pop.Height, PixelFormat.Format32bppArgb)) {
            pop.DrawToBitmap(sub, new Rectangle(Point.Empty, pop.Size));
            int localLeft = Math.Max(8, Math.Min(ClientSize.Width - pop.Width - 8, (ClientSize.Width - pop.Width) / 2));
            int top = Math.Max(8, localTop);
            g.DrawImage(sub, localLeft, top, pop.Width, pop.Height);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11) {
            ToggleFullscreen();
            return true;
        }
        if (inputMode == ViewerInputMode.Takeover && ((keyData & Keys.Control) == Keys.Control) && ((keyData & Keys.Alt) == Keys.Alt)) {
            SetInputMode(ViewerInputMode.ViewOnly);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void OnStageMouseDown(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || isFullscreen || inputMode != ViewerInputMode.ViewOnly) return;
        if (hostPopover.Visible) hostPopover.Hide();
        if (sessionPopover.Visible) sessionPopover.Hide();
        ReleaseCapture();
        SendMessage(Handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
    }

    internal int HitResizeGrip(Point screenPt)
    {
        if (isFullscreen || parkedInTray) return 0;
        Point pt = PointToClient(screenPt);
        int grip = Math.Max(6, (int)Math.Round(8.0 * DeviceDpi / 96.0));
        bool left = pt.X >= 0 && pt.X < grip;
        bool right = pt.X <= ClientSize.Width && pt.X > ClientSize.Width - grip;
        bool top = pt.Y >= 0 && pt.Y < grip;
        bool bottom = pt.Y <= ClientSize.Height && pt.Y > ClientSize.Height - grip;
        if (top && left) return 13;
        if (top && right) return 14;
        if (bottom && left) return 16;
        if (bottom && right) return 17;
        if (left) return 10;
        if (right) return 11;
        if (top) return 12;
        if (bottom) return 15;
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    void ApplyAspectSizing(ref Message m)
    {
        if (isFullscreen || parkedInTray || aspectRatio <= 0.1) return;
        RECT rc = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
        int edge = m.WParam.ToInt32();
        int w = Math.Max(MinimumSize.Width, rc.Right - rc.Left);
        int h = Math.Max(MinimumSize.Height, rc.Bottom - rc.Top);

        bool verticalDriver = (edge == 3 || edge == 6);
        if (verticalDriver) w = (int)Math.Round(h * aspectRatio);
        else h = (int)Math.Round(w / aspectRatio);

        if (w < MinimumSize.Width) { w = MinimumSize.Width; h = (int)Math.Round(w / aspectRatio); }
        if (h < MinimumSize.Height) { h = MinimumSize.Height; w = (int)Math.Round(h * aspectRatio); }

        if (edge == 1 || edge == 4 || edge == 7) rc.Left = rc.Right - w;
        else rc.Right = rc.Left + w;

        if (edge == 3 || edge == 4 || edge == 5) rc.Top = rc.Bottom - h;
        else rc.Bottom = rc.Top + h;

        Marshal.StructureToPtr(rc, m.LParam, false);
        m.Result = new IntPtr(1);
    }

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_APPWINDOW = 0x00040000;
    const uint SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020;
    static readonly IntPtr HWND_BOTTOM = new IntPtr(1), HWND_TOP = IntPtr.Zero;

    static void SetTaskbarTab(IntPtr hwnd, bool visible)
    {
        try {
            Type clsid = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"));
            if (clsid == null) return;
            var list = (ITaskbarList)Activator.CreateInstance(clsid);
            list.HrInit();
            if (visible) list.AddTab(hwnd); else list.DeleteTab(hwnd);
        } catch { }
    }

    // Parks off-screen without WS_MINIMIZE or SW_HIDE (and without toggling Form.ShowInTaskbar, which
    // calls RecreateHandle and destroys AxHost). Keeps the RDP ActiveX hardware framebuffer live so
    // Windows 11 Build 29708 IddCx swapchain watchdogs never trip while games run in the background.
    public void ParkToTray()
    {
        if (parkedInTray) return;
        SetInputMode(ViewerInputMode.ViewOnly);
        HideAllOverlays(true);
        parkedFullscreen = isFullscreen;
        if (isFullscreen) SetFullscreen(false);
        IntPtr hwnd = Handle;
        parkedBounds = Bounds;
        savedExStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt32();
        int toolStyle = (savedExStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(toolStyle));
        SetTaskbarTab(hwnd, false);
        SetWindowPos(hwnd, HWND_BOTTOM, -16000, -16000, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        parkedInTray = true;
    }

    public void RestoreFromTray()
    {
        if (!Visible) Show();
        if (parkedInTray && IsHandleCreated) {
            IntPtr hwnd = Handle;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(savedExStyle));
            SetWindowPos(hwnd, HWND_TOP, parkedBounds.X, parkedBounds.Y, parkedBounds.Width, parkedBounds.Height, SWP_FRAMECHANGED);
            SetTaskbarTab(hwnd, true);
            parkedInTray = false;
            if (parkedFullscreen) SetFullscreen(true);
        } else if (WindowState == FormWindowState.Minimized) {
            WindowState = FormWindowState.Normal;
        }
        PulseHud(1800);
        Activate();
        SyncOverlays();
    }

    protected override void WndProc(ref Message m)
    {
        if (!Preview && m.Msg == 0x0112 && (m.WParam.ToInt64() & 0xFFF0) == 0xF020) {
            Raise(MinimizeRequested);
            return;
        }
        if (m.Msg == 0x0084 && !isFullscreen && !parkedInTray) {
            int lp = m.LParam.ToInt32();
            int hit = HitResizeGrip(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
            if (hit != 0) {
                m.Result = new IntPtr(hit);
                return;
            }
        }
        if (m.Msg == 0x0214) {
            ApplyAspectSizing(ref m);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) {
            hudTimer.Dispose();
            vendors.Dispose();
            darkTip.Dispose();
            takeoverFrame.Dispose();
            takeoverBanner.Dispose();
            pillDock.Dispose();
            cornerHud.Dispose();
            hostPopover.Dispose();
            sessionPopover.Dispose();
        }
        base.Dispose(disposing);
    }
}

static class LauncherPreview
{
    public static LauncherWindow Create(HostState state)
    {
        var form = new LauncherWindow(true);
        form.SetSession("Connected", "Preview of a separate Windows desktop. No real session is connected.", true, true);
        form.SetHost(new HostSnapshot(state,
            state == HostState.Running ? "Sunshine is running in the Annex desktop. Pair your compatible client with this host."
            : state == HostState.Stopped ? "Sunshine is off in the Annex desktop. Start it to make this desktop available to your client."
            : state == HostState.Checking ? "Checking Sunshine in the attached Annex desktop..."
            : "Annex helper unavailable. Run setup and reconnect a newly signed-in Annex desktop.",
            state == HostState.Unavailable || state == HostState.Checking ? 0 : 48989));
        form.ShowGuidance("Preview mode", "Synthetic GUI preview — hover for floating controls, or test Takeover and Host popovers.");
        form.StartHostRequested += delegate { form.SetHost(new HostSnapshot(HostState.Running, "Preview: Sunshine started.", 48989)); };
        form.ConnectRequested += delegate { form.SetNotice("The desktop action is simulated."); };
        form.ReconnectRequested += delegate { form.SetNotice("Reconnect is simulated."); };
        form.SettingsRequested += delegate { form.SetNotice("Settings would open on the validated loopback URL."); };
        form.GuideRequested += delegate { form.SetNotice("Setup is separate and requires administrator rights."); };
        form.MinimizeRequested += delegate { form.WindowState = FormWindowState.Minimized; };
        form.HostSelected += id => {
            if (id == HostSelection.NoneId)
                form.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Status = LauncherPolicy.LocalOnlySnapshot() });
        };
        return form;
    }

    public static int CaptureScreens(string directory, string desktopImage)
    {
        Directory.CreateDirectory(directory);
        Action<LauncherWindow, string, bool, bool> saveLauncher = (window, name, hud, takeover) => {
            using (Bitmap composite = window.CaptureCompositeBitmap(hud, takeover))
                composite.Save(Path.Combine(directory, name), ImageFormat.Png);
        };
        using (var form = Create(HostState.Running)) {
            form.Text = "Annex"; form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
            form.ClientSize = new Size(960, 540);
            form.SetSession("Connected", "The Annex desktop is attached.", true, true);
            form.SetHost(new HostSnapshot(HostState.Running, "Sunshine is running in the Annex desktop.", 48989));
            form.LabelPreview = false; form.SetNotice("Signed in.");
            form.Show();
            if (desktopImage != null && File.Exists(desktopImage)) {
                var desktop = new PictureBox { Image = Image.FromFile(desktopImage), SizeMode = PictureBoxSizeMode.Zoom };
                form.AttachViewer(desktop); form.RevealViewer();
            }
            saveLauncher(form, "launcher-pure.png", false, false);
            saveLauncher(form, "launcher.png", true, false);
            form.SetInputMode(ViewerInputMode.Takeover);
            saveLauncher(form, "takeover.png", true, true);
            form.SetInputMode(ViewerInputMode.ViewOnly);

            foreach (Form owned in form.OwnedForms) {
                if (owned.Controls.Find("PairingSteps", true).Length > 0) {
                    owned.Location = new Point(-20000, -20000);
                    owned.Show();
                    ((Button)owned.Controls.Find("PairingSteps", true)[0]).PerformClick();
                    Application.DoEvents();
                    saveLauncher(form, "pairing.png", true, false);
                    owned.Hide();
                    break;
                }
            }

            form.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Status = LauncherPolicy.LocalOnlySnapshot() });
            saveLauncher(form, "local-only.png", true, false);
            form.Close();
        }
        using (var apps = new ChildAppWindow()) {
            apps.ShowInTaskbar = false; apps.StartPosition = FormStartPosition.Manual; apps.Location = new Point(-20000, -20000);
            apps.ClientSize = new Size(596, 463);
            apps.SetApps(new[] {
                new AgentApp { Id = new string('a', 64), Name = "Chrome", Path = @"C:\Program Files\Google\Chrome\Application\chrome.exe" },
                new AgentApp { Id = new string('b', 64), Name = "Edge", Path = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" },
                new AgentApp { Id = new string('c', 64), Name = "Steam", Path = @"C:\Program Files (x86)\Steam\steam.exe" } }, "");
            apps.Show(); Application.DoEvents();
            using (var full = new Bitmap(apps.Width, apps.Height)) {
                apps.DrawToBitmap(full, new Rectangle(Point.Empty, apps.Size));
                Point origin = apps.PointToScreen(Point.Empty);
                var client = new Rectangle(origin.X - apps.Left, origin.Y - apps.Top, apps.ClientSize.Width, apps.ClientSize.Height);
                using (var crop = full.Clone(client, full.PixelFormat)) crop.Save(Path.Combine(directory, "apps.png"), ImageFormat.Png);
            }
            apps.Close();
        }
        return 0;
    }

    public static int Capture(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (HostState state in new[] { HostState.Stopped, HostState.Running, HostState.Unavailable, HostState.Checking, HostState.Missing })
        using (var form = Create(state)) {
            if (state == HostState.Missing) form.SetDiscovery(new AgentReply { Status = new HostSnapshot(HostState.Missing, "No streaming host detected.", 0) });
            if (state == HostState.Running) form.SetNotice(LauncherPolicy.SettingsFeedback(true));
            form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
            form.Show(); Application.DoEvents();
            using (Bitmap bitmap = form.CaptureCompositeBitmap(true, false))
                bitmap.Save(Path.Combine(directory, state.ToString().ToLowerInvariant() + ".png"), ImageFormat.Png);
            if (state == HostState.Stopped) {
                string selected = new string('a', 64);
                form.SetDiscovery(new AgentReply {
                    SelectionId = selected,
                    Hosts = new[] {
                        new AgentHost { Id = selected, Name = "Apollo", Path = @"C:\Program Files\Apollo\sunshine.exe", Version = "0.4" },
                        new AgentHost { Id = new string('b', 64), Name = "Sunshine", Path = @"E:\Streaming host\Sunshine\sunshine.exe", Version = "2026.914" }
                    },
                    Status = new HostSnapshot(HostState.Stopped, "Apollo is off.", 48989)
                });
                form.ClientSize = new Size(640, 360); Application.DoEvents();
                using (Bitmap bitmap = form.CaptureCompositeBitmap(true, false))
                    bitmap.Save(Path.Combine(directory, "compact.png"), ImageFormat.Png);
            }
            form.Close();
        }
        return 0;
    }
}
