using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

[ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ITaskbarList
{
    void HrInit();
    void AddTab(IntPtr hwnd);
    void DeleteTab(IntPtr hwnd);
    void ActivateTab(IntPtr hwnd);
    void SetActiveAlt(IntPtr hwnd);
}

// Full-bleed 16:9 stage that paints the pre-blurred backdrop + vignette, single-CTA Ready/Setup view,
// animated Auto-Attach spinner, and forwards 8px edge resize hit-tests.
sealed class StagePanel : Panel
{
    readonly LauncherWindow owner;

    public bool IsBooting;
    public bool SetupRequired;
    public float? OverrideScale;
    public string StageTitle = "Annex desktop";
    public string StageSubtitle = "1920 × 1080  ·  Local desktop";
    public string ActionLabel = "";
    public float SpinnerAngle;
    Bitmap backdropBitmap;
    HudDibSurface stageSurface;
    RectangleF actionBounds;
    bool hoverAction, downAction;
    public event EventHandler StageActionClicked;

    public StagePanel(LauncherWindow owner)
    {
        this.owner = owner;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public void LoadBackdrop(string path)
    {
        Bitmap next = null;
        if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
            try {
                byte[] data = File.ReadAllBytes(path);
                using (var ms = new MemoryStream(data))
                using (var decoded = new Bitmap(ms)) {
                    next = new Bitmap(decoded);
                }
            } catch { next = null; }
        }
        Bitmap prev = backdropBitmap;
        backdropBitmap = next;
        if (prev != null) prev.Dispose();
        Invalidate();
    }

    public bool HitsAction(Point clientPt)
    {
        return !string.IsNullOrEmpty(ActionLabel) && !IsBooting && actionBounds.Contains(clientPt);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 0 || Height <= 0) return;
        float s = OverrideScale.HasValue ? OverrideScale.Value : Theme.Scale(owner ?? (Control)this);
        if (stageSurface == null || stageSurface.Width != Width || stageSurface.Height != Height) {
            if (stageSurface != null) stageSurface.Dispose();
            stageSurface = new HudDibSurface(Width, Height);
        }

        var textCalls = new List<HudTextCall>(4);
        using (var g = Graphics.FromImage(stageSurface.Bitmap)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(11, 14, 20));

            if (backdropBitmap != null) {
                // Cover-fit pre-blurred cached desktop image + dark radial vignette for privacy and contrast.
                float scaleX = (float)Width / backdropBitmap.Width;
                float scaleY = (float)Height / backdropBitmap.Height;
                float cover = Math.Max(scaleX, scaleY);
                float dw = backdropBitmap.Width * cover;
                float dh = backdropBitmap.Height * cover;
                var dest = new RectangleF((Width - dw) / 2f, (Height - dh) / 2f, dw, dh);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(backdropBitmap, dest);

                using (var baseTint = new SolidBrush(Color.FromArgb(110, 9, 12, 18)))
                    g.FillRectangle(baseTint, 0, 0, Width, Height);

                float vx = Width * 1.45f, vy = Height * 1.45f;
                var vigRect = new RectangleF((Width - vx) / 2f, (Height - vy) / 2f, vx, vy);
                using (var vp = new GraphicsPath()) {
                    vp.AddEllipse(vigRect);
                    using (var pgb = new PathGradientBrush(vp)) {
                        pgb.CenterColor = Color.FromArgb(24, 11, 14, 20);
                        pgb.SurroundColors = new[] { Color.FromArgb(228, 7, 9, 13) };
                        g.FillRectangle(pgb, 0, 0, Width, Height);
                    }
                }
            } else {
                // First-launch fallback: deep obsidian with subtle radial accent glow.
                float gw = Math.Min(Width * 0.72f, 460f * s), gh = Math.Min(Height * 0.65f, 260f * s);
                var glowRect = new RectangleF((Width - gw) / 2f, (Height - gh) / 2f - 10f * s, gw, gh);
                if (glowRect.Width > 10 && glowRect.Height > 10) {
                    using (var gp = new GraphicsPath()) {
                        gp.AddEllipse(glowRect);
                        using (var pgb = new PathGradientBrush(gp)) {
                            pgb.CenterColor = Color.FromArgb(28, Theme.Accent);
                            pgb.SurroundColors = new[] { Color.FromArgb(0, Theme.Accent) };
                            g.FillPath(pgb, gp);
                        }
                    }
                }
            }

            float lw = Width / s, lh = Height / s;
            float cy = lh / 2f - 10f;
            if (IsBooting) {
                float spinSz = 28f * s;
                var spinRect = new RectangleF((Width - spinSz) / 2f, (cy - 30f) * s, spinSz, spinSz);
                using (var trackPen = new Pen(Color.FromArgb(56, Theme.Accent), 2.5f * s))
                    g.DrawEllipse(trackPen, spinRect);
                using (var arcPen = new Pen(Theme.Accent, 2.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(arcPen, spinRect, SpinnerAngle, 92f);

                float ty = cy - 30f + 28f + 13f;
                textCalls.Add(new HudTextCall {
                    Text = StageTitle, Style = HudFontStyle.Semibold, CssPx = 15f, Color = Theme.Text,
                    LogicalRect = new RectangleF(24f, ty, lw - 48f, 24f),
                    HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Ellipsis = true
                });
                if (!string.IsNullOrEmpty(StageSubtitle)) {
                    textCalls.Add(new HudTextCall {
                        Text = StageSubtitle, Style = HudFontStyle.Mono, CssPx = 12f, Color = Theme.Muted,
                        LogicalRect = new RectangleF(24f, ty + 23f, lw - 48f, 20f),
                        HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Ellipsis = true
                    });
                }
                actionBounds = RectangleF.Empty;
            } else {
                bool hasBtn = !string.IsNullOrEmpty(ActionLabel);
                float tileSz = 44f;
                float blockH = tileSz + 14f + 22f + (string.IsNullOrEmpty(StageSubtitle) ? 0f : 22f) + (hasBtn ? 54f : 0f);
                float y = Math.Max(28f, cy - blockH / 2f);

                // Frosted 44x44 Annex emblem tile matching p3-attach.html
                var tileRectPx = new RectangleF((Width - tileSz * s) / 2f, y * s, tileSz * s, tileSz * s);
                using (var tp = Theme.Rounded(tileRectPx, 12f * s)) {
                    using (var tf = new SolidBrush(Color.FromArgb(182, 22, 26, 36))) g.FillPath(tf, tp);
                    using (var tpen = new Pen(Color.FromArgb(44, 255, 255, 255), Math.Max(1f, s))) g.DrawPath(tpen, tp);
                }
                Rectangle logoBox = Rectangle.Round(RectangleF.Inflate(tileRectPx, -9f * s, -9f * s));
                LogoMark.Draw(g, logoBox);
                y += tileSz + 14f;

                textCalls.Add(new HudTextCall {
                    Text = StageTitle, Style = HudFontStyle.Semibold, CssPx = 16f, Color = Theme.Text,
                    LogicalRect = new RectangleF(32f, y, lw - 64f, 24f),
                    HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Ellipsis = true
                });
                y += 23f;
                if (!string.IsNullOrEmpty(StageSubtitle)) {
                    textCalls.Add(new HudTextCall {
                        Text = StageSubtitle, Style = HudFontStyle.Ui, CssPx = 12.5f, Color = Theme.Muted,
                        LogicalRect = new RectangleF(36f, y, lw - 72f, 22f),
                        HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Ellipsis = true
                    });
                    y += 22f;
                }

                if (hasBtn) {
                    y += 14f;
                    float iconSz = SetupRequired ? 14f : 12f;
                    float textW = HudText.Measure(ActionLabel, HudFontStyle.Semibold, 13f).Width;
                    float bw = Math.Max(148f, 18f + iconSz + 7f + textW + 18f);
                    const float bh = 36f;
                    float bx = (lw - bw) / 2f;
                    actionBounds = new RectangleF(bx * s, y * s, bw * s, bh * s);
                    using (var bpath = Theme.Rounded(actionBounds, (bh * s) / 2f)) {
                        Color bg = downAction ? Color.FromArgb(212, 222, 244) : hoverAction ? HudPalette.PureWhite : HudPalette.OffWhite;
                        using (var fill = new SolidBrush(bg)) g.FillPath(fill, bpath);
                    }
                    float contentW = iconSz + 7f + textW;
                    float startX = bx + (bw - contentW) / 2f;
                    var ibPx = new RectangleF(startX * s, (y + (bh - iconSz) / 2f) * s, iconSz * s, iconSz * s);
                    HudIcons.Draw(g, SetupRequired ? HudGlyph.ShieldCheck : HudGlyph.Play, ibPx, HudPalette.AppBg, s, false);
                    textCalls.Add(new HudTextCall {
                        Text = ActionLabel, Style = HudFontStyle.Semibold, CssPx = 13f, Color = HudPalette.AppBg,
                        LogicalRect = new RectangleF(startX + iconSz + 7f, y, textW + 4f, bh),
                        HAlign = StringAlignment.Near, VAlign = StringAlignment.Center
                    });
                } else {
                    actionBounds = RectangleF.Empty;
                }
            }
        }

        if (textCalls.Count > 0)
            HudText.DrawBatch(stageSurface, textCalls, s, 0f, 0f);

        e.Graphics.DrawImageUnscaled(stageSurface.Bitmap, 0, 0);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) {
            if (backdropBitmap != null) { backdropBitmap.Dispose(); backdropBitmap = null; }
            if (stageSurface != null) { stageSurface.Dispose(); stageSurface = null; }
        }
        base.Dispose(disposing);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool hit = HitsAction(e.Location);
        if (hit != hoverAction) {
            hoverAction = hit;
            Cursor = hit ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverAction || downAction) { hoverAction = downAction = false; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && HitsAction(e.Location)) {
            downAction = true;
            Invalidate();
            return;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (downAction) {
            bool fire = e.Button == MouseButtons.Left && HitsAction(e.Location);
            downAction = false;
            Invalidate();
            if (fire && StageActionClicked != null) StageActionClicked(this, EventArgs.Empty);
            return;
        }
        base.OnMouseUp(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0084 && owner != null && !owner.IsFullscreen && !owner.ParkedInTray) {
            if (owner.HitResizeGrip(HudWin32.PointFromLParam(m.LParam)) != 0) {
                m.Result = new IntPtr(-1);
                return;
            }
        }
        base.WndProc(ref m);
    }
}

sealed class LauncherWindow : Form
{
    sealed class HostEntry
    {
        public string Id;
        public string Label;
        public string ShortName;
    }

    enum DropdownOwner { None, Host, Resolution }

    readonly AnimatedDarkTip darkTip = new AnimatedDarkTip();
    readonly PillDockForm pillDock;
    readonly CornerHudForm cornerHud;
    readonly TakeoverFrameForm takeoverFrame = new TakeoverFrameForm();
    readonly NoticeToastForm noticeToast = new NoticeToastForm();
    readonly FullscreenNotchForm fsNotch;
    readonly AppsPopoverForm appsPopover = new AppsPopoverForm();
    readonly StreamPopoverForm streamPopover;
    readonly MorePopoverForm morePopover = new MorePopoverForm();
    readonly FloatingDropdownForm floatingDropdown = new FloatingDropdownForm();

    // Accessible backing controls preserved for UI automation, screen readers, and LauncherTests
    readonly StatusLabel sessionTitle, hostTitle;
    readonly AnnexButton desktop, reconnect, startHost, stopHost, settings, endSession, copyAddress, copySettings, refreshHosts, browseHost, repairButton, pairingToggle;
    readonly TextBox address, settingsAddress;
    readonly PairingSteps pairingHelp;

    readonly StagePanel workspace;
    readonly Timer hudTimer = new Timer { Interval = 16 };
    readonly List<HostEntry> hostEntries = new List<HostEntry>();

    HostSnapshot host = new HostSnapshot(HostState.Waiting, "Attach the Annex desktop to check its streaming host.", 0);
    ViewerInputMode inputMode = ViewerInputMode.ViewOnly;
    bool connected, connecting, busy, ending, showPairingHelp, setupReady = true, orphanedSession;
    bool hasSelection, localOnlyHost = true, parkedInTray, parkedFullscreen, isFullscreen, pinnedOnTop;
    bool appsPopoverOpen, streamPopoverOpen, morePopoverOpen;
    DropdownOwner dropdownOwner = DropdownOwner.None;
    bool f11Latch, mouseLatch;
    bool stageDragging, stageMoved;
    Point dragCursorOrigin, dragFormOrigin;
    float hudProgress;
    long revealUntilTick, nudgeStartTick, noticeUntilTick;
    double aspectRatio = 16.0 / 9.0;
    int guestWidth = 1280, guestHeight = 720;
    Rectangle parkedBounds, windowedBounds;
    IntPtr savedExStyle;
    string selectedHostId = HostSelection.NoneId;
    string hostName = "host";
    string currentNotice = "";
    string customStageSubtitle = "";
    Control viewer;

    public event EventHandler ConnectRequested, CancelConnectRequested, ReconnectRequested, StartHostRequested, StopHostRequested, SettingsRequested, EndSessionRequested, GuideRequested, MinimizeRequested;
    public event EventHandler RefreshHostsRequested, BrowseHostRequested, OpenAppRequested, QuickAppsRequested;
    public event Action<string> HostSelected, InstallRequested, QuickAppLaunchRequested;
    public event Action<int, int> ResolutionSelected;
    public event Action<bool> InputModeChanged;

    public bool Preview { get; private set; }
    public bool LabelPreview = true;
    public ViewerInputMode InputMode { get { return inputMode; } }
    public bool IsFullscreen { get { return isFullscreen; } }
    public bool PinnedOnTop { get { return pinnedOnTop; } }
    public bool LocalOnlyHost { get { return localOnlyHost; } }
    public bool ParkedInTray { get { return parkedInTray; } }
    public string NoticeText { get { return currentNotice; } }
    internal bool DockShowsPrimary { get { return pillDock.HasVisiblePrimary; } }
    internal bool DockInBootMode { get { return pillDock.InBootMode; } }
    internal bool CornerShowsClose { get { return cornerHud.ShowClose; } }
    internal string FullscreenNotchLabel { get { return fsNotch.CurrentPrimaryLabel; } }
    internal bool FullscreenNotchShowsApp { get { return fsNotch.ShowsAppButton; } }
    internal int QuickAppCount { get { return appsPopover.DisplayedCount; } }

    public LauncherWindow(bool preview)
    {
        Preview = preview;
        localOnlyHost = !preview;
        hasSelection = preview;
        selectedHostId = preview ? "preview-sunshine" : HostSelection.NoneId;
        hostName = preview ? "Sunshine" : "host";

        Text = preview ? "Annex - Preview" : "Annex";
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9.5f);
        ForeColor = Theme.Text;
        BackColor = Color.FromArgb(11, 14, 20);
        FormBorderStyle = FormBorderStyle.None;
        float initScale = Theme.Scale(this);
        MinimumSize = ScaledMinimumSize(initScale);
        ClientSize = ScaledInitialSize(initScale);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        Theme.DarkChrome(this);
        HandleCreated += delegate {
            if (!Theme.HighContrast) {
                HudWin32.SetCornerPreference(Handle, !isFullscreen);
                HudWin32.EnableDwmShadow(Handle);
                UpdateWindowChromeBorder();
            }
        };

        // ---- 16:9 Full-Bleed Desktop Stage ----
        workspace = new StagePanel(this) {
            Name = "DesktopWorkspace",
            AccessibleName = "Annex desktop workspace",
            Dock = DockStyle.Fill,
            BackColor = Theme.HighContrast ? SystemColors.Window : Color.FromArgb(11, 14, 20),
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        workspace.StageActionClicked += delegate {
            if (!setupReady) Raise(GuideRequested);
            else Raise(ConnectRequested);
        };
        workspace.MouseDown += OnStageMouseDown;
        workspace.MouseMove += OnStageMouseMove;
        workspace.MouseUp += OnStageMouseUp;
        Controls.Add(workspace);

        // ---- Off-viewport Accessible Backing Host ----
        var proxyHost = new Panel { Size = new Size(520, 320), Location = new Point(-4000, -4000), TabStop = false };
        Controls.Add(proxyHost);

        pillDock = new PillDockForm(darkTip, proxyHost, OnPrimaryHudClick,
            (s, e) => ToggleAppsPopover(),
            (s, e) => ToggleStreamPopover(),
            (s, e) => ToggleMorePopover(),
            (s, e) => { ClosePopovers(); ToggleFullscreen(); });
        pillDock.CancelClicked += delegate { ClosePopovers(); Raise(CancelConnectRequested); };
        pillDock.SetupClicked += delegate { ClosePopovers(); Raise(GuideRequested); };

        cornerHud = new CornerHudForm(darkTip, proxyHost,
            (s, e) => SetPinnedOnTop(!pinnedOnTop),
            (s, e) => { ClosePopovers(); Raise(MinimizeRequested); },
            (s, e) => { ClosePopovers(); Close(); });

        fsNotch = new FullscreenNotchForm(darkTip);
        fsNotch.ToggleTakeoverRequested += OnPrimaryHudClick;
        fsNotch.OpenAppRequested += delegate { Raise(OpenAppRequested); };
        fsNotch.ExitFullscreenRequested += delegate { SetFullscreen(false); };

        appsPopover.AppLaunched += id => { ClosePopovers(); if (QuickAppLaunchRequested != null) QuickAppLaunchRequested(id); };
        appsPopover.BrowseAllClicked += delegate { ClosePopovers(); Raise(OpenAppRequested); };

        streamPopover = new StreamPopoverForm(darkTip);
        streamPopover.SelectorClicked += delegate { ToggleHostDropdown(); };
        streamPopover.CopyAddressClicked += delegate { CopyClientAddress(); };
        streamPopover.PrimaryActionClicked += delegate { OnHostPrimaryAction(); };
        streamPopover.OpenWebClicked += delegate { Raise(SettingsRequested); };

        morePopover.ResolutionMenuRequested += delegate { ToggleResolutionDropdown(); };
        morePopover.ReconnectClicked += delegate { ClosePopovers(); Raise(ReconnectRequested); };
        morePopover.SetupClicked += delegate { ClosePopovers(); Raise(GuideRequested); };
        morePopover.EndSessionClicked += delegate { ClosePopovers(); Raise(EndSessionRequested); };

        // Backing accessible controls
        sessionTitle = new StatusLabel { Text = "Not connected" };
        hostTitle = new StatusLabel { Text = "Waiting for desktop" };
        desktop = MakeProxy("Start desktop", (s, e) => Raise(ConnectRequested));
        reconnect = MakeProxy("Reconnect", (s, e) => Raise(ReconnectRequested));
        startHost = MakeProxy("Start Sunshine", (s, e) => Raise(StartHostRequested));
        stopHost = MakeProxy("Stop Host", (s, e) => Raise(StopHostRequested));
        settings = MakeProxy("Open Sunshine settings", (s, e) => Raise(SettingsRequested));
        endSession = MakeProxy("End session...", (s, e) => Raise(EndSessionRequested));
        refreshHosts = MakeProxy("Refresh hosts", (s, e) => Raise(RefreshHostsRequested));
        browseHost = MakeProxy("Browse host", (s, e) => Raise(BrowseHostRequested));
        repairButton = MakeProxy("Setup / repair", (s, e) => Raise(GuideRequested));

        address = new TextBox { ReadOnly = true, Text = "Available when host is running", AccessibleName = "Client pairing address" };
        copyAddress = MakeProxy("Copy address", (s, e) => CopyClientAddress());
        settingsAddress = new TextBox { ReadOnly = true, Text = "Available when Sunshine is running", AccessibleName = "Sunshine web UI URL" };
        copySettings = MakeProxy("Copy settings URL", (s, e) => {
            string url = LauncherPolicy.SettingsUrl(host);
            if (!connected || url == null) return;
            try { Clipboard.SetText(url); SetNotice(LauncherPolicy.SettingsFeedback(true)); }
            catch (Exception) { SetNotice("Clipboard is busy. Select and copy the Host web UI URL manually."); }
        });
        pairingHelp = new PairingSteps { Width = 500, Visible = false, Font = new Font("Segoe UI", 8.8f) };
        pairingToggle = MakeProxy("Show pairing steps", null);
        pairingToggle.Name = "PairingSteps";
        pairingToggle.Click += delegate {
            showPairingHelp = !showPairingHelp;
            pairingHelp.Visible = showPairingHelp;
            pairingToggle.Text = pairingToggle.AccessibleName = showPairingHelp ? "Hide pairing steps" : "Show pairing steps";
        };

        proxyHost.Controls.AddRange(new Control[] {
            sessionTitle, hostTitle, desktop, reconnect, startHost, stopHost, settings, endSession,
            refreshHosts, browseHost, repairButton, address, copyAddress, settingsAddress, copySettings,
            pairingToggle, pairingHelp
        });

        AddOwnedForm(takeoverFrame);
        AddOwnedForm(noticeToast);
        AddOwnedForm(pillDock);
        AddOwnedForm(cornerHud);
        AddOwnedForm(fsNotch);
        AddOwnedForm(appsPopover);
        AddOwnedForm(streamPopover);
        AddOwnedForm(morePopover);
        AddOwnedForm(floatingDropdown);

        Shown += delegate {
            PulseHud(2200);
            hudTimer.Start();
            SyncOverlays();
        };
        Move += delegate { SyncOverlays(); };
        Resize += delegate {
            if (viewer != null && workspace != null && viewer.Bounds != workspace.ClientRectangle) {
                viewer.Bounds = workspace.ClientRectangle;
                var box = viewer as RdpBox;
                if (box != null) box.SyncHostBounds(workspace.ClientRectangle);
            }
            SyncOverlays();
        };
        Activated += delegate {
            PulseHud(1200);
            SyncOverlays();
            if (connected && inputMode == ViewerInputMode.Takeover && viewer != null && viewer.Visible
                && !appsPopoverOpen && !streamPopoverOpen && !morePopoverOpen && !floatingDropdown.IsOpen) {
                var rdpBox = viewer as RdpBox;
                if (rdpBox != null) rdpBox.FocusInput();
                else viewer.Focus();
            }
        };
        Deactivate += delegate { OnLauncherDeactivate(); };
        FormClosing += delegate {
            hudTimer.Stop();
            darkTip.HideTip();
            ClosePopovers();
            HideAllOverlays();
        };
        hudTimer.Tick += OnHudTimerTick;

        if (preview) {
            hostEntries.Add(new HostEntry { Id = "preview-sunshine", Label = "Sunshine Portable", ShortName = "Sunshine" });
            hostEntries.Add(new HostEntry { Id = "preview-apollo", Label = @"Apollo (C:\Program Files\Apollo)", ShortName = "Apollo" });
        }
        SetDisplayResolution(1280, 720);
        SetHost(host);
        UpdateActions();
    }

    static Size ScaledMinimumSize(float scale)
    {
        float s = scale > 0.25f ? scale : 1f;
        return new Size(Math.Max(384, (int)Math.Round(384 * s)), Math.Max(216, (int)Math.Round(216 * s)));
    }

    static Size ScaledInitialSize(float scale)
    {
        float s = scale > 0.25f ? scale : 1f;
        int w = (int)Math.Round(832 * s);
        int h = (int)Math.Round(468 * s);
        try {
            Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
            int maxW = (int)(work.Width * 0.85);
            int maxH = (int)(work.Height * 0.85);
            if (w > maxW) { w = maxW; h = (int)Math.Round(w * 9.0 / 16.0); }
            if (h > maxH) { h = maxH; w = (int)Math.Round(h * 16.0 / 9.0); }
        } catch { }
        Size min = ScaledMinimumSize(s);
        return new Size(Math.Max(min.Width, w), Math.Max(min.Height, h));
    }

    static AnnexButton MakeProxy(string name, EventHandler click)
    {
        var b = new AnnexButton { Text = name, AccessibleName = name, Size = new Size(80, 28), Location = new Point(0, 0), TabStop = false };
        if (click != null) b.Click += click;
        return b;
    }

    static string FormatHostEntryLabel(string name, string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return name;
        try {
            string lower = exePath.ToLowerInvariant();
            if (lower.Contains("\\hosts\\") || lower.Contains("portable")) return name + " Portable";
            string dir = Path.GetDirectoryName(exePath);
            string[] skip = { "sunshine", "apollo", "vibepollo", "bin" };
            while (Path.GetDirectoryName(dir) != null && Array.IndexOf(skip, Path.GetFileName(dir).ToLowerInvariant()) >= 0)
                dir = Path.GetDirectoryName(dir);
            return string.IsNullOrEmpty(dir) ? name : (name + " (" + dir + ")");
        } catch (ArgumentException) { return name; }
    }

    void Raise(EventHandler action) { if (action != null) action(this, EventArgs.Empty); }

    void CloseDropdown()
    {
        if (dropdownOwner == DropdownOwner.None && !floatingDropdown.IsOpen) return;
        dropdownOwner = DropdownOwner.None;
        streamPopover.DropdownOpen = false;
        morePopover.ResolutionMenuOpen = false;
        floatingDropdown.CloseDropdown();
    }

    public void ClosePopovers()
    {
        bool changed = appsPopoverOpen || streamPopoverOpen || morePopoverOpen || dropdownOwner != DropdownOwner.None || floatingDropdown.IsOpen;
        appsPopoverOpen = false;
        streamPopoverOpen = false;
        morePopoverOpen = false;
        CloseDropdown();
        if (changed) {
            UpdateActions();
            SyncOverlays();
        }
    }

    void ToggleAppsPopover()
    {
        if (!connected || busy || ending) return;
        appsPopoverOpen = !appsPopoverOpen;
        CloseDropdown();
        if (appsPopoverOpen) {
            streamPopoverOpen = false;
            morePopoverOpen = false;
            Raise(QuickAppsRequested);
        }
        UpdateActions();
        SyncOverlays();
    }

    void ToggleStreamPopover()
    {
        streamPopoverOpen = !streamPopoverOpen;
        CloseDropdown();
        if (streamPopoverOpen) {
            appsPopoverOpen = false;
            morePopoverOpen = false;
        }
        UpdateActions();
        SyncOverlays();
    }

    void ToggleMorePopover()
    {
        morePopoverOpen = !morePopoverOpen;
        CloseDropdown();
        if (morePopoverOpen) {
            appsPopoverOpen = false;
            streamPopoverOpen = false;
        }
        UpdateActions();
        SyncOverlays();
    }

    void ToggleHostDropdown()
    {
        if (dropdownOwner == DropdownOwner.Host && floatingDropdown.IsOpen) {
            CloseDropdown();
            return;
        }
        CloseDropdown();
        var items = new List<DropdownEntry>();
        items.Add(new DropdownEntry {
            Label = "No host (Local desktop only)",
            Checked = localOnlyHost,
            OnClick = delegate { dropdownOwner = DropdownOwner.None; streamPopover.DropdownOpen = false; SelectHostOption(HostSelection.NoneId); }
        });
        foreach (HostEntry entry in hostEntries) {
            HostEntry captured = entry;
            items.Add(new DropdownEntry {
                Label = captured.Label,
                Checked = !localOnlyHost && selectedHostId == captured.Id,
                OnClick = delegate { dropdownOwner = DropdownOwner.None; streamPopover.DropdownOpen = false; SelectHostOption(captured.Id); }
            });
        }
        items.Add(new DropdownEntry {
            Label = "Refresh hosts",
            SeparatorBefore = true,
            Enabled = connected && !busy && !ending,
            OnClick = delegate { dropdownOwner = DropdownOwner.None; streamPopover.DropdownOpen = false; Raise(RefreshHostsRequested); }
        });
        items.Add(new DropdownEntry {
            Label = "Browse host executable...",
            Enabled = connected && !busy && !ending,
            OnClick = delegate { ClosePopovers(); Raise(BrowseHostRequested); }
        });
        items.Add(new DropdownEntry {
            Label = "Install Sunshine...",
            OnClick = delegate { ClosePopovers(); if (InstallRequested != null) InstallRequested("Sunshine"); }
        });
        items.Add(new DropdownEntry {
            Label = "Get Apollo...",
            OnClick = delegate { ClosePopovers(); if (InstallRequested != null) InstallRequested("Apollo"); }
        });
        if (!localOnlyHost) {
            items.Add(new DropdownEntry {
                Label = "Pairing instructions...",
                SeparatorBefore = true,
                OnClick = delegate { ClosePopovers(); AnnexDialog.Tell(this, "Moonlight Pairing Steps", pairingHelp.Text, false); }
            });
        }
        dropdownOwner = DropdownOwner.Host;
        streamPopover.DropdownOpen = true;
        floatingDropdown.Open(items, streamPopover.SelectorBoundsScreen(), false, 258f, Theme.Scale(this));
    }

    void ToggleResolutionDropdown()
    {
        if (dropdownOwner == DropdownOwner.Resolution && floatingDropdown.IsOpen) {
            CloseDropdown();
            return;
        }
        CloseDropdown();
        int[,] presets = { { 1280, 720 }, { 1920, 1080 }, { 2560, 1440 } };
        string[] labels = { "1280 × 720", "1920 × 1080", "2560 × 1440" };
        string[] tags = { "720p", "1080p", "1440p" };
        var items = new List<DropdownEntry>();
        for (int i = 0; i < 3; i++) {
            int pw = presets[i, 0], ph = presets[i, 1];
            items.Add(new DropdownEntry {
                Label = labels[i],
                Meta = tags[i],
                Checked = guestWidth == pw && guestHeight == ph,
                OnClick = delegate { ChooseResolution(pw, ph); }
            });
        }
        dropdownOwner = DropdownOwner.Resolution;
        morePopover.ResolutionMenuOpen = true;
        floatingDropdown.Open(items, morePopover.ResolutionRowBoundsScreen(), true, 192f, Theme.Scale(this));
    }

    void SelectHostOption(string id)
    {
        if (id == HostSelection.NoneId) {
            localOnlyHost = true;
            hasSelection = false;
            selectedHostId = HostSelection.NoneId;
        } else {
            localOnlyHost = false;
            hasSelection = true;
            selectedHostId = id;
            foreach (HostEntry entry in hostEntries)
                if (entry.Id == id) hostName = entry.ShortName;
        }
        UpdateActions();
        SyncOverlays();
        if (HostSelected != null) HostSelected(id);
    }

    void CopyClientAddress()
    {
        if (!HostConfiguration.IsValidPort(host.BasePort)) return;
        try {
            Clipboard.SetText(address.Text);
            streamPopover.FlashCopied();
            SetNotice("Pairing address copied.");
        } catch (Exception) {
            SetNotice("Clipboard is busy. Select and copy the address manually.");
        }
    }

    void OnHostPrimaryAction()
    {
        if (localOnlyHost || busy || ending) return;
        if (host.State == HostState.Missing) {
            ClosePopovers();
            if (InstallRequested != null) InstallRequested("Sunshine");
            return;
        }
        if (host.State == HostState.Running) {
            Raise(StopHostRequested);
            return;
        }
        if (LauncherPolicy.CanStartHost(host, connected)) {
            Raise(StartHostRequested);
        }
    }

    void OnPrimaryHudClick(object sender, EventArgs e)
    {
        ClosePopovers();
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
            ClosePopovers();
            ClearTakeoverNudge();
            Activate();
            if (viewer != null && viewer.Visible) {
                var rdpBox = viewer as RdpBox;
                if (rdpBox != null) rdpBox.FocusInput();
                else viewer.Focus();
            }
        } else {
            ActiveControl = null;
            if (workspace != null && workspace.IsHandleCreated) workspace.Focus();
            PulseHud(1500);
        }
        UpdateActions();
        UpdateWindowChromeBorder();
        SyncOverlays();
    }

    void UpdateWindowChromeBorder()
    {
        if (!IsHandleCreated || Theme.HighContrast) return;
        if (isFullscreen) {
            HudWin32.HideBorderColor(Handle);
        } else if (connected && inputMode == ViewerInputMode.Takeover) {
            HudWin32.SetBorderColor(Handle, Theme.Accent);
        } else {
            HudWin32.ResetBorderColor(Handle);
        }
    }

    void ApplyViewerInputState()
    {
        bool allowInput = connected && inputMode == ViewerInputMode.Takeover && !parkedInTray;
        if (viewer != null) {
            var rdpBox = viewer as RdpBox;
            if (rdpBox != null) rdpBox.SetInputEnabled(allowInput);
            else if (viewer.Enabled != allowInput) viewer.Enabled = allowInput;
        }
        if (InputModeChanged != null) InputModeChanged(allowInput);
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
        ClosePopovers();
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
        UpdateWindowChromeBorder();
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
        if (workspace.IsBooting) {
            workspace.StageSubtitle = guestWidth + " × " + guestHeight;
            workspace.Invalidate();
        }
        UpdateActions();
    }

    void ChooseResolution(int width, int height)
    {
        ClosePopovers();
        SetDisplayResolution(width, height);
        if (ResolutionSelected != null) ResolutionSelected(width, height);
    }

    string DefaultStageMetadata()
    {
        string res = guestWidth + " × " + guestHeight;
        if (localOnlyHost) return res + "  ·  Local desktop";
        string label = (!string.IsNullOrEmpty(hostName) && hostName != "host" && hostName != "No host") ? hostName : "Streaming";
        return res + "  ·  " + label + " ready";
    }

    string SelectedProfileLabel()
    {
        if (localOnlyHost) return "No host (Local desktop only)";
        foreach (HostEntry entry in hostEntries)
            if (entry.Id == selectedHostId) return entry.Label;
        if (!string.IsNullOrEmpty(hostName) && hostName != "host") return hostName + " Portable";
        if (hostEntries.Count > 0) return hostEntries[0].Label;
        return "No host (Local desktop only)";
    }

    void SyncStreamPopoverState()
    {
        string statusWord;
        Color statusColor;
        if (localOnlyHost) {
            statusWord = "Disabled";
            statusColor = Theme.Faint;
        } else if (host.State == HostState.Running) {
            statusWord = "Running";
            statusColor = Theme.Good;
        } else if (host.State == HostState.Starting) {
            statusWord = "Starting";
            statusColor = Theme.Warn;
        } else if (host.State == HostState.Checking) {
            statusWord = "Checking";
            statusColor = Theme.Warn;
        } else if (host.State == HostState.Stopped) {
            statusWord = "Stopped";
            statusColor = Theme.Muted;
        } else if (host.State == HostState.Missing) {
            statusWord = "Not installed";
            statusColor = Theme.Muted;
        } else if (host.State == HostState.Unavailable || host.State == HostState.Error) {
            statusWord = host.State == HostState.Unavailable ? "Unavailable" : "Error";
            statusColor = Theme.Bad;
        } else {
            statusWord = connected ? "Ready" : "Offline";
            statusColor = Theme.Faint;
        }

        bool validPort = HostConfiguration.IsValidPort(host.BasePort);
        string machine = (Preview ? "gaming-pc" : Environment.MachineName.ToLowerInvariant());
        string addrDisplay = validPort ? (machine + ":" + host.BasePort) : "Port assigned on start";
        bool copyOk = connected && !ending && host.State == HostState.Running && validPort;
        bool webOk = connected && !busy && !ending && LauncherPolicy.SettingsUrl(host) != null;

        string primaryLabel;
        bool primaryOk;
        if (host.State == HostState.Running) {
            primaryLabel = "Stop Host";
            primaryOk = connected && !busy && !ending;
        } else if (host.State == HostState.Starting) {
            primaryLabel = "Starting...";
            primaryOk = false;
        } else if (host.State == HostState.Checking) {
            primaryLabel = "Checking...";
            primaryOk = false;
        } else if (host.State == HostState.Missing) {
            primaryLabel = "Install Sunshine";
            primaryOk = !busy && !ending;
        } else if (!connected) {
            primaryLabel = "Attach desktop first";
            primaryOk = false;
        } else {
            primaryLabel = "Start Host";
            primaryOk = hasSelection && !busy && !ending && LauncherPolicy.CanStartHost(host, connected);
        }

        int webPort = validPort && host.BasePort < 65535 ? host.BasePort + 1 : 0;
        streamPopover.Configure(statusWord, statusColor, SelectedProfileLabel(), localOnlyHost,
            addrDisplay, copyOk, primaryLabel, primaryOk, host.State == HostState.Running, webOk, webPort);
    }

    void UpdateActions()
    {
        if (!connected && inputMode == ViewerInputMode.Takeover) {
            inputMode = ViewerInputMode.ViewOnly;
            ApplyViewerInputState();
        }
        desktop.Enabled = setupReady && !ending;
        desktop.Text = desktop.AccessibleName = connected ? "Show desktop" : "Start desktop";
        reconnect.Enabled = connected && !ending;
        endSession.Enabled = (connected || orphanedSession) && !ending && !Preview;

        bool showHost = !localOnlyHost;
        startHost.Visible = showHost && hasSelection && host.State != HostState.Running && host.State != HostState.Waiting && host.State != HostState.Checking;
        startHost.Enabled = showHost && hasSelection && !busy && !ending && LauncherPolicy.CanStartHost(host, connected);
        stopHost.Enabled = showHost && connected && !busy && !ending && host.State == HostState.Running;
        settings.Visible = showHost && host.State == HostState.Running;
        settings.Enabled = showHost && connected && !busy && !ending && LauncherPolicy.SettingsUrl(host) != null;
        copyAddress.Enabled = showHost && connected && !ending && host.State == HostState.Running && HostConfiguration.IsValidPort(host.BasePort);
        copySettings.Enabled = showHost && connected && !ending && LauncherPolicy.SettingsUrl(host) != null;
        refreshHosts.Enabled = browseHost.Enabled = connected && !busy && !ending;

        bool hostRunning = !localOnlyHost && host.State == HostState.Running;
        bool isBooting = !connected && connecting;
        if (!connected && appsPopoverOpen) appsPopoverOpen = false;
        cornerHud.ShowClose = !connected && !isBooting;
        pillDock.ConfigureState(connected, setupReady, isBooting, busy, ending, inputMode,
            hostRunning, appsPopoverOpen, streamPopoverOpen, morePopoverOpen, isFullscreen);
        fsNotch.Configure(connected, setupReady, inputMode == ViewerInputMode.Takeover, connected && !busy && !ending);
        morePopover.Configure(guestWidth, guestHeight, connected && !ending, (connected || orphanedSession) && !ending && !Preview);
        SyncStreamPopoverState();

        workspace.IsBooting = isBooting;
        workspace.SetupRequired = !setupReady;
        if (workspace.IsBooting) {
            workspace.StageTitle = "Attaching Annex desktop";
            workspace.StageSubtitle = guestWidth + " × " + guestHeight;
            workspace.ActionLabel = "";
        } else if (!connected) {
            if (!setupReady) {
                workspace.StageTitle = "One-time desktop setup";
                workspace.StageSubtitle = string.IsNullOrEmpty(customStageSubtitle) ? "Enable Windows child sessions once to attach" : customStageSubtitle;
                workspace.ActionLabel = ending ? "" : "Run setup & repair";
            } else {
                if (string.IsNullOrEmpty(workspace.StageTitle) || workspace.StageTitle == "Attaching Annex desktop" || workspace.StageTitle == "One-time desktop setup")
                    workspace.StageTitle = "Annex desktop";
                workspace.StageSubtitle = string.IsNullOrEmpty(customStageSubtitle) ? DefaultStageMetadata() : customStageSubtitle;
                workspace.ActionLabel = ending ? "" : "Attach desktop";
            }
        }
        workspace.Invalidate();

        if (IsHandleCreated && Visible) SyncOverlays();
    }

    public void SetBusy(bool value) { busy = value; UpdateActions(); }
    public void SetEnding(bool value) { ending = value; if (value) SetInputMode(ViewerInputMode.ViewOnly); UpdateActions(); }
    public void SetOrphanedSession(bool value) { if (orphanedSession == value) return; orphanedSession = value; UpdateActions(); }
    public void SetBackdropPath(string path) { workspace.LoadBackdrop(path); }
    public void SetQuickApps(AgentApp[] apps, string statusMessage)
    {
        appsPopover.Configure(apps, statusMessage);
        if (appsPopoverOpen && IsHandleCreated && Visible) SyncOverlays();
    }

    static bool ShouldToastNotice(string message, out bool isError)
    {
        isError = false;
        if (string.IsNullOrWhiteSpace(message)) return false;
        string trimmed = message.Trim();
        if (trimmed == "Signed in." || trimmed == "Preview mode - Signed in." || trimmed == "Checking the host...")
            return false;
        string lower = trimmed.ToLowerInvariant();
        isError = lower.Contains("failed") || lower.Contains("could not") || lower.Contains("busy")
            || lower.Contains("unavailable") || lower.Contains("did not") || lower.Contains("locked")
            || lower.Contains("error") || lower.Contains("refused") || lower.Contains("wedged");
        return true;
    }

    public void SetNotice(string message)
    {
        currentNotice = Preview && LabelPreview && !string.IsNullOrEmpty(message) ? "Preview mode - " + message : (message ?? "");
        bool err;
        if (ShouldToastNotice(currentNotice, out err)) {
            noticeToast.Configure(currentNotice, err);
            noticeUntilTick = unchecked((uint)Environment.TickCount) + (err ? 3800 : 2600);
            if (IsHandleCreated && Visible) SyncOverlays();
        } else if (noticeUntilTick != 0) {
            noticeUntilTick = 0;
            if (IsHandleCreated && Visible) SyncOverlays();
        }
    }

    public void SetSession(string title, string detail, bool attached, bool ready)
    {
        connected = attached;
        setupReady = ready;
        connecting = !attached && (title.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Reconnecting", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Signing out", StringComparison.OrdinalIgnoreCase));
        sessionTitle.Text = title;
        if (!attached && !connecting) {
            workspace.StageTitle = ready ? "Annex desktop" : "One-time desktop setup";
            customStageSubtitle = "";
        }
        ApplyViewerInputState();
        UpdateActions();
    }

    public void SetHost(HostSnapshot value)
    {
        host = value;
        if (localOnlyHost) {
            hostTitle.Text = "Local desktop only";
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
        }
        address.Text = value.State == HostState.Running && HostConfiguration.IsValidPort(value.BasePort)
            ? (Preview ? "gaming-pc" : Environment.MachineName) + ":" + value.BasePort
            : "Available when host is running";
        settingsAddress.Text = LauncherPolicy.SettingsUrl(value) ?? "Available when host is running";
        pairingHelp.Text = LauncherPolicy.PairingInstructions(Preview ? "gaming-pc" : Environment.MachineName, value, hostName == "No host" ? "Sunshine" : hostName);
        UpdateActions();
    }

    public void SetDiscovery(AgentReply reply)
    {
        hostEntries.Clear();
        foreach (AgentHost item in reply.Hosts ?? new AgentHost[0]) {
            if (item.Name == "VibePollo" && item.Id != reply.SelectionId) continue;
            hostEntries.Add(new HostEntry {
                Id = item.Id,
                Label = FormatHostEntryLabel(item.Name, item.Path),
                ShortName = item.Name
            });
        }

        if (reply.SelectionId == HostSelection.NoneId) {
            localOnlyHost = true;
            hasSelection = false;
            selectedHostId = HostSelection.NoneId;
            hostName = "No host";
        } else if (!string.IsNullOrEmpty(reply.SelectionId)) {
            localOnlyHost = false;
            hasSelection = true;
            selectedHostId = reply.SelectionId;
            hostName = "host";
            foreach (HostEntry entry in hostEntries)
                if (entry.Id == reply.SelectionId) hostName = entry.ShortName;
        } else {
            // Unselected state (e.g. Missing /Unavailable / pre-connect): keep backing host state accurate while never showing a blank selector
            localOnlyHost = false;
            hasSelection = false;
            selectedHostId = "";
            hostName = hostEntries.Count == 1 ? hostEntries[0].ShortName : "host";
        }

        string targetName = localOnlyHost || hostName == "No host" ? "host" : hostName;
        startHost.Text = startHost.AccessibleName = "Start " + targetName;
        settings.Text = settings.AccessibleName = "Open " + targetName + " settings";
        settingsAddress.AccessibleName = targetName == "host" ? "Host web UI URL" : targetName + " web UI URL";
        SetHost(reply.Status);
        if (!string.IsNullOrEmpty(reply.Diagnostic)) SetNotice(reply.Diagnostic);
    }

    public void ShowGuidance(string title, string body)
    {
        bool isBusyTitle = title.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Reconnecting", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("One moment", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Signing out", StringComparison.OrdinalIgnoreCase);
        workspace.IsBooting = isBusyTitle;
        workspace.StageTitle = isBusyTitle ? (title.StartsWith("Signing", StringComparison.OrdinalIgnoreCase) ? "Signing out Annex desktop" : "Attaching Annex desktop") : title;
        customStageSubtitle = isBusyTitle || string.IsNullOrEmpty(body) ? "" : (body.Length > 76 ? body.Substring(0, 73) + "..." : body);
        workspace.StageSubtitle = isBusyTitle ? (guestWidth + " × " + guestHeight) : (string.IsNullOrEmpty(customStageSubtitle) ? DefaultStageMetadata() : customStageSubtitle);
        if (viewer != null) viewer.Visible = false;
        workspace.Invalidate();
        UpdateActions();
    }

    public void AttachViewer(Control control)
    {
        viewer = control;
        viewer.Dock = DockStyle.Fill;
        viewer.BackColor = Color.Black;
        viewer.Visible = false;
        ApplyViewerInputState();
        workspace.Controls.Add(viewer);
        // DockStyle.Fill skips invisible controls during initial layout, leaving AxHost at its
        // 5080x5080 HIMETRIC default (~288x288 at 150% DPI) when EnsureOcx creates the handle.
        if (workspace.ClientRectangle.Width > 0 && workspace.ClientRectangle.Height > 0)
            viewer.Bounds = workspace.ClientRectangle;
    }

    public void DetachViewer(Control control)
    {
        if (control == null) return;
        workspace.Controls.Remove(control);
        if (Object.ReferenceEquals(viewer, control)) viewer = null;
        SetInputMode(ViewerInputMode.ViewOnly);
        workspace.Invalidate();
    }

    public void RevealViewer()
    {
        if (viewer != null) {
            workspace.IsBooting = false;
            workspace.StageTitle = "";
            workspace.StageSubtitle = "";
            workspace.ActionLabel = "";
            Rectangle target = workspace.ClientRectangle;
            viewer.Visible = true;
            if (target.Width > 0 && target.Height > 0) viewer.Bounds = target;
            workspace.PerformLayout();
            var box = viewer as RdpBox;
            if (box != null) box.SyncHostBounds(workspace.ClientRectangle);
            ApplyViewerInputState();
            viewer.BringToFront();
            workspace.Invalidate();
        }
    }

    public void HideOverlaysForExit()
    {
        hudTimer.Stop();
        ClosePopovers();
        HideAllOverlays();
    }

    void PulseHud(int durationMs)
    {
        long target = unchecked((uint)Environment.TickCount) + durationMs;
        if (target > revealUntilTick) revealUntilTick = target;
    }

    void TriggerTakeoverNudge()
    {
        nudgeStartTick = unchecked((uint)Environment.TickCount);
        if (nudgeStartTick == 0) nudgeStartTick = 1;
        PulseHud(1800);
        SyncOverlays();
    }

    void ClearTakeoverNudge()
    {
        if (nudgeStartTick == 0) return;
        nudgeStartTick = 0;
        pillDock.SetTakeoverNudge(0f, 0f);
        fsNotch.SetTakeoverNudge(0f, 0f);
    }

    bool ShouldDisplayChrome()
    {
        if (!IsHandleCreated || !Visible || parkedInTray || WindowState == FormWindowState.Minimized) return false;
        if (Left < -10000 || Top < -10000) return false;
        if (workspace.IsBooting) return true; // keep corner close/tray and Cancel dock accessible while attaching
        if (appsPopoverOpen || streamPopoverOpen || morePopoverOpen || floatingDropdown.IsOpen) return true;

        Point cursor = Cursor.Position;
        float s = Theme.Scale(this);
        if (isFullscreen) {
            return cursor.Y <= Top + (int)(72 * s) || unchecked((uint)Environment.TickCount) < revealUntilTick;
        }
        Rectangle outer = Rectangle.Inflate(Bounds, 6, 6);
        if (!outer.Contains(cursor)) {
            return unchecked((uint)Environment.TickCount) < revealUntilTick && IsProcessForeground();
        }
        if (inputMode != ViewerInputMode.Takeover) return true;
        if (cursor.Y <= Top + (int)(56 * s) || cursor.Y >= Bottom - (int)(78 * s)) return true;
        return unchecked((uint)Environment.TickCount) < revealUntilTick;
    }

    void OnHudTimerTick(object sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (workspace.IsBooting) {
            workspace.SpinnerAngle = (workspace.SpinnerAngle + 7f) % 360f;
            workspace.Invalidate();
        }
        PollGlobalInput();
        float target = ShouldDisplayChrome() ? 1f : 0f;
        if (nudgeStartTick != 0) {
            long elapsed = unchecked((uint)Environment.TickCount) - nudgeStartTick;
            if (elapsed < 0 || elapsed >= 360 || !connected || inputMode != ViewerInputMode.ViewOnly) {
                ClearTakeoverNudge();
            } else {
                float t = elapsed / 360f;
                float decay = (1f - t) * (1f - t);
                float angle = (float)Math.Sin(t * Math.PI * 5.0) * 6.0f * decay;
                if (isFullscreen) fsNotch.SetTakeoverNudge(angle, decay);
                else pillDock.SetTakeoverNudge(angle, decay);
            }
        }
        bool noticeActive = noticeUntilTick != 0 && unchecked((uint)Environment.TickCount) < noticeUntilTick;
        if (!noticeActive && noticeUntilTick != 0) {
            noticeUntilTick = 0;
            SyncOverlays();
        }
        if (Math.Abs(hudProgress - target) > 0.001f) {
            hudProgress = target > hudProgress
                ? Math.Min(1f, hudProgress + 0.13f)
                : Math.Max(0f, hudProgress - 0.10f);
            SyncOverlays();
        } else if (inputMode == ViewerInputMode.Takeover && (!takeoverFrame.Visible || takeoverFrame.ContentBounds != Bounds)) {
            SyncOverlays();
        }
    }

    void PollGlobalInput()
    {
        // Close popovers / dropdown cleanly if the user clicked outside them and outside the dock
        if (appsPopoverOpen || streamPopoverOpen || morePopoverOpen || floatingDropdown.IsOpen) {
            bool lmb = (GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (lmb && !mouseLatch) {
                Point pt = Cursor.Position;
                bool insideDropdown = floatingDropdown.IsOpen && floatingDropdown.ContentBounds.Contains(pt);
                bool insidePop = insideDropdown
                    || (appsPopoverOpen && appsPopover.ContentBounds.Contains(pt))
                    || (streamPopoverOpen && streamPopover.ContentBounds.Contains(pt))
                    || (morePopoverOpen && morePopover.ContentBounds.Contains(pt))
                    || (pillDock.Visible && pillDock.ContentBounds.Contains(pt));
                if (!insidePop) ClosePopovers();
                else if (floatingDropdown.IsOpen && !insideDropdown) {
                    bool onTrigger = (dropdownOwner == DropdownOwner.Host && streamPopover.SelectorBoundsScreen().Contains(pt))
                        || (dropdownOwner == DropdownOwner.Resolution && morePopover.ResolutionRowBoundsScreen().Contains(pt));
                    if (!onTrigger) CloseDropdown();
                }
            }
            mouseLatch = lmb;
        } else {
            mouseLatch = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        }

        if (!Visible || parkedInTray || !IsProcessForeground()) {
            f11Latch = false;
            return;
        }
        bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
        bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
        bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;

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
        if (!IsHandleCreated) {
            ClosePopovers();
            return;
        }
        BeginInvoke(new Action(delegate {
            if (!IsDisposed && !IsProcessForeground()) {
                ClosePopovers();
            }
        }));
    }

    void HideAllOverlays()
    {
        pillDock.HideOverlay();
        cornerHud.HideOverlay();
        fsNotch.HideOverlay();
        takeoverFrame.HideOverlay();
        noticeToast.HideOverlay();
        appsPopover.HideOverlay();
        streamPopover.HideOverlay();
        morePopover.HideOverlay();
        floatingDropdown.CloseDropdown();
        darkTip.HideTip();
    }

    void SyncOverlays()
    {
        if (!IsHandleCreated || !Visible || parkedInTray || WindowState == FormWindowState.Minimized || Left < -10000 || Top < -10000) {
            HideAllOverlays();
            return;
        }
        float s = Theme.Scale(this);

        // 1. Armed 2px live accent ring (windowed Takeover only)
        if (connected && inputMode == ViewerInputMode.Takeover && !isFullscreen) {
            takeoverFrame.RoundedCorners = true;
            takeoverFrame.ShowOverlay(Bounds, 255, s);
        } else {
            takeoverFrame.HideOverlay();
        }

        // 2. Selective action/error notice toast (top-center, below fullscreen notch if present)
        if (noticeUntilTick != 0 && unchecked((uint)Environment.TickCount) < noticeUntilTick) {
            Size nsz = noticeToast.DesiredSize(s);
            int ny = Top + (int)Math.Round((isFullscreen ? 58 : 12) * s);
            noticeToast.ShowOverlay(new Rectangle(Left + (Width - nsz.Width) / 2, ny, nsz.Width, nsz.Height), 245, s);
        } else {
            noticeToast.HideOverlay();
        }

        float eased = (appsPopoverOpen || streamPopoverOpen || morePopoverOpen || floatingDropdown.IsOpen) ? 1f : (1f - (1f - hudProgress) * (1f - hudProgress) * (1f - hudProgress));
        byte alpha = (byte)Math.Round(eased * 255f);
        if (isFullscreen) {
            pillDock.HideOverlay();
            cornerHud.HideOverlay();
            appsPopover.HideOverlay();
            streamPopover.HideOverlay();
            morePopover.HideOverlay();
            floatingDropdown.CloseDropdown();
            if (alpha > 0) {
                Size nsz = fsNotch.MeasureNotch(s);
                fsNotch.ShowOverlay(new Rectangle(Left + (Width - nsz.Width) / 2, Top + (int)Math.Round(12 * s), nsz.Width, nsz.Height), alpha, s);
            } else {
                fsNotch.HideOverlay();
            }
            return;
        }

        fsNotch.HideOverlay();

        // 3. Corner Controls (pure opacity fade, fixed screen position)
        if (alpha > 0) {
            Size csz = cornerHud.DesiredSize(s);
            cornerHud.ShowOverlay(new Rectangle(Right - csz.Width - (int)Math.Round(10 * s), Top + (int)Math.Round(10 * s), csz.Width, csz.Height), alpha, s);
        } else {
            cornerHud.HideOverlay();
        }

        // 4. Bottom Pill Dock (pure opacity fade, fixed screen position)
        if (alpha > 0) {
            Size dsz = pillDock.MeasureDock(s);
            int dockLeft = Left + (Width - dsz.Width) / 2;
            int dockTop = Bottom - dsz.Height - (int)Math.Round(16 * s);
            pillDock.ShowOverlay(new Rectangle(dockLeft, dockTop, dsz.Width, dsz.Height), alpha, s);

            // 5. Centered Popovers above Pill Dock (clamped to monitor WorkingArea)
            int popBottom = dockTop - (int)Math.Round(8 * s);
            Rectangle work = Screen.FromHandle(Handle).WorkingArea;
            if (appsPopoverOpen && !workspace.IsBooting) {
                Size asz = appsPopover.DesiredSize(s);
                int ax = Math.Max(work.Left + 6, Math.Min(work.Right - asz.Width - 6, Left + (Width - asz.Width) / 2));
                int ay = Math.Max(work.Top + 6, popBottom - asz.Height);
                appsPopover.ShowOverlay(new Rectangle(ax, ay, asz.Width, asz.Height), 255, s);
            } else {
                appsPopover.HideOverlay();
            }

            if (streamPopoverOpen && !workspace.IsBooting) {
                Size psz = streamPopover.DesiredSize(s);
                int px = Math.Max(work.Left + 6, Math.Min(work.Right - psz.Width - 6, Left + (Width - psz.Width) / 2));
                int py = Math.Max(work.Top + 6, popBottom - psz.Height);
                streamPopover.ShowOverlay(new Rectangle(px, py, psz.Width, psz.Height), 255, s);
            } else {
                streamPopover.HideOverlay();
            }

            if (morePopoverOpen && !workspace.IsBooting) {
                Size msz = morePopover.DesiredSize(s);
                int mx = Math.Max(work.Left + 6, Math.Min(work.Right - msz.Width - 6, Left + (Width - msz.Width) / 2));
                int my = Math.Max(work.Top + 6, popBottom - msz.Height);
                morePopover.ShowOverlay(new Rectangle(mx, my, msz.Width, msz.Height), 255, s);
            } else {
                morePopover.HideOverlay();
            }

            if (floatingDropdown.IsOpen) {
                HudWin32.BringToFrontNoActivate(floatingDropdown.Handle);
            }
        } else {
            pillDock.HideOverlay();
            appsPopover.HideOverlay();
            streamPopover.HideOverlay();
            morePopover.HideOverlay();
            floatingDropdown.CloseDropdown();
        }
    }

    public Bitmap CaptureCompositeBitmap(bool showHud, bool showTakeover, float? overrideScale = null)
    {
        Application.DoEvents();
        float s = overrideScale.HasValue ? overrideScale.Value : Theme.Scale(this);
        var bmp = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppArgb);
        float? prevStageScale = workspace.OverrideScale;
        workspace.OverrideScale = overrideScale;
        try {
            DrawToBitmap(bmp, new Rectangle(Point.Empty, ClientSize));
        } finally {
            workspace.OverrideScale = prevStageScale;
        }
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (showTakeover) {
                using (var pen = new Pen(Theme.Accent, Math.Max(1f, s)))
                    g.DrawRectangle(pen, 0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f);
            }
            if (showHud) {
                Size csz = cornerHud.DesiredSize(s);
                cornerHud.PaintComposite(g, new Point(ClientSize.Width - csz.Width - (int)Math.Round(10 * s), (int)Math.Round(10 * s)), csz, s);
                Size dsz = pillDock.MeasureDock(s);
                Point dockOrigin = new Point((ClientSize.Width - dsz.Width) / 2, ClientSize.Height - dsz.Height - (int)Math.Round(16 * s));
                pillDock.PaintComposite(g, dockOrigin, dsz, s);
                int popBottom = dockOrigin.Y - (int)Math.Round(8 * s);
                if (!workspace.IsBooting) {
                    if (appsPopoverOpen) {
                        Size asz = appsPopover.DesiredSize(s);
                        appsPopover.PaintComposite(g, new Point((ClientSize.Width - asz.Width) / 2, popBottom - asz.Height), asz, s);
                    }
                    if (streamPopoverOpen) {
                        Size psz = streamPopover.DesiredSize(s);
                        streamPopover.PaintComposite(g, new Point((ClientSize.Width - psz.Width) / 2, popBottom - psz.Height), psz, s);
                    }
                    if (morePopoverOpen) {
                        Size msz = morePopover.DesiredSize(s);
                        morePopover.PaintComposite(g, new Point((ClientSize.Width - msz.Width) / 2, popBottom - msz.Height), msz, s);
                    }
                }
            }
        }
        return bmp;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) {
            if (floatingDropdown.IsOpen) { CloseDropdown(); return true; }
            if (appsPopoverOpen || streamPopoverOpen || morePopoverOpen) { ClosePopovers(); return true; }
            if (workspace.IsBooting) { Raise(CancelConnectRequested); return true; }
        }
        if (keyData == Keys.F11) {
            f11Latch = true;
            ToggleFullscreen();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // View-Only drag-anywhere (>4px moves PiP smoothly) + stationary click jiggles the Takeover pill.
    void OnStageMouseDown(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        bool hadPopover = appsPopoverOpen || streamPopoverOpen || morePopoverOpen || floatingDropdown.IsOpen;
        if (hadPopover) ClosePopovers();
        if (inputMode != ViewerInputMode.ViewOnly) return;
        if (isFullscreen) {
            if (connected) TriggerTakeoverNudge();
            return;
        }
        if (!connected && workspace.HitsAction(e.Location)) return;
        stageDragging = true;
        stageMoved = false;
        dragCursorOrigin = Cursor.Position;
        dragFormOrigin = Location;
        workspace.Capture = true;
    }

    void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (!stageDragging) return;
        Point cur = Cursor.Position;
        int dx = cur.X - dragCursorOrigin.X, dy = cur.Y - dragCursorOrigin.Y;
        if (!stageMoved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)) {
            stageMoved = true;
            workspace.Cursor = Cursors.SizeAll;
        }
        if (stageMoved) {
            Location = new Point(dragFormOrigin.X + dx, dragFormOrigin.Y + dy);
        }
    }

    void OnStageMouseUp(object sender, MouseEventArgs e)
    {
        if (!stageDragging) return;
        bool wasClick = !stageMoved;
        stageDragging = false;
        stageMoved = false;
        workspace.Capture = false;
        workspace.Cursor = Cursors.Default;
        if (wasClick && connected && inputMode == ViewerInputMode.ViewOnly) {
            TriggerTakeoverNudge();
        }
    }

    internal int HitResizeGrip(Point screenPt)
    {
        if (isFullscreen || parkedInTray) return 0;
        Point pt = PointToClient(screenPt);
        int grip = Math.Max(6, (int)Math.Round(8.0 * Theme.Scale(this)));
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
        int edge = (int)(m.WParam.ToInt64() & 0xFFFF);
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
        object instance = null;
        try {
            Type clsid = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"));
            if (clsid == null) return;
            instance = Activator.CreateInstance(clsid);
            var list = (ITaskbarList)instance;
            list.HrInit();
            if (visible) list.AddTab(hwnd); else list.DeleteTab(hwnd);
        } catch (Exception ex) {
            Program.Log("taskbar tab update failed: " + ex.Message);
        } finally {
            if (instance != null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
        }
    }

    public void ParkToTray()
    {
        if (parkedInTray) return;
        ClosePopovers();
        HideAllOverlays();
        parkedFullscreen = isFullscreen;
        if (isFullscreen) SetFullscreen(false);
        IntPtr hwnd = Handle;
        parkedBounds = Bounds;
        savedExStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        long toolStyle = (savedExStyle.ToInt64() | WS_EX_TOOLWINDOW) & ~(long)WS_EX_APPWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(toolStyle));
        SetTaskbarTab(hwnd, false);
        SetWindowPos(hwnd, HWND_BOTTOM, -16000, -16000, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        parkedInTray = true;
        ApplyViewerInputState();
    }

    public void RestoreFromTray()
    {
        if (!Visible) Show();
        if (parkedInTray && IsHandleCreated) {
            IntPtr hwnd = Handle;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, savedExStyle);
            SetWindowPos(hwnd, HWND_TOP, parkedBounds.X, parkedBounds.Y, parkedBounds.Width, parkedBounds.Height, SWP_FRAMECHANGED);
            SetTaskbarTab(hwnd, true);
            parkedInTray = false;
            ApplyViewerInputState();
            if (parkedFullscreen) SetFullscreen(true);
        } else if (WindowState == FormWindowState.Minimized) {
            WindowState = FormWindowState.Normal;
        }
        PulseHud(1800);
        Activate();
        UpdateWindowChromeBorder();
        SyncOverlays();
    }

    protected override void WndProc(ref Message m)
    {
        if (!Preview && m.Msg == 0x0112 && (m.WParam.ToInt64() & 0xFFF0) == 0xF020) {
            Raise(MinimizeRequested);
            return;
        }
        if (m.Msg == 0x0084 && !isFullscreen && !parkedInTray) {
            int hit = HitResizeGrip(HudWin32.PointFromLParam(m.LParam));
            if (hit != 0) {
                m.Result = new IntPtr(hit);
                return;
            }
        }
        if (m.Msg == 0x02E0) { // WM_DPICHANGED
            int newDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
            if (newDpi >= 96) {
                float s = newDpi / 96f;
                MinimumSize = ScaledMinimumSize(s);
                if (!isFullscreen && !parkedInTray && m.LParam != IntPtr.Zero) {
                    RECT suggested = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                    int w = Math.Max(MinimumSize.Width, suggested.Right - suggested.Left);
                    int h = Math.Max(MinimumSize.Height, (int)Math.Round(w / aspectRatio));
                    Bounds = new Rectangle(suggested.Left, suggested.Top, w, h);
                }
                SyncOverlays();
                workspace.Invalidate();
            }
            m.Result = IntPtr.Zero;
            return;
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
            darkTip.Dispose();
            takeoverFrame.Dispose();
            noticeToast.Dispose();
            pillDock.Dispose();
            cornerHud.Dispose();
            fsNotch.Dispose();
            appsPopover.Dispose();
            streamPopover.Dispose();
            morePopover.Dispose();
            floatingDropdown.Dispose();
        }
        base.Dispose(disposing);
    }
}

