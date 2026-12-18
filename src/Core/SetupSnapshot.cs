using System;
using System.IO;

namespace Annex.Core
{
    sealed class SettingSnapshot<T>
    {
        public T Original { get; }
        public T Applied { get; }

        public SettingSnapshot(T original, T applied)
        {
            Original = original;
            Applied = applied;
        }

        public bool ShouldRestore(T current) => !Equals(Original, Applied) && Equals(current, Applied);
    }

    // Each slot is either unrecorded, originally absent, or originally present.
    // Slot order is part of the ANXS v2 format. No paths or registry names come from disk.
    sealed class SetupSnapshot
    {
        public SettingSnapshot<bool> Sessions;
        public SettingSnapshot<int?> RemoteDesktop, FrameInterval, Background, Graphics;

        public byte[] Encode()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(Sessions != null);
            if (Sessions != null) {
                writer.Write(Sessions.Original);
                writer.Write(Sessions.Applied);
            }
            foreach (var item in new[] { RemoteDesktop, FrameInterval, Background, Graphics }) {
                writer.Write(item != null);
                if (item == null) continue;
                writer.Write(item.Original.HasValue);
                if (item.Original.HasValue) writer.Write(item.Original.Value);
                writer.Write(item.Applied.Value);
            }
            writer.Flush();
            return stream.ToArray();
        }

        public static SetupSnapshot Decode(byte[] payload)
        {
            using var stream = new MemoryStream(payload, false);
            using var reader = new BinaryReader(stream);
            bool Flag() => reader.ReadByte() switch {
                0 => false, 1 => true, _ => throw new InvalidDataException("Invalid setup flag.")
            };
            SettingSnapshot<int?> ReadSetting()
            {
                if (!Flag()) return null;
                int? original = Flag() ? reader.ReadInt32() : (int?)null;
                return new SettingSnapshot<int?>(original, reader.ReadInt32());
            }
            var result = new SetupSnapshot {
                Sessions = Flag() ? new SettingSnapshot<bool>(Flag(), Flag()) : null,
                RemoteDesktop = ReadSetting(), FrameInterval = ReadSetting(),
                Background = ReadSetting(), Graphics = ReadSetting()
            };
            if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected setup data.");
            return result;
        }
    }
}
