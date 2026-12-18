using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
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

    sealed partial class LauncherWindow : Form
    {
        sealed class HostEntry { public string Id, Label, ShortName; }
        enum ActivePopover { None, Apps, Stream, More }
        enum DropdownOwner { None, Host, Address, Resolution, StageResolution }

        const int PopoverAnimMs = 135, NoticeEnterMs = 120, NoticeExitMs = 200;

        bool resizingWindow;
        readonly FrameClock frames;
        readonly HudTip darkTip;
        readonly PillDockForm pillDock;
        readonly CornerHudForm cornerHud;
        readonly LiftShadowForm liftShadow = new LiftShadowForm();
        readonly TakeoverFrameForm takeoverFrame = new TakeoverFrameForm();
        readonly NoticeToastForm noticeToast = new NoticeToastForm();
        readonly AppsPopoverForm appsPopover = new AppsPopoverForm();
        readonly StreamPopoverForm streamPopover;
        readonly MorePopoverForm morePopover = new MorePopoverForm();
        readonly DropdownForm floatingDropdown = new DropdownForm();
        readonly HudForm[] overlays;

        // Accessible backing controls preserved for UI automation, screen readers, and LauncherTests
        readonly Font baseFont, pairingFont;
        readonly Label hostTitle;
        readonly AnnexButton desktop, startHost, settings, shutdown, copyAddress, copySettings, pairingToggle;
        readonly TextBox address, settingsAddress;
        readonly PairingSteps pairingHelp;

        readonly StagePanel stage;
        readonly Timer hudTimer = new Timer { Interval = 10 };
        readonly Stopwatch hudClock = Stopwatch.StartNew();
        readonly List<HostEntry> hostEntries = new List<HostEntry>();

        HostSnapshot host = new HostSnapshot(HostState.Waiting, "Start the Annex desktop to check its streaming host.", 0);
        ViewerInputMode inputMode = ViewerInputMode.ViewOnly;
        ActivePopover activePopover = ActivePopover.None;
        DropdownOwner dropdownOwner = DropdownOwner.None;
        bool connected, connecting, busy, ending, signingOut, showPairingHelp, setupReady = true, detachedSession;
        bool hasSelection, localOnlyHost = true, parkedInTray, parkedFullscreen, isFullscreen, pinnedOnTop;
        bool chromeRevealed = Theme.HighContrast;
        bool f11Latch, mouseLatch, stageDragging, stageMoved, noticeEnterSettled = true, popoverAnimating, nudgeActive;
        long releaseHeldSince = -1, lastHudTickMs = -1, revealUntilMs, noticeShownAtMs, noticeUntilMs, popoverOpenAtMs, nudgeStartMs, lastNudgeHitMs;
        Point dragCursorOrigin, dragFormOrigin;
        float hudProgress, takeoverGlowProgress, liftProgress;
        int nudgeHitCount, desktopWidth = 1280, desktopHeight = 720, desktopScale;
        double aspectRatio = 16.0 / 9.0;
        ResolutionPreset[] resolutionOptions = ResolutionPresets.Defaults();
        Rectangle parkedBounds, windowedBounds;
        IntPtr savedExStyle;
        string selectedHostId = HostSelection.NoneId, hostName = "host", customStageSubtitle = "";
        Control viewer;
        bool viewerRevealed;
        DesktopTransition focus;
        internal bool Revealing => focus != null;

        public event EventHandler StartDesktopRequested, CancelStartRequested, StartHostRequested, StopHostRequested, SettingsRequested, ShutdownRequested, TroubleshootRequested, MinimizeRequested;
        public event EventHandler RefreshHostsRequested, BrowseHostRequested, OpenAppRequested, QuickAppsRequested;
        public event EventHandler CustomResolutionRequested, EditResolutionsRequested;
        public event Action<string> HostSelected, InstallRequested, QuickAppLaunchRequested;
        public event Action<ResolutionPreset> ResolutionSelected;
        public event Action<bool> InputModeChanged;

        public ViewerInputMode InputMode => inputMode;
        internal bool CameraLocked { get; set; }
        public bool IsFullscreen => isFullscreen;
        public bool PinnedOnTop => pinnedOnTop;
        public bool LocalOnlyHost => localOnlyHost;
        public bool ParkedInTray => parkedInTray;
        internal bool DockShowsPrimary => pillDock.HasVisiblePrimary;
        internal Rectangle CornerHudBounds => cornerHud.ContentBounds;
        internal bool CornerHudVisible => cornerHud.Visible;
        internal bool PillDockVisible => pillDock.Visible;
        internal Rectangle PillDockBounds => pillDock.ContentBounds;
        internal bool MorePopoverVisible => morePopover.Visible;
        internal Rectangle MorePopoverBounds => morePopover.ContentBounds;
        internal int QuickAppCount => appsPopover.DisplayedCount;
        internal bool HudTimerRunning => hudTimer.Enabled;
        internal bool StageIsBooting => stage.IsBooting;
        internal string StageTitleText => stage.StageTitle;
        internal string StageSubtitleText => stage.StageSubtitle;
        bool AnyPopoverOpen => activePopover != ActivePopover.None || floatingDropdown.IsOpen;

        public LauncherWindow()
        {
            frames = new FrameClock(this, AdvanceFrame);
            darkTip = new HudTip(frames);
            Text = "Annex";
            AutoScaleMode = AutoScaleMode.None;
            baseFont = new Font("Segoe UI", 9.5f);
            Font = baseFont;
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

            stage = new StagePanel(this, pt => (!isFullscreen && !parkedInTray) ? HitResizeGrip(pt) : 0) {
                Name = "DesktopWorkspace",
                AccessibleName = "Annex desktop workspace",
                Dock = DockStyle.Fill,
                BackColor = Theme.HighContrast ? SystemColors.Window : Color.FromArgb(11, 14, 20),
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            stage.ClientSizeChanged += delegate { LayoutViewer(); };
            stage.ResolutionClicked += delegate { OpenResolutionDropdown(fromStage: true); };
            stage.StageActionClicked += delegate {
                ClosePopovers();
                if (stage.CanCancel) Raise(CancelStartRequested);
                else if (!stage.IsBooting) Raise(setupReady ? StartDesktopRequested : TroubleshootRequested);
            };
            stage.MouseDown += OnStageMouseDown;
            stage.MouseMove += OnStageMouseMove;
            stage.MouseUp += OnStageMouseUp;
            Controls.Add(stage);

            var proxyHost = new Panel { Size = new Size(520, 320), Location = new Point(-4000, -4000), TabStop = false };
            Controls.Add(proxyHost);

            pillDock = new PillDockForm(darkTip, proxyHost, OnPrimaryHudClick,
                (s, e) => TogglePopover(ActivePopover.Apps),
                (s, e) => TogglePopover(ActivePopover.Stream),
                (s, e) => TogglePopover(ActivePopover.More),
                (s, e) => { ClosePopovers(); ToggleFullscreen(); });

            cornerHud = new CornerHudForm(darkTip, proxyHost,
                (s, e) => SetPinnedOnTop(!pinnedOnTop),
                (s, e) => { ClosePopovers(); Raise(MinimizeRequested); },
                (s, e) => { ClosePopovers(); Close(); });

            appsPopover.AppLaunched += id => { ClosePopovers(); QuickAppLaunchRequested?.Invoke(id); };
            appsPopover.BrowseAllClicked += delegate { ClosePopovers(); Raise(OpenAppRequested); };

            streamPopover = new StreamPopoverForm(darkTip);
            streamPopover.AddressMenuClicked += delegate { ToggleAddressMenu(); };
            streamPopover.SelectorClicked += delegate { ToggleHostDropdown(); };
            streamPopover.CopyAddressClicked += delegate { CopyClientAddress(false); };
            streamPopover.PrimaryActionClicked += delegate { OnHostPrimaryAction(); };
            streamPopover.OpenWebClicked += delegate { Raise(SettingsRequested); };

            morePopover.FullscreenClicked += delegate { ClosePopovers(); ToggleFullscreen(); };
            morePopover.ResolutionMenuRequested += delegate { OpenResolutionDropdown(); };
            morePopover.TroubleshootClicked += delegate { ClosePopovers(); Raise(TroubleshootRequested); };
            morePopover.ShutdownClicked += delegate { ClosePopovers(); Raise(ShutdownRequested); };

            hostTitle = new Label { Text = "Waiting for desktop" };
            desktop = HudForm.MakeProxy("Start desktop", (s, e) => Raise(StartDesktopRequested));
            startHost = HudForm.MakeProxy("Start Sunshine", (s, e) => Raise(StartHostRequested));
            settings = HudForm.MakeProxy("Open Sunshine settings", (s, e) => Raise(SettingsRequested));
            shutdown = HudForm.MakeProxy("Shutdown", (s, e) => Raise(ShutdownRequested));
            address = new TextBox { ReadOnly = true, Text = "Available when host is running", AccessibleName = "Client pairing address" };
            copyAddress = HudForm.MakeProxy("Copy address", (s, e) => CopyClientAddress(true));
            settingsAddress = new TextBox { ReadOnly = true, Text = "Available when Sunshine is running", AccessibleName = "Sunshine web UI URL" };
            copySettings = HudForm.MakeProxy("Copy settings URL", (s, e) => {
                string url = LauncherPolicy.SettingsUrl(host);
                if (!connected || url == null) return;
                try { Clipboard.SetText(url); ShowToast(ToastKind.Confirmation, "Host web UI URL copied."); }
                catch (Exception) { ShowToast(ToastKind.Error, "Could not copy the host URL."); }
            });
            pairingFont = new Font("Segoe UI", 8.8f);
            pairingHelp = new PairingSteps { Width = 500, Visible = false, Font = pairingFont };
            pairingToggle = HudForm.MakeProxy("Show pairing steps", null);
            pairingToggle.Name = "PairingSteps";
            pairingToggle.Click += delegate {
                showPairingHelp = !showPairingHelp;
                pairingHelp.Visible = showPairingHelp;
                pairingToggle.Text = pairingToggle.AccessibleName = showPairingHelp ? "Hide pairing steps" : "Show pairing steps";
            };

            proxyHost.Controls.AddRange(new Control[] {
                hostTitle, desktop, startHost, settings, shutdown, address, copyAddress, settingsAddress, copySettings, pairingToggle, pairingHelp
            });

            overlays = new HudForm[] { liftShadow, takeoverFrame, noticeToast, pillDock, cornerHud, appsPopover, streamPopover, morePopover, floatingDropdown };
            foreach (HudForm overlay in overlays) AddOwnedForm(overlay);

            Shown += delegate {
                PulseHud(2200);
                mouseLatch = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
                lastHudTickMs = hudClock.ElapsedMilliseconds;
                hudTimer.Start();
                SyncHud();
            };
            Move += delegate { EndFocus(); SyncHud(); };
            ResizeBegin += delegate { stage.BeginResize(); resizingWindow = true; takeoverFrame.HideOverlay(); liftShadow.HideOverlay(); };
            ResizeEnd += delegate { stage.EndResize(); resizingWindow = false; if (!IsDisposed && Visible) SyncHud(); };
            Resize += delegate {
                EndFocus();
                LayoutViewer();
                SyncHud();
            };
            Activated += delegate {
                PulseHud(1200);
                SyncHud();
                if (connected && inputMode == ViewerInputMode.Takeover && viewer != null && viewer.Visible && !AnyPopoverOpen)
                    FocusViewer();
            };
            Deactivate += delegate { OnLauncherDeactivate(); };
            FormClosing += delegate { HideHudForExit(); };
            hudTimer.Tick += delegate {
                PollGlobalInput();
                frames.Poll();
                if (ambient != null && Visible && !parkedInTray && WindowState != FormWindowState.Minimized &&
                    (focus == null || focus is ResolutionTransition) && IsProcessForeground()) ambient.Tick(hudClock.ElapsedMilliseconds);
            };

            SetDisplayResolution(1280, 720);
            SetHost(host);
            UpdateActions();
        }

        void FocusViewer()
        {
            if (viewer is RdpBox rdpBox) rdpBox.FocusInput();
            else viewer?.Focus();
        }

        public void SetResolutionOptions(ResolutionPreset[] options)
        {
            resolutionOptions = (options != null && options.Length > 0) ? options : ResolutionPresets.Defaults();
            UpdateActions();
            RefreshOpenResolutions();
        }

        static Size ScaledMinimumSize(float scale, double ratio)
        {
            float s = scale > 0.25f ? scale : 1f;
            double r = ratio > 0.1 ? ratio : (16.0 / 9.0);
            int baseMinW = Math.Max(r < 1.0 ? 260 : 384, Theme.Px(r < 1.0 ? 260 : 384, s));
            int baseMinH = Math.Max(216, Theme.Px(216, s));
            int w = baseMinW, h = (int)Math.Round(w / r);
            if (h < baseMinH) { h = baseMinH; w = (int)Math.Round(h * r); }
            return new Size(Math.Max(baseMinW, w), Math.Max(baseMinH, h));
        }

        static Size FitSizeToAspect(double area, double ratio, Size min, Rectangle work, double workFraction)
        {
            double r = ratio > 0.1 ? ratio : (16.0 / 9.0);
            int w = (int)Math.Round(Math.Sqrt(area * r)), h = (int)Math.Round(w / r);
            if (work.Width > 0 && work.Height > 0) {
                int maxW = Math.Max(min.Width, (int)(work.Width * workFraction)), maxH = Math.Max(min.Height, (int)(work.Height * workFraction));
                if (w > maxW) { w = maxW; h = (int)Math.Round(w / r); }
                if (h > maxH) { h = maxH; w = (int)Math.Round(h * r); }
            }
            if (w < min.Width) { w = min.Width; h = (int)Math.Round(w / r); }
            if (h < min.Height) { h = min.Height; w = (int)Math.Round(h * r); }
            return new Size(Math.Max(min.Width, w), Math.Max(min.Height, h));
        }

        static Size ScaledInitialSize(float scale, double ratio)
        {
            float s = scale > 0.25f ? scale : 1f;
            Rectangle work = Rectangle.Empty;
            try { work = Screen.FromPoint(Cursor.Position).WorkingArea; } catch { }
            return FitSizeToAspect(832.0 * 468.0 * s * s, ratio, ScaledMinimumSize(s, ratio), work, 0.85);
        }

        static Rectangle FitBoundsToAspect(Rectangle current, double ratio, Size minSize, Rectangle work)
        {
            double area = Math.Max((double)minSize.Width * minSize.Height, (double)current.Width * current.Height);
            Size sz = FitSizeToAspect(area, ratio, minSize, work, 0.90);
            int x = current.Left + (current.Width - sz.Width) / 2, y = current.Top + (current.Height - sz.Height) / 2;
            if (work.Width > 0 && work.Height > 0) {
                x = Math.Max(work.Left, Math.Min(work.Right - sz.Width, x));
                y = Math.Max(work.Top, Math.Min(work.Bottom - sz.Height, y));
            }
            return new Rectangle(x, y, sz.Width, sz.Height);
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

        void Raise(EventHandler action) => action?.Invoke(this, EventArgs.Empty);

        void CloseDropdown()
        {
            if (dropdownOwner == DropdownOwner.None && !floatingDropdown.IsOpen) return;
            dropdownOwner = DropdownOwner.None;
            streamPopover.DropdownOpen = false;
            morePopover.ResolutionMenuOpen = false;
            stage.ResolutionMenuOpen = false;
            floatingDropdown.HideOverlay();
        }

        public void ClosePopovers()
        {
            bool changed = AnyPopoverOpen || dropdownOwner != DropdownOwner.None;
            activePopover = ActivePopover.None;
            popoverAnimating = false;
            CloseDropdown();
            if (changed) { UpdateActions(); SyncHud(); }
        }

        void TogglePopover(ActivePopover kind)
        {
            if (kind == ActivePopover.Apps && (!connected || busy || ending)) return;
            activePopover = activePopover == kind ? ActivePopover.None : kind;
            CloseDropdown();
            popoverAnimating = activePopover != ActivePopover.None;
            if (popoverAnimating) {
                popoverAnimating = HudMotion.Enabled;
                if (popoverAnimating) frames.Request();
                popoverOpenAtMs = hudClock.ElapsedMilliseconds - (popoverAnimating ? 0 : PopoverAnimMs);
                if (activePopover == ActivePopover.Apps) Raise(QuickAppsRequested);
                if (activePopover == ActivePopover.Stream) RefreshAddresses();
            }
            UpdateActions();
            SyncHud();
        }

        void ToggleHostDropdown()
        {
            if (dropdownOwner == DropdownOwner.Host && floatingDropdown.IsOpen) { CloseDropdown(); return; }
            CloseDropdown();
            Action<Action> pickHost = act => { dropdownOwner = DropdownOwner.None; streamPopover.DropdownOpen = false; act(); };
            var items = new List<DropdownEntry> {
                new DropdownEntry { Label = "No host (Local desktop only)", Checked = localOnlyHost, OnClick = () => pickHost(() => SelectHostOption(HostSelection.NoneId)) }
            };
            foreach (HostEntry entry in hostEntries) {
                HostEntry captured = entry;
                items.Add(new DropdownEntry { Label = captured.Label, Checked = !localOnlyHost && selectedHostId == captured.Id, OnClick = () => pickHost(() => SelectHostOption(captured.Id)) });
            }
            bool canManage = connected && !busy && !ending;
            items.Add(new DropdownEntry { Label = "Refresh hosts", SeparatorBefore = true, Enabled = canManage, OnClick = () => pickHost(() => Raise(RefreshHostsRequested)) });
            items.Add(new DropdownEntry { Label = "Browse host executable...", Enabled = canManage, OnClick = () => { ClosePopovers(); Raise(BrowseHostRequested); } });
            items.Add(new DropdownEntry { Label = "Install Sunshine...", OnClick = () => { ClosePopovers(); InstallRequested?.Invoke("Sunshine"); } });
            items.Add(new DropdownEntry { Label = "Get Apollo...", OnClick = () => { ClosePopovers(); InstallRequested?.Invoke("Apollo"); } });
            if (!localOnlyHost)
                items.Add(new DropdownEntry { Label = "Pairing instructions...", SeparatorBefore = true, OnClick = () => { ClosePopovers(); AnnexDialog.ShowPairing(this, "Moonlight Pairing Steps", pairingHelp.Text); } });
            dropdownOwner = DropdownOwner.Host;
            streamPopover.DropdownOpen = true;
            floatingDropdown.Open(items, streamPopover.SelectorBoundsScreen(), false, 258f, Theme.Scale(this));
        }

        void OpenResolutionDropdown(bool fromStage = false)
        {
            if (fromStage) {
                bool wasOpen = dropdownOwner == DropdownOwner.StageResolution;
                ClosePopovers();
                if (wasOpen) return;
            } else {
                if (activePopover != ActivePopover.More || (dropdownOwner == DropdownOwner.Resolution && floatingDropdown.IsOpen)) return;
                CloseDropdown();
            }
            ShowResolutionDropdown(fromStage);
        }

        void RefreshOpenResolutions()
        {
            if (floatingDropdown.IsOpen && (dropdownOwner == DropdownOwner.Resolution || dropdownOwner == DropdownOwner.StageResolution))
                ShowResolutionDropdown(dropdownOwner == DropdownOwner.StageResolution);
        }

        void ShowResolutionDropdown(bool fromStage)
        {
            ResolutionPreset[] list = resolutionOptions ?? ResolutionPresets.Defaults();
            var items = new List<DropdownEntry>();
            ResolutionPreset active = ActiveResolution;
            UpdateMorePopover();
            foreach (ResolutionPreset opt in list) {
                if (opt == null || opt.Width < 200 || opt.Height < 200) continue;
                items.Add(new DropdownEntry {
                    Label = opt.Label,
                    Meta = opt.DisplayTag,
                    Checked = opt == active,
                    OnClick = () => { ClosePopovers(); ResolutionSelected?.Invoke(opt); }
                });
            }
            items.Add(new DropdownEntry { Label = "Custom...", SeparatorBefore = items.Count > 0, OnClick = () => { ClosePopovers(); Raise(CustomResolutionRequested); } });
            items.Add(new DropdownEntry { Label = "Edit presets...", OnClick = () => { ClosePopovers(); Raise(EditResolutionsRequested); } });
            dropdownOwner = fromStage ? DropdownOwner.StageResolution : DropdownOwner.Resolution;
            morePopover.ResolutionMenuOpen = !fromStage;
            stage.ResolutionMenuOpen = fromStage;
            Rectangle anchor = fromStage ? stage.ResolutionBoundsScreen : morePopover.ResolutionRowBoundsScreen();
            floatingDropdown.Open(items, anchor, !fromStage, 192f, Theme.Scale(this), center: fromStage);
        }

        void SelectHostOption(string id)
        {
            localOnlyHost = id == HostSelection.NoneId;
            hasSelection = !localOnlyHost;
            selectedHostId = id;
            if (!localOnlyHost) {
                foreach (HostEntry entry in hostEntries) if (entry.Id == id) hostName = entry.ShortName;
            }
            UpdateActions();
            SyncHud();
            HostSelected?.Invoke(id);
        }

        void CopyClientAddress(bool showSuccessToast = true)
        {
            if (!copyAddress.Enabled) return;
            try {
                Clipboard.SetText(address.Text);
                streamPopover.FlashCopied();
                if (showSuccessToast) ShowToast(ToastKind.Confirmation, "Pairing address copied.");
            } catch (Exception) { ShowToast(ToastKind.Error, "Could not copy the pairing address."); }
        }

        void OnHostPrimaryAction()
        {
            if (localOnlyHost || busy || ending) return;
            if (host.State == HostState.Missing) { ClosePopovers(); InstallRequested?.Invoke("Sunshine"); }
            else if (host.State == HostState.Running) Raise(StopHostRequested);
            else if (LauncherPolicy.CanStartHost(host, connected)) Raise(StartHostRequested);
        }

        void OnPrimaryHudClick(object sender, EventArgs e)
        {
            ClosePopovers();
            if (!setupReady) Raise(TroubleshootRequested);
            else if (!connected) Raise(StartDesktopRequested);
            else ToggleTakeover();
        }

        public void ToggleTakeover() => SetInputMode(inputMode == ViewerInputMode.Takeover ? ViewerInputMode.ViewOnly : ViewerInputMode.Takeover);

        public void SetInputMode(ViewerInputMode mode)
        {
            if (mode == ViewerInputMode.Takeover && (!connected || ending || parkedInTray)) mode = ViewerInputMode.ViewOnly;
            if (inputMode == mode) { ApplyViewerInputState(); return; }
            EndFocus();
            inputMode = mode;
            ApplyViewerInputState();
            if (inputMode == ViewerInputMode.Takeover) {
                ClosePopovers();
                ClearTakeoverNudge(true);
                Activate();
                if (viewer != null && viewer.Visible) FocusViewer();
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
            if (isFullscreen) Win32.HideBorderColor(Handle);
            else if (connected && inputMode == ViewerInputMode.Takeover) Win32.SetBorderColor(Handle, Theme.Accent);
            else Win32.ResetBorderColor(Handle);
        }

        void ApplyViewerInputState()
        {
            bool allowInput = connected && inputMode == ViewerInputMode.Takeover && !parkedInTray;
            if (viewer is RdpBox rdpBox) rdpBox.SetInputEnabled(allowInput);
            else if (viewer != null && viewer.Enabled != allowInput) viewer.Enabled = allowInput;
            InputModeChanged?.Invoke(allowInput);
        }

        public void SetPinnedOnTop(bool value)
        {
            if (pinnedOnTop == value) return;
            pinnedOnTop = TopMost = cornerHud.Pinned = value;
            if (value) foreach (HudForm overlay in overlays) overlay.RaiseOverlay();
            SyncHud();
        }

        public void ToggleFullscreen() => SetFullscreen(!isFullscreen);

        public void SetFullscreen(bool value)
        {
            if (isFullscreen == value || parkedInTray) return;
            ClosePopovers();
            isFullscreen = value;
            if (isFullscreen) {
                windowedBounds = Bounds;
                liftProgress = takeoverGlowProgress = 0f;
                if (IsHandleCreated && !Theme.HighContrast) Win32.SetCornerPreference(Handle, false);
                Bounds = (IsHandleCreated ? Screen.FromHandle(Handle) : Screen.PrimaryScreen).Bounds;
            } else {
                if (IsHandleCreated && !Theme.HighContrast) Win32.SetCornerPreference(Handle, true);
                if (windowedBounds.Width >= MinimumSize.Width && windowedBounds.Height >= MinimumSize.Height) Bounds = windowedBounds;
            }
            LayoutViewer();
            UpdateWindowChromeBorder();
            PulseHud(1600);
            UpdateActions();
            SyncHud();
        }

        public void RemoteDesktopResized(int width, int height) =>
            (focus as ResolutionTransition)?.Resized(width, height);

        public void ChangeLiveResolution(DisplaySettings display, Func<Bitmap> capture)
        {
            // Cover the destination before the window resize can repaint ActiveX.
            Rectangle target = DisplayBounds(display.AspectRatio);
            var transition = PrepareResolutionTransition(display, target, capture);
            EndFocus();
            try {
                SetDisplayResolution(display.Width, display.Height, display.Scale);
                if (transition != null && viewerRevealed && target == stage.RectangleToScreen(stage.ClientRectangle)) {
                    if (isFullscreen) transition.SetDestination(viewer.Bounds, ambient);
                    focus = transition;
                }
            } finally {
                if (transition != focus) transition?.Dispose();
            }
        }

        ResolutionTransition PrepareResolutionTransition(DisplaySettings display, Rectangle target, Func<Bitmap> capture)
        {
            if (!connected || !viewerRevealed || !Visible || parkedInTray || !chromeRevealed
                || WindowState == FormWindowState.Minimized || !HudMotion.Enabled || !hudTimer.Enabled) return null;
            ResolutionTransition transition = null;
            try {
                using (Bitmap previous = capture()) {
                    if (previous == null) return null;
                    using (Bitmap soft = RdpBox.SoftenFocusFrame(previous)) {
                        if (soft == null || !viewerRevealed) return null;
                        bool resize = desktopWidth != display.Width || desktopHeight != display.Height;
                        transition = new ResolutionTransition(this, target, new Size(display.Width, display.Height), resize, capture, RdpBox.SoftenFocusFrame);
                        Rectangle destination = isFullscreen ? FitViewport(target.Size, display.AspectRatio) : Rectangle.Empty;
                        transition.Start(previous, soft, isFullscreen ? viewer.Bounds : Rectangle.Empty, destination, ambient);
                        foreach (HudForm overlay in overlays) overlay.RaiseOverlay();
                        return transition;
                    }
                }
            } catch (Exception ex) {
                transition?.Dispose();
                AppLog.Write("resolution transition unavailable: " + ex.Message);
                return null;
            }
        }

        Rectangle DisplayBounds(double ratio)
        {
            if (isFullscreen || parkedInTray || WindowState != FormWindowState.Normal || Math.Abs(ratio - aspectRatio) <= 0.001)
                return Bounds;
            return FitBoundsToAspect(Bounds, ratio, ScaledMinimumSize(Theme.Scale(this), ratio), Screen.FromControl(this).WorkingArea);
        }

        public void SetDisplayResolution(int width, int height, int scale = DisplaySettings.AutoScale)
        {
            if (width >= 200 && height >= 200) {
                double prevRatio = aspectRatio;
                Rectangle target = DisplayBounds((double)width / height);
                desktopWidth = width; desktopHeight = height; desktopScale = scale; aspectRatio = (double)width / height;
                if (Math.Abs(aspectRatio - prevRatio) > 0.001) {
                    float s = Theme.Scale(this);
                    Size min = MinimumSize = ScaledMinimumSize(s, aspectRatio);
                    if (!IsHandleCreated || !Visible) ClientSize = ScaledInitialSize(s, aspectRatio);
                    else if (isFullscreen) {
                        if (windowedBounds.Width > 0 && windowedBounds.Height > 0)
                            windowedBounds = FitBoundsToAspect(windowedBounds, aspectRatio, min, Screen.FromRectangle(windowedBounds).WorkingArea);
                    } else if (!parkedInTray && WindowState == FormWindowState.Normal) {
                        Bounds = target;
                        SyncHud();
                    }
                }
            }
            LayoutViewer();
            UpdateActions();
            RefreshOpenResolutions();
        }

        string SelectedProfileLabel()
        {
            if (localOnlyHost) return "No host (Local desktop only)";
            foreach (HostEntry entry in hostEntries) if (entry.Id == selectedHostId) return entry.Label;
            if (!string.IsNullOrEmpty(hostName) && hostName != "host") return hostName + " Portable";
            return hostEntries.Count > 0 ? hostEntries[0].Label : "No host (Local desktop only)";
        }

        void SyncStreamPopoverState()
        {
            (string statusWord, Color statusColor) = localOnlyHost ? ("Disabled", Theme.Faint) : host.State switch {
                HostState.Running => ("Running", Theme.Good),
                HostState.Starting => ("Starting", Theme.Warn),
                HostState.Checking => ("Checking", Theme.Warn),
                HostState.Stopped => ("Stopped", Theme.Muted),
                HostState.Missing => ("Not installed", Theme.Muted),
                HostState.Unavailable => ("Unavailable", Theme.Bad),
                HostState.Error => ("Error", Theme.Bad),
                _ => (connected ? "Ready" : "Offline", Theme.Faint)
            };
            bool validPort = HostConfiguration.IsValidPort(host.BasePort);
            string addrDisplay = !validPort ? "Port assigned on start" : ResolvingAddress ? "Finding addresses..."
                : ClientAddress.Format(selectedAddress.Host, host.BasePort);
            bool webOk = connected && !busy && !ending && LauncherPolicy.SettingsUrl(host) != null;

            (string primaryLabel, bool primaryOk) = host.State switch {
                HostState.Running => ("Stop Host", connected && !busy && !ending),
                HostState.Starting => ("Starting...", false),
                HostState.Checking => ("Checking...", false),
                HostState.Missing => ("Install Sunshine", !busy && !ending),
                _ => !connected ? ("Start desktop first", false) : ("Start Host", hasSelection && !busy && !ending && LauncherPolicy.CanStartHost(host, connected))
            };
            int webPort = validPort && host.BasePort < 65535 ? host.BasePort + 1 : 0;
            streamPopover.Configure(statusWord, statusColor, SelectedProfileLabel(), localOnlyHost,
                addrDisplay, copyAddress.Enabled, primaryLabel, primaryOk, host.State == HostState.Running, webOk, webPort);
        }

        ResolutionPreset ActiveResolution => ResolutionPresets.FindActive(resolutionOptions, desktopWidth, desktopHeight, desktopScale);

        string ResolutionName => ActiveResolution?.DisplayTag ?? (desktopWidth + "×" + desktopHeight);

        void UpdateMorePopover() =>
            morePopover.Configure(ResolutionName,
                (connected || detachedSession) && !ending, connected, isFullscreen);

        void UpdateActions()
        {
            if (!connected && inputMode == ViewerInputMode.Takeover) { inputMode = ViewerInputMode.ViewOnly; ApplyViewerInputState(); }
            desktop.Enabled = setupReady && !ending;
            desktop.Text = desktop.AccessibleName = connected ? "Show desktop" : detachedSession ? "Resume desktop" : "Start desktop";
            shutdown.Enabled = (connected || detachedSession) && !ending;

            bool showHost = !localOnlyHost;
            startHost.Visible = showHost && hasSelection && host.State != HostState.Running && host.State != HostState.Waiting && host.State != HostState.Checking;
            startHost.Enabled = showHost && hasSelection && !busy && !ending && LauncherPolicy.CanStartHost(host, connected);
            settings.Visible = showHost && host.State == HostState.Running;
            settings.Enabled = showHost && connected && !busy && !ending && LauncherPolicy.SettingsUrl(host) != null;
            copyAddress.Enabled = !ResolvingAddress && showHost && connected && !ending && host.State == HostState.Running && HostConfiguration.IsValidPort(host.BasePort);
            copySettings.Enabled = showHost && connected && !ending && LauncherPolicy.SettingsUrl(host) != null;

            bool hostRunning = showHost && host.State == HostState.Running;
            bool isBooting = ending || signingOut || connecting || (connected && viewer != null && !viewerRevealed);
            if (!connected && activePopover == ActivePopover.Apps) activePopover = ActivePopover.None;
            cornerHud.Glass = connected && !isBooting;
            pillDock.Configure(connected && !isBooting, setupReady, busy, ending, inputMode,
                hostRunning, activePopover == ActivePopover.Apps, activePopover == ActivePopover.Stream, activePopover == ActivePopover.More, isFullscreen);
            UpdateMorePopover();
            SyncStreamPopoverState();

            stage.IsBooting = isBooting;
            stage.CanCancel = isBooting && !connected && !ending && !signingOut;
            stage.ShowResolution = false;
            if (isBooting) {
                stage.StageTitle = (ending || signingOut) ? "Signing out Annex desktop" : "Opening Annex desktop";
                stage.ShowResolution = !ending && !signingOut;
                stage.StageSubtitle = ResolutionName;
                // Keep Resume active until the first frame is visible.
                bool resuming = detachedSession || (connected && stage.Action == StageAction.Resuming);
                stage.Action = !stage.ShowResolution ? StageAction.None : resuming ? StageAction.Resuming : StageAction.Starting;
            } else if (!connected) {
                bool defaultTitle = string.IsNullOrEmpty(stage.StageTitle)
                    || stage.StageTitle == "Opening Annex desktop" || stage.StageTitle == "Signing out Annex desktop" || stage.StageTitle == "Desktop setup";
                if (defaultTitle) stage.StageTitle = setupReady ? "" : "Desktop setup";
                stage.ShowResolution = setupReady && string.IsNullOrEmpty(customStageSubtitle);
                stage.StageSubtitle = !string.IsNullOrEmpty(customStageSubtitle) ? customStageSubtitle
                    : setupReady ? ResolutionName : StagePanel.SetupSubtitle;
                stage.Action = !setupReady ? StageAction.Troubleshoot : detachedSession ? StageAction.Resume : StageAction.Start;
            } else stage.Action = StageAction.None;
            if ((isBooting || !stage.ShowResolution) && dropdownOwner == DropdownOwner.StageResolution) CloseDropdown();
            UpdateAmbient();
            stage.Invalidate();
            if (IsHandleCreated && Visible) SyncHud();
        }

        public void SetBusy(bool value) { busy = value; UpdateActions(); }
        public void SetEnding(bool value) { ending = value; if (value) SetInputMode(ViewerInputMode.ViewOnly); else signingOut = false; UpdateActions(); }
        public void SetDetachedSession(bool value) { if (detachedSession == value) return; detachedSession = value; UpdateActions(); }
        public void SetBackdrop(byte[] data) => stage.LoadBackdrop(data);

        public void SetQuickApps(AgentApp[] apps, string statusMessage)
        {
            QuickAppEntry[] entries = apps == null ? null : Array.ConvertAll(apps, a => a == null ? null : new QuickAppEntry { Id = a.Id, Name = a.Name, Path = a.Path ?? "" });
            appsPopover.Configure(entries, statusMessage);
            if (activePopover == ActivePopover.Apps && IsHandleCreated && Visible) SyncHud();
        }

        public void ShowToast(ToastKind kind, string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            noticeToast.Configure(message, kind);
            noticeShownAtMs = hudClock.ElapsedMilliseconds;
            noticeUntilMs = noticeShownAtMs + (kind == ToastKind.Confirmation ? 1800 : 3800);
            noticeEnterSettled = false;
            frames.Request();
            if (IsHandleCreated && Visible) SyncHud();
        }

        public void SetSession(string title, bool isConnected, bool ready)
        {
            string safeTitle = title ?? "";
            if (!isConnected) EndFocus();
            connected = isConnected; setupReady = ready;
            bool titleSigningOut = safeTitle.StartsWith("Signing out", StringComparison.OrdinalIgnoreCase);
            connecting = !isConnected && (safeTitle.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase)
                || safeTitle.StartsWith("Reconnecting", StringComparison.OrdinalIgnoreCase) || titleSigningOut);
            if (titleSigningOut) signingOut = true;
            else if (isConnected || !ending) signingOut = false;
            if (!isConnected && !connecting && !ending && !signingOut) {
                stage.StageTitle = ready ? "" : "Desktop setup";
                customStageSubtitle = "";
            }
            ApplyViewerInputState();
            UpdateActions();
        }

        public void SetHost(HostSnapshot value)
        {
            host = value;
            hostTitle.Text = localOnlyHost ? "Local desktop only" : value.State switch {
                HostState.Running => hostName + " running",
                HostState.Stopped => hostName + " is off",
                HostState.Missing => "No host detected",
                HostState.Unavailable => "Helper unavailable",
                HostState.Starting => "Starting " + hostName,
                HostState.Checking => "Checking " + hostName,
                HostState.Error => "Needs attention",
                HostState.Unknown => "Status unknown",
                _ => "Waiting for desktop"
            };
            address.Text = ResolvingAddress ? "" : value.State == HostState.Running && HostConfiguration.IsValidPort(value.BasePort)
                ? ClientAddress.Format(selectedAddress.Host, value.BasePort) : "Available when host is running";
            settingsAddress.Text = LauncherPolicy.SettingsUrl(value) ?? "Available when host is running";
            pairingHelp.Text = LauncherPolicy.PairingInstructions(ResolvingAddress ? null : selectedAddress.Host, value, hostName == "No host" ? "Sunshine" : hostName);
            UpdateActions();
        }

        public void SetDiscovery(AgentReply reply)
        {
            hostEntries.Clear();
            foreach (AgentHost item in reply.Hosts ?? Array.Empty<AgentHost>()) {
                if (item.Name == "VibePollo" && item.Id != reply.SelectionId) continue;
                hostEntries.Add(new HostEntry { Id = item.Id, Label = FormatHostEntryLabel(item.Name, item.Path), ShortName = item.Name });
            }
            if (reply.SelectionId == HostSelection.NoneId) {
                localOnlyHost = true; hasSelection = false; selectedHostId = HostSelection.NoneId; hostName = "No host";
            } else if (!string.IsNullOrEmpty(reply.SelectionId)) {
                localOnlyHost = false; hasSelection = true; selectedHostId = reply.SelectionId; hostName = "host";
                foreach (HostEntry entry in hostEntries) if (entry.Id == reply.SelectionId) hostName = entry.ShortName;
            } else {
                localOnlyHost = false; hasSelection = false; selectedHostId = "";
                hostName = hostEntries.Count == 1 ? hostEntries[0].ShortName : "host";
            }
            string targetName = localOnlyHost || hostName == "No host" ? "host" : hostName;
            startHost.Text = startHost.AccessibleName = "Start " + targetName;
            settings.Text = settings.AccessibleName = "Open " + targetName + " settings";
            settingsAddress.AccessibleName = targetName == "host" ? "Host web UI URL" : targetName + " web UI URL";
            SetHost(reply.Status);
        }

        public void ShowGuidance(string title, string body)
        {
            string safeTitle = (title ?? "").Trim();
            bool isSigningOut = safeTitle.StartsWith("Signing out", StringComparison.OrdinalIgnoreCase);
            bool isBusyTitle = isSigningOut || safeTitle.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase)
                || safeTitle.StartsWith("Reconnecting", StringComparison.OrdinalIgnoreCase) || safeTitle.StartsWith("One moment", StringComparison.OrdinalIgnoreCase);
            signingOut = isSigningOut;
            string trimmedBody = string.IsNullOrWhiteSpace(body) ? "" : body.Trim();
            if (trimmedBody.Length > 280) trimmedBody = trimmedBody.Substring(0, 277).TrimEnd() + "...";
            stage.IsBooting = isBusyTitle;
            stage.StageTitle = isBusyTitle ? (isSigningOut ? "Signing out Annex desktop" : "Opening Annex desktop") : safeTitle;
            customStageSubtitle = isBusyTitle ? "" : trimmedBody;
            stage.StageSubtitle = string.IsNullOrEmpty(customStageSubtitle) ? ResolutionName : customStageSubtitle;
            EndFocus();
            viewerRevealed = false;
            if (viewer != null) viewer.Visible = false;
            stage.Invalidate();
            UpdateActions();
        }

        internal static Rectangle FitViewport(Size area, double ratio)
        {
            int width = Math.Min(area.Width, (int)Math.Round(area.Height * ratio));
            int height = Math.Min(area.Height, (int)Math.Round(area.Width / ratio));
            return new Rectangle((area.Width - width) / 2, (area.Height - height) / 2, width, height);
        }

        public event Action ViewportChanged;
        AmbientLight ambient;

        void UpdateAmbient()
        {
            if (!isFullscreen || !connected || !viewerRevealed || viewer == null || !viewer.IsHandleCreated ||
                viewer.Bounds == stage.ClientRectangle || WindowState == FormWindowState.Minimized || ending || Theme.HighContrast) {
                ambient?.Dispose();
                ambient = null;
                return;
            }
            ambient ??= new AmbientLight(stage);
            ambient.Layout(viewer.Handle, viewer.Bounds, stage.ClientSize);
        }

        void LayoutViewer(bool force = false)
        {
            if (viewer == null || stage == null || viewer.IsDisposed) return;
            Rectangle target = isFullscreen ? FitViewport(stage.ClientSize, aspectRatio) : stage.ClientRectangle;
            if (target.Width <= 0 || target.Height <= 0) return;
            if (!force && viewer.Bounds == target) { UpdateAmbient(); return; }
            if (viewer is RdpBox box) box.SyncHostBounds(target);
            else viewer.Bounds = target;
            ViewportChanged?.Invoke();
            UpdateAmbient();
        }

        public void AttachViewer(Control control)
        {
            EndFocus();
            viewerRevealed = false;
            viewer = control;
            viewer.Dock = DockStyle.None;
            viewer.BackColor = Color.Black;
            viewer.Visible = false;
            ApplyViewerInputState();
            stage.Controls.Add(viewer);
            LayoutViewer();
        }

        public void DetachViewer(Control control)
        {
            if (control == null) return;
            EndFocus();
            stage.Controls.Remove(control);
            if (ReferenceEquals(viewer, control)) { viewer = null; viewerRevealed = false; }
            UpdateAmbient();
            SetInputMode(ViewerInputMode.ViewOnly);
            stage.Invalidate();
        }

        public void FlushStagePaint()
        {
            if (stage != null && stage.IsHandleCreated) stage.Refresh();
            else if (IsHandleCreated) Update();
        }

        void EndFocus()
        {
            var transition = focus;
            focus = null;
            transition?.Dispose();
        }

        public void RevealViewer(Func<Bitmap> sample = null)
        {
            if (viewer == null) return;
            EndFocus();
            if (sample != null && stage.IsStarting && !viewerRevealed && Visible && !parkedInTray
                && WindowState != FormWindowState.Minimized && HudMotion.Enabled && hudTimer.Enabled) {
                stage.Refresh();
                if (stage.BackgroundFrame != null && stage.ControlsFrame != null) {
                    focus = new FocusTransition(this, stage, cornerHud, sample, RdpBox.SoftenFocusFrame);
                }
            }
            signingOut = false;
            stage.IsBooting = false;
            stage.StageTitle = stage.StageSubtitle = "";
            stage.Action = StageAction.None;
            // Apply the viewport before and after ActiveX activation.
            LayoutViewer(force: true);
            viewerRevealed = true;
            connecting = false;
            viewer.Visible = true;
            stage.PerformLayout();
            LayoutViewer(force: true);
            ApplyViewerInputState();
            viewer.BringToFront();
            PulseHud(2400);
            UpdateActions();
        }

        public void HideHudForExit()
        {
            hudTimer.Stop();
            lastHudTickMs = -1;
            darkTip.HideTip();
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

        static bool StepToward(ref float value, float target, float dt, float upMs, float downMs)
        {
            if (value == target || dt <= 0f) return false;
            value = target > value ? Math.Min(target, value + dt / upMs) : Math.Max(target, value - dt / downMs);
            return true;
        }

        void PulseHud(int durationMs) { long target = hudClock.ElapsedMilliseconds + durationMs; if (target > revealUntilMs) revealUntilMs = target; }

        void TriggerTakeoverNudge()
        {
            if (!HudMotion.Enabled) { PulseHud(1800); return; }
            long now = hudClock.ElapsedMilliseconds;
            nudgeHitCount = (nudgeHitCount > 0 && now - lastNudgeHitMs <= WiggleKinematics.ComboWindowMs) ? nudgeHitCount + 1 : 1;
            lastNudgeHitMs = nudgeStartMs = now;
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
            if (!IsHandleCreated || !Visible || parkedInTray || WindowState == FormWindowState.Minimized || Left < -10000 || Top < -10000) return false;
            if (focus is FocusTransition || !connected || pillDock.MovingWindow || stage.IsBooting || AnyPopoverOpen) return true;
            if (CameraLocked) return false; // Hidden relative movement can reach the top edge without a hover.
            long now = hudClock.ElapsedMilliseconds;
            Point cursor = Cursor.Position;
            float s = Theme.Scale(this);
            if (isFullscreen) return cursor.Y <= Top + (int)(72 * s) || now < revealUntilMs;
            if (!Rectangle.Inflate(Bounds, 6, 6).Contains(cursor)) return now < revealUntilMs && IsProcessForeground();
            return inputMode != ViewerInputMode.Takeover || cursor.Y <= Top + (int)(72 * s) || now < revealUntilMs;
        }

        void AdvanceFrame()
        {
            if (IsDisposed || !IsHandleCreated) return;
            darkTip.Advance();
            if (!hudTimer.Enabled || WindowState == FormWindowState.Minimized) return;
            long now = hudClock.ElapsedMilliseconds;
            float dt = lastHudTickMs < 0 ? 16f : Math.Max(0f, Math.Min(64f, (float)(now - lastHudTickMs)));
            lastHudTickMs = now;

            if (!HudMotion.Enabled) dt = 500;
            bool stageMoving = !viewerRevealed && stage.TickMotion();
            var current = focus;
            bool revealing = current != null;
            if (revealing && !current.Tick() && current == focus) EndFocus();
            bool needSync = pillDock.TickMotion(dt) || revealing;
            float scale = Theme.Scale(this);
            needSync |= takeoverFrame.Publish(Size, scale);
            needSync |= liftShadow.Publish(Size, scale);

            if (nudgeActive) {
                if (!connected || inputMode != ViewerInputMode.ViewOnly) ClearTakeoverNudge(true);
                else {
                    float elapsed = (float)(now - nudgeStartMs);
                    if (elapsed < 0f || elapsed >= WiggleKinematics.DurationMs) ClearTakeoverNudge(false);
                    else pillDock.SetTakeoverNudge(WiggleKinematics.Evaluate(elapsed, nudgeHitCount));
                }
            }

            if (noticeUntilMs != 0) {
                if (now >= noticeUntilMs) { noticeUntilMs = 0; noticeEnterSettled = true; needSync = true; }
                else {
                    if (HudMotion.Enabled && (now - noticeShownAtMs < NoticeEnterMs || noticeUntilMs - now <= NoticeExitMs)) needSync = true;
                    else if (!noticeEnterSettled) { noticeEnterSettled = true; needSync = true; }
                }
            }

            if (popoverAnimating) {
                if (activePopover == ActivePopover.None || stage.IsBooting) popoverAnimating = false;
                else { needSync = true; if (now - popoverOpenAtMs >= PopoverAnimMs) popoverAnimating = false; }
            }

            bool wantTakeoverGlow = connected && inputMode == ViewerInputMode.Takeover && !isFullscreen;
            needSync |= StepToward(ref liftProgress, wantTakeoverGlow && pillDock.MovingWindow ? 1f : 0f, dt, 180f, 180f);
            needSync |= StepToward(ref takeoverGlowProgress, wantTakeoverGlow ? 1f : 0f, dt, 145f, 130f);
            needSync |= StepToward(ref hudProgress, ShouldShowHud() ? 1f : 0f, dt, 145f, 180f);

            if (needSync) SyncHud();
            if (needSync || stageMoving || nudgeActive) frames.Request();
        }

        void PollGlobalInput()
        {
            bool lmb = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (AnyPopoverOpen && lmb && !mouseLatch) {
                Point pt = Cursor.Position;
                bool insideDropdown = floatingDropdown.IsOpen && floatingDropdown.ContentBounds.Contains(pt);
                bool onStageResolution = dropdownOwner == DropdownOwner.StageResolution && stage.ResolutionBoundsScreen.Contains(pt);
                bool insidePop = insideDropdown || onStageResolution
                    || (activePopover == ActivePopover.Apps && appsPopover.ContentBounds.Contains(pt))
                    || (activePopover == ActivePopover.Stream && streamPopover.ContentBounds.Contains(pt))
                    || (activePopover == ActivePopover.More && morePopover.ContentBounds.Contains(pt))
                    || (pillDock.Visible && pillDock.ContentBounds.Contains(pt));
                if (!insidePop) ClosePopovers();
                else if (floatingDropdown.IsOpen && !insideDropdown && !onStageResolution) {
                    bool onTrigger = (dropdownOwner == DropdownOwner.Host && streamPopover.SelectorBoundsScreen().Contains(pt))
                        || (dropdownOwner == DropdownOwner.Address && streamPopover.AddressBoundsScreen().Contains(pt))
                        || (dropdownOwner == DropdownOwner.Resolution && morePopover.ResolutionRowBoundsScreen().Contains(pt));
                    if (!onTrigger) CloseDropdown();
                }
            }
            mouseLatch = lmb;

            if (!Visible || parkedInTray || !IsProcessForeground()) { f11Latch = false; releaseHeldSince = -1; return; }
            // RDP's keyboard hook consumes ordinary shortcuts even when the HUD is hidden.
            // The host still sees the two Shift keys independently.
            if (inputMode == ViewerInputMode.Takeover && (Win32.GetAsyncKeyState(0xA0) & 0x8000) != 0 && (Win32.GetAsyncKeyState(0xA1) & 0x8000) != 0) {
                long now = hudClock.ElapsedMilliseconds;
                if (releaseHeldSince < 0) releaseHeldSince = now;
                if (now - releaseHeldSince >= 500) { releaseHeldSince = -1; ClosePopovers(); SetInputMode(ViewerInputMode.ViewOnly); return; }
            } else releaseHeldSince = -1;

            bool f11Now = (Win32.GetAsyncKeyState(0x7A) & 0x8000) != 0;
            if (f11Now && !f11Latch && (Win32.GetAsyncKeyState(0x11) & 0x8000) == 0 && (Win32.GetAsyncKeyState(0x12) & 0x8000) == 0 && (Win32.GetAsyncKeyState(0x10) & 0x8000) == 0) {
                f11Latch = true;
                ToggleFullscreen();
            } else if (!f11Now) f11Latch = false;
        }

        static bool IsProcessForeground()
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            Win32.GetWindowThreadProcessId(fg, out uint pid);
            return pid == Win32.CurrentProcessId;
        }

        void OnLauncherDeactivate()
        {
            if (!IsHandleCreated) { ClosePopovers(); return; }
            BeginInvoke(new Action(delegate { if (!IsDisposed && !IsProcessForeground()) ClosePopovers(); }));
        }

        void HideHud()
        {
            EndFocus();
            foreach (HudForm overlay in overlays) overlay.HideOverlay();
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
            bool windowed = !isFullscreen && !resizingWindow;
            if (windowed && (lift > 0 || inputMode == ViewerInputMode.Takeover) && liftShadow.Prepare(Size, s) && lift > 0)
                liftShadow.ShowOverlay(Bounds, (byte)Math.Round(lift * 255f), s);
            else liftShadow.HideOverlay();
            byte glowAlpha = !isFullscreen && takeoverGlowProgress > 0f ? (byte)Math.Round(EaseOutCubic(takeoverGlowProgress) * (255f - 120f * lift)) : (byte)0;
            if (windowed && (glowAlpha > 0 || inputMode == ViewerInputMode.Takeover) && takeoverFrame.Prepare(Size, s) && glowAlpha > 0)
                takeoverFrame.ShowOverlay(Bounds, glowAlpha, s);
            else takeoverFrame.HideOverlay();

            // 2. Selective action/error notice toast (bottom-center, enter rise + hold + smooth fade-out)
            if (noticeUntilMs != 0 && now < noticeUntilMs) {
                long nElapsed = now - noticeShownAtMs, nRemain = noticeUntilMs - now;
                float nAlphaF = 245f, nOffsetLogicalY = 0f;
                bool entering = HudMotion.Enabled && nElapsed < NoticeEnterMs;
                if (entering) {
                    float ee = EaseOutCubic(Math.Max(0f, nElapsed / (float)NoticeEnterMs));
                    nAlphaF = 245f * ee; nOffsetLogicalY = 5f * (1f - ee);
                } else if (HudMotion.Enabled && nRemain < NoticeExitMs) {
                    float xt = Math.Max(0f, Math.Min(1f, 1f - nRemain / (float)NoticeExitMs)), xe = xt * xt * (3f - 2f * xt);
                    nAlphaF = 245f * (1f - xe); nOffsetLogicalY = 3f * xe;
                }
                byte nAlpha = (byte)Math.Max(entering ? 1 : 0, Math.Min(255, (int)Math.Round(nAlphaF)));
                if (nAlpha > 0) {
                    Size nsz = noticeToast.DesiredSize(s);
                    int ny = Bottom - nsz.Height - Theme.Px(16, s) + (int)Math.Round(nOffsetLogicalY * s);
                    noticeToast.ShowOverlay(new Rectangle(Left + (Width - nsz.Width) / 2, ny, nsz.Width, nsz.Height), nAlpha, s);
                } else noticeToast.HideOverlay();
            } else noticeToast.HideOverlay();

            float eased = AnyPopoverOpen ? 1f : EaseOutCubic(hudProgress);
            byte alpha = (byte)Math.Round(eased * 255f);

            // 3. Corner Controls (windowed View-Only only; hidden during Takeover so top-right guest controls are unobstructed)
            bool showCorner = !isFullscreen && inputMode != ViewerInputMode.Takeover;
            Size csz = showCorner ? cornerHud.DesiredSize(s) : Size.Empty;
            int cornerLeft = Right - csz.Width - Theme.Px(10, s);
            if (showCorner && alpha > 0) {
                int cornerTop = Math.Max(Top, Top + Theme.Px(14, s) + (int)Math.Round(-4f * (1f - eased) * s));
                cornerHud.ShowOverlay(new Rectangle(cornerLeft, cornerTop, csz.Width, csz.Height), alpha, s);
            } else cornerHud.HideOverlay();

            // 4. The entry tools stay at the left edge. Only the viewer gets a centered dock.
            if (alpha > 0) {
                if (pillDock.ResizingPill) frames.Request();
                Size dsz = pillDock.DesiredSize(s);
                bool entry = !connected || stage.IsBooting;
                int dockLeft = entry ? Left + Theme.Px(10, s) : Left + (Width - dsz.Width) / 2;
                if (!entry && showCorner) {
                    int maxDockRight = cornerLeft - Theme.Px(12, s);
                    if (dockLeft + dsz.Width > maxDockRight) dockLeft = Math.Max(Left + Theme.Px(8, s), maxDockRight - dsz.Width);
                }
                float dockProgress = focus?.DockProgress ?? 1f;
                int dockTop = Math.Max(Top, Top + Theme.Px(entry ? 14 : 10, s)
                    - (int)Math.Round((5f * (1f - eased) + 12f * (1f - dockProgress)) * s));
                darkTip.DockRightLimit = showCorner ? cornerLeft : int.MaxValue;
                if (stage.IsBooting) pillDock.HideOverlay();
                else pillDock.ShowOverlay(new Rectangle(dockLeft, dockTop, dsz.Width, dsz.Height), (byte)Math.Round(alpha * dockProgress), s);

                // 5. Centered Popovers below Top Pill Dock (clamped to monitor bounds / WorkingArea)
                int dockCenterX = dockLeft + dsz.Width / 2, dockBottom = dockTop + dsz.Height;
                long popElapsed = now - popoverOpenAtMs;
                float pe = EaseOutCubic(popElapsed >= PopoverAnimMs ? 1f : Math.Max(0f, popElapsed / (float)PopoverAnimMs));
                byte popAlpha = (byte)Math.Round(64f + (255f - 64f) * pe);
                int popTop = Math.Max(dockBottom, dockBottom + Theme.Px(8, s) + (int)Math.Round(-5f * (1f - pe) * s));
                Screen scr = Screen.FromHandle(Handle);
                Rectangle area = isFullscreen ? scr.Bounds : scr.WorkingArea;

                void SyncPopover(HudForm pop, Func<Size> desired, bool open)
                {
                    if (!open) { pop.HideOverlay(); return; }
                    Size sz = desired();
                    int x = Math.Max(area.Left + 6, Math.Min(area.Right - sz.Width - 6, entry ? dockLeft : dockCenterX - sz.Width / 2));
                    int y = Math.Max(area.Top + 6, Math.Min(area.Bottom - sz.Height - 6, popTop));
                    pop.ShowOverlay(new Rectangle(x, y, sz.Width, sz.Height), popAlpha, s);
                }
                SyncPopover(appsPopover, () => appsPopover.DesiredSize(s), activePopover == ActivePopover.Apps && !stage.IsBooting);
                SyncPopover(streamPopover, () => streamPopover.DesiredSize(s), activePopover == ActivePopover.Stream && !stage.IsBooting);
                SyncPopover(morePopover, () => morePopover.DesiredSize(s), activePopover == ActivePopover.More && !stage.IsBooting);
                if (floatingDropdown.IsOpen) Win32.BringToFrontNoActivate(floatingDropdown.Handle);
            } else {
                pillDock.HideOverlay(); appsPopover.HideOverlay(); streamPopover.HideOverlay(); morePopover.HideOverlay(); floatingDropdown.HideOverlay();
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) {
                if (floatingDropdown.IsOpen) { CloseDropdown(); return true; }
                if (activePopover != ActivePopover.None) { ClosePopovers(); return true; }
                if (stage.CanCancel) { Raise(CancelStartRequested); return true; }
            }
            if (keyData == Keys.F11) { f11Latch = true; ToggleFullscreen(); return true; }
            if (floatingDropdown.IsOpen && (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Enter || keyData == Keys.Space || keyData == Keys.Left)) {
                bool handled = floatingDropdown.HandleKey(keyData);
                if (keyData == Keys.Left || !floatingDropdown.IsOpen) CloseDropdown();
                if (handled) return true;
            } else if (activePopover == ActivePopover.Apps && (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Enter || keyData == Keys.Space) && appsPopover.HandleKey(keyData)) {
                return true;
            } else if (activePopover == ActivePopover.More && (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Right || keyData == Keys.Enter || keyData == Keys.Space) && morePopover.HandleKey(keyData)) {
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // View-Only drag-anywhere (>4px moves PiP smoothly) + stationary click jiggles the Takeover pill.
        void OnStageMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (AnyPopoverOpen) ClosePopovers();
            if (inputMode != ViewerInputMode.ViewOnly) return;
            if (isFullscreen) { if (connected) TriggerTakeoverNudge(); return; }
            stageDragging = true; stageMoved = false; dragCursorOrigin = Cursor.Position; dragFormOrigin = Location; stage.Capture = true;
        }

        void OnStageMouseMove(object sender, MouseEventArgs e)
        {
            if (!stageDragging) return;
            Point cur = Cursor.Position;
            int dx = cur.X - dragCursorOrigin.X, dy = cur.Y - dragCursorOrigin.Y;
            if (!stageMoved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)) { stageMoved = true; stage.Cursor = Cursors.SizeAll; }
            if (stageMoved) Location = new Point(dragFormOrigin.X + dx, dragFormOrigin.Y + dy);
        }

        void OnStageMouseUp(object sender, MouseEventArgs e)
        {
            if (!stageDragging) return;
            bool wasClick = !stageMoved;
            stageDragging = stageMoved = stage.Capture = false;
            stage.Cursor = Cursors.Default;
            if (wasClick && connected && inputMode == ViewerInputMode.ViewOnly) TriggerTakeoverNudge();
        }

        internal int HitResizeGrip(Point screenPt)
        {
            if (isFullscreen || parkedInTray) return 0;
            Point pt = PointToClient(screenPt);
            int grip = Math.Max(6, Theme.Px(8, Theme.Scale(this)));
            bool left = pt.X >= 0 && pt.X < grip, right = pt.X <= ClientSize.Width && pt.X > ClientSize.Width - grip;
            bool top = pt.Y >= 0 && pt.Y < grip, bottom = pt.Y <= ClientSize.Height && pt.Y > ClientSize.Height - grip;
            if (top && left) return 13; if (top && right) return 14; if (bottom && left) return 16; if (bottom && right) return 17;
            if (left) return 10; if (right) return 11; if (top) return 12; if (bottom) return 15;
            return 0;
        }

        void ApplyAspectSizing(ref Message m)
        {
            if (isFullscreen || parkedInTray || aspectRatio <= 0.1) return;
            Win32.RECT rc = Marshal.PtrToStructure<Win32.RECT>(m.LParam);
            int edge = (int)(m.WParam.ToInt64() & 0xFFFF);
            int w = Math.Max(MinimumSize.Width, rc.Right - rc.Left), h = Math.Max(MinimumSize.Height, rc.Bottom - rc.Top);
            if (edge == 3 || edge == 6) w = (int)Math.Round(h * aspectRatio); else h = (int)Math.Round(w / aspectRatio);
            if (w < MinimumSize.Width) { w = MinimumSize.Width; h = (int)Math.Round(w / aspectRatio); }
            if (h < MinimumSize.Height) { h = MinimumSize.Height; w = (int)Math.Round(h * aspectRatio); }
            if (edge == 1 || edge == 4 || edge == 7) rc.Left = rc.Right - w; else rc.Right = rc.Left + w;
            if (edge == 3 || edge == 4 || edge == 5) rc.Top = rc.Bottom - h; else rc.Bottom = rc.Top + h;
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
            } catch (Exception ex) { AppLog.Write("taskbar tab update failed: " + ex.Message); }
            finally { if (instance != null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance); }
        }

        public void ParkToTray()
        {
            if (parkedInTray) return;
            hudTimer.Stop(); lastHudTickMs = -1; hudProgress = liftProgress = takeoverGlowProgress = 0f; popoverAnimating = false;
            ClosePopovers(); HideHud();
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
            } else if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            PulseHud(1800);
            if (!IsDisposed && Visible) { lastHudTickMs = hudClock.ElapsedMilliseconds; hudTimer.Start(); }
            Activate();
            UpdateWindowChromeBorder();
            SyncHud();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0112 && (m.WParam.ToInt64() & 0xFFF0) == 0xF020) { Raise(MinimizeRequested); return; }
            if (m.Msg == 0x0084 && !isFullscreen && !parkedInTray) {
                int hit = HitResizeGrip(Win32.PointFromLParam(m.LParam));
                if (hit != 0) { m.Result = new IntPtr(hit); return; }
            }
            if (m.Msg == 0x02E0) { // WM_DPICHANGED
                int newDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                if (newDpi >= 96) {
                    MinimumSize = ScaledMinimumSize(newDpi / 96f, aspectRatio);
                    if (!isFullscreen && !parkedInTray && m.LParam != IntPtr.Zero) {
                        Win32.RECT suggested = Marshal.PtrToStructure<Win32.RECT>(m.LParam);
                        int w = Math.Max(MinimumSize.Width, suggested.Right - suggested.Left);
                        Bounds = new Rectangle(suggested.Left, suggested.Top, w, Math.Max(MinimumSize.Height, (int)Math.Round(w / aspectRatio)));
                    }
                    SyncHud(); stage.Invalidate();
                }
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == 0x0214) { ApplyAspectSizing(ref m); return; }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                EndFocus();
                ambient?.Dispose();
                ambient = null;
                StopAddressRefresh();
                hudTimer.Dispose();
                darkTip.Dispose();
                foreach (HudForm overlay in overlays) overlay.Dispose();
            }
            base.Dispose(disposing);
            if (disposing) { baseFont?.Dispose(); pairingFont?.Dispose(); }
        }
    }
}