// Interactive synthetic 16:9 desktop feed for `Annex.exe -preview` (renders live desktop canvas + Takeover click ripples).
sealed class SyntheticDesktopFeed : Control
{
    readonly Timer rippleTimer = new Timer { Interval = 16 };
    Point ripplePoint;
    float rippleProgress = -1f;

    public SyntheticDesktopFeed()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        rippleTimer.Tick += delegate {
            rippleProgress += 0.08f;
            if (rippleProgress >= 1f) { rippleProgress = -1f; rippleTimer.Stop(); }
            Invalidate();
        };
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        ripplePoint = e.Location;
        rippleProgress = 0f;
        rippleTimer.Start();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        Rectangle r = ClientRectangle;
        if (r.Width <= 0 || r.Height <= 0) return;

        // Warm sand-to-turquoise coastal game feed evoking the prototype desktop-feed.webp
        using (var sea = new LinearGradientBrush(r, Color.FromArgb(196, 134, 96), Color.FromArgb(24, 138, 132), 28f))
            g.FillRectangle(sea, r);

        using (var shore = new GraphicsPath()) {
            shore.AddBezier(new PointF(r.Width * 0.28f, 0), new PointF(r.Width * 0.42f, r.Height * 0.36f),
                new PointF(r.Width * 0.34f, r.Height * 0.72f), new PointF(r.Width * 0.56f, r.Height));
            shore.AddLine(new PointF(r.Width * 0.56f, r.Height), new PointF(0, r.Height));
            shore.AddLine(new PointF(0, r.Height), new PointF(0, 0));
            shore.CloseFigure();
            using (var sand = new LinearGradientBrush(r, Color.FromArgb(215, 206, 146, 104), Color.FromArgb(180, 170, 108, 76), 18f))
                g.FillPath(sand, shore);
            using (var foam = new Pen(Color.FromArgb(145, 236, 248, 246), Math.Max(3f, r.Width * 0.012f)))
                g.DrawBezier(foam, new PointF(r.Width * 0.29f, 0), new PointF(r.Width * 0.43f, r.Height * 0.36f),
                    new PointF(r.Width * 0.35f, r.Height * 0.72f), new PointF(r.Width * 0.57f, r.Height));
        }

