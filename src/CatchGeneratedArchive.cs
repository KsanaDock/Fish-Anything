using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;

namespace GullSync
{
    internal sealed class CatchGeneratedArchive
    {
        private const int SchemaVersion = 1;
        private const int MaxMetadataBytes = 8192;
        private const string MetadataFile = "record.json";
        private const string ModelFile = "asset.gull";
        private static readonly string DefaultFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GullSync", "GeneratedModels");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            MaxDepth = 8,
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
        };
        private readonly string folder;

        private sealed class Metadata
        {
            [JsonProperty("version")] public int Version { get; set; }
            [JsonProperty("name")] public string Name { get; set; }
            [JsonProperty("prompt")] public string Prompt { get; set; }
            [JsonProperty("behavior")] public string Behavior { get; set; }
            [JsonProperty("sizeMeters")] public float SizeMeters { get; set; }
            [JsonProperty("createdUtc")] public DateTimeOffset CreatedUtc { get; set; }
        }

        internal sealed class Record
        {
            internal CatchLibrary.Entry Entry { get; }
            internal string Prompt { get; }
            internal CatchBehavior Behavior { get; }
            internal float SizeMeters => Entry.DefaultSizeMeters;
            internal DateTimeOffset CreatedUtc { get; }

            internal Record(CatchLibrary.Entry entry, string prompt, CatchBehavior behavior, DateTimeOffset createdUtc)
            {
                Entry = entry;
                Prompt = prompt;
                Behavior = behavior;
                CreatedUtc = createdUtc;
            }
        }

        internal CatchGeneratedArchive() : this(DefaultFolder) { }

        internal CatchGeneratedArchive(string folder) => this.folder = Path.GetFullPath(folder);

        internal Record Save(string name, string prompt, CatchBehavior behavior, float sizeMeters, byte[] model)
        {
            if (!CatchLibrary.ValidName(name) || string.IsNullOrWhiteSpace(prompt) ||
                !Enum.IsDefined(typeof(CatchBehavior), behavior) || !CatchAppearance.IsValidSize(sizeMeters))
                throw new InvalidDataException("生成档案的名称、描述、行为或尺寸无效。");
            if (model == null || model.Length < 12 ||
                !IsModel(BitConverter.ToUInt32(model, 0), BitConverter.ToInt32(model, 4),
                    BitConverter.ToInt32(model, 8), model.LongLength))
                throw new InvalidDataException("生成档案的模型无效。");

            var metadata = new Metadata
            {
                Version = SchemaVersion,
                Name = name,
                Prompt = prompt,
                Behavior = behavior.ToString().ToLowerInvariant(),
                SizeMeters = sizeMeters,
                CreatedUtc = DateTimeOffset.UtcNow,
            };
            byte[] info = Utf8.GetBytes(JsonConvert.SerializeObject(metadata, JsonSettings));
            if (info.Length > MaxMetadataBytes) throw new InvalidDataException("生成档案的描述过长。");

            Directory.CreateDirectory(folder);
            if (IsLink(folder)) throw new IOException("生成档案目录不能是文件夹链接。");
            string id = "gen-" + Guid.NewGuid().ToString("N");
            string final = Path.Combine(folder, id);
            string stage = Path.Combine(folder, "." + id + ".pending");
            Directory.CreateDirectory(stage);
            try
            {
                WriteFile(Path.Combine(stage, ModelFile), model);
                WriteFile(Path.Combine(stage, MetadataFile), info);
                // Publish both files together. A terminated write leaves a hidden
                // staging directory that ReadAll never treats as a saved model.
                Directory.Move(stage, final);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stage))
                    {
                        File.Delete(Path.Combine(stage, ModelFile));
                        File.Delete(Path.Combine(stage, MetadataFile));
                        Directory.Delete(stage);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return CreateRecord(id, Path.Combine(final, ModelFile), metadata, behavior);
        }

        internal IReadOnlyList<Record> ReadAll()
        {
            if (!Directory.Exists(folder) || IsLink(folder)) return Array.Empty<Record>();
            var records = new List<Record>();
            foreach (string directory in Directory.EnumerateDirectories(folder, "gen-*", SearchOption.TopDirectoryOnly))
            {
                string id = Path.GetFileName(directory);
                if (id.Length != 36 || !Guid.TryParseExact(id.Substring(4), "N", out var guid) ||
                    id != "gen-" + guid.ToString("N")) continue;
                try
                {
                    if (IsLink(directory)) continue;
                    string metadataFile = Path.Combine(directory, MetadataFile);
                    string modelFile = Path.Combine(directory, ModelFile);
                    if (IsLink(metadataFile) || IsLink(modelFile)) continue;
                    var metadata = ReadMetadata(metadataFile);
                    if (metadata == null || metadata.Version != SchemaVersion || !CatchLibrary.ValidName(metadata.Name) ||
                        string.IsNullOrWhiteSpace(metadata.Prompt) || !CatchAppearance.IsValidSize(metadata.SizeMeters) ||
                        metadata.CreatedUtc == default || !CatchBehaviorInfo.TryParse(metadata.Behavior, out var behavior))
                        continue;

                    using var model = File.OpenRead(modelFile);
                    if (model.Length < 12 || model.Length > GullModel.MaxBytes) continue;
                    using var header = new BinaryReader(model);
                    if (!IsModel(header.ReadUInt32(), header.ReadInt32(), header.ReadInt32(), model.Length)) continue;
                    records.Add(CreateRecord(id, modelFile, metadata, behavior));
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                    error is JsonException || error is DecoderFallbackException)
                {
                    // An interrupted write or a single damaged record should not
                    // hide the other generated models.
                }
            }
            return records.OrderByDescending(record => record.CreatedUtc)
                .ThenBy(record => record.Entry.Id, StringComparer.Ordinal).ToArray();
        }

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        private static Metadata ReadMetadata(string path)
        {
            using var file = File.OpenRead(path);
            if (file.Length < 2 || file.Length > MaxMetadataBytes) return null;
            using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
            return JsonConvert.DeserializeObject<Metadata>(reader.ReadToEnd(), JsonSettings);
        }

        private static bool IsModel(uint magic, int vertices, int indices, long length) =>
            magic == HeadPacket.MeshMagic && length <= GullModel.MaxBytes &&
            vertices >= 3 && vertices <= 65000 && indices >= 3 && indices <= 300000 && indices % 3 == 0 &&
            12L + vertices * 16L + indices * 4L == length;

        private static Record CreateRecord(string id, string path, Metadata metadata, CatchBehavior behavior) =>
            new Record(new CatchLibrary.Entry(id, metadata.Name, path, Array.Empty<string>(), metadata.SizeMeters,
                defaultBehavior: behavior),
                metadata.Prompt, behavior, metadata.CreatedUtc.ToUniversalTime());

        private static void WriteFile(string path, byte[] bytes)
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes, 0, bytes.Length);
            file.Flush(flushToDisk: true);
        }
    }
}
