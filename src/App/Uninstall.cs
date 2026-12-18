using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Annex.Core;
using Annex.Hud;

namespace Annex.App
{
    static class Uninstall
    {
        internal static Form Dialog(Removal removal, string root)
        {
            float scale = Theme.Scale(null);
            var title = Theme.DialogTitle(scale);
            var form = Theme.CreateDialog("Annex", Theme.DialogBody(scale), title);
            int Px(int value) => Theme.Px(value, scale);
            int pad = Px(Theme.DialogInset), width = Px(394), y = pad;
            void Text(string value, Color color, Font font)
            {
                var label = new Label { Text = value, UseMnemonic = false, ForeColor = color, Font = font,
                    Left = pad, Top = y, AutoSize = true, MaximumSize = new Size(width, 0) };
                form.Controls.Add(label);
                y += label.PreferredHeight + Px(10);
            }
            void Option(string label, bool selected, Action<bool> set)
            {
                var box = new AnnexCheckBox { Text = label, AutoSize = true, UseMnemonic = false,
                    Left = pad, Top = y, Checked = selected, ForeColor = Theme.Text, BackColor = HudPalette.Dialog };
                box.CheckedChanged += delegate { set(box.Checked); };
                form.Controls.Add(box);
                width = Math.Max(width, box.PreferredSize.Width);
                y += box.PreferredSize.Height + Px(6);
            }
            Text("Uninstall Annex?", Theme.Text, title);
            Text("Remove Annex and its sign-in shortcut. Restore Windows settings that still match the values Annex applied.", Theme.Text, form.Font);
            Text(root, Theme.Muted, form.Font);
            y += Px(4);
            Option("Remove settings and saved sign-in", removal.Settings, v => removal.Settings = v);
            if (removal.HasSunshine) Option("Remove Sunshine installed by Annex", removal.Sunshine, v => removal.Sunshine = v);
            if (removal.HasProfiles) Option("Remove isolated browser and VS Code profiles", removal.Profiles, v => removal.Profiles = v);
            var cancel = AnnexDialog.MakeButton("Cancel", ButtonKind.Secondary, DialogResult.Cancel, scale);
            var remove = AnnexDialog.MakeButton("Uninstall", ButtonKind.Danger, DialogResult.OK, scale);
            AnnexDialog.LayoutButtonRow(form, pad + width, y, cancel, remove);
            form.CancelButton = form.AcceptButton = cancel;
            form.Shown += delegate { cancel.Focus(); };
            return form;
        }

        public static Removal Confirm(IWin32Window owner, string root)
        {
            try {
                if (!InstallationIdentity.SameRoot(root, InstallationIdentity.Load()))
                    throw new IOException("Open the registered copy of Annex to uninstall it.");
                WindowsSettings.EnsureSignedOut();
                WindowsSettings.RequiresElevation(root);
                var plan = new Removal(root, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                using var dialog = Dialog(plan, root);
                return dialog.ShowDialog(owner) == DialogResult.OK ? plan : null;
            } catch (Exception ex) { AnnexDialog.Tell(owner, "Cannot uninstall Annex", ex.Message, true); return null; }
        }

        public static int Run(string root, Removal plan)
        {
            if (plan == null) return 1;
            try {
                if (WindowsSettings.RequiresElevation(root)) {
                    if (DesktopSetup.Run(root, null, true) != 0) throw new IOException("Windows settings could not be restored. Annex is still installed.");
                } else WindowsSettings.Restore(root);
                plan.Finish();
                return 0;
            } catch (Exception ex) {
                AnnexDialog.Tell(null, "Uninstall incomplete", ex.Message, true);
                return 1;
            }
        }
    }
}
