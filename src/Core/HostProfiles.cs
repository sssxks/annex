using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using Annex.Platform;

namespace Annex.Core
{
    sealed class NetworkPort
    {
        public readonly bool Tcp;
        public readonly int Port;
        public NetworkPort(bool tcp, int port) { Tcp = tcp; Port = port; }
    }

    static class HostPorts
    {
        public static NetworkPort[] Family(int port)
        {
            if (port < 1029 || port > 65514) throw new ArgumentOutOfRangeException(nameof(port), "The complete host port family must fit from 1029 to 65514.");
            return new[] {
                new NetworkPort(true, port - 5), new NetworkPort(true, port), new NetworkPort(true, port + 1), new NetworkPort(true, port + 21),
                new NetworkPort(false, port + 9), new NetworkPort(false, port + 10), new NetworkPort(false, port + 11)
            };
        }

        public static int FindAvailable(NetworkPort[] occupied, int first, int last)
        {
            Family(first); Family(last);
            if (last < first) throw new ArgumentOutOfRangeException(nameof(last));
            for (int candidate = first; candidate <= last; candidate++) if (!Collides(candidate, occupied)) return candidate;
            throw new IOException("No free Annex host port family is available. Close the conflicting listener or choose another configuration.");
        }

        public static bool Collides(int port, NetworkPort[] occupied) =>
            Family(port).Any(p => (occupied ?? Array.Empty<NetworkPort>()).Any(o => p.Tcp == o.Tcp && p.Port == o.Port));

        public static NetworkPort[] Occupied()
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            return props.GetActiveTcpListeners().Select(e => new NetworkPort(true, e.Port))
                .Concat(props.GetActiveUdpListeners().Select(e => new NetworkPort(false, e.Port))).ToArray();
        }
    }

    static class NativeArguments
    {
        public static string Quote(string argument)
        {
            if (argument == null || argument.IndexOf('\0') >= 0) throw new ArgumentException("Invalid native argument.", nameof(argument));
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char ch in argument) {
                if (ch == '\\') { slashes++; continue; }
                result.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes).Append(ch);
                slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        public static string Join(string[] arguments) => string.Join(" ", arguments.Select(Quote));
    }

    sealed class HostProfile
    {
        public readonly HostInstallation Installation;
        public readonly string ConfigPath, DataDirectory, Identity, InstallRoot;
        public readonly int BasePort;
        public readonly string[] Arguments;
        public string ReceiptKey => HostProfiles.Digest(DataDirectory.ToUpperInvariant()).Substring(0, 16);

        public HostProfile(HostInstallation installation, string config, string directory, int port, string installRoot)
        {
            Installation = installation; ConfigPath = config; DataDirectory = directory; BasePort = port; InstallRoot = installRoot;
            Arguments = new[] { config };
            Identity = CurrentIdentity();
        }

        public string CurrentIdentity() => HostProfiles.Digest(Installation.Id + "|" + ConfigPath.ToUpperInvariant() + "|" + HostProfiles.ReadConfiguration(ConfigPath));
    }

    static class HostProfiles
    {
        internal static string Digest(string text) => Win32.Sha256Hex(text, lowercase: true);
        internal static string ReadConfiguration(string path) =>
            new FileInfo(path).Length > 1024 * 1024 ? throw new InvalidDataException("The host configuration exceeds 1 MiB.") : File.ReadAllText(path);

        static string Validate(HostInstallation host)
        {
            if (string.IsNullOrWhiteSpace(host.Version) || !char.IsDigit(host.Version[0]))
                return "This host has no recognized version metadata. Choose a released Sunshine or Apollo build.";
            if (host.Kind == HostKind.VibePollo)
                return "VibePollo was detected, but starting it inside Annex is not supported yet: its shared helper/display state and simultaneous instances need verification. Install Sunshine or Apollo for the Annex desktop; your main host can stay installed.";
            return null;
        }

        internal static string BuildConfiguration(HostKind kind, string directory, int basePort)
        {
            HostPorts.Family(basePort);
            if (directory.IndexOfAny(new[] { '#', '\r', '\n', '"' }) >= 0)
                throw new NotSupportedException("The Annex host folder contains characters that the host configuration cannot represent. Move Annex to a folder without # or quotes.");
            var config = new StringBuilder();
            config.AppendLine("# Annex desktop. Independent from the main host.");
            config.AppendLine("sunshine_name = " + Environment.MachineName + " Annex");
            config.AppendLine("port = " + basePort.ToString(CultureInfo.InvariantCulture));
            config.AppendLine("capture = wgc");
            config.AppendLine("dd_configuration_option = disabled");
            if (kind == HostKind.Apollo) config.AppendLine("isolated_virtual_display_option = disabled");
            config.AppendLine("install_steam_audio_drivers = disabled");
            config.AppendLine("upnp = disabled");
            string[] keys = { "file_state", "credentials_file", "pkey", "cert", "file_apps", "log_path" };
            string[] files = { "sunshine_state.json", "credentials.json", "private-key.pem", "certificate.pem", "apps.json", "sunshine.log" };
            for (int i = 0; i < keys.Length; i++) config.AppendLine(keys[i] + " = " + Path.Combine(directory, files[i]));
            return config.ToString();
        }

        internal const string DefaultApps = "{\"env\":{},\"apps\":[{\"name\":\"Desktop\",\"image-path\":\"desktop.png\"}]}";

        internal static string ExternalDirectory(string root, HostInstallation host) =>
            Path.Combine(Path.GetFullPath(root), "Hosts", Digest(host.Kind + "|" + host.ExecutablePath.ToUpperInvariant()));

        public static HostProfile Prepare(string installRoot, HostInstallation host, NetworkPort[] occupied)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            string error = Validate(host);
            if (error != null) throw new NotSupportedException(error);
            if (!File.Exists(host.ExecutablePath)) throw new FileNotFoundException("The selected host executable is no longer installed.");

            var legacy = HostConfiguration.Load(installRoot);
            bool managed = host.Kind == HostKind.Sunshine && HostController.SamePath(host.ExecutablePath, legacy.ExecutablePath);
            string directory = managed ? Path.GetDirectoryName(legacy.ConfigPath) : ExternalDirectory(installRoot, host);
            string config = managed ? legacy.ConfigPath : Path.Combine(directory, "sunshine.conf");
            Directory.CreateDirectory(directory);
            int port;
            if (File.Exists(config)) {
                port = HostConfiguration.ParsePort(ReadConfiguration(config));
                HostPorts.Family(port);
            } else {
                port = HostPorts.FindAvailable(occupied, 48989, 65514);
                byte[] bytes = new UTF8Encoding(false).GetBytes(BuildConfiguration(host.Kind, directory, port));
                using (var output = new FileStream(config, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) output.Write(bytes, 0, bytes.Length);
                string apps = Path.Combine(directory, "apps.json");
                if (!File.Exists(apps)) File.WriteAllText(apps, DefaultApps, new UTF8Encoding(false));
            }
            return new HostProfile(host, config, directory, port, Path.GetFullPath(installRoot));
        }
    }

    sealed class HostLaunchReceipt
    {
        public readonly int ProcessId;
        public readonly long StartTimeUtcTicks;
        public readonly string ProfileIdentity;
        public HostLaunchReceipt(int pid, long ticks, string identity) { ProcessId = pid; StartTimeUtcTicks = ticks; ProfileIdentity = identity; }
        public bool SameProcess(ProcessInfo process) => ProcessId > 0 && StartTimeUtcTicks > 0 && ProcessId == process.ProcessId && StartTimeUtcTicks == process.StartTimeUtcTicks;
    }
}
