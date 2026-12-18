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

        public string[] Steps => steps;

        public override string Text
        {
            get => base.Text;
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

        bool Numbered => steps.Length == Titles.Length;
        int Columns => !Numbered ? 1 : Width >= 760 * Theme.Dpi(this) / 96 ? 4 : 2;
        float S => Theme.Scale(this);
        int Gap => (int)(12 * S);
        int Pad => (int)(14 * S);
        int Circle => (int)(26 * S);
        Font Bold { get { if (bold == null || bold.Size != Font.Size) { bold?.Dispose(); bold = new Font(Font, FontStyle.Bold); } return bold; } }
        int CellWidth { get { int cols = Columns; return Math.Max(80, (Width - Gap * (cols - 1)) / cols); } }

        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); FitHeight(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); FitHeight(); }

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

        protected override void Dispose(bool disposing) { if (disposing) bold?.Dispose(); base.Dispose(disposing); }
    }

    sealed class CustomResolutionResult
    {
        public readonly int Width, Height;
        public readonly bool SaveToPresets;
        public CustomResolutionResult(int width, int height, bool saveToPresets) { Width = width; Height = height; SaveToPresets = saveToPresets; }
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

        public static string PromptAddress(IWin32Window owner, string initial, Func<string, bool> valid)
        {
            using Form form = Theme.CreateDialog("Client address", Theme.DialogBody(Theme.Scale(null)));
            float s = Theme.Scale(form);
            int pad = Theme.Px(22, s), right = pad + Theme.Px(360, s);
            var label = new Label { Text = "Hostname or IP address without a port", ForeColor = Theme.Text, AutoSize = true, Left = pad, Top = pad };
            var field = new TextBox { Text = initial, MaxLength = 253, AccessibleName = "Hostname or IP address",
                ForeColor = Theme.Text };
            var input = new FieldBox(field) { Left = pad, Width = right - pad };
            form.Controls.AddRange(new Control[] { label, input });
            input.Top = label.Bottom + Theme.Px(10, s);
            var ok = MakeButton("Use address", ButtonKind.Primary, DialogResult.OK, s);
            var cancel = MakeButton("Cancel", ButtonKind.Secondary, DialogResult.Cancel, s);
            LayoutButtonRow(form, pad, ref right, input.Bottom + pad, s, cancel, ok);
            form.CancelButton = cancel;
            form.AcceptButton = ok;
            field.TextChanged += delegate { ok.Enabled = valid(field.Text.Trim()); };
            ok.Enabled = valid(field.Text.Trim());
            form.Shown += delegate { field.Focus(); field.SelectAll(); };
            return form.ShowDialog(owner) == DialogResult.OK ? field.Text.Trim() : null;
        }

        public static CustomResolutionResult PromptResolution(IWin32Window owner, int initialWidth, int initialHeight, Func<int, int, string> formatRatio)
        {
            using (var form = BuildCustomResolution(initialWidth, initialHeight, formatRatio, out Func<CustomResolutionResult> read))
                return form.ShowDialog(owner) == DialogResult.OK ? read() : null;
        }

        static AnnexButton MakeButton(string text, ButtonKind kind, DialogResult result, float s, string name = null) =>
            new AnnexButton {
                Name = name ?? "", Text = text, Kind = kind, DialogResult = result, UseMnemonic = false,
                Padding = new Padding(Theme.Px(16, s), Theme.Px(2, s), Theme.Px(16, s), Theme.Px(2, s))
            };

        static void LayoutButtonRow(Form form, int marginX, ref int contentRight, int top, float s, params AnnexButton[] buttons)
        {
            int btnH = Theme.Px(Theme.ActionHeight, s), minW = Theme.Px(96, s), gap = Theme.Px(8, s);
            int[] widths = new int[buttons.Length];
            int totalW = gap * Math.Max(0, buttons.Length - 1), rowH = btnH;
            for (int i = 0; i < buttons.Length; i++) {
                form.Controls.Add(buttons[i]);
                widths[i] = Math.Max(minW, buttons[i].PreferredSize.Width);
                rowH = Math.Max(rowH, buttons[i].PreferredSize.Height);
                totalW += widths[i];
            }
            if (marginX + totalW > contentRight) contentRight = marginX + totalW;
            int right = contentRight;
            for (int i = buttons.Length - 1; i >= 0; i--) {
                buttons[i].Bounds = new Rectangle(right - widths[i], top, widths[i], rowH);
                right = buttons[i].Left - gap;
            }
            form.ClientSize = new Size(contentRight + marginX, top + rowH + Theme.Px(20, s));
        }

        internal static Form Build(string title, string message, string confirm, string cancel, ButtonKind kind, Color tone)
        {
            var headingFont = Theme.DialogTitle(Theme.Scale(null));
            Form form = Theme.CreateDialog("Annex", Theme.DialogBody(Theme.Scale(null)), headingFont);
            float s = Theme.Scale(form);
            int marginX = Theme.Px(24, s), marginTop = Theme.Px(22, s), badgeSize = Theme.Px(36, s);
            int textLeft = marginX + badgeSize + Theme.Px(14, s), textWidth = Theme.Px(356, s), contentRight = textLeft + textWidth;

            var badge = new Badge { Tone = tone, Left = marginX, Top = marginTop, Size = new Size(badgeSize, badgeSize) };
            var heading = new Label { Text = title, Left = textLeft, Top = marginTop + Theme.Px(2, s), AutoSize = true, MaximumSize = new Size(textWidth, 0), Font = headingFont, ForeColor = Theme.Text, UseMnemonic = false };
            var body = new Label { Text = message, Left = textLeft, AutoSize = true, MaximumSize = new Size(textWidth, 0), ForeColor = Theme.Muted, UseMnemonic = false };
            form.Controls.AddRange(new Control[] { badge, heading, body });
            body.Top = heading.Top + heading.PreferredSize.Height + Theme.Px(8, s);
            int buttonsTop = Math.Max(badge.Bottom, body.Top + body.PreferredSize.Height) + Theme.Px(24, s);

            AnnexButton ok = MakeButton(confirm, kind, DialogResult.OK, s);
            if (cancel != null) {
                AnnexButton no = MakeButton(cancel, ButtonKind.Secondary, DialogResult.Cancel, s);
                LayoutButtonRow(form, marginX, ref contentRight, buttonsTop, s, no, ok);
                form.CancelButton = form.AcceptButton = no;
                form.Shown += delegate { no.Focus(); };
            } else {
                LayoutButtonRow(form, marginX, ref contentRight, buttonsTop, s, ok);
                form.AcceptButton = form.CancelButton = ok;
            }
            return form;
        }

        internal static Form BuildPairing(string title, string instructions)
        {
            var headingFont = Theme.DialogTitle(Theme.Scale(null));
            var cardFont = new Font("Segoe UI", 9f);
            Form form = Theme.CreateDialog("Annex", Theme.DialogBody(Theme.Scale(null)), headingFont, cardFont);
            float s = Theme.Scale(form);
            int padX = Theme.Px(24, s), contentW = Theme.Px(560, s), contentRight = padX + contentW;

            var heading = new Label {
                Text = string.IsNullOrEmpty(title) ? "Pairing steps" : title,
                Left = padX, Top = Theme.Px(20, s), AutoSize = true, MaximumSize = new Size(contentW, 0),
                Font = headingFont, ForeColor = Theme.Text, UseMnemonic = false
            };
            var steps = new PairingSteps { Left = padX, Width = contentW, Font = cardFont, BackColor = HudPalette.Dialog };
            form.Controls.AddRange(new Control[] { heading, steps });
            steps.Top = heading.Top + heading.PreferredSize.Height + Theme.Px(14, s);
            steps.Text = instructions ?? "";

            AnnexButton close = MakeButton("Close", ButtonKind.Primary, DialogResult.OK, s);
            LayoutButtonRow(form, padX, ref contentRight, steps.Bottom + Theme.Px(18, s), s, close);
            form.AcceptButton = form.CancelButton = close;
            form.Shown += delegate { close.Focus(); };
            return form;
        }

        internal static Form BuildCustomResolution(int initialWidth, int initialHeight, Func<int, int, string> formatRatio, out Func<CustomResolutionResult> readResult)
        {
            var headingFont = Theme.DialogTitle(Theme.Scale(null));
            var labelFont = new Font("Segoe UI Semibold", 8.5f);
            var inputFont = new Font("Consolas", 10.5f);
            Form form = Theme.CreateDialog("Annex", Theme.DialogBody(Theme.Scale(null)), headingFont, labelFont, inputFont);
            float s = Theme.Scale(form);
            int padX = Theme.Px(24, s), contentW = Theme.Px(340, s), contentRight = padX + contentW;

            var heading = new Label { Text = "Custom resolution", Left = padX, Top = Theme.Px(20, s), AutoSize = true, MaximumSize = new Size(contentW, 0), Font = headingFont, ForeColor = Theme.Text, UseMnemonic = false };
            var sub = new Label { Text = "Set any guest desktop width and height (200\u20138192 px).", Left = padX, AutoSize = true, MaximumSize = new Size(contentW, 0), ForeColor = Theme.Muted, UseMnemonic = false };
            form.Controls.AddRange(new Control[] { heading, sub });
            sub.Top = heading.Top + heading.PreferredSize.Height + Theme.Px(6, s);

            int fieldsLabelTop = sub.Top + sub.PreferredSize.Height + Theme.Px(16, s), crossW = Theme.Px(26, s), fieldW = (contentW - crossW) / 2;
            var wLbl = new Label { Text = "Width", Left = padX, Top = fieldsLabelTop, AutoSize = true, Font = labelFont, ForeColor = Theme.Muted, UseMnemonic = false };
            var hLbl = new Label { Text = "Height", Left = padX + fieldW + crossW, Top = fieldsLabelTop, AutoSize = true, Font = labelFont, ForeColor = Theme.Muted, UseMnemonic = false };
            int fieldTop = fieldsLabelTop + wLbl.PreferredSize.Height + Theme.Px(5, s);

            var wBox = new TextBox { Name = "CustomWidthBox", AccessibleName = "Width", Font = inputFont, Text = Math.Max(200, Math.Min(8192, initialWidth > 0 ? initialWidth : 1920)).ToString(CultureInfo.InvariantCulture) };
            var hBox = new TextBox { Name = "CustomHeightBox", AccessibleName = "Height", Font = inputFont, Text = Math.Max(200, Math.Min(8192, initialHeight > 0 ? initialHeight : 1080)).ToString(CultureInfo.InvariantCulture) };
            var wField = new FieldBox(wBox) { Left = padX, Top = fieldTop, Width = fieldW };
            var hField = new FieldBox(hBox) { Left = padX + fieldW + crossW, Top = fieldTop, Width = contentW - fieldW - crossW };
            var cross = new Label { Text = "\u00D7", Left = padX + fieldW, Top = fieldTop, Width = crossW, Height = wField.Height, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Muted, Font = headingFont, UseMnemonic = false };
            var preview = new Label { Name = "CustomRatioPreview", Left = padX, Top = wField.Bottom + Theme.Px(10, s), AutoSize = true, MaximumSize = new Size(contentW, 0), ForeColor = Theme.Muted, UseMnemonic = false };
            var saveCheck = new CheckBox { Name = "SavePresetCheck", Text = "Save to preset list (annex.toml)", Left = padX, AutoSize = true, Checked = true, ForeColor = Theme.Text, BackColor = HudPalette.Dialog, UseMnemonic = false };
            form.Controls.AddRange(new Control[] { wLbl, hLbl, wField, cross, hField, preview, saveCheck });

            AnnexButton apply = MakeButton("Apply", ButtonKind.Primary, DialogResult.OK, s, "ApplyCustomButton");
            AnnexButton cancel = MakeButton("Cancel", ButtonKind.Secondary, DialogResult.Cancel, s);

            int parsedW = initialWidth, parsedH = initialHeight;
            bool valid = false, splitting = false;
            void UpdatePreview()
            {
                bool okW = int.TryParse((wBox.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int w) && w >= 200 && w <= 8192;
                bool okH = int.TryParse((hBox.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int h) && h >= 200 && h <= 8192;
                valid = okW && okH;
                if (valid) {
                    parsedW = w; parsedH = h;
                    string ratio = formatRatio?.Invoke(w, h) ?? "";
                    preview.ForeColor = Theme.Muted;
                    preview.Text = string.IsNullOrEmpty(ratio) ? (w + " \u00D7 " + h + " px") : ("Aspect ratio: " + ratio + "  (" + w + " \u00D7 " + h + ")");
                } else {
                    preview.ForeColor = Theme.Bad;
                    preview.Text = "Enter width and height between 200 and 8192.";
                }
                apply.Enabled = valid;
            }

            wBox.TextChanged += delegate {
                if (!splitting) {
                    string raw = (wBox.Text ?? "").Trim();
                    int sepIdx = raw.IndexOfAny(new[] { 'x', 'X', '\u00D7', '*', ',' });
                    if (sepIdx > 0 && sepIdx < raw.Length - 1) {
                        string left = raw.Substring(0, sepIdx).Trim(), right = raw.Substring(sepIdx + 1).Trim();
                        if (int.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out _) && int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out _)) {
                            splitting = true;
                            try { wBox.Text = left; hBox.Text = right; hBox.SelectionStart = hBox.TextLength; }
                            finally { splitting = false; }
                        }
                    }
                }
                UpdatePreview();
            };
            hBox.TextChanged += delegate { UpdatePreview(); };
            UpdatePreview();

            saveCheck.Top = preview.Top + Math.Max(preview.PreferredSize.Height, Theme.Px(18, s)) + Theme.Px(12, s);
            LayoutButtonRow(form, padX, ref contentRight, saveCheck.Top + saveCheck.PreferredSize.Height + Theme.Px(20, s), s, cancel, apply);
            form.AcceptButton = apply;
            form.CancelButton = cancel;
            form.Shown += delegate { wBox.Focus(); wBox.SelectAll(); };
            readResult = () => valid ? new CustomResolutionResult(parsedW, parsedH, saveCheck.Checked) : null;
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
                float ringWidth = Math.Max(1.25f, 1.5f * Theme.Scale(this)), inset = ringWidth * 0.5f + 0.25f;
                var r = new RectangleF(inset, inset, Width - inset * 2f - 0.5f, Height - inset * 2f - 0.5f);
                using (var fill = new SolidBrush(Theme.HighContrast ? SystemColors.Window : Color.FromArgb(36, Tone))) g.FillEllipse(fill, r);
                using (var pen = new Pen(Theme.HighContrast ? SystemColors.WindowText : Color.FromArgb(145, Tone), ringWidth)) g.DrawEllipse(pen, r);

                float cx = Width / 2f, cy = Height / 2f, size = Math.Min(Width, Height), stroke = Math.Max(2f, size * 0.082f), dotD = Math.Max(2.5f, size * 0.095f);
                Color ink = Theme.HighContrast ? SystemColors.WindowText : Tone;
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
