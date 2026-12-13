using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using Annex.Hud;

namespace Annex.App
{
    // Progress window for scripts\install-sunshine.ps1 -Report (STEP / OK / PROGRESS / DONE / ERROR lines).
    sealed class InstallWindow : Form
    {
        readonly Label titleLabel, step, detail, done, status;
        readonly ProgressLine bar;
        readonly AnnexButton action;
        Font bodyFont, titleFont;
        float appliedScale;
        bool canceling;

        public bool Finished { get; private set; }
        public bool Canceling => canceling;
        public event EventHandler CancelRequested;

        public InstallWindow(string title)
        {
            Text = "Annex"; FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Background; ForeColor = Theme.Text; AutoScaleMode = AutoScaleMode.None;
            Theme.DarkChrome(this);

            titleLabel = new Label { Text = title ?? "", ForeColor = Theme.Text, UseMnemonic = false, AutoEllipsis = true };
            step = new Label { ForeColor = Theme.Text, UseMnemonic = false, AutoEllipsis = true, Text = "Starting..." };
            bar = new ProgressLine();
            detail = new Label { ForeColor = Theme.Faint, UseMnemonic = false, AutoEllipsis = true };
            done = new Label { ForeColor = Theme.Muted, UseMnemonic = false, AutoEllipsis = true };
            status = new Label { ForeColor = Theme.Muted, UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            action = new AnnexButton { Text = "Cancel", AccessibleName = "Cancel", Kind = ButtonKind.Secondary, Enabled = true, DialogResult = DialogResult.None };
            action.Click += delegate { if (!Finished) RequestCancel(); else if (!Modal) Close(); };
            Controls.AddRange(new Control[] { titleLabel, step, bar, detail, done, status, action });

            ApplyScale(Theme.Scale(this));
            HandleCreated += delegate { float actual = Theme.Scale(this); if (Math.Abs(actual - appliedScale) > 0.01f) ApplyScale(actual); };
            FormClosing += (_, e) => { if (Finished) return; if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true; RequestCancel(); };
        }

        void ApplyScale(float scale)
        {
            if (scale < 0.5f) scale = 1f;
            appliedScale = scale;
            Font oldBody = bodyFont, oldTitle = titleFont;
            bodyFont = new Font("Segoe UI", 9.5f * 96f / 72f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            titleFont = new Font("Segoe UI Semibold", 14f * 96f / 72f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Font = bodyFont; titleLabel.Font = titleFont;
            oldBody?.Dispose(); oldTitle?.Dispose();

            int pad = Theme.Px(24, scale), width = Theme.Px(500, scale), contentW = width - pad * 2, lineH = bodyFont.Height;
            titleLabel.SetBounds(pad, Theme.Px(20, scale), contentW, Math.Max(Theme.Px(28, scale), titleFont.Height + Theme.Px(4, scale)));
            step.SetBounds(pad, titleLabel.Bottom + Theme.Px(12, scale), contentW, Math.Max(Theme.Px(38, scale), lineH * 2 + Theme.Px(4, scale)));
            bar.SetBounds(pad, step.Bottom + Theme.Px(8, scale), contentW, Math.Max(6, Theme.Px(8, scale)));
            detail.SetBounds(pad, bar.Bottom + Theme.Px(8, scale), contentW, Math.Max(Theme.Px(20, scale), lineH + Theme.Px(2, scale)));
            done.SetBounds(pad, detail.Bottom + Theme.Px(12, scale), contentW, Math.Max(Theme.Px(104, scale), lineH * 5 + Theme.Px(8, scale)));

            int btnW = Math.Max(Theme.Px(112, scale), TextRenderer.MeasureText("Canceling...", bodyFont).Width + Theme.Px(28, scale));
            int btnH = Math.Max(Theme.Px(36, scale), lineH + Theme.Px(16, scale));
            int statusH = Math.Max(Math.Max(btnH, Theme.Px(46, scale)), lineH * 3 + Theme.Px(4, scale));
            status.SetBounds(pad, done.Bottom + Theme.Px(10, scale), Math.Max(Theme.Px(120, scale), contentW - btnW - Theme.Px(16, scale)), statusH);
            action.SetBounds(pad + contentW - btnW, status.Top + (status.Height - btnH) / 2, btnW, btnH);
            ClientSize = new Size(width, Math.Max(status.Bottom, action.Bottom) + Theme.Px(20, scale));
        }

        void RequestCancel()
        {
            if (Finished || canceling || IsDisposed || Disposing) return;
            canceling = true; action.Enabled = false;
            action.Text = action.AccessibleName = "Canceling...";
            step.Text = "Canceling installation..."; detail.Text = "";
            CancelRequested?.Invoke(this, EventArgs.Empty);
        }

        public void Report(string line)
        {
            if (IsDisposed || Disposing || Finished || canceling || string.IsNullOrEmpty(line)) return;
            int space = line.IndexOf(' ');
            string kind = space < 0 ? line : line.Substring(0, space), text = space < 0 ? "" : line.Substring(space + 1);
            switch (kind) {
                case "STEP": step.Text = text; detail.Text = ""; bar.Value = 0; break;
                case "OK": done.Text += "\u2713  " + text + Environment.NewLine; break;
                case "PROGRESS":
                    int split = text.IndexOf(' ');
                    if (split > 0 && int.TryParse(text.Substring(0, split), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct)) {
                        bar.Value = pct; detail.Text = pct + "%   " + text.Substring(split + 1);
                    }
                    break;
                case "DONE": Finish(true, text); break;
                case "ERROR": Finish(false, text); break;
            }
        }

        public void Finish(bool success, string message)
        {
            if (Finished || IsDisposed || Disposing) return;
            bool wasCanceling = canceling;
            Finished = true; canceling = false;
            bar.Finish(success);
            step.Text = success ? "Sunshine is ready" : wasCanceling ? "Installation canceled" : "Sunshine was not installed";
            step.ForeColor = success ? Theme.Good : wasCanceling ? Theme.Warn : Theme.Bad;
            if (success || wasCanceling) detail.Text = "";
            status.Text = message ?? "";
            status.ForeColor = success || wasCanceling ? Theme.Muted : Theme.Bad;
            action.Text = action.AccessibleName = "Close";
            action.Kind = success ? ButtonKind.Primary : ButtonKind.Secondary;
            action.DialogResult = DialogResult.OK;
            action.Enabled = true;
            AcceptButton = action;
            if (IsHandleCreated && Visible) action.Focus();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) { bodyFont?.Dispose(); bodyFont = null; titleFont?.Dispose(); titleFont = null; }
        }

        // Thin rounded progress bar with smooth easing and an indeterminate shimmer while Value == 0.
        sealed class ProgressLine : Control
        {
            readonly Timer anim = new Timer { Interval = 16 };
            readonly Stopwatch clock = Stopwatch.StartNew();
            int value; float displayed; bool finished; long lastMs;

            public int Value
            {
                get => value;
                set {
                    int clamped = Math.Max(0, Math.Min(100, value));
                    if (this.value == clamped && (finished || !Indeterminate)) return;
                    this.value = clamped;
                    if (this.value == 0 && !finished) displayed = 0f;
                    else if (finished) displayed = this.value;
                    UpdateTimer(); Invalidate();
                }
            }

            public bool Indeterminate => value == 0 && !finished;

            public ProgressLine()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                anim.Tick += OnTick;
            }

            public void Finish(bool success)
            {
                if (IsDisposed || Disposing) return;
                finished = true;
                if (success) { value = 100; displayed = 100f; } else displayed = value;
                anim.Stop(); Invalidate();
            }

            protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); UpdateTimer(); }
            protected override void OnHandleDestroyed(EventArgs e) { anim.Stop(); base.OnHandleDestroyed(e); }

