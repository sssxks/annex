using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Windows.Forms;
using Annex.Core;
using Annex.Hud;

namespace Annex.App
{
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
            Icon appIcon = Program.LoadAppIcon();
            if (appIcon != null) {
                form.Icon = appIcon;
                Theme.AppIcon = appIcon;
                form.FormClosed += delegate {
                    if (object.ReferenceEquals(Theme.AppIcon, appIcon)) Theme.AppIcon = null;
                    appIcon.Dispose();
                };
            }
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
            form.QuickAppLaunchRequested += id => { form.ShowToast(ToastKind.Confirmation, "Launch app is simulated."); };
            form.ConnectRequested += delegate { form.ShowToast(ToastKind.Confirmation, "The desktop action is simulated."); };
            form.ReconnectRequested += delegate { form.ShowToast(ToastKind.Confirmation, "Reconnect is simulated."); };
            form.SettingsRequested += delegate { form.ShowToast(ToastKind.Confirmation, "Settings would open on the validated loopback URL."); };
            form.SetupRequested += delegate { form.ShowToast(ToastKind.Confirmation, "Setup is separate and requires administrator rights."); };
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
            using (var apps = new AppWindow()) {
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
}
