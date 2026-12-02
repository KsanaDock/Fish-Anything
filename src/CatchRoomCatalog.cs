using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace GullSync
{
    internal static class CatchRoomCatalog
    {
        private const uint Magic = 0x31435247; // GRC1
        private const uint PhysicsMagic = 0x32435247; // GRC2
        internal const int MaxEntries = 16;
        internal const float LegacyMaxSizeMeters = 30f;
        private const int MaxBytes = 4096;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal readonly struct Entry
        {
            internal readonly int ObjectId;
            internal readonly byte ItemId;
            internal readonly string Hash, Name, Flair;
            internal readonly float SizeMeters;
            internal readonly bool Solid, HasSolidFlag;

            internal Entry(int objectId, byte itemId, string hash, string name, string flair, float sizeMeters,
                bool solid = false, bool hasSolidFlag = true)
            {
                ObjectId = objectId;
                ItemId = itemId;
                Hash = hash;
                Name = name;
                Flair = flair;
                SizeMeters = sizeMeters;
                Solid = solid;
                HasSolidFlag = hasSolidFlag;
            }

            internal bool SameAppearance(Entry other) => Hash == other.Hash && ItemId == other.ItemId &&
                Name == other.Name && Flair == other.Flair && SizeMeters == other.SizeMeters && Solid == other.Solid &&
                HasSolidFlag == other.HasSolidFlag;
        }

        internal static byte[] Write(IEnumerable<Entry> entries) => WriteVersion(entries, false);

        internal static byte[] WritePhysics(IEnumerable<Entry> entries) => WriteVersion(entries, true);

        private static byte[] WriteVersion(IEnumerable<Entry> entries, bool includePhysics)
        {
            var ordered = entries.OrderBy(entry => entry.ObjectId).ToArray();
            if (ordered.Length == 0 || ordered.Length > MaxEntries)
                throw new InvalidDataException("房间模型清单数量无效。");
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Utf8);
            writer.Write(includePhysics ? PhysicsMagic : Magic);
            writer.Write((byte)ordered.Length);
            foreach (var entry in ordered)
            {
                Validate(entry);
                writer.Write(entry.ObjectId);
                writer.Write(entry.ItemId);
                writer.Write(entry.Hash);
                writer.Write(entry.Name);
                writer.Write(entry.Flair == "prized" ? (byte)2 : entry.Flair == "rare" ? (byte)1 : (byte)0);
                writer.Write(entry.SizeMeters);
                if (includePhysics) writer.Write(entry.Solid ? (byte)1 : (byte)0);
            }
            return stream.ToArray();
        }

        internal static Dictionary<int, Entry> Read(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 5 || bytes.Length > MaxBytes)
                throw new InvalidDataException("房间模型清单大小无效。");
            using var stream = new MemoryStream(bytes, false);
            using var reader = new BinaryReader(stream, Utf8);
            uint magic = reader.ReadUInt32();
            if (magic != Magic && magic != PhysicsMagic)
                throw new InvalidDataException("房间模型清单版本不兼容。");
            bool hasSolidFlag = magic == PhysicsMagic;
            int count = reader.ReadByte();
            if (count == 0 || count > MaxEntries)
                throw new InvalidDataException("房间模型清单数量无效。");
            var entries = new Dictionary<int, Entry>(count);
            for (int index = 0; index < count; index++)
            {
                int objectId = reader.ReadInt32();
                byte itemId = reader.ReadByte();
                string hash = reader.ReadString(), name = reader.ReadString();
                byte tier = reader.ReadByte();
                if (tier > 2) throw new InvalidDataException("房间模型特效无效。");
                float size = reader.ReadSingle();
                byte physics = hasSolidFlag ? reader.ReadByte() : (byte)0;
                if (physics > 1) throw new InvalidDataException("房间模型碰撞设置无效。");
                var entry = new Entry(objectId, itemId, hash, name, tier == 2 ? "prized" : tier == 1 ? "rare" : "normal",
                    size, physics == 1, hasSolidFlag);
                Validate(entry);
                if (!entries.TryAdd(objectId, entry))
                    throw new InvalidDataException("房间模型清单有重复物品。");
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("房间模型清单包含多余数据。");
            return entries;
        }

        private static void Validate(Entry entry)
        {
            if (entry.ObjectId < 0 || !SteamAvatarLink.IsHash(entry.Hash) ||
                entry.Name == null || entry.Name.Length > 32 || entry.Name.IndexOfAny(new[] { '<', '>', '\u2028', '\u2029', '\ufffd' }) >= 0 ||
                entry.Name.Any(char.IsControl) || (entry.Flair != "normal" && entry.Flair != "rare" && entry.Flair != "prized") ||
                !(CatchAppearance.IsValidSize(entry.SizeMeters) || entry.SizeMeters == 0f && !entry.Solid))
                throw new InvalidDataException("房间模型描述无效。");
        }
    }
}
