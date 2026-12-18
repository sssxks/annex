using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // WinForms owns dismissal, keyboard navigation, accessibility and command routing.
    // Draw the same layered card as the Session popover over the native item bounds.
    sealed class TrayMenu : ContextMenuStrip
    {
        const int Inset = 8, CardWidth = 224;
        static readonly Padding Shadow = new Padding(32, 22, 32, 42);
        readonly List<HudTextCall> labels = new List<HudTextCall>();
        HudCanvas surface;
        Bitmap card;
        float scale;
        bool pending;

        public TrayMenu()
        {
            if (Theme.HighContrast) { Renderer = new ToolStripSystemRenderer(); return; }
            DropShadowEnabled = false;
            ShowImageMargin = false;
        }

        protected override Padding DefaultPadding {
            get {
                if (Theme.HighContrast) return base.DefaultPadding;
                int Pad(int shadow) => Theme.Px(shadow + Inset, scale > 0 ? scale : 1);
                return new Padding(Pad(Shadow.Left), Pad(Shadow.Top), Pad(Shadow.Right), Pad(Shadow.Bottom));
            }
        }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                if (!Theme.HighContrast) cp.ExStyle |= Win32.WS_EX_LAYERED;
                return cp;
            }
        }

        protected override void OnOpening(CancelEventArgs e)
        {
            base.OnOpening(e);
            if (e.Cancel || Theme.HighContrast) return;
            scale = Theme.Scale(this);
            Padding = DefaultPadding;
            MinimumSize = new Size(Theme.Px(CardWidth + Shadow.Horizontal, scale), 0);
            int width = Theme.Px(CardWidth - 2 * Inset, scale);
            SuspendLayout();
            try {
                bool gap = false;
                foreach (ToolStripItem item in Items) {
                    if (!item.Available) continue;
                    bool separator = item is ToolStripSeparator;
                    item.AutoSize = false;
                    item.Margin = new Padding(Padding.Left, gap && !separator ? Theme.Px(2, scale) : 0, 0, 0);
                    item.Size = new Size(width, Theme.Px(separator ? 9 : 32, scale));
                    gap = !separator;
                }
            } finally { ResumeLayout(); }
            card?.Dispose();
            card = null;
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            if (!Theme.HighContrast) RenderMenu();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (!Theme.HighContrast && (e.X < Shadow.Left * scale || e.X >= Width - Shadow.Right * scale
                || e.Y < Shadow.Top * scale || e.Y >= Height - Shadow.Bottom * scale)) {
                Close(ToolStripDropDownCloseReason.AppClicked);
                return;
            }
            base.OnMouseDown(e);
        }

        protected override void OnInvalidated(InvalidateEventArgs e)
        {
            base.OnInvalidated(e);
            if (pending || Theme.HighContrast || !Visible || !IsHandleCreated || scale <= 0) return;
            pending = true;
            BeginInvoke(new Action(() => {
                pending = false;
                if (Visible) RenderMenu();
            }));
        }

        void RenderMenu()
        {
            if (surface == null || surface.Size != Size) {
                surface?.Dispose();
                surface = new HudCanvas(Width, Height);
            }
            float width = Width / scale - Shadow.Horizontal;
            if (card == null || card.Size != Size) {
                card?.Dispose();
                card = new Bitmap(Width, Height);
                using (var g = Graphics.FromImage(card)) {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.ScaleTransform(scale, scale);
                    g.TranslateTransform(Shadow.Left, Shadow.Top);
                    HudForm.DrawCard(g, new SizeF(width, Height / scale - Shadow.Vertical));
                }
            }
            labels.Clear();
            using (var g = Graphics.FromImage(surface.Bitmap)) {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImageUnscaled(card, 0, 0);
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(scale, scale);
                g.TranslateTransform(Shadow.Left, Shadow.Top);
                foreach (ToolStripItem item in Items) {
                    if (!item.Available) continue;
                    float y = item.Bounds.Y / scale - Shadow.Top;
                    if (item is ToolStripSeparator) {
                        HudMenuDraw.Separator(g, Inset, width, ref y);
                        continue;
                    }
                    var glyph = (HudGlyph)item.Tag;
                    var row = new RectangleF(Inset, y, width - 2 * Inset, item.Height / scale);
                    labels.Add(HudMenuDraw.Row(g, row, glyph, item.Text, item.Enabled, glyph == HudGlyph.Power,
                        item.Enabled && item.Selected, ((ToolStripMenuItem)item).Checked));
                }
            }
            HudText.DrawBatch(surface, labels, scale, Shadow.Left, Shadow.Top);
            Win32.CommitLayeredHdc(Handle, Location, surface.Hdc, Size, 255);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { surface?.Dispose(); card?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
