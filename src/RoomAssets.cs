using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GullSync
{
    // Only the digest of this list is announced to Steam. The list and the
    // individual models use the same authenticated download channel.
    internal static class RoomAssets
    {
        private const uint Magic = 0x31534842; // BHS1
        private const int MaxEntries = 512;
        private const int MaxBytes = 352 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal sealed class Entry
        {
            internal readonly string Hash, Label, Credit;
            internal Entry(string hash, string label, string credit)
            {
                Hash = hash;
                Label = HeadCatalog.CleanLabel(label);
                Credit = HeadCatalog.CleanCredit(credit);
            }
        }

        internal static byte[] Write(Dictionary<string, Entry> assets)
        {
            if (assets.Count == 0 || assets.Count > MaxEntries)
                throw new InvalidDataException($"一次房间分享可列出 1 至 {MaxEntries} 个头套。");
            var keys = new List<string>(assets.Keys);
            keys.Sort(StringComparer.Ordinal);
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms, Utf8);
            writer.Write(Magic);
            writer.Write(assets.Count);
            foreach (string hash in keys)
            {
                var entry = assets[hash];
                writer.Write(hash);
                writer.Write(entry.Label ?? "");
                writer.Write(entry.Credit ?? "");
            }
            if (ms.Length > MaxBytes) throw new InvalidDataException("头像分享清单过大。");
            return ms.ToArray();
        }

        internal static Dictionary<string, Entry> Read(byte[] bytes)
        {
            if (bytes.Length < 16 || bytes.Length > MaxBytes)
                throw new InvalidDataException("头像分享清单长度无效。");
            using var reader = new BinaryReader(new MemoryStream(bytes, false), Utf8);
            if (reader.ReadUInt32() != Magic) throw new InvalidDataException("头像分享清单格式无效。");
            int count = reader.ReadInt32();
            if (count < 1 || count > MaxEntries) throw new InvalidDataException("头像分享清单数量无效。");
            var result = new Dictionary<string, Entry>(count);
            for (int i = 0; i < count; i++)
            {
                string hash = reader.ReadString();
                string label = reader.ReadString();
                string credit = reader.ReadString();
                if (!SteamAvatarLink.IsHash(hash) || !result.TryAdd(hash, new Entry(hash, label, credit)))
                    throw new InvalidDataException("头像分享清单包含无效或重复的资产 ID。");
            }
            if (reader.BaseStream.Position != bytes.Length)
                throw new InvalidDataException("头像分享清单包含多余数据。");
            return result;
        }
    }
}
