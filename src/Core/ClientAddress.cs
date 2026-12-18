using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Web.Script.Serialization;

namespace Annex.Core
{
    sealed class ClientAddress
    {
        public readonly string Key, Label, Host;

        public ClientAddress(string key, string label, string host)
        {
            Key = key;
            Label = label;
            Host = host;
        }

        public static readonly ClientAddress Computer = new ClientAddress("computer", "Computer name", Environment.MachineName.ToLowerInvariant());

        public static string Format(string host, int port) =>
            (host.Contains(":") ? "[" + host + "]" : host) + ":" + port.ToString(CultureInfo.InvariantCulture);

        public static bool ValidHost(string host) => !string.IsNullOrWhiteSpace(host) && host.Length <= 253
            && host.IndexOfAny(new[] { '[', ']', '%', '/', '\\' }) < 0 && Uri.CheckHostName(host) != UriHostNameType.Unknown;

        public static IEnumerable<ClientAddress> Lan()
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .Select(n => (Adapter: n, Properties: n.GetIPProperties()))
                .Where(n => n.Properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .OrderBy(n => n.Adapter.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var item in adapters) {
                foreach (var ip in item.Properties.UnicastAddresses.Select(a => a.Address)) {
                    if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)) continue;
                    byte[] bytes = ip.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue;
                    yield return new ClientAddress("lan:" + item.Adapter.Id, item.Adapter.Name, ip.ToString());
                    break;
                }
            }
        }

        internal static IEnumerable<ClientAddress> Node(string key, string label, string dns, string[] ips)
        {
            foreach (string value in ips ?? Array.Empty<string>()) {
                if (IPAddress.TryParse(value, out IPAddress ip) && ip.AddressFamily == AddressFamily.InterNetwork) {
                    yield return new ClientAddress(key + ":ip", label, ip.ToString());
                    break;
                }
            }
            string name = dns?.TrimEnd('.');
            if (ValidHost(name)) yield return new ClientAddress(key + ":dns", label + " DNS", name);
        }

        sealed class Status
        {
            public string BackendState { get; set; }
            public Peer Self { get; set; }
            public Network CurrentTailnet { get; set; }
        }

        sealed class Network { public bool MagicDNSEnabled { get; set; } }
        sealed class Peer
        {
            public string DNSName { get; set; }
            public string[] TailscaleIPs { get; set; }
            public bool Online { get; set; }
        }

        internal static IEnumerable<ClientAddress> ParseStatus(string json)
        {
            var status = new JavaScriptSerializer().Deserialize<Status>(json);
            if (status?.BackendState != "Running" || status.Self?.Online != true) return Array.Empty<ClientAddress>();
            return Node("tailscale", "Tailscale", status.CurrentTailnet?.MagicDNSEnabled == true ? status.Self.DNSName : null, status.Self.TailscaleIPs);
        }

        public static IEnumerable<ClientAddress> Tailscale()
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
            if (!File.Exists(exe)) return Array.Empty<ClientAddress>();
            using var process = Process.Start(new ProcessStartInfo(exe, "status --json --peers=false") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(exe)
            });
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(2500)) {
                process.Kill();
                throw new TimeoutException("Tailscale did not respond.");
            }
            return process.ExitCode == 0 ? ParseStatus(output.GetAwaiter().GetResult()) : Array.Empty<ClientAddress>();
        }
    }
}
