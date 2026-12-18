using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;

namespace Annex.Core
{
    sealed class StateData
    {
        public SetupSnapshot Setup;
        public byte[] Credential;
        public byte[] Backdrop;
        public string HostSelection;
        public readonly Dictionary<string, HostLaunchReceipt> LaunchReceipts =
            new Dictionary<string, HostLaunchReceipt>(StringComparer.OrdinalIgnoreCase);

        public HostLaunchReceipt GetReceipt(string profileKey) =>
            !string.IsNullOrEmpty(profileKey) && LaunchReceipts.TryGetValue(profileKey, out HostLaunchReceipt receipt) ? receipt : null;
    }

    // Versioned TLV binary codec for annex.state ("ANXS" v2) with a trailing SHA-256 checksum.
    static class StateCodec
    {
        static readonly byte[] Magic = { (byte)'A', (byte)'N', (byte)'X', (byte)'S' };
        const ushort CurrentVersion = 2;
        const int ChecksumBytes = 32;
        const byte TagCredential = 1, TagBackdrop = 2, TagHostSelection = 3, TagLaunchReceipt = 4, TagSetup = 5;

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
                if (state.Setup != null) WriteTlv(w, TagSetup, state.Setup.Encode());
                w.Flush();
                using var sha = SHA256.Create();
                w.Write(sha.ComputeHash(ms.GetBuffer(), 0, (int)ms.Length));
                return ms.ToArray();
            }
        }

        public static StateData Decode(byte[] bytes)
        {
            var state = new StateData();
            if (bytes == null || bytes.Length < 8 || bytes.Length > MaxFileBytes) throw Corrupt();
            for (int i = 0; i < Magic.Length; i++) if (bytes[i] != Magic[i]) throw Corrupt();
            if (BitConverter.ToUInt16(bytes, 4) != CurrentVersion || BitConverter.ToUInt16(bytes, 6) != 0)
                throw new NotSupportedException("Unsupported annex.state version. The file was left unchanged.");
            int length = bytes.Length - ChecksumBytes;
            if (length < 8) throw Corrupt();
            using var sha = SHA256.Create();
            if (!sha.ComputeHash(bytes, 0, length).SequenceEqual(bytes.Skip(length))) throw Corrupt();
            using var ms = new MemoryStream(bytes, 0, length, false);
            using var r = new BinaryReader(ms);
            ms.Position = 8;
            while (ms.Position < ms.Length) {
                if (ms.Length - ms.Position < 5) throw Corrupt();
                byte tag = r.ReadByte();
                int count = r.ReadInt32();
                if (count <= 0 || count > ms.Length - ms.Position) throw Corrupt();
                byte[] payload = r.ReadBytes(count);
                switch (tag) {
                    case TagSetup when state.Setup == null:
                        state.Setup = SetupSnapshot.Decode(payload);
                        break;
                    case TagCredential when state.Credential == null && count <= MaxCredentialBytes:
                        state.Credential = payload;
                        break;
                    case TagBackdrop when state.Backdrop == null && count <= MaxBackdropBytes:
                        state.Backdrop = payload;
                        break;
                    case TagHostSelection when state.HostSelection == null && count <= MaxHostSelectionBytes:
                        state.HostSelection = StrictUtf8.GetString(payload);
                        if (!IsValidHostSelection(state.HostSelection)) throw Corrupt();
                        break;
                    case TagLaunchReceipt when state.LaunchReceipts.Count < MaxReceipts:
                        if (!TryDecodeReceipt(payload, out string key, out var receipt) || state.LaunchReceipts.ContainsKey(key)) throw Corrupt();
                        state.LaunchReceipts.Add(key, receipt);
                        break;
                    default: throw Corrupt();
                }
            }
            return state;
        }

        static InvalidDataException Corrupt() => new InvalidDataException("Damaged annex.state. Restore a known good copy before making changes.");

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

        public static string FilePath(string root) => Path.Combine(root, FileName);

        static StateData ReadDecoded(string path)
        {
            byte[] bytes = AtomicFile.TryReadAllBytes(path, StateCodec.MaxFileBytes, rejectOversize: true);
            return bytes != null ? StateCodec.Decode(bytes) : new StateData();
        }

        public static StateData Load(string root)
        {
            try { return ReadDecoded(FilePath(root)); }
            catch (Exception) { return new StateData(); }
        }

        public static StateData ReadRequired(string root)
        {
            string path = FilePath(root);
            var bytes = AtomicFile.TryReadAllBytes(path, StateCodec.MaxFileBytes, rejectOversize: true);
            if (bytes == null) throw new FileNotFoundException("Missing annex.state. Windows settings were left unchanged.", path);
            return StateCodec.Decode(bytes);
        }

        internal static void Update(string root, Action<StateData> mutate)
        {
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                StateData state = ReadDecoded(path);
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
            FileLock.WithLock(path, () => {
                if (!File.Exists(path)) return;
                StateData state = ReadDecoded(path);
                state.Credential = null;
                AtomicFile.WriteAllBytes(path, StateCodec.Encode(state));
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

        public static HostLaunchReceipt GetLaunchReceipt(string root, string profileKey) =>
            string.IsNullOrEmpty(profileKey) ? null : Load(root).GetReceipt(profileKey);

        public static void SetLaunchReceipt(string root, string profileKey, HostLaunchReceipt receipt)
        {
            if (string.IsNullOrEmpty(profileKey)) throw new ArgumentException("Profile key is required.", nameof(profileKey));
            if (receipt == null) throw new ArgumentNullException(nameof(receipt));
            Update(root, state => {
                if (!state.LaunchReceipts.ContainsKey(profileKey) && state.LaunchReceipts.Count >= StateCodec.MaxReceipts)
                    state.LaunchReceipts.Remove(state.LaunchReceipts.OrderBy(p => p.Value.StartTimeUtcTicks).First().Key);
                state.LaunchReceipts[profileKey] = receipt;
            });
        }
    }
}