        // Subtle in-world HUD badge so the user immediately sees it is a live 16:9 child desktop feed
        float s = Theme.Scale(this);
        Font hudFont = HudFonts.Semibold(12f, s);
        Font subFont = HudFonts.Ui(11f, s);
        var quest = new RectangleF(18f * s, 18f * s, 210f * s, 46f * s);
        using (var qp = Theme.Rounded(quest, 8f * s))
        using (var qf = new SolidBrush(Color.FromArgb(115, 13, 15, 20)))
            g.FillPath(qf, qp);
        using (var dot = new SolidBrush(Color.FromArgb(249, 226, 175)))
            g.FillEllipse(dot, 28f * s, 27f * s, 7f * s, 7f * s);
        using (var white = new SolidBrush(Color.FromArgb(240, 255, 255, 255)))
        using (var sub = new SolidBrush(Color.FromArgb(195, 235, 241, 255))) {
            g.DrawString("Annex Child Session #2", hudFont, white, 41f * s, 22f * s);
            g.DrawString("1280 × 720 (Locked 16:9)", subFont, sub, 41f * s, 39f * s);
        }

        if (rippleProgress >= 0f) {
            float rad = (10f + 26f * rippleProgress) * s;
            int alpha = Math.Max(0, Math.Min(255, (int)((1f - rippleProgress) * 240)));
            using (var pen = new Pen(Color.FromArgb(alpha, Theme.Accent), 2.2f * s))
                g.DrawEllipse(pen, ripplePoint.X - rad, ripplePoint.Y - rad, rad * 2f, rad * 2f);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) rippleTimer.Dispose();
        base.Dispose(disposing);
    }
}

