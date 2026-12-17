using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Annex.Platform;

namespace Annex.Core
{
    static class PipeIdentity
    {
        public static string Name(string root, string sid, uint session)
        {
            string normalized = Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant();
            return "Annex." + sid + "." + session.ToString(CultureInfo.InvariantCulture) + "." + Win32.Sha256Hex(normalized).Substring(0, 20);
        }

        public static string ExecName(string root, string sid, uint session) => Name(root, sid, session) + ".Exec";
    }

    static class PeerIdentity
    {
        public static bool IsTarget(uint target, uint current, uint console) => target > 0 && target <= int.MaxValue && target != current && target != console;
        public static bool MatchesChild(uint target, uint reported, bool querySucceeded, uint current, uint console) => querySucceeded && target == reported && IsTarget(target, current, console);
        public static bool IsAgentSession(int current, int boundSession, uint console) => current > 0 && current == boundSession && (uint)current != console;

        public static bool IsChildSession(int session, uint console, ushort protocolType, string winStation) =>
            session > 0 && (uint)session != console && protocolType == 2
            && !string.IsNullOrEmpty(winStation)
            && !string.Equals(winStation, "Console", StringComparison.OrdinalIgnoreCase)
            && !winStation.StartsWith("RDP-Tcp", StringComparison.OrdinalIgnoreCase);

        public static bool IsServer(string path, int session, string expectedPath, uint expectedSession) =>
            expectedSession > 0 && expectedSession <= int.MaxValue && session == (int)expectedSession && HostController.SamePath(path, expectedPath);

        public static bool IsCaller(string path, int session, string expectedPath, int serverSession) =>
            session > 0 && session != serverSession && HostController.SamePath(path, expectedPath);

        public static bool VerifyClient(NamedPipeServerStream pipe, string expectedPath, int serverSession)
        {
            if (!Win32.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)) throw new Win32Exception(Marshal.GetLastWin32Error());
            ProcessInfo peer = NativeProcess.Peer(pid);
            return IsCaller(peer.ExecutablePath, peer.SessionId, expectedPath, serverSession);
        }

