using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace Annex.Core
{
    static class HelperShortcut
    {
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, IntPtr data, uint flags);
            void GetIDList(out IntPtr list);
            void SetIDList(IntPtr list);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int count);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int count);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short key);
            void SetHotkey(short key);
            void GetShowCmd(out int command);
            void SetShowCmd(int command);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr owner, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        }

        static IShellLinkW Create() => (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046")));

        public static Finding Inspect(string path, string root)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == default) {
                var shortcut = Create();
                ((IPersistFile)shortcut).Load(path, 0);
                var buffer = new StringBuilder(32768);
                shortcut.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 4);
                string target = buffer.ToString();
                shortcut.GetArguments(buffer, buffer.Capacity);
                if (buffer.ToString() == "-agent" && string.Equals(Path.GetFileName(target), "Annex.exe", StringComparison.OrdinalIgnoreCase)) {
                    if (string.Equals(target, Path.Combine(root, "Annex.exe"), StringComparison.OrdinalIgnoreCase))
                        return new Finding.Ready(Check.Startup, "Registered");
                    return new Finding.Change(Check.Startup, "Different folder", target);
                }
            }
            return new Finding.Issue(Check.Startup, "Customized", "Review annex-helper.lnk in your Startup folder. Annex will keep your custom shortcut.");
        }

        public static void Register(string legacy, string root)
        {
            string path = Path.ChangeExtension(legacy, ".lnk");
            var shortcut = Create();
            shortcut.SetPath(Path.Combine(root, "Annex.exe"));
            shortcut.SetArguments("-agent");
            shortcut.SetWorkingDirectory(root);
            shortcut.SetDescription("Annex desktop helper");
            ((IPersistFile)shortcut).Save(path, true);
            if (!(Inspect(path, root) is Finding.Ready)) throw new IOException("Could not verify the Annex startup shortcut.");
            if (File.Exists(legacy)) FileSystem.DeleteFile(legacy, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
    }
}
