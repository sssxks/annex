using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.VisualBasic.FileIO;

namespace Annex.Core
{
    static class SunshineInstaller
    {
        public const string Marker = "annex-installed.marker";
        const string Release = "https://api.github.com/repos/LizardByte/Sunshine/releases/latest";
        const int Limit = 256 * 1024 * 1024;

        internal static (Uri Url, string Digest) Select(string json, string name)
        {
            var release = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            foreach (var item in (IEnumerable)release["assets"]) {
                var asset = (Dictionary<string, object>)item;
                if ((string)asset["name"] != name) continue;
                if (!asset.TryGetValue("digest", out var raw) || !(raw is string digest) || digest.Length != 71 ||
                    !digest.StartsWith("sha256:", StringComparison.Ordinal)) throw new InvalidDataException("GitHub did not publish a SHA-256 digest.");
                var url = new Uri((string)asset["browser_download_url"]);
                if (!url.AbsoluteUri.StartsWith("https://github.com/LizardByte/Sunshine/releases/download/", StringComparison.OrdinalIgnoreCase)
                    && !url.AbsoluteUri.StartsWith("https://github.com/SunshineStream/Sunshine/releases/download/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unexpected Sunshine download location.");
                return (url, digest.Substring(7));
            }
            throw new InvalidDataException("The latest release has no " + name + ".");
        }

        internal static void Verify(Stream archive, string expected)
        {
            using var sha = SHA256.Create();
            string digest = BitConverter.ToString(sha.ComputeHash(archive)).Replace("-", "");
            if (!string.Equals(expected, digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Sunshine download checksum mismatch.");
            archive.Position = 0;
        }

        public static async Task Install(string root, IProgress<string> step, IProgress<int> progress, CancellationToken token)
        {
            var host = HostConfiguration.Load(root);
            string target = Path.GetDirectoryName(host.ExecutablePath);
            if (Directory.Exists(target)) throw new IOException("The Sunshine folder already exists. Its files were left unchanged.");
            step.Report("Looking up the latest Sunshine release...");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Annex");
            using var release = await http.GetAsync(Release, token);
            release.EnsureSuccessStatusCode();
            string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") == "ARM64" ? "ARM64" : "AMD64";
            var asset = Select(await release.Content.ReadAsStringAsync(), "Sunshine-Windows-" + arch + "-lite.zip");
            step.Report("Downloading Sunshine...");
            using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? 0;
            using var input = await response.Content.ReadAsStreamAsync();
            using var abort = token.Register(input.Dispose);
            using var bytes = new MemoryStream();
            var buffer = new byte[131072];
            int count, last = -1;
            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token)) > 0) {
                if (bytes.Length + count > Limit) throw new InvalidDataException("Sunshine download is too large.");
                bytes.Write(buffer, 0, count);
                int percent = total > 0 ? (int)Math.Min(100, bytes.Length * 100 / total) : 0;
                if (percent != last) progress.Report(last = percent);
            }
            step.Report("Checking SHA-256...");
            bytes.Position = 0;
            Verify(bytes, asset.Digest);
            token.ThrowIfCancellationRequested();
            step.Report("Installing the verified release...");
            string stage = Path.Combine(root, ".sunshine-" + Guid.NewGuid().ToString("N"));
            try {
                using (var zip = new ZipArchive(bytes, ZipArchiveMode.Read)) zip.ExtractToDirectory(stage);
                string[] found = Directory.GetFiles(stage, "sunshine.exe", System.IO.SearchOption.AllDirectories);
                if (found.Length != 1) throw new InvalidDataException("Expected one Sunshine executable.");
                string dir = Path.GetDirectoryName(found[0]);
                string config = Path.Combine(dir, "config");
                Directory.CreateDirectory(config);
                File.WriteAllText(Path.Combine(config, "sunshine.conf"), HostProfiles.BuildConfiguration(HostKind.Sunshine,
                    Path.GetDirectoryName(host.ConfigPath), HostPorts.FindAvailable(HostPorts.Occupied(), 48989, 65514)), new UTF8Encoding(false));
                string apps = Path.Combine(config, "apps.json");
                if (!File.Exists(apps)) File.WriteAllText(apps, HostProfiles.DefaultApps, new UTF8Encoding(false));
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.WriteAllText(Path.Combine(dir, Marker), "Annex Sunshine");
                Directory.Move(dir, target);
            } finally {
                if (Directory.Exists(stage)) FileSystem.DeleteDirectory(stage, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
        }
    }
}
