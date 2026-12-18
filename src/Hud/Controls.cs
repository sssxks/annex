using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace Annex.Hud
{
    sealed class PairingSteps : Control
    {
        int[] rowHeights = Array.Empty<int>();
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
                if (base.Text == value) return;
                base.Text = value; AccessibleDescription = value;
                string[] parts = (value ?? "").Split(new[] { Environment.NewLine + Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++) {
                    string prefix = (i + 1) + ". ";
                    if (parts[i].StartsWith(prefix, StringComparison.Ordinal)) parts[i] = parts[i].Substring(prefix.Length);
                }
                steps = parts; FitHeight(); Invalidate();
            }
        }

        bool Numbered => steps.Length == 4;
        int Gap => Theme.Px(12, Theme.Scale(this));
        int Circle => Theme.Px(21, Theme.Scale(this));
        int TextLeft => Numbered ? Circle + Gap : 0;
        readonly StringFormat bodyFormat = new StringFormat { Trimming = StringTrimming.None };

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            bold?.Dispose();
            bold = null;
            FitHeight();
        }
        protected override void OnResize(EventArgs e) { base.OnResize(e); FitHeight(); }

        void FitHeight()
        {
            if (sizing || Width <= 0) return;
            sizing = true;
            try {
                using var measure = Graphics.FromHwnd(IntPtr.Zero);
                int width = Math.Max(1, Width - TextLeft);
                int height = 0;
                rowHeights = new int[steps.Length];
                for (int i = 0; i < steps.Length; i++) {
                    int textHeight = (int)Math.Ceiling(measure.MeasureString(steps[i], Font, width, bodyFormat).Height);
                    rowHeights[i] = Math.Max(Numbered ? Circle : 0, textHeight);
                    height += rowHeights[i] + (i == 0 ? 0 : Gap);
                }
                Height = Math.Max(1, height);
            } finally { sizing = false; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var ink = new SolidBrush(Theme.Text);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            int y = 0, left = TextLeft, circle = Circle, gap = Gap;
            for (int i = 0; i < steps.Length; i++) {
                if (Numbered) {
                    var dot = new Rectangle(0, y, circle, circle);
                    using var fill = new SolidBrush(HudPalette.AccentSoft);
                    g.FillEllipse(fill, dot);
                    bold ??= new Font(Font, FontStyle.Bold);
                    TextRenderer.DrawText(g, (i + 1).ToString(CultureInfo.InvariantCulture), bold, dot, HudPalette.SelectedIcon,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
                var area = new Rectangle(left, y, Math.Max(1, Width - left), rowHeights[i]);
                g.DrawString(steps[i], Font, ink, area, bodyFormat);
                y += rowHeights[i] + gap;
            }
        }

        protected override void Dispose(bool disposing) { if (disposing) { bold?.Dispose(); bodyFormat.Dispose(); } base.Dispose(disposing); }
    }

    sealed class AnnexCheckBox : CheckBox
    {
        public AnnexCheckBox()
        {
            if (Theme.HighContrast) return;
            FlatStyle = FlatStyle.Flat;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            if (Theme.HighContrast) return base.GetPreferredSize(proposedSize);
            var text = TextRenderer.MeasureText(Text, Font);
            return new Size(text.Width + Theme.Px(26, Theme.Scale(this)), Math.Max(text.Height, Theme.Px(24, Theme.Scale(this))));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Theme.HighContrast) { base.OnPaint(e); return; }
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Theme.Scale(this), size = 15 * s;
            var box = new RectangleF(s, (Height - size) / 2, size, size);
            using var path = Theme.Rounded(box, 4 * s);
            using var fill = new SolidBrush(Checked ? Theme.Accent : HudPalette.Elevated);
            g.FillPath(fill, path);
            if (Checked) HudIcons.Draw(g, HudGlyph.Check, RectangleF.Inflate(box, -2 * s, -2 * s), Theme.OnAccent, false);
            else {
                using var pen = new Pen(Theme.Muted, s);
                g.DrawPath(pen, path);
            }
            int left = Theme.Px(23, s);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(left, 0, Width - left, Height), ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle, ForeColor, BackColor);
        }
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
            int pad = Theme.Px(Theme.DialogInset, s), right = pad + Theme.Px(360, s);
            var label = new Label { Text = "Hostname or IP address without a port", ForeColor = Theme.Text, AutoSize = true, Left = pad, Top = pad };
            var field = new TextBox { Text = initial, MaxLength = 253, AccessibleName = "Hostname or IP address",
                ForeColor = Theme.Text };
            var input = new FieldBox(field) { Left = pad, Width = right - pad };
            form.Controls.AddRange(new Control[] { label, input });
            input.Top = label.Bottom + Theme.Px(10, s);
            var ok = MakeButton("Use address", ButtonKind.Primary, DialogResult.OK, s);
            var cancel = MakeButton("Cancel", ButtonKind.Secondary, DialogResult.Cancel, s);
            LayoutButtonRow(form, right, input.Bottom, cancel, ok);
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

        internal static AnnexButton MakeButton(string text, ButtonKind kind, DialogResult result, float s, string name = null) =>
            new AnnexButton {
                Name = name ?? "", Text = text, Kind = kind, DialogResult = result, UseMnemonic = false,
                Padding = new Padding(Theme.Px(16, s), Theme.Px(2, s), Theme.Px(16, s), Theme.Px(2, s))
            };

        internal static void LayoutButtonRow(Form form, int contentRight, int contentBottom, params AnnexButton[] buttons)
        {
            float s = Theme.Scale(form);
            int marginX = Theme.Px(Theme.DialogInset, s), top = contentBottom + marginX;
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
            form.ClientSize = new Size(contentRight + marginX, top + rowH + marginX);
        }

        internal static Form Build(string title, string message, string confirm, string cancel, ButtonKind kind, Color tone)
        {
            var headingFont = Theme.DialogTitle(Theme.Scale(null));
            Form form = Theme.CreateDialog("Annex", Theme.DialogBody(Theme.Scale(null)), headingFont);
            float s = Theme.Scale(form);
            int marginX = Theme.Px(Theme.DialogInset, s), marginTop = marginX, badgeSize = Theme.Px(28, s);
            int textLeft = marginX + badgeSize + Theme.Px(14, s), textWidth = Theme.Px(356, s), contentRight = textLeft + textWidth;

            var badge = new Badge { Tone = tone, Left = marginX, Top = marginTop, Size = new Size(badgeSize, badgeSize) };
            var heading = new Label { Text = title, Left = textLeft, Top = marginTop + Theme.Px(2, s), AutoSize = true, MaximumSize = new Size(textWidth, 0), Font = headingFont, ForeColor = Theme.Text, UseMnemonic = false };
            var body = new Label { Text = message, Left = textLeft, AutoSize = true, MaximumSize = new Size(textWidth, 0), ForeColor = Theme.Muted, UseMnemonic = false };
            form.Controls.AddRange(new Control[] { badge, heading, body });
            body.Top = heading.Top + heading.PreferredSize.Height + Theme.Px(8, s);
            int contentBottom = Math.Max(badge.Bottom, body.Top + body.PreferredSize.Height);

            AnnexButton ok = MakeButton(confirm, kind, DialogResult.OK, s);
            if (cancel != null) {
                AnnexButton no = MakeButton(cancel, ButtonKind.Secondary, DialogResult.Cancel, s);
                LayoutButtonRow(form, contentRight, contentBottom, no, ok);
                form.CancelButton = form.AcceptButton = no;
                form.Shown += delegate { no.Focus(); };
            } else {
                LayoutButtonRow(form, contentRight, contentBottom, ok);
                form.AcceptButton = form.CancelButton = ok;
            }
            return form;
        }

        internal static Form BuildPairing(string title, string instructions)
        {
            Form form = Theme.CreateDialog(string.IsNullOrEmpty(title) ? "Pairing steps" : title, Theme.DialogBody(Theme.Scale(null)));
            float s = Theme.Scale(form);
            int padX = Theme.Px(Theme.DialogInset, s), contentW = Theme.Px(458, s), contentRight = padX + contentW;
            var steps = new PairingSteps { Left = padX, Top = padX, Width = contentW };
            form.Controls.Add(steps);
            steps.Text = instructions ?? "";

            AnnexButton close = MakeButton("Close", ButtonKind.Primary, DialogResult.OK, s);
            LayoutButtonRow(form, contentRight, steps.Bottom, close);
            form.AcceptButton = form.CancelButton = close;
            form.Shown += delegate { close.Focus(); };
            return form;
        }

        internal static Form BuildCustomResolution(int initialWidth, int initialHeight, Func<int, int, string> formatRatio, out Func<CustomResolutionResult> readResult)
        {
            float s = Theme.Scale(null);
            var inputFont = new Font("Consolas", 14f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            Form form = Theme.CreateDialog("Custom resolution", Theme.DialogBody(s), inputFont);
            int padX = Theme.Px(Theme.DialogInset, s), contentW = Theme.Px(340, s), contentRight = padX + contentW;
            int fieldsLabelTop = padX, crossW = Theme.Px(26, s), fieldW = (contentW - crossW) / 2;
            var wLbl = new Label { Text = "Width", Left = padX, Top = fieldsLabelTop, AutoSize = true, Font = form.Font, ForeColor = Theme.Muted, UseMnemonic = false };
            var hLbl = new Label { Text = "Height", Left = padX + fieldW + crossW, Top = fieldsLabelTop, AutoSize = true, Font = form.Font, ForeColor = Theme.Muted, UseMnemonic = false };
            int fieldTop = fieldsLabelTop + wLbl.PreferredSize.Height + Theme.Px(5, s);

            var wBox = new TextBox { Name = "CustomWidthBox", AccessibleName = "Width", Font = inputFont, Text = Math.Max(200, Math.Min(8192, initialWidth > 0 ? initialWidth : 1920)).ToString(CultureInfo.InvariantCulture) };
            var hBox = new TextBox { Name = "CustomHeightBox", AccessibleName = "Height", Font = inputFont, Text = Math.Max(200, Math.Min(8192, initialHeight > 0 ? initialHeight : 1080)).ToString(CultureInfo.InvariantCulture) };
            var wField = new FieldBox(wBox) { Left = padX, Top = fieldTop, Width = fieldW };
            var hField = new FieldBox(hBox) { Left = padX + fieldW + crossW, Top = fieldTop, Width = contentW - fieldW - crossW };
            var cross = new Label { Text = "\u00D7", Left = padX + fieldW, Top = fieldTop, Width = crossW, Height = wField.Height, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Muted, UseMnemonic = false };
            var preview = new Label { Name = "CustomRatioPreview", Left = padX, Top = wField.Bottom + Theme.Px(10, s), AutoSize = true, MaximumSize = new Size(contentW, 0), ForeColor = Theme.Muted, UseMnemonic = false };
            var saveCheck = new AnnexCheckBox { Name = "SavePresetCheck", Text = "Save as a preset", Left = padX, AutoSize = true, Checked = true, ForeColor = Theme.Text, BackColor = HudPalette.Dialog, UseMnemonic = false };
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
                    preview.Text = string.IsNullOrEmpty(ratio) ? (w + " \u00D7 " + h + " px") : ratio + " aspect ratio";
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
            LayoutButtonRow(form, contentRight, saveCheck.Bottom, cancel, apply);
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
