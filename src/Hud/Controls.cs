using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace Annex.Hud
{
    // Pairing steps as numbered cards: four in a row on wide windows, two columns otherwise.
    sealed class PairingSteps : Control
    {
        static readonly string[] Titles = { "Open host settings", "Create a login", "Add this PC", "Enter the PIN" };
        string[] steps = Array.Empty<string>();
        Font bold;
        bool sizing;

        public PairingSteps()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AccessibleName = "Pairing instructions"; AccessibleRole = AccessibleRole.StaticText; TabStop = false;
        }

        public string[] Steps { get { return steps; } }

        public override string Text
        {
            get { return base.Text; }
            set {
                base.Text = value; AccessibleDescription = value;
                string[] parts = (value ?? "").Split(new[] { Environment.NewLine + Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++) {
                    string prefix = (i + 1) + ". ";
                    if (parts[i].StartsWith(prefix, StringComparison.Ordinal)) parts[i] = parts[i].Substring(prefix.Length);
                }
                steps = parts; FitHeight(); Invalidate();
            }
        }

        bool Numbered { get { return steps.Length == Titles.Length; } }
        int Columns { get { return !Numbered ? 1 : Width >= 760 * Theme.Dpi(this) / 96 ? 4 : 2; } }
        float S { get { return Theme.Scale(this); } }
        int Gap { get { return (int)(12 * S); } }
        int Pad { get { return (int)(14 * S); } }
        int Circle { get { return (int)(26 * S); } }
        Font Bold { get { if (bold == null || bold.Size != Font.Size) { if (bold != null) bold.Dispose(); bold = new Font(Font, FontStyle.Bold); } return bold; } }

        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); FitHeight(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); FitHeight(); }

        int CellWidth { get { int cols = Columns; return Math.Max(80, (Width - Gap * (cols - 1)) / cols); } }

        int RowHeight()
        {
            int body = 0;
            foreach (string step in steps)
                body = Math.Max(body, TextRenderer.MeasureText(step, Font, new Size(CellWidth - Pad * 2, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height);
            return Pad + (Numbered ? Circle + (int)(8 * S) : 0) + body + Pad;
        }

        void FitHeight()
        {
            if (sizing || Width <= 0) return;
            sizing = true;
            try {
                int rows = (steps.Length + Columns - 1) / Columns;
                Height = Math.Max(1, rows * RowHeight() + Math.Max(0, rows - 1) * Gap);
            } finally { sizing = false; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Background);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int rowHeight = RowHeight(), cols = Columns, width = CellWidth;
            for (int i = 0; i < steps.Length; i++) {
                var cell = new Rectangle((i % cols) * (width + Gap), (i / cols) * (rowHeight + Gap), width, rowHeight);
                using (var path = Theme.Rounded(new RectangleF(cell.X + 0.5f, cell.Y + 0.5f, cell.Width - 1.5f, cell.Height - 1.5f), 10 * S)) {
                    using (var fill = new SolidBrush(Theme.Card)) g.FillPath(fill, path);
                    using (var pen = new Pen(Theme.Border)) g.DrawPath(pen, path);
                }
                int textTop = cell.Y + Pad;
                if (Numbered) {
                    var dot = new RectangleF(cell.X + Pad, cell.Y + Pad, Circle, Circle);
                    using (Brush fill = Theme.HighContrast ? (Brush)new SolidBrush(SystemColors.Highlight) : new LinearGradientBrush(dot, Theme.Accent, Theme.Accent2, LinearGradientMode.ForwardDiagonal)) g.FillEllipse(fill, dot);
                    TextRenderer.DrawText(g, (i + 1).ToString(CultureInfo.InvariantCulture), Bold, Rectangle.Round(dot), Theme.OnAccent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    int titleLeft = cell.X + Pad + Circle + (int)(10 * S);
                    TextRenderer.DrawText(g, Titles[i], Bold, new Rectangle(titleLeft, cell.Y + Pad, cell.Right - Pad - titleLeft, Circle), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    textTop += Circle + (int)(8 * S);
                }
                TextRenderer.DrawText(g, steps[i], Font, new Rectangle(cell.X + Pad, textTop, cell.Width - Pad * 2, cell.Bottom - textTop), Theme.Muted, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
        }

        protected override void Dispose(bool disposing) { if (disposing && bold != null) bold.Dispose(); base.Dispose(disposing); }
    }

    sealed class CustomResolutionResult
    {
        public readonly int Width;
        public readonly int Height;
        public readonly bool SaveToPresets;
        public CustomResolutionResult(int width, int height, bool saveToPresets)
        {
            Width = width;
            Height = height;
            SaveToPresets = saveToPresets;
        }
    }

    // Dark replacements for MessageBox confirmations.
    static class AnnexDialog
    {
        public static bool Ask(IWin32Window owner, string title, string message, string confirm, string cancel, bool danger)
        {
            using (var form = Build(title, message, confirm, cancel, danger ? ButtonKind.Danger : ButtonKind.Primary, danger ? Theme.Bad : Theme.Accent))
                return form.ShowDialog(owner) == DialogResult.OK;
        }

        public static void Tell(IWin32Window owner, string title, string message, bool error)
        {
            using (var form = Build(title, message, "OK", null, ButtonKind.Primary, error ? Theme.Bad : Theme.Accent)) form.ShowDialog(owner);
        }

        public static void ShowPairing(IWin32Window owner, string title, string instructions)
        {
            using (var form = BuildPairing(title, instructions)) form.ShowDialog(owner);
        }

        public static CustomResolutionResult PromptResolution(IWin32Window owner, int initialWidth, int initialHeight, Func<int, int, string> formatRatio)
        {
            Func<CustomResolutionResult> read;
            using (var form = BuildCustomResolution(initialWidth, initialHeight, formatRatio, out read)) {
                return form.ShowDialog(owner) == DialogResult.OK ? read() : null;
            }
        }

        static int S(int px, float scale) { return (int)Math.Round(px * scale); }

        internal static Form Build(string title, string message, string confirm, string cancel, ButtonKind kind, Color tone)
        {
            var bodyFont = new Font("Segoe UI", 9.5f);
            var headingFont = new Font("Segoe UI Semibold", 12.5f);
            var form = new Form {
                Text = "Annex", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                BackColor = Theme.Background, ForeColor = Theme.Text, Font = bodyFont,
                AutoScaleMode = AutoScaleMode.None
            };
            form.Disposed += delegate { bodyFont.Dispose(); headingFont.Dispose(); };
            Theme.DarkChrome(form);
            float s = Theme.Scale(form);

            int marginX = S(24, s);
            int marginTop = S(22, s);
            int marginBottom = S(20, s);
            int badgeSize = S(36, s);
            int textLeft = marginX + badgeSize + S(14, s);
            int textWidth = S(356, s);
            int contentRight = textLeft + textWidth;
            int formWidth = contentRight + marginX;

            var badge = new Badge { Tone = tone, Left = marginX, Top = marginTop, Size = new Size(badgeSize, badgeSize) };
            var heading = new Label { Text = title, Left = textLeft, Top = marginTop + S(2, s), AutoSize = true, MaximumSize = new Size(textWidth, 0), Font = headingFont, ForeColor = Theme.Text, UseMnemonic = false };
            var body = new Label { Text = message, Left = textLeft, AutoSize = true, MaximumSize = new Size(textWidth, 0), ForeColor = Theme.Muted, UseMnemonic = false };
            form.Controls.AddRange(new Control[] { badge, heading, body });
            body.Top = heading.Top + heading.PreferredSize.Height + S(8, s);
            int buttonsTop = Math.Max(badge.Bottom, body.Top + body.PreferredSize.Height) + S(24, s);

            int btnHeight = S(36, s);
            int btnMinWidth = S(96, s);
            int btnGap = S(8, s);
            var btnPad = new Padding(S(16, s), S(2, s), S(16, s), S(2, s));
            var ok = new AnnexButton { Text = confirm, Kind = kind, Padding = btnPad, DialogResult = DialogResult.OK, Top = buttonsTop, UseMnemonic = false };
            form.Controls.Add(ok);
            int okW = Math.Max(btnMinWidth, ok.PreferredSize.Width);
            int rowH = Math.Max(btnHeight, ok.PreferredSize.Height);
            if (cancel != null) {
                var no = new AnnexButton { Text = cancel, Kind = ButtonKind.Secondary, Padding = btnPad, DialogResult = DialogResult.Cancel, Top = buttonsTop, UseMnemonic = false };
                form.Controls.Add(no);
                int noW = Math.Max(btnMinWidth, no.PreferredSize.Width);
                rowH = Math.Max(rowH, no.PreferredSize.Height);
                int minRight = marginX + noW + btnGap + okW;
                if (minRight > contentRight) {
                    contentRight = minRight;
                    formWidth = contentRight + marginX;
                }
                ok.Size = new Size(okW, rowH);
                no.Size = new Size(noW, rowH);
                ok.Left = contentRight - okW;
                no.Left = ok.Left - btnGap - noW;
                // Safe default, like the MessageBox it replaces: Enter/Escape pick the cancel action.
                form.CancelButton = no; form.AcceptButton = no; form.Shown += delegate { no.Focus(); };
            } else {
                ok.Size = new Size(okW, rowH);
                ok.Left = contentRight - okW;
                form.AcceptButton = ok; form.CancelButton = ok;
            }
            form.ClientSize = new Size(formWidth, buttonsTop + rowH + marginBottom);
            return form;
        }

        internal static Form BuildPairing(string title, string instructions)
        {
            var bodyFont = new Font("Segoe UI", 9.5f);
            var headingFont = new Font("Segoe UI Semibold", 13f);
            var cardFont = new Font("Segoe UI", 9f);
            var form = new Form {
                Text = "Annex", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                BackColor = Theme.Background, ForeColor = Theme.Text, Font = bodyFont,
                AutoScaleMode = AutoScaleMode.None
            };
            form.Disposed += delegate { bodyFont.Dispose(); headingFont.Dispose(); cardFont.Dispose(); };
            Theme.DarkChrome(form);
            float s = Theme.Scale(form);

            int padX = S(24, s);
            int padTop = S(20, s);
            int padBottom = S(20, s);
            int contentWidth = S(560, s);

            var heading = new Label {
                Text = string.IsNullOrEmpty(title) ? "Pairing steps" : title,
                Left = padX, Top = padTop, AutoSize = true, MaximumSize = new Size(contentWidth, 0),
                Font = headingFont, ForeColor = Theme.Text, UseMnemonic = false
            };
            var steps = new PairingSteps {
                Left = padX, Width = contentWidth, Font = cardFont, BackColor = Theme.Background
            };
            form.Controls.AddRange(new Control[] { heading, steps });
            steps.Top = heading.Top + heading.PreferredSize.Height + S(14, s);
            steps.Text = instructions ?? "";

            int btnHeight = S(36, s);
            int btnMinWidth = S(96, s);
            var close = new AnnexButton {
                Text = "Close", Kind = ButtonKind.Primary,
                Padding = new Padding(S(16, s), S(2, s), S(16, s), S(2, s)),
                DialogResult = DialogResult.OK,
                Top = steps.Bottom + S(18, s),
                UseMnemonic = false
            };
            form.Controls.Add(close);
            int closeW = Math.Max(btnMinWidth, close.PreferredSize.Width);
            int closeH = Math.Max(btnHeight, close.PreferredSize.Height);
            close.Size = new Size(closeW, closeH);
            close.Left = padX + contentWidth - closeW;

            form.AcceptButton = close;
            form.CancelButton = close;
            form.Shown += delegate { close.Focus(); };
            form.ClientSize = new Size(contentWidth + padX * 2, close.Bottom + padBottom);
            return form;
        }

        internal static Form BuildCustomResolution(int initialWidth, int initialHeight, Func<int, int, string> formatRatio, out Func<CustomResolutionResult> readResult)
        {
            var bodyFont = new Font("Segoe UI", 9.5f);
            var headingFont = new Font("Segoe UI Semibold", 12.5f);
            var labelFont = new Font("Segoe UI Semibold", 8.5f);
            var inputFont = new Font("Consolas", 10.5f);
            var form = new Form {
                Text = "Annex", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                BackColor = Theme.Background, ForeColor = Theme.Text, Font = bodyFont,
                AutoScaleMode = AutoScaleMode.None
            };
            form.Disposed += delegate { bodyFont.Dispose(); headingFont.Dispose(); labelFont.Dispose(); inputFont.Dispose(); };
            Theme.DarkChrome(form);
            float s = Theme.Scale(form);

            int padX = S(24, s);
            int padTop = S(20, s);
            int padBottom = S(20, s);
            int contentW = S(340, s);

            var heading = new Label {
                Text = "Custom resolution", Left = padX, Top = padTop, AutoSize = true,
                MaximumSize = new Size(contentW, 0), Font = headingFont, ForeColor = Theme.Text, UseMnemonic = false
            };
            var sub = new Label {
                Text = "Set any guest desktop width and height (200\u20138192 px).",
                Left = padX, AutoSize = true, MaximumSize = new Size(contentW, 0),
                ForeColor = Theme.Muted, UseMnemonic = false
            };
            form.Controls.AddRange(new Control[] { heading, sub });
            sub.Top = heading.Top + heading.PreferredSize.Height + S(6, s);

            int fieldsLabelTop = sub.Top + sub.PreferredSize.Height + S(16, s);
            int crossW = S(26, s);
            int fieldW = (contentW - crossW) / 2;

            var wLbl = new Label { Text = "Width", Left = padX, Top = fieldsLabelTop, AutoSize = true, Font = labelFont, ForeColor = Theme.Muted, UseMnemonic = false };
            var hLbl = new Label { Text = "Height", Left = padX + fieldW + crossW, Top = fieldsLabelTop, AutoSize = true, Font = labelFont, ForeColor = Theme.Muted, UseMnemonic = false };
            int fieldTop = fieldsLabelTop + wLbl.PreferredSize.Height + S(5, s);

            var wBox = new TextBox {
                Name = "CustomWidthBox", AccessibleName = "Width", Font = inputFont,
                Text = Math.Max(200, Math.Min(8192, initialWidth > 0 ? initialWidth : 1920)).ToString(CultureInfo.InvariantCulture)
            };
            var hBox = new TextBox {
                Name = "CustomHeightBox", AccessibleName = "Height", Font = inputFont,
                Text = Math.Max(200, Math.Min(8192, initialHeight > 0 ? initialHeight : 1080)).ToString(CultureInfo.InvariantCulture)
            };
            var wField = new FieldBox(wBox) { Left = padX, Top = fieldTop, Width = fieldW };
            var hField = new FieldBox(hBox) { Left = padX + fieldW + crossW, Top = fieldTop, Width = contentW - fieldW - crossW };
            var cross = new Label {
                Text = "\u00D7", Left = padX + fieldW, Top = fieldTop, Width = crossW, Height = wField.Height,
                TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Muted, Font = headingFont, UseMnemonic = false
            };
            form.Controls.AddRange(new Control[] { wLbl, hLbl, wField, cross, hField });

            var preview = new Label {
                Name = "CustomRatioPreview", Left = padX, Top = wField.Bottom + S(10, s), AutoSize = true,
                MaximumSize = new Size(contentW, 0), ForeColor = Theme.Muted, UseMnemonic = false
            };
            var saveCheck = new CheckBox {
                Name = "SavePresetCheck", Text = "Save to preset list (resolutions.cfg)",
                Left = padX, AutoSize = true, Checked = true,
                ForeColor = Theme.Text, BackColor = Theme.Background, UseMnemonic = false
            };
            form.Controls.AddRange(new Control[] { preview, saveCheck });

            int btnHeight = S(36, s);
            int btnMinW = S(96, s);
            int btnGap = S(8, s);
            var btnPad = new Padding(S(16, s), S(2, s), S(16, s), S(2, s));
            var apply = new AnnexButton { Name = "ApplyCustomButton", Text = "Apply", Kind = ButtonKind.Primary, Padding = btnPad, DialogResult = DialogResult.OK, UseMnemonic = false };
            var cancel = new AnnexButton { Text = "Cancel", Kind = ButtonKind.Secondary, Padding = btnPad, DialogResult = DialogResult.Cancel, UseMnemonic = false };
            form.Controls.AddRange(new Control[] { cancel, apply });

            int parsedW = initialWidth, parsedH = initialHeight;
            bool valid = false;
            bool splitting = false;

            Action updatePreview = delegate {
                int w, h;
                bool okW = int.TryParse((wBox.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out w) && w >= 200 && w <= 8192;
                bool okH = int.TryParse((hBox.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out h) && h >= 200 && h <= 8192;
                valid = okW && okH;
                if (valid) {
                    parsedW = w;
                    parsedH = h;
                    string ratio = formatRatio != null ? formatRatio(w, h) : "";
                    preview.ForeColor = Theme.Muted;
                    preview.Text = string.IsNullOrEmpty(ratio)
                        ? (w + " \u00D7 " + h + " px")
                        : ("Aspect ratio: " + ratio + "  (" + w + " \u00D7 " + h + ")");
                } else {
                    preview.ForeColor = Theme.Bad;
                    preview.Text = "Enter width and height between 200 and 8192.";
                }
                apply.Enabled = valid;
            };

            EventHandler onWidthChanged = delegate {
                if (!splitting) {
                    string raw = (wBox.Text ?? "").Trim();
                    int sepIdx = raw.IndexOfAny(new[] { 'x', 'X', '\u00D7', '*', ',' });
                    if (sepIdx > 0 && sepIdx < raw.Length - 1) {
                        string left = raw.Substring(0, sepIdx).Trim();
                        string right = raw.Substring(sepIdx + 1).Trim();
                        int pw, ph;
                        if (int.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out pw)
                            && int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out ph)) {
                            splitting = true;
                            try {
                                wBox.Text = left;
                                hBox.Text = right;
                                hBox.SelectionStart = hBox.TextLength;
                            } finally {
                                splitting = false;
                            }
                        }
                    }
                }
                updatePreview();
            };

            wBox.TextChanged += onWidthChanged;
            hBox.TextChanged += delegate { updatePreview(); };
            updatePreview();

            saveCheck.Top = preview.Top + Math.Max(preview.PreferredSize.Height, S(18, s)) + S(12, s);
            int buttonsTop = saveCheck.Top + saveCheck.PreferredSize.Height + S(20, s);
            int applyW = Math.Max(btnMinW, apply.PreferredSize.Width);
            int cancelW = Math.Max(btnMinW, cancel.PreferredSize.Width);
            int rowH = Math.Max(btnHeight, Math.Max(apply.PreferredSize.Height, cancel.PreferredSize.Height));
            apply.Bounds = new Rectangle(padX + contentW - applyW, buttonsTop, applyW, rowH);
            cancel.Bounds = new Rectangle(apply.Left - btnGap - cancelW, buttonsTop, cancelW, rowH);

            form.AcceptButton = apply;
            form.CancelButton = cancel;
            form.Shown += delegate { wBox.Focus(); wBox.SelectAll(); };
            form.ClientSize = new Size(contentW + padX * 2, apply.Bottom + padBottom);
            readResult = delegate { return valid ? new CustomResolutionResult(parsedW, parsedH, saveCheck.Checked) : null; };
            return form;
        }

        sealed class Badge : Control
        {
            public Color Tone;
            public Badge()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
                BackColor = Color.Transparent; TabStop = false; AccessibleRole = AccessibleRole.Graphic;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                if (Width <= 2 || Height <= 2) return;
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float s = Theme.Scale(this);
                float ringWidth = Math.Max(1.25f, 1.5f * s);
                float inset = ringWidth * 0.5f + 0.25f;
                var r = new RectangleF(inset, inset, Width - inset * 2f - 0.5f, Height - inset * 2f - 0.5f);
                Color fillCol = Theme.HighContrast ? SystemColors.Window : Color.FromArgb(36, Tone);
                Color ringCol = Theme.HighContrast ? SystemColors.WindowText : Color.FromArgb(145, Tone);
                Color ink = Theme.HighContrast ? SystemColors.WindowText : Tone;
                using (var fill = new SolidBrush(fillCol)) g.FillEllipse(fill, r);
                using (var pen = new Pen(ringCol, ringWidth)) g.DrawEllipse(pen, r);

                float cx = Width / 2f, cy = Height / 2f, size = Math.Min(Width, Height);
                float stroke = Math.Max(2f, size * 0.082f);
                float dotD = Math.Max(2.5f, size * 0.095f);
                using (var pen = new Pen(ink, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (var brush = new SolidBrush(ink)) {
                    if (Tone == Theme.Bad) {
                        g.DrawLine(pen, cx, cy - size * 0.23f, cx, cy + size * 0.05f);
                        g.FillEllipse(brush, cx - dotD / 2f, cy + size * 0.21f - dotD / 2f, dotD, dotD);
                    } else {
                        g.FillEllipse(brush, cx - dotD / 2f, cy - size * 0.21f - dotD / 2f, dotD, dotD);
                        g.DrawLine(pen, cx, cy - size * 0.05f, cx, cy + size * 0.23f);
                    }
                }
            }
        }
    }
}
