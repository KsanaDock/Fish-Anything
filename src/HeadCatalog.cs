using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GullSync
{
    internal sealed class HeadCatalog
    {
        private const string Original = "original";
        private const string PeerPrefix = "peer-";
        private const string Extension = ".headcache";
        private const int MaxLabelLength = 24;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string bundledFolder, cacheFolder;
        private readonly List<string> ids = new List<string> { Original };
        private readonly Dictionary<string, string> labels = new Dictionary<string, string> { [Original] = "原版" };
        private readonly Dictionary<string, string> idsByHash = new Dictionary<string, string>();

        internal IReadOnlyList<string> Ids => ids;
        internal string DefaultId => Contains("nai-wa") ? "nai-wa" : Original;

        internal HeadCatalog(string bundledFolder, string cacheFolder)
        {
            this.bundledFolder = bundledFolder;
            this.cacheFolder = cacheFolder;
            string manifest = Path.Combine(bundledFolder, "heads.tsv");
            if (File.Exists(manifest))
            {
                foreach (string line in File.ReadLines(manifest, Encoding.UTF8))
                {
                    string[] cells = line.Split('\t');
                    if (cells.Length == 2) AddBuiltIn(cells[0], cells[1]);
                }
            }
            else
            {
                AddBuiltIn("nai-wa", "奶蛙");
            }

            if (!Directory.Exists(cacheFolder)) return;
            string[] files;
            try { files = Directory.GetFiles(cacheFolder, "*" + Extension); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return; }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
            {
                string hash = Path.GetFileNameWithoutExtension(file);
                if (!IsHash(hash) || idsByHash.ContainsKey(hash)) continue;
                try
                {
                    ReadCache(hash, out string label);
                    Add(PeerPrefix + hash, label, hash);
                }
                catch (Exception e) when (IsBadFile(e)) { } // Other complete downloads remain usable.
            }
        }

        private void AddBuiltIn(string id, string rawLabel)
        {
            string label = CleanLabel(rawLabel);
            if (label == null || labels.ContainsKey(id) || id.Length == 0 || id.Length > 64 ||
                id.StartsWith(PeerPrefix, StringComparison.Ordinal)) return;
            foreach (char c in id)
                if (!(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-' || c == '_')) return;
            try
            {
                string hash = HeadPacket.Hash(HeadPacket.Load(bundledFolder, id));
                if (!idsByHash.ContainsKey(hash)) Add(id, label, hash);
            }
            catch (Exception e) when (IsBadFile(e)) { } // A catalog entry may be missing from an older install.
        }

        private static bool IsBadFile(Exception e) =>
            e is IOException || e is InvalidDataException || e is UnauthorizedAccessException || e is DecoderFallbackException;

        private void Add(string id, string label, string hash)
        {
            ids.Add(id);
            labels.Add(id, label);
            idsByHash[hash] = id;
        }

        internal string Resolve(string id)
        {
            if (id == null) return null;
            if (labels.ContainsKey(id)) return id;
            // A head previously downloaded by this player can become a bundled head after an update.
            return id.StartsWith(PeerPrefix, StringComparison.Ordinal) &&
                idsByHash.TryGetValue(id.Substring(PeerPrefix.Length), out string canonical) ? canonical : null;
        }

        internal bool Contains(string id) => Resolve(id) != null;
        internal string Label(string id)
        {
            string canonical = Resolve(id) ?? Original;
            return I18n.HeadLabel(canonical, labels[canonical]);
        }
        internal bool HasAsset(string hash) => idsByHash.ContainsKey(hash);

        // Credits are UTF-8 plain text. Keep remote text out of filenames and rich-text markup.
        internal static string CleanCredit(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 512) return null;
            var clean = new StringBuilder(text.Length);
            foreach (char c in text)
                if (c == '\n' || (!char.IsControl(c) && c != '<' && c != '>')) clean.Append(c);
            string result = clean.ToString().Trim();
            return result.Length == 0 ? null : result;
        }

        private string CreditPath(string canonical)
        {
            if (canonical.StartsWith(PeerPrefix, StringComparison.Ordinal))
                return Path.Combine(cacheFolder, canonical.Substring(PeerPrefix.Length) + ".CREDIT.txt");
            return Path.Combine(bundledFolder, canonical + ".CREDIT.txt");
        }

        internal string ReadCredit(string id)
        {
            string canonical = Resolve(id);
            if (canonical == null || canonical == Original) return null;
            var file = new FileInfo(CreditPath(canonical));
            try
            {
                if (!file.Exists || file.Length > 512) return null;
                return CleanCredit(File.ReadAllText(file.FullName, Encoding.UTF8));
            }
            catch (Exception error) when (IsBadFile(error)) { return null; }
        }

        internal void SavePeerCredit(string id, string credit)
        {
            string canonical = Resolve(id);
            credit = CleanCredit(credit);
            if (credit == null || canonical == null || !canonical.StartsWith(PeerPrefix, StringComparison.Ordinal)) return;
            string destination = CreditPath(canonical);
            if (File.Exists(destination)) return;
            string staging = Path.Combine(cacheFolder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(staging, credit, Utf8);
                try { File.Move(staging, destination); }
                catch (IOException) when (File.Exists(destination)) { }
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }

        internal byte[] Load(string id)
        {
            string canonical = Resolve(id);
            if (canonical == null || canonical == Original)
                throw new InvalidOperationException("这个形象没有可分享的头套文件。");
            if (canonical.StartsWith(PeerPrefix, StringComparison.Ordinal))
                return ReadCache(canonical.Substring(PeerPrefix.Length), out _);
            return HeadPacket.Load(bundledFolder, canonical);
        }

        internal byte[] LoadMatching(string hash)
        {
            if (!idsByHash.TryGetValue(hash, out string id)) return null;
            try
            {
                byte[] bytes = Load(id);
                return HeadPacket.Hash(bytes) == hash ? bytes : null;
            }
            catch (Exception error) when (IsBadFile(error)) { return null; }
        }

        internal static string CleanLabel(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            var value = new StringBuilder(MaxLabelLength);
            foreach (char c in input)
            {
                if (value.Length == MaxLabelLength) break;
                if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '(' ||
                    c == ')' || c == '（' || c == '）' || c == '·') value.Append(c);
            }
            string clean = value.ToString().Trim();
            return clean.Length == 0 ? null : clean;
        }

        private static bool IsHash(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value)
                if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) return false;
            return true;
        }

        private static void Validate(byte[] packet, string hash)
        {
            if (packet == null || packet.Length < 16 || packet.Length > PeerLink.MaxModelBytes ||
                BitConverter.ToUInt32(packet, 0) != HeadPacket.HeadMagic ||
                BitConverter.ToUInt32(packet, 4) != HeadPacket.MeshMagic || !IsHash(hash) || HeadPacket.Hash(packet) != hash)
                throw new InvalidDataException("头套文件校验失败。");
        }

        // A cache entry is one atomic file: UTF-8 label length, label, then the exact HEAD packet.
        private byte[] ReadCache(string hash, out string label)
        {
            using var file = File.OpenRead(Path.Combine(cacheFolder, hash + Extension));
            using var reader = new BinaryReader(file);
            int count = reader.ReadByte();
            long remaining = file.Length - 1 - count;
            if (count == 0 || count > MaxLabelLength * 4 || remaining < 16 || remaining > PeerLink.MaxModelBytes)
                throw new InvalidDataException("无效的头套缓存。");
            label = CleanLabel(Utf8.GetString(reader.ReadBytes(count))) ?? FallbackLabel(hash);
            byte[] packet = reader.ReadBytes((int)remaining);
            Validate(packet, hash);
            return packet;
        }

        private static string FallbackLabel(string hash) => "好友头套 " + hash.Substring(0, 8);

        private bool TryReadExisting(string hash, out string label)
        {
            try { ReadCache(hash, out label); return true; }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException ||
                e is InvalidDataException || e is EndOfStreamException || e is DecoderFallbackException)
            {
                label = null;
                return false;
            }
        }

        internal string StoreReceived(byte[] packet, string hash, string displayName)
        {
            Validate(packet, hash);
            // The local creator may have edited a bundled .gull since launch.
            if (idsByHash.TryGetValue(hash, out string bundled) && !bundled.StartsWith(PeerPrefix, StringComparison.Ordinal))
            {
                try { if (HeadPacket.Hash(Load(bundled)) == hash) return bundled; }
                catch (Exception e) when (IsBadFile(e)) { }
                idsByHash.Remove(hash);
            }
            string label = CleanLabel(displayName) ?? FallbackLabel(hash);
            string id = PeerPrefix + hash;
            Directory.CreateDirectory(cacheFolder);
            string destination = Path.Combine(cacheFolder, hash + Extension);
            if (File.Exists(destination) && TryReadExisting(hash, out var existingLabel))
            {
                if (!labels.ContainsKey(id)) Add(id, existingLabel, hash);
                return id;
            }
            string staging = Path.Combine(cacheFolder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                byte[] name = Utf8.GetBytes(label);
                using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.WriteByte((byte)name.Length);
                    file.Write(name, 0, name.Length);
                    file.Write(packet, 0, packet.Length);
                }
                try { File.Move(staging, destination); }
                catch (IOException) when (File.Exists(destination))
                {
                    // If another process already saved this head, keep the first valid copy.
                    if (TryReadExisting(hash, out existingLabel)) label = existingLabel;
                    else File.Replace(staging, destination, null);
                }
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
            if (!labels.ContainsKey(id)) Add(id, label, hash);
            return id;
        }
    }
}
