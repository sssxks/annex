using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Annex.Core
{
    sealed class StateData
    {
        public byte[] Credential;
        public byte[] Backdrop;
        public string HostSelection;
        public readonly Dictionary<string, HostLaunchReceipt> LaunchReceipts =
            new Dictionary<string, HostLaunchReceipt>(StringComparer.OrdinalIgnoreCase);

        public HostLaunchReceipt GetReceipt(string profileKey) =>
            !string.IsNullOrEmpty(profileKey) && LaunchReceipts.TryGetValue(profileKey, out HostLaunchReceipt receipt) ? receipt : null;
    }

    // Versioned TLV binary codec for annex.state ("ANXS" v1).
    static class StateCodec
    {
        static readonly byte[] Magic = { (byte)'A', (byte)'N', (byte)'X', (byte)'S' };
        const ushort CurrentVersion = 1;
        const byte TagCredential = 1, TagBackdrop = 2, TagHostSelection = 3, TagLaunchReceipt = 4;

        public const int MaxFileBytes = 512 * 1024;
        public const int MaxCredentialBytes = 65536;
        public const int MaxBackdropBytes = 262144;
        public const int MaxHostSelectionBytes = 8192;
        public const int MaxReceipts = 32;

        static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static bool IsValidHostSelection(string id) => id == HostSelection.NoneId || HostInstallation.PathFromId(id) != null;

        public static byte[] Encode(StateData state)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) {
                w.Write(Magic);
                w.Write(CurrentVersion);
                w.Write((ushort)0);

                if (state.Credential != null && state.Credential.Length > 0 && state.Credential.Length <= MaxCredentialBytes)
                    WriteTlv(w, TagCredential, state.Credential);
                if (state.Backdrop != null && state.Backdrop.Length > 0 && state.Backdrop.Length <= MaxBackdropBytes)
                    WriteTlv(w, TagBackdrop, state.Backdrop);
                if (!string.IsNullOrEmpty(state.HostSelection) && IsValidHostSelection(state.HostSelection)) {
                    byte[] hostBytes = StrictUtf8.GetBytes(state.HostSelection);
                    if (hostBytes.Length > 0 && hostBytes.Length <= MaxHostSelectionBytes) WriteTlv(w, TagHostSelection, hostBytes);
                }
                int written = 0;
                foreach (KeyValuePair<string, HostLaunchReceipt> pair in state.LaunchReceipts) {
                    if (written >= MaxReceipts) break;
                    if (string.IsNullOrEmpty(pair.Key) || pair.Value == null) continue;
                    byte[] payload = EncodeReceipt(pair.Key, pair.Value);
                    if (payload == null) continue;
                    WriteTlv(w, TagLaunchReceipt, payload);
                    written++;
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        public static StateData Decode(byte[] bytes)
        {
            var state = new StateData();
            if (bytes == null || bytes.Length < 8 || bytes.Length > MaxFileBytes) return state;
            for (int i = 0; i < Magic.Length; i++) if (bytes[i] != Magic[i]) return state;

            using (var ms = new MemoryStream(bytes, writable: false))
            using (var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true)) {
                ms.Position = 4;
                if (r.ReadUInt16() != CurrentVersion) return state;
                r.ReadUInt16(); // flags

                while (ms.Position < ms.Length) {
                    if (ms.Length - ms.Position < 5) return new StateData();
                    byte tag = r.ReadByte();
                    int length = r.ReadInt32();
                    if (length < 0 || length > ms.Length - ms.Position) return new StateData();
                    byte[] payload = r.ReadBytes(length);

                    switch (tag) {
                        case TagCredential:
                            if (payload.Length > 0 && payload.Length <= MaxCredentialBytes) state.Credential = payload;
                            break;
                        case TagBackdrop:
                            if (payload.Length > 0 && payload.Length <= MaxBackdropBytes) state.Backdrop = payload;
                            break;
                        case TagHostSelection:
                            if (payload.Length > 0 && payload.Length <= MaxHostSelectionBytes) {
                                try {
                                    string id = StrictUtf8.GetString(payload).Trim();
                                    if (IsValidHostSelection(id)) state.HostSelection = id;
                                } catch (DecoderFallbackException) { }
                            }
                            break;
                        case TagLaunchReceipt:
                            if (state.LaunchReceipts.Count < MaxReceipts && TryDecodeReceipt(payload, out string key, out HostLaunchReceipt receipt))
                                state.LaunchReceipts[key] = receipt;
                            break;
                    }
                }
            }
            return state;
        }

        static void WriteTlv(BinaryWriter w, byte tag, byte[] payload) { w.Write(tag); w.Write(payload.Length); w.Write(payload); }

        static byte[] EncodeReceipt(string key, HostLaunchReceipt receipt)
        {
            if (receipt.ProcessId <= 0 || receipt.StartTimeUtcTicks <= 0 || string.IsNullOrEmpty(receipt.ProfileIdentity) || receipt.ProfileIdentity.Length != 64)
                return null;
            byte[] keyBytes = StrictUtf8.GetBytes(key);
            byte[] idBytes = StrictUtf8.GetBytes(receipt.ProfileIdentity);
            if (keyBytes.Length == 0 || keyBytes.Length > 64 || idBytes.Length != 64) return null;
            using (var ms = new MemoryStream(16 + keyBytes.Length + idBytes.Length))
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) {
                w.Write((ushort)keyBytes.Length);
                w.Write(keyBytes);
                w.Write(receipt.ProcessId);
                w.Write(receipt.StartTimeUtcTicks);
                w.Write((ushort)idBytes.Length);
                w.Write(idBytes);
                w.Flush();
                return ms.ToArray();
            }
        }

        static bool TryDecodeReceipt(byte[] payload, out string key, out HostLaunchReceipt receipt)
        {
            key = null;
            receipt = null;
            if (payload == null || payload.Length < 16 || payload.Length > 256) return false;
            try {
                using (var ms = new MemoryStream(payload, writable: false))
                using (var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true)) {
                    ushort keyLen = r.ReadUInt16();
                    if (keyLen == 0 || keyLen > 64 || ms.Length - ms.Position < keyLen + 14) return false;
                    string decodedKey = StrictUtf8.GetString(r.ReadBytes(keyLen));
                    int pid = r.ReadInt32();
                    long ticks = r.ReadInt64();
                    ushort idLen = r.ReadUInt16();
                    if (idLen != 64 || ms.Length - ms.Position != idLen) return false;
                    string identity = StrictUtf8.GetString(r.ReadBytes(idLen));
                    if (pid <= 0 || ticks <= 0 || identity.Length != 64) return false;
                    key = decodedKey;
                    receipt = new HostLaunchReceipt(pid, ticks, identity);
                    return true;
                }
            } catch (Exception) { return false; }
        }
    }

    static class StateStore
    {
        public const string FileName = "annex.state";
        internal static string LegacyReceiptRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Annex");

        public static string FilePath(string root) => Path.Combine(root, FileName);

        static StateData ReadDecoded(string path)
        {
            byte[] bytes = AtomicFile.TryReadAllBytes(path, StateCodec.MaxFileBytes);
            return bytes != null ? StateCodec.Decode(bytes) : new StateData();
        }

        public static StateData Load(string root)
        {
            try { return TryMigrateLegacy(root) ?? ReadDecoded(FilePath(root)); }
            catch (Exception) { return new StateData(); }
        }

        static void Update(string root, Action<StateData> mutate)
        {
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                StateData state = !File.Exists(path) ? (MigrateLegacyLocked(root) ?? new StateData()) : ReadDecoded(path);
                mutate(state);
                AtomicFile.WriteAllBytes(path, StateCodec.Encode(state));
            });
        }

        public static bool HasCredential(string root) { byte[] c = GetCredential(root); return c != null && c.Length > 0; }
        public static byte[] GetCredential(string root) => Load(root).Credential;

        public static void SetCredential(string root, byte[] protectedBytes)
        {
            if (protectedBytes == null || protectedBytes.Length == 0 || protectedBytes.Length > StateCodec.MaxCredentialBytes)
                throw new ArgumentException("Invalid protected credential payload.", nameof(protectedBytes));
            Update(root, state => state.Credential = protectedBytes);
        }

        public static void ClearCredential(string root)
        {
            string path = FilePath(root);
            string legacyCred = Path.Combine(root, "cred.bin");
            FileLock.WithLock(path, () => {
                if (File.Exists(path)) {
                    StateData state = ReadDecoded(path);
                    state.Credential = null;
                    AtomicFile.WriteAllBytes(path, StateCodec.Encode(state));
                }
                if (File.Exists(legacyCred)) File.Delete(legacyCred);
            });
        }

        public static byte[] GetBackdrop(string root) => Load(root).Backdrop;

        public static void SetBackdrop(string root, byte[] pngBytes)
        {
            if (pngBytes == null || pngBytes.Length == 0 || pngBytes.Length > StateCodec.MaxBackdropBytes)
                throw new ArgumentException("Invalid backdrop payload.", nameof(pngBytes));
            Update(root, state => state.Backdrop = pngBytes);
        }

        public static string GetHostSelection(string root) => Load(root).HostSelection;

        public static void SetHostSelection(string root, string installationId)
        {
            if (!StateCodec.IsValidHostSelection(installationId)) throw new InvalidDataException("Invalid host selection.");
            Update(root, state => state.HostSelection = installationId);
        }

        public static HostLaunchReceipt GetLaunchReceipt(string root, string profileKey)
        {
            if (string.IsNullOrEmpty(profileKey)) return null;
            return Load(root).GetReceipt(profileKey) ?? TryMigrateLegacyReceipt(root, profileKey);
        }

        public static void SetLaunchReceipt(string root, string profileKey, HostLaunchReceipt receipt)
        {
            if (string.IsNullOrEmpty(profileKey)) throw new ArgumentException("Profile key is required.", nameof(profileKey));
            if (receipt == null) throw new ArgumentNullException(nameof(receipt));
            Update(root, state => {
                if (!state.LaunchReceipts.ContainsKey(profileKey) && state.LaunchReceipts.Count >= StateCodec.MaxReceipts)
                    state.LaunchReceipts.Remove(state.LaunchReceipts.OrderBy(p => p.Value.StartTimeUtcTicks).First().Key);
                state.LaunchReceipts[profileKey] = receipt;
            });
            if (!string.IsNullOrEmpty(LegacyReceiptRoot))
                AtomicFile.DeleteQuietly(Path.Combine(LegacyReceiptRoot, "launch-" + profileKey + ".txt"));
        }

        static bool HasLegacyFiles(string root) =>
            File.Exists(Path.Combine(root, "cred.bin"))
            || File.Exists(Path.Combine(root, "stage-backdrop.png"))
            || File.Exists(Path.Combine(root, "host-selection.txt"));

        static StateData TryMigrateLegacy(string root)
        {
            string path = FilePath(root);
            if (File.Exists(path) || !HasLegacyFiles(root)) return null;
            try { return FileLock.WithLock(path, () => MigrateLegacyLocked(root)); }
            catch (Exception) { return ReadLegacyInMemory(root); }
        }

        static StateData MigrateLegacyLocked(string root)
        {
            string path = FilePath(root);
            if (File.Exists(path) || !HasLegacyFiles(root)) return null;
            StateData migrated = ReadLegacyInMemory(root);
            List<string> receiptFiles = CollectLegacyReceiptsIfRegistered(root, migrated);
            AtomicFile.WriteAllBytes(path, StateCodec.Encode(migrated));
            foreach (string name in new[] { "cred.bin", "stage-backdrop.png", "stage-backdrop.png.tmp", "host-selection.txt" })
                AtomicFile.DeleteQuietly(Path.Combine(root, name));
            foreach (string file in receiptFiles) AtomicFile.DeleteQuietly(file);
            return migrated;
        }

        static List<string> CollectLegacyReceiptsIfRegistered(string root, StateData target)
        {
            var files = new List<string>();
            string legacyRoot = LegacyReceiptRoot;
            if (string.IsNullOrEmpty(legacyRoot) || !Directory.Exists(legacyRoot)) return files;
            string registered = InstallationIdentity.Load();
            if (registered == null || !InstallationIdentity.SameRoot(registered, root)) return files;
            try {
                foreach (string file in Directory.GetFiles(legacyRoot, "launch-*.txt")) {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (name == null || !name.StartsWith("launch-", StringComparison.OrdinalIgnoreCase)) continue;
                    string key = name.Substring("launch-".Length);
                    if (key.Length == 0 || key.Length > 64) continue;
                    HostLaunchReceipt receipt = ParseLegacyReceipt(file);
                    if (receipt != null && target.LaunchReceipts.Count < StateCodec.MaxReceipts)
                        target.LaunchReceipts[key] = receipt;
                    files.Add(file);
                }
            } catch (Exception) { }
            return files;
        }

        static StateData ReadLegacyInMemory(string root)
        {
            var state = new StateData();
            byte[] cred = AtomicFile.TryReadAllBytes(Path.Combine(root, "cred.bin"), StateCodec.MaxCredentialBytes);
            if (cred != null && cred.Length > 0) state.Credential = cred;
            byte[] backdrop = AtomicFile.TryReadAllBytes(Path.Combine(root, "stage-backdrop.png"), StateCodec.MaxBackdropBytes);
            if (backdrop != null && backdrop.Length > 0) state.Backdrop = backdrop;
            string hostText = AtomicFile.TryReadAllText(Path.Combine(root, "host-selection.txt"), StateCodec.MaxHostSelectionBytes);
            if (hostText != null) {
                string trimmed = hostText.Trim();
                if (StateCodec.IsValidHostSelection(trimmed)) state.HostSelection = trimmed;
            }
            return state;
        }

        static HostLaunchReceipt TryMigrateLegacyReceipt(string root, string profileKey)
        {
            string legacyRoot = LegacyReceiptRoot;
            if (string.IsNullOrEmpty(legacyRoot)) return null;
            HostLaunchReceipt receipt = ParseLegacyReceipt(Path.Combine(legacyRoot, "launch-" + profileKey + ".txt"));
            if (receipt == null) return null;
            try { SetLaunchReceipt(root, profileKey, receipt); } catch (Exception) { }
            return receipt;
        }

        static HostLaunchReceipt ParseLegacyReceipt(string path)
        {
            try {
                string text = AtomicFile.TryReadAllText(path, 256);
                if (string.IsNullOrEmpty(text)) return null;
                string[] parts = text.Split('|');
                if (parts.Length != 3
                    || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                    || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                    || pid <= 0 || ticks <= 0 || parts[2].Length != 64)
                    return null;
                return new HostLaunchReceipt(pid, ticks, parts[2]);
            } catch (Exception) { return null; }
        }
    }
}
