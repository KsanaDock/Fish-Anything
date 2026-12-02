using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace GullSync
{
    internal sealed class CatchLibrary
    {
        private const float FallbackSizeMeters = 0.6f;

        internal sealed class Entry
        {
            internal const int MaxPreviewBytes = 192 * 1024;
            private readonly string modelPath;
            internal readonly string Id, Name;
            internal readonly string[] Aliases;
            internal readonly float DefaultSizeMeters;
            internal readonly CatchBehavior DefaultBehavior;
            internal bool HasLocalModel => modelPath != null;

            internal Entry(string id, string name, string modelPath, string[] aliases, float defaultSizeMeters,
                CatchBehavior defaultBehavior = CatchBehavior.Prop)
            {
                Id = id;
                Name = name;
                this.modelPath = modelPath;
                Aliases = aliases;
                DefaultSizeMeters = defaultSizeMeters;
                DefaultBehavior = defaultBehavior;
            }

            internal byte[] ReadModel()
            {
                using var file = File.OpenRead(modelPath);
                if (file.Length < 12 || file.Length > GullModel.MaxBytes)
                    throw new InvalidDataException("道具模型大小无效。");
                using var reader = new BinaryReader(file);
                byte[] bytes = reader.ReadBytes((int)file.Length);
                if (bytes.Length != file.Length || BitConverter.ToUInt32(bytes, 0) != HeadPacket.MeshMagic)
                    throw new InvalidDataException("道具模型无效。");
                return bytes;
            }

            internal byte[] ReadPreview()
            {
                var file = new FileInfo(Path.ChangeExtension(modelPath, ".jpg"));
                if (!file.Exists || file.Length < 4 || file.Length > MaxPreviewBytes) return null;
                return File.ReadAllBytes(file.FullName);
            }
        }

        private readonly List<Entry> entries = new List<Entry>();
        private readonly Dictionary<string, Entry> byId = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> defaultSizes = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly string[] CommandPrefixes =
        {
            "帮我召唤一个", "帮我召唤一只", "帮我生成一个", "帮我找一个", "给我拿一个",
            "我想要一个", "我想要一只", "给我一个", "给我一只", "给我一瓶", "给我一棵", "给我一条",
            "召唤一个", "召唤一只", "生成一个", "生成一只", "找一个", "找一只",
            "来一个", "来一只", "来一瓶", "来一棵", "来一条", "来个", "给我", "召唤", "生成",
            "spawn an ", "spawn a ", "give me an ", "give me a ", "summon an ", "summon a ", "spawn ", "summon "
        };
        internal IReadOnlyList<Entry> Entries => entries;

        internal CatchLibrary(string folder)
        {
            ReadDefaultSizes(Path.Combine(folder, "semantic-sizes.tsv"));
            var manifest = new FileInfo(Path.Combine(folder, "catalog.tsv"));
            if (!manifest.Exists || manifest.Length > 65536) return;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (string line in File.ReadLines(manifest.FullName, Utf8))
                {
                    string[] cells = line.Split('\t');
                    if (cells.Length != 3) continue;
                    string id = cells[0], name = cells[1].Trim();
                    if (!ValidId(id)) continue;
                    if (!ValidName(name)) continue;
                    string modelPath = Path.Combine(folder, id + ".gull");
                    if (!File.Exists(modelPath) || !ids.Add(id)) continue;
                    string[] aliases = string.IsNullOrWhiteSpace(cells[2]) ? Array.Empty<string>() :
                        cells[2].Split('|').Append(name).Select(Normalize).Where(alias => alias.Length > 0).Distinct().ToArray();
                    var entry = new Entry(id, name, modelPath, aliases, DefaultSize(id));
                    entries.Add(entry);
                    byId.Add(id, entry);
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is DecoderFallbackException)
            {
                // A malformed row or interrupted install should not stop the game.
            }
        }

        private void ReadDefaultSizes(string path)
        {
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > 256 * 1024) return;
                foreach (string line in File.ReadLines(file.FullName, Utf8))
                {
                    string[] cells = line.Split('\t');
                    if (cells.Length == 2 && ValidId(cells[0]) &&
                        float.TryParse(cells[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float meters) &&
                        CatchAppearance.IsValidSize(meters))
                        defaultSizes.TryAdd(cells[0], meters);
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is DecoderFallbackException)
            {
                // Older installs can still give a reasonable size to any model.
            }
        }

        private float DefaultSize(string id) => defaultSizes.TryGetValue(id, out float meters) ? meters : FallbackSizeMeters;

        internal Entry FindSearchResult(string id, string name)
        {
            if (id == null) return null;
            if (byId.TryGetValue(id, out var entry)) return entry;
            if (id.Length != 12 || !id.StartsWith("ccore-", StringComparison.Ordinal) ||
                id.Skip(6).Any(c => c < '0' || c > '9') || !ValidName(name)) return null;
            return new Entry(id, name, null, Array.Empty<string>(), DefaultSize(id));
        }

        private static bool ValidId(string id) => id.Length != 0 && id.Length <= 48 &&
            id.All(c => c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-' || c == '_');

        internal static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 32 &&
            !name.Any(c => char.IsControl(c) || c == '<' || c == '>' || c == '\u2028' || c == '\u2029' || c == '\ufffd');

        internal Entry MatchDirect(string sentence)
        {
            string query = NormalizeCommand(sentence);
            var named = entries.Where(entry => entry.Aliases.Contains(query)).Take(2).ToArray();
            if (named.Length != 0) return named.Length == 1 ? named[0] : null;
            var titles = entries.Where(entry => Normalize(entry.Name) == query).Take(2).ToArray();
            return titles.Length == 1 ? titles[0] : null;
        }

        internal const int ExactArchiveScore = 100;

        internal static (CatchGeneratedArchive.Record Record, int Score)[] MatchGenerated(
            IReadOnlyList<CatchGeneratedArchive.Record> records, string sentence, int limit)
        {
            string query = NormalizeCommand(sentence);
            if (query.Length == 0) return Array.Empty<(CatchGeneratedArchive.Record, int)>();
            var terms = SearchTerms(query);
            return records.Select(record => (Record: record, Score: ScoreArchive(record, query, terms)))
                .Where(match => match.Score > 0).OrderByDescending(match => match.Score).Take(limit).ToArray();
        }

        private static int ScoreArchive(CatchGeneratedArchive.Record record, string query, HashSet<string> terms)
        {
            string name = Normalize(record.Entry.Name);
            string prompt = NormalizeCommand(record.Prompt);
            if (name == query || prompt == query || Normalize(record.Entry.Id) == query) return ExactArchiveScore;
            if (ContainsSearchText(name, query)) return 90;
            if (ContainsSearchText(prompt, query)) return 80;
            if (terms.Count == 0) return 0;
            var titleTerms = SearchTerms(name);
            var promptTerms = SearchTerms(prompt);
            int titleHits = terms.Count(titleTerms.Contains);
            int hits = terms.Count(term => titleTerms.Contains(term) || promptTerms.Contains(term));
            return hits * 2 >= terms.Count ? (30 * hits + 15 * titleHits) / terms.Count : 0;
        }

        private static bool ContainsSearchText(string text, string query)
        {
            if (query.Any(IsCjk)) return text.Contains(query);
            for (int start = 0; start < text.Length;)
            {
                int found = text.IndexOf(query, start, StringComparison.Ordinal);
                if (found < 0) break;
                if (IsWholeWord(text, found, found + query.Length)) return true;
                start = found + 1;
            }
            return false;
        }

        private static HashSet<string> SearchTerms(string text)
        {
            var terms = new HashSet<string>(StringComparer.Ordinal);
            foreach (string word in text.Split(' '))
            {
                if (!word.Any(IsCjk))
                {
                    if (word.Length != 0) terms.Add(word);
                    continue;
                }
                for (int i = 1; i < word.Length; i++)
                    if (IsCjk(word[i - 1]) && IsCjk(word[i])) terms.Add(word.Substring(i - 1, 2));
            }
            return terms;
        }

        internal Entry Match(string sentence, out bool ambiguous)
        {
            ambiguous = false;
            string query = Normalize(sentence);
            if (query.Length == 0) return null;

            var matches = new List<(Entry Entry, int Start, int End)>();
            foreach (Entry entry in entries)
            {
                foreach (string alias in entry.Aliases)
                {
                    bool containsCjk = alias.Any(IsCjk);
                    for (int start = 0; start < query.Length;)
                    {
                        int found = query.IndexOf(alias, start, StringComparison.Ordinal);
                        if (found < 0) break;
                        int end = found + alias.Length;
                        if (containsCjk || IsWholeWord(query, found, end)) matches.Add((entry, found, end));
                        start = found + 1;
                    }
                }
            }

            // A longer name can contain a generic alias ("炸弹鱼" contains "鱼").
            // Separate mentions of two objects still require the player to choose.
            Entry selected = null;
            foreach (var match in matches)
            {
                if (matches.Any(other => other.Start <= match.Start && other.End >= match.End &&
                    (other.Start < match.Start || other.End > match.End))) continue;
                if (selected != null && selected != match.Entry) { ambiguous = true; return null; }
                selected = match.Entry;
            }
            return selected;
        }

        private static bool IsWholeWord(string text, int start, int end) =>
            (start == 0 || !IsLatinWordCharacter(text[start - 1])) &&
            (end == text.Length || !IsLatinWordCharacter(text[end]));

        private static bool IsLatinWordCharacter(char c) => c >= 'a' && c <= 'z' || c >= '0' && c <= '9';

        private static bool IsCjk(char c) => c >= '\u3400' && c <= '\u9fff';

        private static string NormalizeCommand(string text)
        {
            string query = Normalize(text);
            if (query.StartsWith("请", StringComparison.Ordinal)) query = query.Substring(1).TrimStart();
            if (query.StartsWith("please ", StringComparison.Ordinal)) query = query.Substring(7);
            foreach (string prefix in CommandPrefixes)
                if (query.StartsWith(prefix, StringComparison.Ordinal)) return query.Substring(prefix.Length).Trim();
            return query;
        }

        private static string Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string normalized;
            try { normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(); }
            catch (ArgumentException) { return ""; }
            var result = new StringBuilder(normalized.Length);
            bool space = false;
            foreach (char c in normalized)
            {
                if (!char.IsLetterOrDigit(c)) { space = result.Length != 0; continue; }
                if (space) result.Append(' ');
                result.Append(c);
                space = false;
            }
            return result.ToString();
        }
    }
}
