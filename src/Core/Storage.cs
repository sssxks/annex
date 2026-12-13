using System;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Annex.Core
{
    // Cross-session file lock and atomic read/write helpers shared by ConfigStore and StateStore.
    // The launcher (console session) and helper (-agent, child session) share annex.toml and annex.state
    // under the same user account across different Windows sessions.
    static class FileLock
    {
        const int LockTimeoutMs = 5000;
        static readonly SecurityIdentifier CurrentUserSid = ResolveCurrentUserSid();

        static SecurityIdentifier ResolveCurrentUserSid()
        {
            try {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    return identity.User;
            } catch (Exception) {
                return null;
            }
        }

        static string MutexKey(string targetPath)
        {
            string normalized = Path.GetFullPath(targetPath).ToUpperInvariant();
            string sid = CurrentUserSid != null ? CurrentUserSid.Value : "";
            using (SHA256 sha = SHA256.Create()) {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(sid + "|" + normalized));
                return BitConverter.ToString(digest).Replace("-", "").Substring(0, 24);
            }
        }

        static Mutex OpenMutex(string key)
        {
            MutexSecurity security = null;
            if (CurrentUserSid != null) {
                security = new MutexSecurity();
                security.SetAccessRuleProtection(true, false);
                security.SetOwner(CurrentUserSid);
                security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), MutexRights.FullControl, AccessControlType.Deny));
                security.AddAccessRule(new MutexAccessRule(CurrentUserSid, MutexRights.FullControl, AccessControlType.Allow));
            }
            bool created;
            try {
                return security != null
                    ? new Mutex(false, "Global\\Annex.Store." + key, out created, security)
                    : new Mutex(false, "Global\\Annex.Store." + key);
            } catch (UnauthorizedAccessException) {
                return security != null
                    ? new Mutex(false, "Local\\Annex.Store." + key, out created, security)
                    : new Mutex(false, "Local\\Annex.Store." + key);
            }
        }

        public static void WithLock(string targetPath, Action action)
        {
            if (string.IsNullOrEmpty(targetPath)) throw new ArgumentException("Target path is required.", nameof(targetPath));
            if (action == null) throw new ArgumentNullException(nameof(action));
            string key = MutexKey(targetPath);
            using (Mutex mutex = OpenMutex(key)) {
                bool acquired = false;
                try {
                    try {
                        acquired = mutex.WaitOne(LockTimeoutMs);
                    } catch (AbandonedMutexException) {
                        // Previous holder exited unexpectedly; atomic file swaps keep the file on disk consistent.
                        acquired = true;
                    }
                    if (!acquired)
                        throw new TimeoutException("Timed out waiting for exclusive access to " + Path.GetFileName(targetPath) + ".");
                    action();
                } finally {
                    if (acquired) {
                        try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
                    }
                }
            }
        }

        public static T WithLock<T>(string targetPath, Func<T> func)
        {
            if (func == null) throw new ArgumentNullException(nameof(func));
            T result = default(T);
            WithLock(targetPath, delegate { result = func(); });
            return result;
        }
    }

    static class AtomicFile
    {
        const int MaxAttempts = 6;
        const int RetryDelayMs = 15;
        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        static bool IsTransientShareError(IOException ex)
        {
            int code = ex.HResult & 0xFFFF;
            // ERROR_SHARING_VIOLATION (32), ERROR_LOCK_VIOLATION (33), ERROR_UNABLE_TO_MOVE_REPLACEMENT (1176),
            // ERROR_UNABLE_TO_MOVE_REPLACEMENT_2 (1177), ERROR_ALREADY_EXISTS (183).
            return code == 32 || code == 33 || code == 183 || code == 1176 || code == 1177;
        }

        // Reads up to maxBytes using FileShare.ReadWrite | FileShare.Delete so concurrent readers never block atomic swaps.
        // Returns null if the file does not exist or exceeds maxBytes.
        public static byte[] TryReadAllBytes(string path, int maxBytes)
        {
            if (string.IsNullOrEmpty(path)) return null;
            for (int attempt = 0; attempt < MaxAttempts; attempt++) {
                try {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                        if (stream.Length > maxBytes) return null;
                        int length = (int)stream.Length;
                        byte[] buffer = new byte[length];
                        int offset = 0;
                        while (offset < length) {
                            int read = stream.Read(buffer, offset, length - offset);
                            if (read <= 0) break;
                            offset += read;
                        }
                        if (offset == length) return buffer;
                        byte[] trimmed = new byte[offset];
                        Buffer.BlockCopy(buffer, 0, trimmed, 0, offset);
                        return trimmed;
                    }
                } catch (FileNotFoundException) {
                    return null;
                } catch (DirectoryNotFoundException) {
                    return null;
                } catch (IOException ex) when (attempt + 1 < MaxAttempts && IsTransientShareError(ex)) {
                    Thread.Sleep(RetryDelayMs);
                }
            }
            return null;
        }

        public static string TryReadAllText(string path, int maxBytes)
        {
            byte[] bytes = TryReadAllBytes(path, maxBytes);
            if (bytes == null) return null;
            int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        }

        public static void WriteAllBytes(string targetPath, byte[] bytes)
        {
            if (string.IsNullOrEmpty(targetPath)) throw new ArgumentException("Target path is required.", nameof(targetPath));
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            string fullTarget = Path.GetFullPath(targetPath);
            string dir = Path.GetDirectoryName(fullTarget);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tempPath = Path.Combine(
                dir ?? ".",
                "." + Path.GetFileName(fullTarget) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            try {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }

                for (int attempt = 0; attempt < MaxAttempts; attempt++) {
                    try {
                        if (File.Exists(fullTarget)) {
                            // Fail explicitly if destination is read-only rather than silently stripping attributes.
                            if ((File.GetAttributes(fullTarget) & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                                throw new UnauthorizedAccessException(string.Format(CultureInfo.InvariantCulture, "Access to the path '{0}' is denied because it is read-only.", fullTarget));
                            File.Replace(tempPath, fullTarget, null, true);
                        } else {
                            File.Move(tempPath, fullTarget);
                        }
                        return;
                    } catch (IOException ex) when (attempt + 1 < MaxAttempts && IsTransientShareError(ex)) {
                        Thread.Sleep(RetryDelayMs);
                    }
                }
            } finally {
                try {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                } catch (Exception) { }
            }
        }

        public static void WriteAllText(string targetPath, string text)
        {
            WriteAllBytes(targetPath, Utf8NoBom.GetBytes(text ?? ""));
        }
    }
}
