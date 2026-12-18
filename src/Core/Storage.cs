using System;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Annex.Platform;

namespace Annex.Core
{
    // Cross-session file lock and atomic read/write helpers shared by ConfigStore and StateStore.
    static class FileLock
    {
        const int LockTimeoutMs = 5000;

        static string MutexKey(string targetPath)
        {
            string sid = Win32.CurrentUserSid != null ? Win32.CurrentUserSid.Value : "";
            return Win32.Sha256Hex(sid + "|" + Path.GetFullPath(targetPath).ToUpperInvariant()).Substring(0, 24);
        }

        static Mutex OpenMutex(string key)
        {
            MutexSecurity security = null;
            if (Win32.CurrentUserSid != null) {
                security = new MutexSecurity();
                security.SetAccessRuleProtection(true, false);
                security.SetOwner(Win32.CurrentUserSid);
                security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), MutexRights.FullControl, AccessControlType.Deny));
                security.AddAccessRule(new MutexAccessRule(Win32.CurrentUserSid, MutexRights.FullControl, AccessControlType.Allow));
            }
            Mutex Create(string prefix) => security != null
                ? new Mutex(false, prefix + "Annex.Store." + key, out _, security)
                : new Mutex(false, prefix + "Annex.Store." + key);
            try { return Create("Global\\"); }
            catch (UnauthorizedAccessException) { return Create("Local\\"); }
        }

        public static void WithLock(string targetPath, Action action)
        {
            if (string.IsNullOrEmpty(targetPath)) throw new ArgumentException("Target path is required.", nameof(targetPath));
            if (action == null) throw new ArgumentNullException(nameof(action));
            using (Mutex mutex = OpenMutex(MutexKey(targetPath))) {
                bool acquired = false;
                try {
                    try { acquired = mutex.WaitOne(LockTimeoutMs); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) throw new TimeoutException("Timed out waiting for exclusive access to " + Path.GetFileName(targetPath) + ".");
                    action();
                } finally {
                    if (acquired) { try { mutex.ReleaseMutex(); } catch (ApplicationException) { } }
                }
            }
        }

        public static T WithLock<T>(string targetPath, Func<T> func)
        {
            if (func == null) throw new ArgumentNullException(nameof(func));
            T result = default;
            WithLock(targetPath, () => { result = func(); });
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
            return code == 32 || code == 33 || code == 183 || code == 1176 || code == 1177;
        }

        static T RetryTransient<T>(Func<T> op)
        {
            for (int attempt = 0; ; attempt++) {
                try { return op(); }
                catch (IOException ex) when (attempt + 1 < MaxAttempts && IsTransientShareError(ex)) {
                    Thread.Sleep(RetryDelayMs);
                }
            }
        }

        public static byte[] TryReadAllBytes(string path, int maxBytes, bool rejectOversize = false)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try {
                return RetryTransient(() => {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                        if (stream.Length > maxBytes) {
                            if (rejectOversize) throw new InvalidDataException("File too large: " + Path.GetFileName(path));
                            return null;
                        }
                        byte[] buffer = new byte[(int)stream.Length];
                        int offset = 0;
                        while (offset < buffer.Length) {
                            int read = stream.Read(buffer, offset, buffer.Length - offset);
                            if (read <= 0) break;
                            offset += read;
                        }
                        if (offset < buffer.Length) Array.Resize(ref buffer, offset);
                        return buffer;
                    }
                });
            } catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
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

            string tempPath = Path.Combine(dir ?? ".", "." + Path.GetFileName(fullTarget) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            try {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                RetryTransient(() => {
                    if (File.Exists(fullTarget)) {
                        if ((File.GetAttributes(fullTarget) & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                            throw new UnauthorizedAccessException(string.Format(CultureInfo.InvariantCulture, "Access to the path '{0}' is denied because it is read-only.", fullTarget));
                        File.Replace(tempPath, fullTarget, null, true);
                    } else {
                        File.Move(tempPath, fullTarget);
                    }
                    return true;
                });
            } finally {
                DeleteQuietly(tempPath);
            }
        }

        public static void WriteAllText(string targetPath, string text) => WriteAllBytes(targetPath, Utf8NoBom.GetBytes(text ?? ""));

        static void DeleteQuietly(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