            void UpdateTimer()
            {
                if (IsDisposed || Disposing) return;
                if (!finished && IsHandleCreated && (Indeterminate || Math.Abs(displayed - value) > 0.05f)) {
                    if (!anim.Enabled) { lastMs = clock.ElapsedMilliseconds; anim.Start(); }
                } else if (anim.Enabled) anim.Stop();
            }

            void OnTick(object sender, EventArgs e)
            {
                if (IsDisposed || Disposing || finished) { anim.Stop(); return; }
                long now = clock.ElapsedMilliseconds;
                float dt = Math.Max(0f, Math.Min(0.1f, (now - lastMs) / 1000f));
                lastMs = now;
                if (!Indeterminate) {
                    displayed += (value - displayed) * (1f - (float)Math.Exp(-dt * 10.0));
                    if (Math.Abs(value - displayed) <= 0.1f) { displayed = value; anim.Stop(); }
                }
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                if (Width <= 2 || Height <= 2) return;
                var g = e.Graphics;
                g.Clear(Parent?.BackColor ?? Theme.Background);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var track = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
                float radius = track.Height / 2f;
                using (var trackPath = Theme.Rounded(track, radius)) {
                    using (var trackFill = new SolidBrush(Theme.Surface)) g.FillPath(trackFill, trackPath);
                    GraphicsState state = g.Save();
                    try {
                        g.SetClip(trackPath, CombineMode.Intersect);
                        if (Indeterminate) {
                            float t = (float)((clock.ElapsedMilliseconds % 1400L) / 1400.0);
                            float eased = 0.5f - 0.5f * (float)Math.Cos(Math.PI * t);
                            float shimmerW = Math.Max(track.Height * 3f, track.Width * 0.36f);
                            float x = track.X - shimmerW + (track.Width + shimmerW) * eased;
                            var shimmerRect = new RectangleF(x, track.Y, shimmerW, track.Height);
                            if (Theme.HighContrast) {
                                using (var path = Theme.Rounded(shimmerRect, radius)) using (var brush = new SolidBrush(SystemColors.Highlight)) g.FillPath(brush, path);
                            } else {
                                using (var brush = new LinearGradientBrush(new RectangleF(x - 1f, track.Y, shimmerW + 2f, track.Height), Color.Transparent, Color.Transparent, LinearGradientMode.Horizontal)) {
                                    brush.InterpolationColors = new ColorBlend {
                                        Colors = new[] { Color.FromArgb(0, Theme.Accent), Color.FromArgb(165, Theme.Accent), Color.FromArgb(205, Theme.Accent2), Color.FromArgb(0, Theme.Accent2) },
                                        Positions = new[] { 0f, 0.35f, 0.65f, 1f }
                                    };
                                    g.FillRectangle(brush, shimmerRect);
                                }
                            }
                        } else if (displayed > 0.05f) {
                            float fillW = Math.Min(track.Width, Math.Max(track.Height, track.Width * Math.Min(100f, displayed) / 100f));
                            using (var fillPath = Theme.Rounded(new RectangleF(track.X, track.Y, fillW, track.Height), radius))
                            using (Brush fill = Theme.HighContrast ? (Brush)new SolidBrush(SystemColors.Highlight) : new LinearGradientBrush(new RectangleF(0, 0, Width, Height), Theme.Accent, Theme.Accent2, LinearGradientMode.Horizontal))
                                g.FillPath(fill, fillPath);
                        }
                    } finally { g.Restore(state); }
                    if (Theme.HighContrast) using (var pen = new Pen(Theme.Border)) g.DrawPath(pen, trackPath);
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { anim.Stop(); anim.Dispose(); }
                base.Dispose(disposing);
            }
        }
    }
}
