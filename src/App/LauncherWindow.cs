using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;

namespace Annex.App
{
    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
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

        readonly HudTip darkTip = new HudTip();
        readonly PillDockForm pillDock;
        readonly CornerHudForm cornerHud;
        readonly LiftShadowForm liftShadow = new LiftShadowForm();
        readonly TakeoverFrameForm takeoverFrame = new TakeoverFrameForm();
        readonly NoticeToastForm noticeToast = new NoticeToastForm();
        readonly AppsPopoverForm appsPopover = new AppsPopoverForm();
        readonly StreamPopoverForm streamPopover;
        readonly MorePopoverForm morePopover = new MorePopoverForm();
        readonly DropdownForm floatingDropdown = new DropdownForm();

        // Accessible backing controls preserved for UI automation, screen readers, and LauncherTests
        readonly StatusLabel sessionTitle, hostTitle;
        readonly AnnexButton desktop, reconnect, startHost, stopHost, settings, endSession, copyAddress, copySettings, refreshHosts, browseHost, repairButton, pairingToggle;
        readonly TextBox address, settingsAddress;
        readonly PairingSteps pairingHelp;

        const int PopoverAnimMs = 135;
        const int NoticeEnterMs = 120;
        const int NoticeExitMs = 200;

        readonly StagePanel stage;
        readonly Timer hudTimer = new Timer { Interval = 16 };
        readonly Stopwatch hudClock = Stopwatch.StartNew();
        readonly List<HostEntry> hostEntries = new List<HostEntry>();

        HostSnapshot host = new HostSnapshot(HostState.Waiting, "Attach the Annex desktop to check its streaming host.", 0);
        ViewerInputMode inputMode = ViewerInputMode.ViewOnly;
        bool connected, connecting, busy, ending, signingOut, showPairingHelp, setupReady = true, orphanedSession;
        bool hasSelection, localOnlyHost = true, parkedInTray, parkedFullscreen, isFullscreen, pinnedOnTop;
        bool chromeRevealed = Theme.HighContrast;
        bool appsPopoverOpen, streamPopoverOpen, morePopoverOpen;
        DropdownOwner dropdownOwner = DropdownOwner.None;
        bool f11Latch, mouseLatch;
        bool stageDragging, stageMoved;
        Point dragCursorOrigin, dragFormOrigin;
        float hudProgress, takeoverGlowProgress, liftProgress;
        long lastHudTickMs = -1;
        long revealUntilMs, noticeShownAtMs, noticeUntilMs;
        bool noticeEnterSettled = true;
        long popoverOpenAtMs;
        bool popoverAnimating;
        bool nudgeActive;
        long nudgeStartMs, lastNudgeHitMs;
        int nudgeHitCount;
        double aspectRatio = 16.0 / 9.0;
        int desktopWidth = 1280, desktopHeight = 720;
        ResolutionOption[] resolutionOptions = DefaultResolutionOptions();
        Rectangle parkedBounds, windowedBounds;
        IntPtr savedExStyle;
        string selectedHostId = HostSelection.NoneId;
        string hostName = "host";
        string currentNotice = "";
        string customStageSubtitle = "";
        Control viewer;

        public event EventHandler ConnectRequested, CancelConnectRequested, ReconnectRequested, StartHostRequested, StopHostRequested, SettingsRequested, EndSessionRequested, SetupRequested, MinimizeRequested;
        public event EventHandler RefreshHostsRequested, BrowseHostRequested, OpenAppRequested, QuickAppsRequested;
        public event EventHandler ResolutionMenuOpening, CustomResolutionRequested, EditResolutionsRequested;
        public event Action<string> HostSelected, InstallRequested, QuickAppLaunchRequested;
        public event Action<int, int> ResolutionSelected;
        public event Action<bool> InputModeChanged;

        public bool Preview { get; private set; }
        public bool LabelPreview = true;
        public ViewerInputMode InputMode { get { return inputMode; } }
        internal bool CameraLocked { get; set; }
        public bool IsFullscreen { get { return isFullscreen; } }
        public bool PinnedOnTop { get { return pinnedOnTop; } }
        public bool LocalOnlyHost { get { return localOnlyHost; } }
        public bool ParkedInTray { get { return parkedInTray; } }
        public string NoticeText { get { return currentNotice; } }
        internal bool DockShowsPrimary { get { return pillDock.HasVisiblePrimary; } }
        internal bool DockInBootMode { get { return pillDock.InBootMode; } }
        internal bool CornerShowsClose { get { return cornerHud.ShowClose; } }
        internal bool CornerHudVisible { get { return cornerHud.Visible; } }
        internal bool PillDockVisible { get { return pillDock.Visible; } }
        internal Rectangle PillDockBounds { get { return pillDock.ContentBounds; } }
        internal bool MorePopoverVisible { get { return morePopover.Visible; } }
        internal Rectangle MorePopoverBounds { get { return morePopover.ContentBounds; } }
        internal int QuickAppCount { get { return appsPopover.DisplayedCount; } }
        internal bool HudTimerRunning { get { return hudTimer.Enabled; } }
        internal bool StageIsBooting { get { return stage.IsBooting; } }
        internal string StageTitleText { get { return stage.StageTitle; } }
        internal string StageSubtitleText { get { return stage.StageSubtitle; } }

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
            MinimumSize = ScaledMinimumSize(initScale, aspectRatio);
            ClientSize = ScaledInitialSize(initScale, aspectRatio);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Theme.DarkChrome(this, delegate {
                chromeRevealed = true;
                if (!IsDisposed && Visible) SyncHud();
            });
            HandleCreated += delegate {
                if (!Theme.HighContrast) {
                    Win32.SetCornerPreference(Handle, !isFullscreen);
                    Win32.EnableDwmShadow(Handle);
                    UpdateWindowChromeBorder();
                }
            };