        public static bool VerifyServer(NamedPipeClientStream pipe, string expectedPath, uint expectedSession)
        {
            if (!Win32.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid)) throw new Win32Exception(Marshal.GetLastWin32Error());
            ProcessInfo peer = NativeProcess.Peer(pid);
            return IsServer(peer.ExecutablePath, peer.SessionId, expectedPath, expectedSession);
        }
    }

    static class PipeProtocol
    {
        const int MaxFrame = 4096;
        static readonly UTF8Encoding utf8 = new UTF8Encoding(false, true);

        static void Wait(Task operation, Stream stream, int remaining)
        {
            try {
                if (remaining <= 0 || !operation.Wait(remaining)) {
                    stream.Dispose();
                    _ = operation.ContinueWith(t => GC.KeepAlive(t.Exception), TaskContinuationOptions.OnlyOnFaulted);
                    throw new TimeoutException("The Annex helper did not respond in time.");
                }
            } catch (AggregateException ex) { throw new IOException("Pipe operation failed.", ex.GetBaseException()); }
        }

        static byte[] ReadBytes(Stream stream, int count, Stopwatch clock, int timeout)
        {
            byte[] bytes = new byte[count];
            int offset = 0;
            while (offset < count) {
                Task<int> operation = stream.ReadAsync(bytes, offset, count - offset);
                Wait(operation, stream, timeout - (int)clock.ElapsedMilliseconds);
                int read = operation.Result;
                if (read == 0) throw new EndOfStreamException("The Annex helper disconnected.");
                offset += read;
            }
            return bytes;
        }

        public static string ReadText(Stream stream, int timeout)
        {
            var clock = Stopwatch.StartNew();
            int length = BitConverter.ToInt32(ReadBytes(stream, 4, clock, timeout), 0);
            if (length < 0 || length > MaxFrame) throw new InvalidDataException("Invalid helper frame length.");
            try { return utf8.GetString(ReadBytes(stream, length, clock, timeout)); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid helper text.", ex); }
        }

        public static void WriteText(Stream stream, string text, int timeout)
        {
            byte[] body;
            try { body = utf8.GetBytes(text ?? ""); }
            catch (EncoderFallbackException ex) { throw new InvalidDataException("Invalid helper text.", ex); }
            if (body.Length > MaxFrame) throw new InvalidDataException("Helper message is too large.");
            byte[] packet = new byte[body.Length + 4];
            Buffer.BlockCopy(BitConverter.GetBytes(body.Length), 0, packet, 0, 4);
            Buffer.BlockCopy(body, 0, packet, 4, body.Length);
            Wait(stream.WriteAsync(packet, 0, packet.Length), stream, timeout);
        }
    }

    static class NativeProcess
    {
        public static int CurrentSession() { using (var process = Process.GetCurrentProcess()) return process.SessionId; }

        public static bool IsCurrentSessionChild()
        {
            int session = CurrentSession();
            if (session <= 0) return false;
            uint console = Win32.WTSGetActiveConsoleSessionId();
            if ((uint)session == console) return false;
            IntPtr protoBuf = IntPtr.Zero, nameBuf = IntPtr.Zero;
            try {
                if (!Win32.WTSQuerySessionInformation(IntPtr.Zero, (uint)session, Win32.WTSClientProtocolType, out protoBuf, out uint bytes) || protoBuf == IntPtr.Zero || bytes < 2)
                    return false;
                ushort protocol = (ushort)Marshal.ReadInt16(protoBuf);
                if (!Win32.WTSQuerySessionInformation(IntPtr.Zero, (uint)session, Win32.WTSWinStationName, out nameBuf, out _) || nameBuf == IntPtr.Zero)
                    return false;
                return PeerIdentity.IsChildSession(session, console, protocol, Marshal.PtrToStringUni(nameBuf));
            } finally {
                if (protoBuf != IntPtr.Zero) Win32.WTSFreeMemory(protoBuf);
                if (nameBuf != IntPtr.Zero) Win32.WTSFreeMemory(nameBuf);
            }
        }

        static T WithProcessHandle<T>(uint pid, Func<IntPtr, T> read)
        {
            IntPtr handle = Win32.OpenProcess(0x1000, false, pid);
            if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return read(handle); }
            finally { Win32.CloseHandle(handle); }
        }

        static string QueryImageName(IntPtr handle)
        {
            var path = new StringBuilder(32768);
            uint size = (uint)path.Capacity;
            if (!Win32.QueryFullProcessImageName(handle, 0, path, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return path.ToString();
        }

        static long QueryStartTicks(IntPtr handle)
        {
            if (!Win32.GetProcessTimes(handle, out long created, out _, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return DateTime.FromFileTimeUtc(created).Ticks;
        }

        public static string ProcessPath(uint pid) => WithProcessHandle(pid, QueryImageName);
        internal static long ProcessStartTicks(int pid) => WithProcessHandle((uint)pid, QueryStartTicks);

        public static ProcessInfo Peer(uint pid)
        {
            using (var process = Process.GetProcessById(checked((int)pid)))
                return new ProcessInfo(process.SessionId, ProcessPath(pid), false);
        }

        public static ProcessInfo[] Processes(string executablePath)
        {
            var result = new List<ProcessInfo>();
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executablePath)))
            using (process) {
                int session = -1;
                try {
                    session = process.SessionId;
                    result.Add(WithProcessHandle((uint)process.Id, h => new ProcessInfo(session, QueryImageName(h), false, process.Id, QueryStartTicks(h), null)));
                } catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException) { }
                catch (Win32Exception) { result.Add(new ProcessInfo(session, null, true)); }
            }
            return result.ToArray();
        }

        public static void EndStalledHost(ProcessInfo host)
        {
            try {
                if (ProcessStartTicks(host.ProcessId) != host.StartTimeUtcTicks) return;
                using (var process = Process.GetProcessById(host.ProcessId)) { process.Kill(); process.WaitForExit(5000); return; }
            } catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return; }
            catch (Win32Exception) { }
            try {
                if (ProcessStartTicks(host.ProcessId) != host.StartTimeUtcTicks) return;
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/PID " + host.ProcessId + " /F") {
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var killer = Process.Start(start)) killer?.WaitForExit(15000);
            } catch (Exception ex) { AppLog.Write("could not end stalled host " + host.ProcessId + ": " + ex.Message); }
        }

        public static HostLaunchReceipt StartHost(HostProfile profile)
        {
            if (profile.CurrentIdentity() != profile.Identity) throw new IOException("The host configuration changed. Refresh and confirm startup again.");
            if (HostPorts.Collides(profile.BasePort, HostPorts.Occupied())) throw new IOException("An Annex host TCP or UDP port is already in use. No existing listener was stopped. Close the conflicting app or change the host configuration.");
            string exe = profile.Installation.ExecutablePath;
            Process started;
            using (IDisposable held = ElevationPolicy.Hold(exe, profile.ConfigPath)) {
                bool elevate = held != null && ElevationPolicy.CanElevate(exe, profile.ConfigPath);
                ElevationPolicy.LastLaunchNote = elevate ? null : ElevationPolicy.UnelevatedNote;
                started = Process.Start(new ProcessStartInfo(exe, NativeArguments.Join(profile.Arguments)) {
                    UseShellExecute = true, Verb = elevate ? "runas" : null, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(exe)
                });
            }
            using (var process = started) {
                if (process == null) throw new IOException("Windows did not return a host process.");
                long ticks = ProcessStartTicks(process.Id);
                if (process.WaitForExit(1200)) throw new IOException("The host exited during startup (exit code " + process.ExitCode + "). Check " + Path.Combine(profile.DataDirectory, "sunshine.log") + ".");
                if (process.SessionId != CurrentSession() || !HostController.SamePath(ProcessPath((uint)process.Id), exe)) throw new IOException("The host did not start in this Annex desktop.");
                return new HostLaunchReceipt(process.Id, ticks, profile.Identity);
            }
        }
    }

    sealed class AgentClient
    {
        public const string OutdatedAgent = "The Annex helper in this desktop is from a different or older Annex.exe. Use End session, then Start desktop to load the current helper.";
        readonly string root;
        public AgentClient(string baseDirectory) { root = baseDirectory; }

        public AgentReply Request(uint childSessionId, AgentRequest request)
        {
            try {
                string encoded = AgentCodec.Encode(request);
                bool found = Win32.WTSGetChildSessionId(out uint reported);
                if (!PeerIdentity.MatchesChild(childSessionId, reported, found, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId()))
                    return new AgentReply { Status = new HostSnapshot(HostState.Unavailable, "Connect the actual Annex desktop before controlling its host.", 0) };
                using (var pipe = new NamedPipeClientStream(".", PipeIdentity.Name(root, Win32.CurrentUserSid.Value, childSessionId), PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification)) {
                    pipe.Connect(750);
                    if (!PeerIdentity.VerifyServer(pipe, System.Windows.Forms.Application.ExecutablePath, childSessionId))
                        throw new UnauthorizedAccessException("The helper's application or Windows session does not match.");
                    PipeProtocol.WriteText(pipe, encoded, 2000);
                    return AgentCodec.DecodeReply(PipeProtocol.ReadText(pipe, 2500));
                }
            } catch (UnauthorizedAccessException) {
                return new AgentReply { Status = new HostSnapshot(HostState.Unavailable, OutdatedAgent, 0), Diagnostic = "" };
            } catch (InvalidDataException) {
                return new AgentReply { Status = new HostSnapshot(HostState.Unavailable, "Annex helper upgrade/repair required. Restart this folder's Annex.exe -agent inside the Annex desktop, or use Setup / repair and reconnect after saving work. Folder: " + root, 0) };
            } catch (Exception ex) {
                if (ForeignAgentRunning(childSessionId)) return new AgentReply { Status = new HostSnapshot(HostState.Unavailable, OutdatedAgent, 0), Diagnostic = "" };
                if (AgentStartup.Disabled()) return new AgentReply { Status = new HostSnapshot(HostState.Unavailable, AgentStartup.DisabledMessage, 0), Diagnostic = "" };
                return new AgentReply { Status = new HostSnapshot(HostState.Unavailable, "Annex helper unavailable for " + root + ". Use Setup / repair, then restart this folder's helper inside the Annex desktop. " + ex.Message, 0) };
            }
        }

        static bool ForeignAgentRunning(uint childSessionId)
        {
            string own = System.Windows.Forms.Application.ExecutablePath;
            foreach (var process in Process.GetProcessesByName("Annex"))
            using (process) {
                try {
                    if (process.SessionId != childSessionId) continue;
                    string path = NativeProcess.ProcessPath((uint)process.Id);
                    if (path != null && !string.Equals(path, own, StringComparison.OrdinalIgnoreCase)) return true;
                } catch (Exception) { }
            }
            return false;
        }
    }

    static class SessionAgent
    {
        public static PipeSecurity CreatePipeSecurity(SecurityIdentifier user)
        {
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(user);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            return security;
        }

        internal static void Log(string root, string message)
        {
            try { File.AppendAllText(Path.Combine(root, "autostart.log"), DateTime.Now.ToString("o") + " " + message + Environment.NewLine); } catch { }
        }

        public static int Run(string baseDirectory)
        {
            try {
                int session = NativeProcess.CurrentSession();
                SecurityIdentifier user = Win32.CurrentUserSid;
                if (session <= 0 || user == null) return 1;
                string name = PipeIdentity.Name(baseDirectory, user.Value, (uint)session);
                using (var singleton = new Mutex(false, "Local\\" + name + ".Agent", out bool created)) {
                    if (!created) return 0;
                    Func<bool> isChild = () => PeerIdentity.IsAgentSession(NativeProcess.CurrentSession(), session, Win32.WTSGetActiveConsoleSessionId());
                    var service = new AgentService(baseDirectory, session, new NativeHostDiscovery(), NativeProcess.Processes, NativeProcess.StartHost, isChild);
                    bool environmentApplied = NativeProcess.IsCurrentSessionChild()
                        && SessionEnvironment.TryApplyCurrentSession(session, msg => Log(baseDirectory, msg));
                    PipeSecurity security = CreatePipeSecurity(user);
                    if (NativeProcess.IsCurrentSessionChild()) CursorChannel.Start(name, security, session, msg => Log(baseDirectory, msg));
                    using (ExecServer.Start(PipeIdentity.ExecName(baseDirectory, user.Value, (uint)session), security,
                        System.Windows.Forms.Application.ExecutablePath, session, isChild, msg => Log(baseDirectory, msg)))
                    for (;;)
                    using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security)) {
                        pipe.WaitForConnection();
                        try {
                            if (!PeerIdentity.VerifyClient(pipe, System.Windows.Forms.Application.ExecutablePath, session))
                                throw new UnauthorizedAccessException("Only this install's launcher in a parent session may control its host.");
                            if (!environmentApplied)
                                environmentApplied = SessionEnvironment.TryApplyCurrentSession(session, msg => Log(baseDirectory, msg));
                            string command = PipeProtocol.ReadText(pipe, 2000);
                            AgentReply reply;
                            try { reply = service.Handle(AgentCodec.DecodeRequest(command)); }
                            catch (InvalidDataException) { reply = new AgentReply { Status = new HostSnapshot(HostState.Unavailable, "Helper upgrade/repair required. This helper requires protocol version 2.", 0) }; }
                            PipeProtocol.WriteText(pipe, AgentCodec.Encode(reply), 2000);
                        } catch (Exception ex) { Log(baseDirectory, "helper request failed: " + ex.Message); }
                    }
                }
            } catch (Exception ex) { Log(baseDirectory, "helper failed: " + ex.Message); return 1; }
        }
    }

    static class AgentStartup
    {
        public const string DisabledMessage = "Windows has the Annex helper turned off in Startup apps. Turn on \"annex-helper\" in Settings > Apps > Startup (or Task Manager > Startup apps), then End session and Start desktop.";

        public static bool Disabled()
        {
            try { return ReadDisabled(); } catch (Exception) { return false; }
        }

        public static bool ReadDisabled()
        {
            var value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", "annex-helper.cmd", null) as byte[];
            return value != null && value.Length > 0 && (value[0] & 1) == 1;
        }
    }

    static class SessionEnvironment
    {
        public const string VSCodeAppDataVariable = "VSCODE_APPDATA";
        const string VolatileRoot = "Volatile Environment";

        public static bool WriteSessionVariables(RegistryKey hive, string volatileRootSubKey, int session, string localAppData)
        {
            if (hive == null || string.IsNullOrEmpty(volatileRootSubKey) || session <= 0 || string.IsNullOrWhiteSpace(localAppData)) return false;
            string vscodeAppData = AppLauncher.VSCodeAppDataRoot(localAppData);
            Directory.CreateDirectory(vscodeAppData);
            string subKey = volatileRootSubKey.TrimEnd('\\') + "\\" + session.ToString(CultureInfo.InvariantCulture);
            using (RegistryKey key = hive.OpenSubKey(subKey, true)) {
                if (key == null) return false;
                if (!string.Equals(key.GetValue(VSCodeAppDataVariable, null) as string, vscodeAppData, StringComparison.Ordinal))
                    key.SetValue(VSCodeAppDataVariable, vscodeAppData, RegistryValueKind.String);
                return true;
            }
        }

        public static bool TryPrepareChildSession(int childSession) =>
            TryWrite(childSession, applyProcess: false, msg => AppLog.Write("child session environment prepare failed: " + msg));

        public static bool TryApplyCurrentSession(int session, Action<string> log) =>
            TryWrite(session, applyProcess: true, msg => log?.Invoke("child environment setup failed: " + msg));

        static bool TryWrite(int session, bool applyProcess, Action<string> onError)
        {
            if (session <= 0) return false;
            try {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (applyProcess) {
                    string vscodeAppData = AppLauncher.VSCodeAppDataRoot(localAppData);
                    Directory.CreateDirectory(vscodeAppData);
                    Environment.SetEnvironmentVariable(VSCodeAppDataVariable, vscodeAppData, EnvironmentVariableTarget.Process);
                }
                bool wrote = WriteSessionVariables(Registry.CurrentUser, VolatileRoot, session, localAppData);
                if (applyProcess) {
                    ThreadPool.QueueUserWorkItem(delegate {
                        try { Win32.SendMessageTimeout(Win32.HWND_BROADCAST, (uint)Win32.WM_SETTINGCHANGE, UIntPtr.Zero, "Environment", Win32.SMTO_ABORTIFHUNG, 1000, out _); } catch { }
                    });
                }
                return wrote;
            } catch (Exception ex) { onError?.Invoke(ex.Message); return false; }
        }
    }
}
