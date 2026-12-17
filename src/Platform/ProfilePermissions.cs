using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Annex.Platform
{
    static class ProfilePermissions
    {
        static readonly SecurityIdentifier Administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        static readonly SecurityIdentifier SystemAccount = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        // Setup is elevated, so opening a file for write would test the wrong token.
        public static bool TrustedInstallation(string executable)
        {
            var installer = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
            bool Trusted(IdentityReference id) => Administrators.Equals(id) || SystemAccount.Equals(id) || installer.Equals(id);
            foreach (var acl in new FileSystemSecurity[] { File.GetAccessControl(executable), Directory.GetAccessControl(Path.GetDirectoryName(executable)) }) {
                if (!Trusted(acl.GetOwner(typeof(SecurityIdentifier)))) return false;
                foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
                    if (rule.AccessControlType == AccessControlType.Allow && !Trusted(rule.IdentityReference)
                        && (rule.PropagationFlags & PropagationFlags.InheritOnly) == PropagationFlags.None
                        && (rule.FileSystemRights & ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)) != default) return false;
                }
            }
            return true;
        }

        // Check the descriptor itself so inspection also works in the elevated setup process.
        public static bool Protected(string path, bool directory)
        {
            FileSystemSecurity acl = directory ? (FileSystemSecurity)Directory.GetAccessControl(path) : File.GetAccessControl(path);
            if (!Administrators.Equals(acl.GetOwner(typeof(SecurityIdentifier)))) return false;
            bool read = false, admin = false, system = false;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
                if (rule.AccessControlType != AccessControlType.Allow || rule.PropagationFlags != PropagationFlags.None) return false;
                if (directory && (rule.InheritanceFlags & InheritanceFlags.ObjectInherit) == InheritanceFlags.None) return false;
                if (Administrators.Equals(rule.IdentityReference)) { admin = rule.FileSystemRights == FileSystemRights.FullControl; continue; }
                if (SystemAccount.Equals(rule.IdentityReference)) { system = rule.FileSystemRights == FileSystemRights.FullControl; continue; }
                if (!Win32.CurrentUserSid.Equals(rule.IdentityReference)
                    || (rule.FileSystemRights & ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)) != default) return false;
                read = (rule.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute;
            }
            return read && admin && system;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

        [StructLayout(LayoutKind.Explicit, Size = 52)]
        struct FileInformation
        {
            [FieldOffset(0)] public FileAttributes Attributes;
            [FieldOffset(40)] public uint Links;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);

        // Keep every ancestor below the install root open without delete sharing. Never
        // follow a junction or modify an ACL through a hard link to another file.
        public static SafeFileHandle Pin(string path, bool directory, bool repair)
        {
            const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000, writeOwnerAndDacl = 0xC0000;
            var handle = ElevationPolicy.CreateFile(path, repair ? writeOwnerAndDacl : 0, directory ? 3u : 1u,
                IntPtr.Zero, 3, openReparsePoint | backupSemantics, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) {
                int code = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException(Path.GetFileName(path) + ": " + new Win32Exception(code).Message);
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) != default || directory != ((info.Attributes & FileAttributes.Directory) != default)
                || (!directory && info.Links != 1)) {
                handle.Dispose();
                throw new IOException("Review the linked or unexpected profile entry " + Path.GetFileName(path) + ".");
            }
            return handle;
        }

        public static void Protect(SafeFileHandle handle, bool directory)
        {
            string flags = directory ? "OICI" : "";
            var acl = new RawSecurityDescriptor($"O:BAD:P(A;{flags};FA;;;BA)(A;{flags};FA;;;SY)(A;{flags};0x1200a9;;;{Win32.CurrentUserSid.Value})");
            var bytes = new byte[acl.BinaryLength];
            acl.GetBinaryForm(bytes, 0);
            const uint ownerAndProtectedDacl = 0x80000005;
            if (!SetKernelObjectSecurity(handle, ownerAndProtectedDacl, bytes)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}