static class LauncherPreview
{
    public static LauncherWindow Create(HostState state)
    {
        string sunId = new string('a', 64);
        string apoId = new string('b', 64);
        var hosts = new[] {
            new AgentHost { Id = sunId, Name = "Sunshine", Path = @"C:\Annex\Hosts\Sunshine\sunshine.exe", Version = "2026.1" },
            new AgentHost { Id = apoId, Name = "Apollo", Path = @"C:\Program Files\Apollo\sunshine.exe", Version = "0.4" }
        };

        var form = new LauncherWindow(true);
        form.SetSession("Connected", "Preview of a separate Windows desktop.", true, true);
        int port = state == HostState.Unavailable || state == HostState.Checking ? 0 : 48989;
        string currentSelection = sunId;
        HostState currentState = state;

        Action syncPreviewHost = delegate {
            if (currentSelection == HostSelection.NoneId) {
                form.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Hosts = hosts, Status = LauncherPolicy.LocalOnlySnapshot() });
            } else {
                form.SetDiscovery(new AgentReply {
                    SelectionId = currentSelection,
                    Hosts = hosts,
                    Status = new HostSnapshot(currentState,
                        currentState == HostState.Running ? "Running in the Annex desktop."
                        : currentState == HostState.Stopped ? "Stopped in the Annex desktop."
                        : currentState == HostState.Checking ? "Checking host..."
                        : "Helper unavailable.",
                        currentState == HostState.Unavailable || currentState == HostState.Checking ? 0 : port)
                });
            }
        };
        syncPreviewHost();

        var feed = new SyntheticDesktopFeed();
        form.AttachViewer(feed);
        form.RevealViewer();
        form.SetQuickApps(new[] {
            new AgentApp { Id = new string('1', 64), Name = "Petit Planet", Path = @"C:\Games\PetitPlanet\petit.exe" },
            new AgentApp { Id = new string('2', 64), Name = "Google Chrome", Path = @"C:\Program Files\Google\Chrome\Application\chrome.exe" },
            new AgentApp { Id = new string('3', 64), Name = "Steam", Path = @"C:\Program Files (x86)\Steam\steam.exe" }
        }, "");

        form.StartHostRequested += delegate { currentState = HostState.Running; syncPreviewHost(); };
        form.StopHostRequested += delegate { currentState = HostState.Stopped; syncPreviewHost(); };
        form.HostSelected += id => {
            currentSelection = id;
            if (id != HostSelection.NoneId && (currentState == HostState.Waiting || currentState == HostState.Missing))
                currentState = HostState.Running;
            syncPreviewHost();
        };
        form.QuickAppLaunchRequested += id => { form.SetNotice("Launch app is simulated."); };
        form.ConnectRequested += delegate { form.SetNotice("The desktop action is simulated."); };
        form.ReconnectRequested += delegate { form.SetNotice("Reconnect is simulated."); };
        form.SettingsRequested += delegate { form.SetNotice("Settings would open on the validated loopback URL."); };
        form.GuideRequested += delegate { form.SetNotice("Setup is separate and requires administrator rights."); };
        form.MinimizeRequested += delegate { form.WindowState = FormWindowState.Minimized; };
        return form;
    }

    public static int CaptureScreens(string directory, string desktopImage)
    {
        Directory.CreateDirectory(directory);
        Action<LauncherWindow, string, bool, bool> saveLauncher = (window, name, hud, takeover) => {
            using (Bitmap composite = window.CaptureCompositeBitmap(hud, takeover, 1f))
                composite.Save(Path.Combine(directory, name), ImageFormat.Png);
        };
        using (var form = Create(HostState.Running)) {
            form.Text = "Annex"; form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
            form.MinimumSize = new Size(384, 216);
            form.ClientSize = new Size(832, 468);
            form.LabelPreview = false; form.SetNotice("Signed in.");
            form.Show();
            if (desktopImage != null && File.Exists(desktopImage)) {
                var ws = form.Controls.Find("DesktopWorkspace", true);
                if (ws.Length > 0 && ws[0].Controls.Count > 0) form.DetachViewer(ws[0].Controls[0]);
                var desktop = new PictureBox { Image = Image.FromFile(desktopImage), SizeMode = PictureBoxSizeMode.Zoom };
                form.AttachViewer(desktop); form.RevealViewer();
            }
            saveLauncher(form, "launcher-pure.png", false, false);
            saveLauncher(form, "launcher.png", true, false);
            form.SetInputMode(ViewerInputMode.Takeover);
            saveLauncher(form, "takeover.png", true, true);
            form.SetInputMode(ViewerInputMode.ViewOnly);

            // Open 248px Launch in Annex Popover
            FindProxyButton(form, "Open app").PerformClick();
            saveLauncher(form, "apps-popover.png", true, false);

            // Open 282px Streaming Host Popover (Running state)
            FindProxyButton(form, "Streaming host").PerformClick();
            saveLauncher(form, "host-running.png", true, false);

            // Switch to No host (Local desktop only)
            string sunId = new string('a', 64);
            form.SetDiscovery(new AgentReply {
                SelectionId = HostSelection.NoneId,
                Hosts = new[] { new AgentHost { Id = sunId, Name = "Sunshine", Path = @"C:\Annex\Hosts\Sunshine\sunshine.exe", Version = "2026.1" } },
                Status = LauncherPolicy.LocalOnlySnapshot()
            });
            saveLauncher(form, "host-none.png", true, false);

            // Open 224px Session Menu Popover
            FindProxyButton(form, "Session").PerformClick();
            saveLauncher(form, "session-menu.png", true, false);
            form.ClosePopovers();

            // Disconnected single-CTA Attach Stage
            form.SetSession("Not connected", "", false, true);
            form.ShowGuidance("Annex desktop", "");
            saveLauncher(form, "attach-stage.png", true, false);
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

    static Button FindProxyButton(Control root, string accessibleName)
    {
        foreach (Control c in root.Controls) {
            var b = c as Button;
            if (b != null && b.AccessibleName == accessibleName) return b;
            var sub = FindProxyButton(c, accessibleName);
            if (sub != null) return sub;
        }
        return null;
    }

    public static int Capture(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (HostState state in new[] { HostState.Stopped, HostState.Running, HostState.Unavailable, HostState.Checking, HostState.Missing })
        using (var form = Create(state)) {
            if (state == HostState.Missing) form.SetDiscovery(new AgentReply { Status = new HostSnapshot(HostState.Missing, "No streaming host detected.", 0) });
            form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
            form.Show(); Application.DoEvents();
            using (Bitmap bitmap = form.CaptureCompositeBitmap(true, false))
                bitmap.Save(Path.Combine(directory, state.ToString().ToLowerInvariant() + ".png"), ImageFormat.Png);
            form.Close();
        }
        return 0;
    }
}
