using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Annex.Platform;

namespace Annex.Core
{
    static class WindowsSettings
    {
        internal static readonly Check[] Dwords = { Check.RemoteDesktop, Check.FrameInterval, Check.Background, Check.Graphics };

        public static (string Path, string Name, int Target) Setting(Check check) => check switch {
            Check.RemoteDesktop => (DesktopSetup.TerminalServerKey, "fDenyTSConnections", 0),
            Check.FrameInterval => (DesktopSetup.WinStationsKey, "DWMFRAMEINTERVAL", 8),
            Check.Background => (DesktopSetup.ClientKey, "RemoteDesktop_SuppressWhenMinimized", 2),
            Check.Graphics => (HardwareGraphics.PolicyKey, HardwareGraphics.ValueName, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(check))
        };

        static ref SettingSnapshot<int?> Slot(SetupSnapshot snapshot, Check check)
        {
            switch (check) {
                case Check.RemoteDesktop: return ref snapshot.RemoteDesktop;
                case Check.FrameInterval: return ref snapshot.FrameInterval;
                case Check.Background: return ref snapshot.Background;
                case Check.Graphics: return ref snapshot.Graphics;
                default: throw new ArgumentOutOfRangeException(nameof(check));
            }
        }

        static bool Sessions() => Win32.ChildSessionsEnabled(out bool enabled) ? enabled
            : throw new IOException("Could not read Windows child session settings.");

        static int? Read(Check check)
        {
            var setting = Setting(check);
            object value = Registry.GetValue(setting.Path, setting.Name, null);
            if (value == null || value is int) return (int?)value;
            throw new InvalidDataException("Unexpected registry type for " + setting.Name + ".");
        }

        internal static void Capture(SetupSnapshot snapshot, Check check, Func<Check, int?> read, Func<bool> sessions)
        {
            if (check == Check.Sessions) snapshot.Sessions ??= new SettingSnapshot<bool>(sessions(), true);
            else Slot(snapshot, check) ??= new SettingSnapshot<int?>(read(check), Setting(check).Target);
        }

        // The state file is writable by the user. Bind privileged rollbacks to the
        // values captured by elevated setup, independent of the file's checksum.
        const string VerificationKey = @"SOFTWARE\Annex\Setup";
        static string Owner => Win32.CurrentUserSid.Value;

        internal static string MachineDigest(SetupSnapshot value)
        {
            if (value == null) return null;
            var machine = new SetupSnapshot {
                RemoteDesktop = value.RemoteDesktop, FrameInterval = value.FrameInterval,
                Graphics = value.Graphics, Sessions = value.Sessions
            };
            if (machine.Sessions?.ShouldRestore(true) != true &&
                !Dwords.Any(c => Slot(machine, c)?.ShouldRestore(Setting(c).Target) == true)) return null;
            return Win32.Sha256Hex(Convert.ToBase64String(machine.Encode()));
        }

        static void Validate(SetupSnapshot snapshot)
        {
            if (snapshot == null || snapshot.Sessions?.Applied == false ||
                Dwords.Any(c => Slot(snapshot, c) is SettingSnapshot<int?> item && item.Applied != Setting(c).Target))
                throw new InvalidDataException("Missing or invalid setup snapshot.");
        }

        static void Verify(SetupSnapshot snapshot)
        {
            if (snapshot != null) Validate(snapshot);
            using var key = Registry.LocalMachine.OpenSubKey(VerificationKey);
            if (!Equals(key?.GetValue(Owner), MachineDigest(snapshot)))
                throw new InvalidDataException("The Windows restore record does not match annex.state. Recover the original file before continuing.");
        }

        public static void Record(string root, Check? only = null)
        {
            FileLock.WithLock(StateStore.FilePath(root), () => {
                string digest = null;
                SetupSnapshot previous = null;
                StateStore.Update(root, data => {
                    previous = data.Setup == null ? null : SetupSnapshot.Decode(data.Setup.Encode());
                    Verify(data.Setup);
                    var snapshot = data.Setup ??= new SetupSnapshot();
                    if (only.HasValue) Capture(snapshot, only.Value, Read, Sessions);
                    else {
                        Capture(snapshot, Check.Sessions, Read, Sessions);
                        foreach (var check in Dwords) Capture(snapshot, check, Read, Sessions);
                    }
                    digest = MachineDigest(snapshot);
                });
                if (digest == null || digest == MachineDigest(previous)) return;
                try {
                    using var key = Registry.LocalMachine.CreateSubKey(VerificationKey);
                    key.SetValue(Owner, digest);
                } catch {
                    StateStore.Update(root, data => data.Setup = previous, required: true);
                    throw;
                }
            });
        }

        public static void Write(Check check, int? value)
        {
            var setting = Setting(check);
            if (value.HasValue) Registry.SetValue(setting.Path, setting.Name, value.Value, RegistryValueKind.DWord);
            else {
                var hive = check == Check.Background ? Registry.CurrentUser : Registry.LocalMachine;
                using var key = hive.OpenSubKey(setting.Path.Substring(setting.Path.IndexOf('\\') + 1), true);
                key?.DeleteValue(setting.Name, false);
            }
            if (Read(check) != value) throw new IOException("Could not verify " + setting.Name + ".");
        }

        internal static void RestoreValues(SetupSnapshot snapshot, Func<Check, int?> read, Action<Check, int?> write,
            Func<bool> sessions, Action<bool> setSessions)
        {
            Validate(snapshot);
            foreach (var check in Dwords) {
                var item = Slot(snapshot, check);
                if (item != null && item.ShouldRestore(read(check))) write(check, item.Original);
            }
            if (snapshot.Sessions != null && snapshot.Sessions.ShouldRestore(sessions())) setSessions(snapshot.Sessions.Original);
        }

        public static bool RequiresElevation(string root)
        {
            var snapshot = StateStore.ReadRequired(root).Setup;
            Validate(snapshot);
            Verify(snapshot);
            return MachineDigest(snapshot) != null;
        }

        public static void Restore(string root)
        {
            if (!InstallationIdentity.SameRoot(root, InstallationIdentity.Load()))
                throw new IOException("Run uninstall from the registered Annex folder.");
            EnsureSignedOut();
            FileLock.WithLock(StateStore.FilePath(root), () => {
                var snapshot = StateStore.ReadRequired(root).Setup;
                Verify(snapshot);
                RestoreValues(snapshot, Read, Write, Sessions, enabled => {
                    if (!Win32.WTSEnableChildSessions(enabled) || Sessions() != enabled)
                        throw new IOException("Could not restore Windows child sessions.");
                });
                // A retry after interrupted file cleanup must not replay a completed restore.
                StateStore.Update(root, data => {
                    if (data.Setup == null || !snapshot.Encode().SequenceEqual(data.Setup.Encode()))
                        throw new IOException("Setup changed during restore. Check annex.state.");
                    data.Setup = new SetupSnapshot();
                }, required: true);
                if (MachineDigest(snapshot) != null) {
                    try {
                        using var key = Registry.LocalMachine.OpenSubKey(VerificationKey, true);
                        key.DeleteValue(Owner);
                    } catch {
                        StateStore.Update(root, data => data.Setup = snapshot, required: true);
                        throw;
                    }
                }
            });
        }

        public static void EnsureSignedOut()
        {
            if (NativeProcess.IsCurrentSessionChild() || (Win32.WTSGetChildSessionId(out uint id) && id != 0 && id != uint.MaxValue))
                throw new IOException("Save your work and sign out of the Annex desktop first.");
        }
    }
}
