using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.App
{
    // RDP normally registers its input window when the guest hides the mouse.
    // If that happened in view-only mode, focus can return without a registration.
    sealed class RdpMouseCapture
    {
        const ushort GenericDesktop = 1, Mouse = 2;
        const uint Remove = 1, NoLegacy = 0x30, CaptureMouse = 0x200;
        const uint RelativeFlags = NoLegacy | CaptureMouse;

        [StructLayout(LayoutKind.Sequential)]
        struct Device
        {
            public ushort Page, Usage;
            public uint Flags;
            public IntPtr Target;
        }

        static readonly uint DeviceSize = (uint)Marshal.SizeOf<Device>();
        [DllImport("user32.dll")] static extern IntPtr GetFocus();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hwnd, StringBuilder name, int length);
        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetRegisteredRawInputDevices([Out] Device[] devices, ref uint count, uint size);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterRawInputDevices(ref Device device, uint count, uint size);

        IntPtr owner;

        // Mouse registration is process-wide. Never displace a different receiver
        // or unregister one that replaced us after a focus or cursor transition.
        static bool ReadMouse(out Device mouse)
        {
            mouse = default;
            uint count = 0;
            if (GetRegisteredRawInputDevices(null, ref count, DeviceSize) != 0) return false;
            if (count == 0) return true;
            var devices = new Device[count];
            uint found = GetRegisteredRawInputDevices(devices, ref count, DeviceSize);
            if (found == uint.MaxValue) return false;
            for (int i = 0; i < found; i++) {
                if (devices[i].Page == GenericDesktop && devices[i].Usage == Mouse) {
                    mouse = devices[i];
                    break;
                }
            }
            return true;
        }

        public void Resume()
        {
            IntPtr input = GetFocus();
            var name = new StringBuilder(64);
            if (input == IntPtr.Zero || GetClassName(input, name, name.Capacity) == 0 || name.ToString() != "IHWindowClass") return;
            if (!ReadMouse(out Device current) || current.Usage != 0) return;
            var device = new Device { Page = GenericDesktop, Usage = Mouse, Flags = RelativeFlags, Target = input };
            if (!RegisterRawInputDevices(ref device, 1, DeviceSize)) {
                AppLog.Write("Cannot resume raw mouse input: " + Marshal.GetLastWin32Error());
                return;
            }
            owner = input;
            Cursor.Hide();
        }

        public void Release()
        {
            if (owner == IntPtr.Zero) return;
            if (ReadMouse(out Device current) && current.Target == owner && current.Flags == RelativeFlags) {
                var remove = new Device { Page = GenericDesktop, Usage = Mouse, Flags = Remove };
                if (!RegisterRawInputDevices(ref remove, 1, DeviceSize))
                    AppLog.Write("Cannot release raw mouse input: " + Marshal.GetLastWin32Error());
            }
            owner = IntPtr.Zero;
            Cursor.Show();
        }
    }
}