            // ---- 16:9 Full-Bleed Desktop Stage ----
            stage = new StagePanel(this, pt => (!isFullscreen && !parkedInTray) ? HitResizeGrip(pt) : 0) {
                Name = "DesktopWorkspace",
                AccessibleName = "Annex desktop workspace",
                Dock = DockStyle.Fill,
                BackColor = Theme.HighContrast ? SystemColors.Window : Color.FromArgb(11, 14, 20),
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            stage.StageActionClicked += delegate {
                if (!setupReady) Raise(SetupRequested);
                else Raise(ConnectRequested);
            };
            stage.MouseDown += OnStageMouseDown;
            stage.MouseMove += OnStageMouseMove;
            stage.MouseUp += OnStageMouseUp;
            Controls.Add(stage);

            // ---- Off-viewport Accessible Backing Host ----
            var proxyHost = new Panel { Size = new Size(520, 320), Location = new Point(-4000, -4000), TabStop = false };
            Controls.Add(proxyHost);

            pillDock = new PillDockForm(darkTip, proxyHost, OnPrimaryHudClick,
                (s, e) => ToggleAppsPopover(),
                (s, e) => ToggleStreamPopover(),
                (s, e) => ToggleMorePopover(),
                (s, e) => { ClosePopovers(); ToggleFullscreen(); });
            pillDock.CancelClicked += delegate { ClosePopovers(); Raise(CancelConnectRequested); };
            pillDock.SetupClicked += delegate { ClosePopovers(); Raise(SetupRequested); };

            cornerHud = new CornerHudForm(darkTip, proxyHost,
                (s, e) => SetPinnedOnTop(!pinnedOnTop),
                (s, e) => { ClosePopovers(); Raise(MinimizeRequested); },
                (s, e) => { ClosePopovers(); Close(); });

            appsPopover.AppLaunched += id => { ClosePopovers(); if (QuickAppLaunchRequested != null) QuickAppLaunchRequested(id); };
            appsPopover.BrowseAllClicked += delegate { ClosePopovers(); Raise(OpenAppRequested); };

            streamPopover = new StreamPopoverForm(darkTip);
            streamPopover.SelectorClicked += delegate { ToggleHostDropdown(); };
            streamPopover.CopyAddressClicked += delegate { CopyClientAddress(false); };
            streamPopover.PrimaryActionClicked += delegate { OnHostPrimaryAction(); };
            streamPopover.OpenWebClicked += delegate { Raise(SettingsRequested); };

            morePopover.ResolutionMenuRequested += delegate { ToggleResolutionDropdown(); };
            morePopover.ResolutionHoverOpened += delegate { if (morePopoverOpen && dropdownOwner != DropdownOwner.Resolution) ToggleResolutionDropdown(); };
            morePopover.ReconnectClicked += delegate { ClosePopovers(); Raise(ReconnectRequested); };
            morePopover.SetupClicked += delegate { ClosePopovers(); Raise(SetupRequested); };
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
            repairButton = MakeProxy("Setup / repair", (s, e) => Raise(SetupRequested));

            address = new TextBox { ReadOnly = true, Text = "Available when host is running", AccessibleName = "Client pairing address" };
            copyAddress = MakeProxy("Copy address", (s, e) => CopyClientAddress(true));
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

            AddOwnedForm(liftShadow);
            AddOwnedForm(takeoverFrame);
            AddOwnedForm(noticeToast);
            AddOwnedForm(pillDock);
            AddOwnedForm(cornerHud);
            AddOwnedForm(appsPopover);
            AddOwnedForm(streamPopover);
            AddOwnedForm(morePopover);
            AddOwnedForm(floatingDropdown);

            Shown += delegate {
                PulseHud(2200);
                mouseLatch = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
                lastHudTickMs = hudClock.ElapsedMilliseconds;
                hudTimer.Start();
                SyncHud();
            };
            Move += delegate { SyncHud(); };
            ResizeBegin += delegate { takeoverFrame.GlowSuspended = true; };
            ResizeEnd += delegate {
                takeoverFrame.GlowSuspended = false;
                if (!IsDisposed && Visible) SyncHud();
            };
            Resize += delegate {
                if (viewer != null && stage != null && viewer.Bounds != stage.ClientRectangle) {
                    viewer.Bounds = stage.ClientRectangle;
                    var box = viewer as RdpBox;
                    if (box != null) box.SyncHostBounds(stage.ClientRectangle);
                }
                SyncHud();
            };
            Activated += delegate {
                PulseHud(1200);
                SyncHud();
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
                HideHud();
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

        static ResolutionOption[] DefaultResolutionOptions()
        {
            ResolutionPreset[] defaults = ResolutionPresets.Defaults();
            var list = new ResolutionOption[defaults.Length];
            for (int i = 0; i < defaults.Length; i++) {
                list[i] = new ResolutionOption {
                    Width = defaults[i].Width,
                    Height = defaults[i].Height,
                    Label = defaults[i].Label,
                    Meta = defaults[i].DisplayTag
                };
            }
            return list;
        }

        public void SetResolutionOptions(ResolutionOption[] options)
        {
            resolutionOptions = (options != null && options.Length > 0) ? options : DefaultResolutionOptions();
        }

        static Size ScaledMinimumSize(float scale, double ratio)
        {
            float s = scale > 0.25f ? scale : 1f;
            double r = ratio > 0.1 ? ratio : (16.0 / 9.0);
            int baseMinW = r < 1.0 ? Math.Max(260, (int)Math.Round(260 * s)) : Math.Max(384, (int)Math.Round(384 * s));
            int baseMinH = Math.Max(216, (int)Math.Round(216 * s));
            int w = baseMinW;
            int h = (int)Math.Round(w / r);
            if (h < baseMinH) {
                h = baseMinH;
                w = (int)Math.Round(h * r);
            }
            return new Size(Math.Max(baseMinW, w), Math.Max(baseMinH, h));
        }

        static Size ScaledInitialSize(float scale, double ratio)
        {
            float s = scale > 0.25f ? scale : 1f;
            double r = ratio > 0.1 ? ratio : (16.0 / 9.0);
            double area = 832.0 * 468.0 * s * s;
            int w = (int)Math.Round(Math.Sqrt(area * r));
            int h = (int)Math.Round(w / r);
            try {
                Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
                int maxW = (int)(work.Width * 0.85);
                int maxH = (int)(work.Height * 0.85);
                if (w > maxW) { w = maxW; h = (int)Math.Round(w / r); }
                if (h > maxH) { h = maxH; w = (int)Math.Round(h * r); }
            } catch { }
            Size min = ScaledMinimumSize(s, r);
            if (w < min.Width) { w = min.Width; h = (int)Math.Round(w / r); }
            if (h < min.Height) { h = min.Height; w = (int)Math.Round(h * r); }
            return new Size(Math.Max(min.Width, w), Math.Max(min.Height, h));
        }

        static Rectangle FitBoundsToAspect(Rectangle current, double ratio, Size minSize, Rectangle work)
        {
            double r = ratio > 0.1 ? ratio : (16.0 / 9.0);
            double area = Math.Max((double)minSize.Width * minSize.Height, (double)current.Width * current.Height);
            int w = (int)Math.Round(Math.Sqrt(area * r));
            int h = (int)Math.Round(w / r);
            int maxW = Math.Max(minSize.Width, (int)(work.Width * 0.90));
            int maxH = Math.Max(minSize.Height, (int)(work.Height * 0.90));
            if (w > maxW) { w = maxW; h = (int)Math.Round(w / r); }
            if (h > maxH) { h = maxH; w = (int)Math.Round(h * r); }
            if (w < minSize.Width) { w = minSize.Width; h = (int)Math.Round(w / r); }
            if (h < minSize.Height) { h = minSize.Height; w = (int)Math.Round(h * r); }
            w = Math.Max(minSize.Width, w);
            h = Math.Max(minSize.Height, h);
            int cx = current.Left + current.Width / 2;
            int cy = current.Top + current.Height / 2;
            int x = cx - w / 2;
            int y = cy - h / 2;
            if (work.Width > 0 && work.Height > 0) {
                x = Math.Max(work.Left, Math.Min(work.Right - w, x));
                y = Math.Max(work.Top, Math.Min(work.Bottom - h, y));
            }
            return new Rectangle(x, y, w, h);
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
            floatingDropdown.HideOverlay();
        }

        public void ClosePopovers()
        {
            bool changed = appsPopoverOpen || streamPopoverOpen || morePopoverOpen || dropdownOwner != DropdownOwner.None || floatingDropdown.IsOpen;
            appsPopoverOpen = false;
            streamPopoverOpen = false;
            morePopoverOpen = false;
            popoverAnimating = false;
            CloseDropdown();
            if (changed) {
                UpdateActions();
                SyncHud();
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
                popoverOpenAtMs = hudClock.ElapsedMilliseconds;
                popoverAnimating = true;
                Raise(QuickAppsRequested);
            } else {
                popoverAnimating = false;
            }
            UpdateActions();
            SyncHud();
        }

        void ToggleStreamPopover()
        {
            streamPopoverOpen = !streamPopoverOpen;
            CloseDropdown();
            if (streamPopoverOpen) {
                appsPopoverOpen = false;
                morePopoverOpen = false;
                popoverOpenAtMs = hudClock.ElapsedMilliseconds;
                popoverAnimating = true;
            } else {
                popoverAnimating = false;
            }
            UpdateActions();
            SyncHud();
        }

        void ToggleMorePopover()
        {
            morePopoverOpen = !morePopoverOpen;
            CloseDropdown();
            if (morePopoverOpen) {
                appsPopoverOpen = false;
                streamPopoverOpen = false;
                popoverOpenAtMs = hudClock.ElapsedMilliseconds;
                popoverAnimating = true;
            } else {
                popoverAnimating = false;
            }
            UpdateActions();
            SyncHud();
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
                    OnClick = delegate { ClosePopovers(); AnnexDialog.ShowPairing(this, "Moonlight Pairing Steps", pairingHelp.Text); }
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
            Raise(ResolutionMenuOpening);
            ResolutionOption[] list = resolutionOptions ?? DefaultResolutionOptions();
            var items = new List<DropdownEntry>();
            for (int i = 0; i < list.Length; i++) {
                ResolutionOption opt = list[i];
                if (opt == null || opt.Width < 200 || opt.Height < 200) continue;
                int pw = opt.Width, ph = opt.Height;
                items.Add(new DropdownEntry {
                    Label = string.IsNullOrEmpty(opt.Label) ? (pw + " \u00D7 " + ph) : opt.Label,
                    Meta = opt.Meta ?? "",
                    Checked = desktopWidth == pw && desktopHeight == ph,
                    OnClick = delegate { ChooseResolution(pw, ph); }
                });
            }
            items.Add(new DropdownEntry {
                Label = "Custom...",
                SeparatorBefore = items.Count > 0,
                OnClick = delegate { ClosePopovers(); Raise(CustomResolutionRequested); }
            });
            items.Add(new DropdownEntry {
                Label = "Edit presets...",
                OnClick = delegate { ClosePopovers(); Raise(EditResolutionsRequested); }
            });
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
            SyncHud();
            if (HostSelected != null) HostSelected(id);
        }

        void CopyClientAddress(bool showSuccessToast = true)
        {
            if (!HostConfiguration.IsValidPort(host.BasePort)) return;
            try {
                Clipboard.SetText(address.Text);
                streamPopover.FlashCopied();
                if (showSuccessToast) SetNotice("Pairing address copied.");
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
            if (!setupReady) { Raise(SetupRequested); return; }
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
                ClearTakeoverNudge(true);
                Activate();
                if (viewer != null && viewer.Visible) {
                    var rdpBox = viewer as RdpBox;
                    if (rdpBox != null) rdpBox.FocusInput();
                    else viewer.Focus();
                }
            } else {
                ActiveControl = null;
                if (stage != null && stage.IsHandleCreated) stage.Focus();
                PulseHud(1500);
            }
            UpdateActions();
            UpdateWindowChromeBorder();
            SyncHud();
        }

        void UpdateWindowChromeBorder()
        {
            if (!IsHandleCreated || Theme.HighContrast) return;
            if (isFullscreen) {
                Win32.HideBorderColor(Handle);
            } else if (connected && inputMode == ViewerInputMode.Takeover) {
                Win32.SetBorderColor(Handle, Theme.Accent);
            } else {
                Win32.ResetBorderColor(Handle);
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
            SyncHud();
        }

        public void ToggleFullscreen() { SetFullscreen(!isFullscreen); }

        public void SetFullscreen(bool value)
        {
            if (isFullscreen == value || parkedInTray) return;
            ClosePopovers();
            isFullscreen = value;
            if (isFullscreen) {
                windowedBounds = Bounds;
                liftProgress = takeoverGlowProgress = 0f;
                if (IsHandleCreated && !Theme.HighContrast) Win32.SetCornerPreference(Handle, false);
                Screen monitor = IsHandleCreated ? Screen.FromHandle(Handle) : Screen.PrimaryScreen;
                Bounds = monitor.Bounds;
            } else {
                if (IsHandleCreated && !Theme.HighContrast) Win32.SetCornerPreference(Handle, true);
                if (windowedBounds.Width >= MinimumSize.Width && windowedBounds.Height >= MinimumSize.Height)
                    Bounds = windowedBounds;
            }
            takeoverFrame.RoundedCorners = !isFullscreen;
            UpdateWindowChromeBorder();
            PulseHud(1600);
            UpdateActions();
            SyncHud();
        }

        public void SetDisplayResolution(int width, int height)
        {
            if (width >= 200 && height >= 200) {
                double prevRatio = aspectRatio;
                desktopWidth = width;
                desktopHeight = height;
                aspectRatio = (double)width / height;
                if (Math.Abs(aspectRatio - prevRatio) > 0.001) {
                    float s = Theme.Scale(this);
                    Size min = ScaledMinimumSize(s, aspectRatio);
                    MinimumSize = min;
                    if (!IsHandleCreated || !Visible) {
                        ClientSize = ScaledInitialSize(s, aspectRatio);
                    } else if (isFullscreen) {
                        if (windowedBounds.Width > 0 && windowedBounds.Height > 0) {
                            Rectangle work = Screen.FromRectangle(windowedBounds).WorkingArea;
                            windowedBounds = FitBoundsToAspect(windowedBounds, aspectRatio, min, work);
                        }
                    } else if (!parkedInTray && WindowState == FormWindowState.Normal) {
                        Rectangle work = Screen.FromControl(this).WorkingArea;
                        Bounds = FitBoundsToAspect(Bounds, aspectRatio, min, work);
                        SyncHud();
                    }
                }
            }
            if (stage.IsBooting) {
                stage.StageSubtitle = desktopWidth + " × " + desktopHeight;
                stage.Invalidate();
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
            string res = desktopWidth + " × " + desktopHeight;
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
            bool isBooting = ending || signingOut || (!connected && connecting);
            if (!connected && appsPopoverOpen) appsPopoverOpen = false;
            cornerHud.ShowClose = !connected && !isBooting;
            pillDock.Configure(connected, setupReady, isBooting, busy, ending, inputMode,
                hostRunning, appsPopoverOpen, streamPopoverOpen, morePopoverOpen, isFullscreen);
            morePopover.Configure(desktopWidth, desktopHeight, connected && !ending, (connected || orphanedSession) && !ending && !Preview);
            SyncStreamPopoverState();

            stage.IsBooting = isBooting;
            stage.SetupRequired = !setupReady;
            if (stage.IsBooting) {
                stage.StageTitle = (ending || signingOut) ? "Signing out Annex desktop" : "Attaching Annex desktop";
                stage.StageSubtitle = desktopWidth + " × " + desktopHeight;
                stage.ActionLabel = "";
            } else if (!connected) {
                if (!setupReady) {
                    if (string.IsNullOrEmpty(stage.StageTitle)
                        || stage.StageTitle == "Annex desktop"
                        || stage.StageTitle == "Attaching Annex desktop"
                        || stage.StageTitle == "Signing out Annex desktop")
                        stage.StageTitle = "One-time desktop setup";
                    stage.StageSubtitle = string.IsNullOrEmpty(customStageSubtitle) ? "Enable Windows child sessions once to attach" : customStageSubtitle;
                    stage.ActionLabel = ending ? "" : "Run setup & repair";
                } else {
                    if (string.IsNullOrEmpty(stage.StageTitle)
                        || stage.StageTitle == "Attaching Annex desktop"
                        || stage.StageTitle == "Signing out Annex desktop"
                        || stage.StageTitle == "One-time desktop setup")
                        stage.StageTitle = "Annex desktop";
                    stage.StageSubtitle = string.IsNullOrEmpty(customStageSubtitle) ? DefaultStageMetadata() : customStageSubtitle;
                    stage.ActionLabel = ending ? "" : "Attach desktop";
                }
            }
            stage.Invalidate();

            if (IsHandleCreated && Visible) SyncHud();
        }

        public void SetBusy(bool value) { busy = value; UpdateActions(); }
        public void SetEnding(bool value) { ending = value; if (value) SetInputMode(ViewerInputMode.ViewOnly); else signingOut = false; UpdateActions(); }
        public void SetOrphanedSession(bool value) { if (orphanedSession == value) return; orphanedSession = value; UpdateActions(); }
        public void SetBackdropPath(string path) { stage.LoadBackdrop(path); }
        public void SetQuickApps(AgentApp[] apps, string statusMessage)
        {
            QuickAppEntry[] entries = null;
            if (apps != null) {
                entries = new QuickAppEntry[apps.Length];
                for (int i = 0; i < apps.Length; i++)
                    entries[i] = apps[i] == null ? null : new QuickAppEntry { Id = apps[i].Id, Name = apps[i].Name, Path = apps[i].Path ?? "" };
            }
            appsPopover.Configure(entries, statusMessage);
            if (appsPopoverOpen && IsHandleCreated && Visible) SyncHud();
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
                long now = hudClock.ElapsedMilliseconds;
                noticeShownAtMs = now;
                noticeUntilMs = now + (err ? 3800 : 2600);
                noticeEnterSettled = false;
                if (IsHandleCreated && Visible) SyncHud();
            } else if (noticeUntilMs != 0) {
                noticeUntilMs = 0;
                noticeEnterSettled = true;
                if (IsHandleCreated && Visible) SyncHud();
            }
        }

        public void SetSession(string title, string detail, bool attached, bool ready)
        {
            string safeTitle = title ?? "";
            connected = attached;
            setupReady = ready;
            bool titleSigningOut = safeTitle.StartsWith("Signing out", StringComparison.OrdinalIgnoreCase);
            connecting = !attached && (safeTitle.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase)
                || safeTitle.StartsWith("Reconnecting", StringComparison.OrdinalIgnoreCase)
                || titleSigningOut);
            if (titleSigningOut) signingOut = true;
            else if (attached || !ending) signingOut = false;
            sessionTitle.Text = safeTitle;
            if (!attached && !connecting && !ending && !signingOut) {
                stage.StageTitle = ready ? "Annex desktop" : "One-time desktop setup";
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
            foreach (AgentHost item in reply.Hosts ?? Array.Empty<AgentHost>()) {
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
            string safeTitle = (title ?? "").Trim();
            bool isSigningOut = safeTitle.StartsWith("Signing out", StringComparison.OrdinalIgnoreCase);
            bool isBusyTitle = isSigningOut
                || safeTitle.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase)
                || safeTitle.StartsWith("Reconnecting", StringComparison.OrdinalIgnoreCase)
                || safeTitle.StartsWith("One moment", StringComparison.OrdinalIgnoreCase);
            signingOut = isSigningOut;
            string trimmedBody = string.IsNullOrWhiteSpace(body) ? "" : body.Trim();
            if (trimmedBody.Length > 280) trimmedBody = trimmedBody.Substring(0, 277).TrimEnd() + "...";
            stage.IsBooting = isBusyTitle;
            stage.StageTitle = isBusyTitle ? (isSigningOut ? "Signing out Annex desktop" : "Attaching Annex desktop") : safeTitle;
            customStageSubtitle = isBusyTitle ? "" : trimmedBody;
            stage.StageSubtitle = isBusyTitle ? (desktopWidth + " × " + desktopHeight) : (string.IsNullOrEmpty(customStageSubtitle) ? DefaultStageMetadata() : customStageSubtitle);
            if (viewer != null) viewer.Visible = false;
            stage.Invalidate();
            UpdateActions();
        }

        public void AttachViewer(Control control)
        {
            viewer = control;
            viewer.Dock = DockStyle.Fill;
            viewer.BackColor = Color.Black;
            viewer.Visible = false;
            ApplyViewerInputState();
            stage.Controls.Add(viewer);
            // DockStyle.Fill skips invisible controls during initial layout, leaving AxHost at its
            // 5080x5080 HIMETRIC default (~288x288 at 150% DPI) when EnsureOcx creates the handle.
            if (stage.ClientRectangle.Width > 0 && stage.ClientRectangle.Height > 0)
                viewer.Bounds = stage.ClientRectangle;
        }

        public void DetachViewer(Control control)
        {
            if (control == null) return;
            stage.Controls.Remove(control);
            if (Object.ReferenceEquals(viewer, control)) viewer = null;
            SetInputMode(ViewerInputMode.ViewOnly);
            stage.Invalidate();
        }

        public void FlushStagePaint()
        {
            if (stage != null && stage.IsHandleCreated) stage.Refresh();
            else if (IsHandleCreated) Update();
        }

        public void RevealViewer()
        {
            if (viewer != null) {
                signingOut = false;
                stage.IsBooting = false;
                stage.StageTitle = "";
                stage.StageSubtitle = "";
                stage.ActionLabel = "";
                Rectangle target = stage.ClientRectangle;
                var box = viewer as RdpBox;
                // Sync host/inner bounds while hidden so revealing never flashes a stale size or white erase.
                if (target.Width > 0 && target.Height > 0) {
                    viewer.Bounds = target;
                    if (box != null) box.SyncHostBounds(target);
                }
                viewer.Visible = true;
                stage.PerformLayout();
                if (box != null && stage.ClientRectangle.Width > 0 && stage.ClientRectangle.Height > 0)
                    box.SyncHostBounds(stage.ClientRectangle);
                ApplyViewerInputState();
                viewer.BringToFront();
                stage.Invalidate();
            }
        }

        public void HideHudForExit()
        {
            hudTimer.Stop();
            lastHudTickMs = -1;
            ClosePopovers();
            HideHud();
        }

        static float EaseOutCubic(float t)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            float inv = 1f - t;
            return 1f - inv * inv * inv;
        }

        void PulseHud(int durationMs)
        {
            long target = hudClock.ElapsedMilliseconds + durationMs;
            if (target > revealUntilMs) revealUntilMs = target;
        }

        void TriggerTakeoverNudge()
        {
            long now = hudClock.ElapsedMilliseconds;
            if (nudgeHitCount > 0 && now - lastNudgeHitMs <= WiggleKinematics.ComboWindowMs)
                nudgeHitCount++;
            else
                nudgeHitCount = 1;
            lastNudgeHitMs = now;
            nudgeStartMs = now;
            nudgeActive = true;
            PulseHud(1800);
            SyncHud();
        }

        void ClearTakeoverNudge(bool resetStreak)
        {
            if (resetStreak) nudgeHitCount = 0;
            if (!nudgeActive) return;
            nudgeActive = false;
            pillDock.SetTakeoverNudge(TakeoverNudge.None);
        }

        bool ShouldShowHud()
        {
            if (!IsHandleCreated || !Visible || parkedInTray || WindowState == FormWindowState.Minimized) return false;
            if (Left < -10000 || Top < -10000) return false;
            if (pillDock.MovingWindow || stage.IsBooting) return true; // keep corner close/tray and Cancel dock accessible while attaching
            if (appsPopoverOpen || streamPopoverOpen || morePopoverOpen || floatingDropdown.IsOpen) return true;
            // Hidden relative movement can reach the top edge without a hover.
            if (CameraLocked) return false;

            long now = hudClock.ElapsedMilliseconds;
            Point cursor = Cursor.Position;
            float s = Theme.Scale(this);
            if (isFullscreen) {
                return cursor.Y <= Top + (int)(72 * s) || now < revealUntilMs;
            }
            Rectangle outer = Rectangle.Inflate(Bounds, 6, 6);
            if (!outer.Contains(cursor)) {
                return now < revealUntilMs && IsProcessForeground();
            }
            if (inputMode != ViewerInputMode.Takeover) return true;
            if (cursor.Y <= Top + (int)(72 * s)) return true;
            return now < revealUntilMs;
        }

        void OnHudTimerTick(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            long now = hudClock.ElapsedMilliseconds;
            float dt = lastHudTickMs < 0 ? 16f : Math.Max(0f, Math.Min(64f, (float)(now - lastHudTickMs)));
            lastHudTickMs = now;

            if (stage.IsBooting) {
                stage.SpinnerAngle = (stage.SpinnerAngle + 7f) % 360f;
                stage.Invalidate();
            }
            PollGlobalInput();
            bool needSync = pillDock.TickMotion(dt);
            // A 16 ms WinForms timer can round up to two Windows clock ticks.
            hudTimer.Interval = needSync || liftProgress > 0 && liftProgress < 1 ? 10 : 16;

            if (nudgeActive) {
                if (!connected || inputMode != ViewerInputMode.ViewOnly) {
                    ClearTakeoverNudge(true);
                } else {
                    float elapsed = (float)(now - nudgeStartMs);
                    if (elapsed < 0f || elapsed >= WiggleKinematics.DurationMs) {
                        ClearTakeoverNudge(false);
                    } else {
                        pillDock.SetTakeoverNudge(WiggleKinematics.Evaluate(elapsed, nudgeHitCount));
                    }
                }
            }

            if (noticeUntilMs != 0) {
                if (now >= noticeUntilMs) {
                    noticeUntilMs = 0;
                    noticeEnterSettled = true;
                    needSync = true;
                } else {
                    long nElapsed = now - noticeShownAtMs;
                    long nRemain = noticeUntilMs - now;
                    if (nElapsed < NoticeEnterMs) {
                        needSync = true;
                    } else if (!noticeEnterSettled) {
                        noticeEnterSettled = true;
                        needSync = true;
                    }
                    if (nRemain <= NoticeExitMs) {
                        needSync = true;
                    }
                }
            }

            bool anyPopover = (appsPopoverOpen || streamPopoverOpen || morePopoverOpen) && !stage.IsBooting;
            if (popoverAnimating) {
                if (!anyPopover) {
                    popoverAnimating = false;
                } else {
                    needSync = true;
                    if (now - popoverOpenAtMs >= PopoverAnimMs)
                        popoverAnimating = false;
                }
            }

            bool wantTakeoverGlow = connected && inputMode == ViewerInputMode.Takeover && !isFullscreen;
            float liftTarget = wantTakeoverGlow && pillDock.MovingWindow ? 1f : 0f;
            if (liftProgress != liftTarget) {
                liftProgress = liftTarget > liftProgress
                    ? Math.Min(1f, liftProgress + dt / 180f)
                    : Math.Max(0f, liftProgress - dt / 180f);
                needSync = true;
            }
            float glowTarget = wantTakeoverGlow ? 1f : 0f;
            if (takeoverGlowProgress != glowTarget) {
                if (dt > 0f) {
                    takeoverGlowProgress = glowTarget > takeoverGlowProgress
                        ? Math.Min(1f, takeoverGlowProgress + dt / 145f)
                        : Math.Max(0f, takeoverGlowProgress - dt / 130f);
                    needSync = true;
                }
            } else if (wantTakeoverGlow && !takeoverFrame.GlowSuspended && (!takeoverFrame.Visible || takeoverFrame.ContentBounds != Bounds)) {
                needSync = true;
            }

            float target = ShouldShowHud() ? 1f : 0f;
            if (hudProgress != target) {
                if (dt > 0f) {
                    hudProgress = target > hudProgress
                        ? Math.Min(1f, hudProgress + dt / 145f)
                        : Math.Max(0f, hudProgress - dt / 180f);
                    needSync = true;
                }
            }

            if (needSync) SyncHud();
        }

        void PollGlobalInput()
        {
            // Close popovers / dropdown cleanly if the user clicked outside them and outside the dock
            if (appsPopoverOpen || streamPopoverOpen || morePopoverOpen || floatingDropdown.IsOpen) {
                bool lmb = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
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
                mouseLatch = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
            }

            if (!Visible || parkedInTray || !IsProcessForeground()) {
                f11Latch = false;
                return;
            }
            bool ctrl = (Win32.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (Win32.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool shift = (Win32.GetAsyncKeyState(0x10) & 0x8000) != 0;

            bool f11Now = (Win32.GetAsyncKeyState(0x7A) & 0x8000) != 0;
            if (f11Now && !f11Latch && !ctrl && !alt && !shift) {
                f11Latch = true;
                ToggleFullscreen();
            } else if (!f11Now) {
                f11Latch = false;
            }
        }

        static bool IsProcessForeground()
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            uint pid;
            Win32.GetWindowThreadProcessId(fg, out pid);
            return pid == Win32.CurrentProcessId;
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

        void HideHud()
        {
            pillDock.HideOverlay();
            cornerHud.HideOverlay();
            liftShadow.HideOverlay();
            takeoverFrame.HideOverlay();
            noticeToast.HideOverlay();
            appsPopover.HideOverlay();
            streamPopover.HideOverlay();
            morePopover.HideOverlay();
            floatingDropdown.HideOverlay();
            darkTip.HideTip();
        }

        void SyncHud()
        {
            if (!chromeRevealed || !IsHandleCreated || !Visible || parkedInTray || WindowState == FormWindowState.Minimized || Left < -10000 || Top < -10000) {
                HideHud();
                return;
            }
            float s = Theme.Scale(this);
            long now = hudClock.ElapsedMilliseconds;

            // 1. Soft feathered outward accent glow (windowed Takeover, smoothly faded on arm/disarm)
            float lift = EaseOutCubic(liftProgress);
            if (!isFullscreen && lift > 0 && !takeoverFrame.GlowSuspended)
                liftShadow.ShowOverlay(Bounds, (byte)Math.Round(lift * 255f), s);
            else liftShadow.HideOverlay();
            if (!isFullscreen && takeoverGlowProgress > 0f) {
                byte glowAlpha = (byte)Math.Round(EaseOutCubic(takeoverGlowProgress) * (255f - 120f * lift));
                if (glowAlpha > 0) {
                    takeoverFrame.RoundedCorners = true;
                    takeoverFrame.ShowOverlay(Bounds, glowAlpha, s);
                } else {
                    takeoverFrame.HideOverlay();
                }
            } else {
                takeoverFrame.HideOverlay();
            }

            // 2. Selective action/error notice toast (bottom-center, enter rise + hold + smooth fade-out)
            if (noticeUntilMs != 0 && now < noticeUntilMs) {
                long nElapsed = now - noticeShownAtMs;
                long nRemain = noticeUntilMs - now;
                float nAlphaF = 245f;
                float nOffsetLogicalY = 0f;
                bool entering = nElapsed < NoticeEnterMs;
                if (entering) {
                    float et = Math.Max(0f, nElapsed / (float)NoticeEnterMs);
                    float ee = EaseOutCubic(et);
                    nAlphaF = 245f * ee;
                    nOffsetLogicalY = 5f * (1f - ee);
                } else if (nRemain < NoticeExitMs) {
                    float xt = Math.Max(0f, Math.Min(1f, 1f - nRemain / (float)NoticeExitMs));
                    float xe = xt * xt * (3f - 2f * xt);
                    nAlphaF = 245f * (1f - xe);
                    nOffsetLogicalY = 3f * xe;
                }
                int roundedAlpha = (int)Math.Round(nAlphaF);
                byte nAlpha = (byte)Math.Max(entering ? 1 : 0, Math.Min(255, roundedAlpha));
                if (nAlpha > 0) {
                    Size nsz = noticeToast.DesiredSize(s);
                    int ny = Bottom - nsz.Height - (int)Math.Round(16 * s) + (int)Math.Round(nOffsetLogicalY * s);
                    noticeToast.ShowOverlay(new Rectangle(Left + (Width - nsz.Width) / 2, ny, nsz.Width, nsz.Height), nAlpha, s);
                } else {
                    noticeToast.HideOverlay();
                }
            } else {
                noticeToast.HideOverlay();
            }

            float eased = (appsPopoverOpen || streamPopoverOpen || morePopoverOpen || floatingDropdown.IsOpen) ? 1f : EaseOutCubic(hudProgress);
            byte alpha = (byte)Math.Round(eased * 255f);

            // 3. Corner Controls (windowed View-Only only; hidden during Takeover so top-right guest controls are unobstructed)
            bool showCorner = !isFullscreen && inputMode != ViewerInputMode.Takeover;
            Size csz = showCorner ? cornerHud.DesiredSize(s) : Size.Empty;
            int cornerLeft = Right - csz.Width - (int)Math.Round(10 * s);
            if (showCorner && alpha > 0) {
                int cornerSlideY = (int)Math.Round(-4f * (1f - eased) * s);
                int cornerTop = Math.Max(Top, Top + (int)Math.Round(10 * s) + cornerSlideY);
                cornerHud.ShowOverlay(new Rectangle(cornerLeft, cornerTop, csz.Width, csz.Height), alpha, s);
            } else {
                cornerHud.HideOverlay();
            }

            // 4. Unified Top Pill Dock (shared by windowed and fullscreen modes)
            if (alpha > 0) {
                if (pillDock.ResizingPill) hudTimer.Interval = 10;
                Size dsz = pillDock.DesiredSize(s);
                int dockLeft = Left + (Width - dsz.Width) / 2;
                if (showCorner) {
                    int maxDockRight = cornerLeft - (int)Math.Round(6 * s);
                    if (dockLeft + dsz.Width > maxDockRight)
                        dockLeft = Math.Max(Left + (int)Math.Round(8 * s), maxDockRight - dsz.Width);
                }
                int dockSlideY = (int)Math.Round(-5f * (1f - eased) * s);
                int dockTop = Math.Max(Top, Top + (int)Math.Round(12 * s) + dockSlideY);
                pillDock.ShowOverlay(new Rectangle(dockLeft, dockTop, dsz.Width, dsz.Height), alpha, s);

                // 5. Centered Popovers below Top Pill Dock (clamped to monitor bounds / WorkingArea)
                int dockCenterX = dockLeft + dsz.Width / 2;
                int dockBottom = dockTop + dsz.Height;
                int popBaseTop = dockBottom + (int)Math.Round(8 * s);
                long popElapsed = now - popoverOpenAtMs;
                float popT = popElapsed >= PopoverAnimMs ? 1f : Math.Max(0f, popElapsed / (float)PopoverAnimMs);
                float pe = EaseOutCubic(popT);
                byte popAlpha = (byte)Math.Round(64f + (255f - 64f) * pe);
                int popSlideY = (int)Math.Round(-5f * (1f - pe) * s);
                int popTop = Math.Max(dockBottom, popBaseTop + popSlideY);

                Screen scr = Screen.FromHandle(Handle);
                Rectangle area = isFullscreen ? scr.Bounds : scr.WorkingArea;
                if (appsPopoverOpen && !stage.IsBooting) {
                    Size asz = appsPopover.DesiredSize(s);
                    int ax = Math.Max(area.Left + 6, Math.Min(area.Right - asz.Width - 6, dockCenterX - asz.Width / 2));
                    int ay = Math.Max(area.Top + 6, Math.Min(area.Bottom - asz.Height - 6, popTop));
                    appsPopover.ShowOverlay(new Rectangle(ax, ay, asz.Width, asz.Height), popAlpha, s);
                } else {
                    appsPopover.HideOverlay();
                }

                if (streamPopoverOpen && !stage.IsBooting) {
                    Size psz = streamPopover.DesiredSize(s);
                    int px = Math.Max(area.Left + 6, Math.Min(area.Right - psz.Width - 6, dockCenterX - psz.Width / 2));
                    int py = Math.Max(area.Top + 6, Math.Min(area.Bottom - psz.Height - 6, popTop));
                    streamPopover.ShowOverlay(new Rectangle(px, py, psz.Width, psz.Height), popAlpha, s);
                } else {
                    streamPopover.HideOverlay();
                }

                if (morePopoverOpen && !stage.IsBooting) {
                    Size msz = morePopover.DesiredSize(s);
                    int mx = Math.Max(area.Left + 6, Math.Min(area.Right - msz.Width - 6, dockCenterX - msz.Width / 2));
                    int my = Math.Max(area.Top + 6, Math.Min(area.Bottom - msz.Height - 6, popTop));
                    morePopover.ShowOverlay(new Rectangle(mx, my, msz.Width, msz.Height), popAlpha, s);
                } else {
                    morePopover.HideOverlay();
                }

                if (floatingDropdown.IsOpen) {
                    Win32.BringToFrontNoActivate(floatingDropdown.Handle);
                }
            } else {
                pillDock.HideOverlay();
                appsPopover.HideOverlay();
                streamPopover.HideOverlay();
                morePopover.HideOverlay();
                floatingDropdown.HideOverlay();
            }
        }

        public Bitmap CaptureCompositeBitmap(bool showHud, bool showTakeover, float? overrideScale = null)
        {
            Application.DoEvents();
            pillDock.FinishResize();
            float s = overrideScale.HasValue ? overrideScale.Value : Theme.Scale(this);
            var bmp = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppArgb);
            float? prevStageScale = stage.OverrideScale;
            stage.OverrideScale = overrideScale;
            try {
                DrawToBitmap(bmp, new Rectangle(Point.Empty, ClientSize));
            } finally {
                stage.OverrideScale = prevStageScale;
            }
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (showTakeover) {
                    using (var pen = new Pen(Theme.Accent, Math.Max(1f, s)))
                        g.DrawRectangle(pen, 0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f);
                }
                if (showHud) {
                    bool showCorner = !isFullscreen && !showTakeover && inputMode != ViewerInputMode.Takeover;
                    Size csz = showCorner ? cornerHud.DesiredSize(s) : Size.Empty;
                    int cornerLeft = ClientSize.Width - csz.Width - (int)Math.Round(10 * s);
                    if (showCorner) {
                        cornerHud.PaintComposite(g, new Point(cornerLeft, (int)Math.Round(10 * s)), csz, s);
                    }
                    Size dsz = pillDock.DesiredSize(s);
                    int dockLeft = (ClientSize.Width - dsz.Width) / 2;
                    if (showCorner) {
                        int maxDockRight = cornerLeft - (int)Math.Round(6 * s);
                        if (dockLeft + dsz.Width > maxDockRight)
                            dockLeft = Math.Max((int)Math.Round(8 * s), maxDockRight - dsz.Width);
                    }
                    Point dockOrigin = new Point(dockLeft, (int)Math.Round(12 * s));
                    pillDock.PaintComposite(g, dockOrigin, dsz, s);
                    int dockCenterX = dockOrigin.X + dsz.Width / 2;
                    int popTop = dockOrigin.Y + dsz.Height + (int)Math.Round(8 * s);
                    if (!stage.IsBooting) {
                        if (appsPopoverOpen) {
                            Size asz = appsPopover.DesiredSize(s);
                            appsPopover.PaintComposite(g, new Point(dockCenterX - asz.Width / 2, popTop), asz, s);
                        }
                        if (streamPopoverOpen) {
                            Size psz = streamPopover.DesiredSize(s);
                            streamPopover.PaintComposite(g, new Point(dockCenterX - psz.Width / 2, popTop), psz, s);
                        }
                        if (morePopoverOpen) {
                            Size msz = morePopover.DesiredSize(s);
                            morePopover.PaintComposite(g, new Point(dockCenterX - msz.Width / 2, popTop), msz, s);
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
                if (stage.IsBooting) { Raise(CancelConnectRequested); return true; }
            }
            if (keyData == Keys.F11) {
                f11Latch = true;
                ToggleFullscreen();
                return true;
            }
            if (floatingDropdown.IsOpen) {
                if (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Enter || keyData == Keys.Space || keyData == Keys.Left) {
                    bool handled = floatingDropdown.HandleKey(keyData);
                    if (keyData == Keys.Left || !floatingDropdown.IsOpen) CloseDropdown();
                    if (handled) return true;
                }
            } else if (appsPopoverOpen) {
                if (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Enter || keyData == Keys.Space) {
                    if (appsPopover.HandleKey(keyData)) return true;
                }
            } else if (morePopoverOpen) {
                if (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Right || keyData == Keys.Enter || keyData == Keys.Space) {
                    if (morePopover.HandleKey(keyData)) return true;
                }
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
            if (!connected && stage.HitsAction(e.Location)) return;
            stageDragging = true;
            stageMoved = false;
            dragCursorOrigin = Cursor.Position;
            dragFormOrigin = Location;
            stage.Capture = true;
        }

        void OnStageMouseMove(object sender, MouseEventArgs e)
        {
            if (!stageDragging) return;
            Point cur = Cursor.Position;
            int dx = cur.X - dragCursorOrigin.X, dy = cur.Y - dragCursorOrigin.Y;
            if (!stageMoved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)) {
                stageMoved = true;
                stage.Cursor = Cursors.SizeAll;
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
            stage.Capture = false;
            stage.Cursor = Cursors.Default;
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
            RECT rc = Marshal.PtrToStructure<RECT>(m.LParam);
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
                AppLog.Write("taskbar tab update failed: " + ex.Message);
            } finally {
                if (instance != null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
            }
        }

        public void ParkToTray()
        {
            if (parkedInTray) return;
            hudTimer.Stop();
            lastHudTickMs = -1;
            hudProgress = 0f;
            liftProgress = takeoverGlowProgress = 0f;
            popoverAnimating = false;
            ClosePopovers();
            HideHud();
            parkedFullscreen = isFullscreen;
            if (isFullscreen) SetFullscreen(false);
            IntPtr hwnd = Handle;
            parkedBounds = Bounds;
            savedExStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
            long toolStyle = (savedExStyle.ToInt64() | Win32.WS_EX_TOOLWINDOW) & ~(long)Win32.WS_EX_APPWINDOW;
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(toolStyle));
            SetTaskbarTab(hwnd, false);
            Win32.SetWindowPos(hwnd, Win32.HWND_BOTTOM, -16000, -16000, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
            parkedInTray = true;
            ApplyViewerInputState();
        }

        public void RestoreFromTray()
        {
            if (!Visible) Show();
            if (parkedInTray && IsHandleCreated) {
                IntPtr hwnd = Handle;
                Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, savedExStyle);
                Win32.SetWindowPos(hwnd, Win32.HWND_TOP, parkedBounds.X, parkedBounds.Y, parkedBounds.Width, parkedBounds.Height, Win32.SWP_FRAMECHANGED);
                SetTaskbarTab(hwnd, true);
                parkedInTray = false;
                ApplyViewerInputState();
                if (parkedFullscreen) SetFullscreen(true);
            } else if (WindowState == FormWindowState.Minimized) {
                WindowState = FormWindowState.Normal;
            }
            PulseHud(1800);
            if (!IsDisposed && Visible) {
                lastHudTickMs = hudClock.ElapsedMilliseconds;
                hudTimer.Start();
            }
            Activate();
            UpdateWindowChromeBorder();
            SyncHud();
        }

        protected override void WndProc(ref Message m)
        {
            if (!Preview && m.Msg == 0x0112 && (m.WParam.ToInt64() & 0xFFF0) == 0xF020) {
                Raise(MinimizeRequested);
                return;
            }
            if (m.Msg == 0x0084 && !isFullscreen && !parkedInTray) {
                int hit = HitResizeGrip(Win32.PointFromLParam(m.LParam));
                if (hit != 0) {
                    m.Result = new IntPtr(hit);
                    return;
                }
            }
            if (m.Msg == 0x02E0) { // WM_DPICHANGED
                int newDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                if (newDpi >= 96) {
                    float s = newDpi / 96f;
                    MinimumSize = ScaledMinimumSize(s, aspectRatio);
                    if (!isFullscreen && !parkedInTray && m.LParam != IntPtr.Zero) {
                        RECT suggested = Marshal.PtrToStructure<RECT>(m.LParam);
                        int w = Math.Max(MinimumSize.Width, suggested.Right - suggested.Left);
                        int h = Math.Max(MinimumSize.Height, (int)Math.Round(w / aspectRatio));
                        Bounds = new Rectangle(suggested.Left, suggested.Top, w, h);
                    }
                    SyncHud();
                    stage.Invalidate();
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
                liftShadow.Dispose();
                takeoverFrame.Dispose();
                noticeToast.Dispose();
                pillDock.Dispose();
                cornerHud.Dispose();
                appsPopover.Dispose();
                streamPopover.Dispose();
                morePopover.Dispose();
                floatingDropdown.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
