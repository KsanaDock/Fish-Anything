using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorWorldRecipe;

namespace GullSync
{
    internal sealed class DirectorBuildingArchive
    {
        private const int SchemaVersion = 1;
        private const int MaxRecordBytes = 32 * 1024;
        private const string RecipeId = "archive";
        private static readonly string DefaultFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GullSync", "GeneratedBuildings");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly JsonLoadSettings ReadSettings =
            new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
        private readonly string folder;

        internal sealed class Record
        {
            private readonly Part[] parts;
            internal string Id { get; }
            internal string Name { get; }
            internal DateTimeOffset CreatedUtc { get; }
            internal int PartCount => parts.Length;
            internal Vector2 GroundArea { get; }
            internal Vector2 FoundationArea { get; }

            internal Record(string id, Structure structure, DateTimeOffset createdUtc)
            {
                Id = id;
                Name = structure.Name;
                CreatedUtc = createdUtc;
                parts = structure.Parts;
                GroundArea = RequiredGroundArea(parts);
                var foundation = GroundFootprint(parts).Size;
                FoundationArea = foundation.x > 0f && foundation.y > 0f ? foundation : GroundArea;
            }

            internal Structure CreateStructure() =>
                new Structure { Id = RecipeId, Name = Name, Parts = (Part[])parts.Clone() };
        }

        internal DirectorBuildingArchive() : this(DefaultFolder) { }

        internal DirectorBuildingArchive(string folder) => this.folder = Path.GetFullPath(folder);

        internal void Save(Structure structure)
        {
            if (structure?.Parts == null || structure.Parts.Length < 1 || structure.Parts.Length > MaxParts ||
                !ReadStructure(structure.Name, new JArray(structure.Parts.Select(part => part.Pack())), out var recipe))
                throw new InvalidDataException("建筑档案的名称或构件无效。");

            JObject payload = PackRecipe(recipe);
            string id = RecipeHash(payload);
            payload["createdUtc"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            byte[] bytes = Utf8.GetBytes(payload.ToString(Formatting.None));
            if (bytes.Length > MaxRecordBytes) throw new InvalidDataException("建筑档案太大。");

            Directory.CreateDirectory(folder);
            if (IsLink(folder)) throw new IOException("建筑档案目录不能是文件夹链接。");
            string path = Path.Combine(folder, id + ".json");
            if (ReadRecord(path) != null) return;

            string stage = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".pending");
            try
            {
                using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(flushToDisk: true);
                }
                if (ReadRecord(path) != null) return;
                if (File.Exists(path))
                {
                    if (IsLink(path)) throw new IOException("建筑档案不能是文件链接。");
                    File.Replace(stage, path, null);
                }
                else
                {
                    try { File.Move(stage, path); }
                    catch (IOException) when (ReadRecord(path) != null) { }
                }
            }
            finally
            {
                try { File.Delete(stage); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal IReadOnlyList<Record> ReadAll()
        {
            var records = new List<Record>();
            try
            {
                if (!Directory.Exists(folder) || IsLink(folder)) return Array.Empty<Record>();
                foreach (string path in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
                {
                    var record = ReadRecord(path);
                    if (record != null) records.Add(record);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return records.OrderByDescending(record => record.CreatedUtc)
                .ThenBy(record => record.Id, StringComparer.Ordinal).ToArray();
        }

        private static Record ReadRecord(string path)
        {
            string id = Path.GetFileNameWithoutExtension(path);
            if (id.Length != 64 || id.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))) return null;
            try
            {
                if (!File.Exists(path) || IsLink(path)) return null;
                using var file = File.OpenRead(path);
                long size = file.Length;
                if (size < 2 || size > MaxRecordBytes) return null;
                using var input = new BinaryReader(file);
                var bytes = input.ReadBytes((int)size);
                if (bytes.Length != size || file.ReadByte() != -1) return null;
                using var reader = new JsonTextReader(new StringReader(Utf8.GetString(bytes)))
                {
                    MaxDepth = 5,
                    DateParseHandling = DateParseHandling.None
                };
                var document = JObject.Load(reader, ReadSettings);
                if (reader.Read() || document.Count != 4 || !JToken.DeepEquals(document["version"], new JValue(SchemaVersion)) ||
                    document["createdUtc"]?.Type != JTokenType.Integer ||
                    !long.TryParse(document["createdUtc"].ToString(Formatting.None), NumberStyles.None, CultureInfo.InvariantCulture,
                        out long timestamp) || timestamp > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ||
                    !ReadStructure(document["name"], document["parts"], out var structure) ||
                    RecipeHash(PackRecipe(structure)) != id) return null;
                return new Record(id, structure, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is JsonException || error is DecoderFallbackException)
            {
                return null;
            }
        }

        private static bool ReadStructure(JToken name, JToken parts, out Structure structure)
        {
            structure = null;
            // Reuse the network recipe validation without persisting a location or a live world ID.
            var snapshot = new JObject
            {
                ["version"] = DirectorWorldRecipe.Version,
                ["structures"] = new JArray(new JObject
                {
                    ["id"] = RecipeId, ["name"] = name, ["parts"] = parts, ["anchor"] = new JArray(0, 0, 0, 0)
                })
            };
            if (!ReadSnapshot(snapshot, out var structures)) return false;
            structure = structures[0];
            return true;
        }

        private static JObject PackRecipe(Structure structure) => new JObject
        {
            ["version"] = SchemaVersion, ["name"] = structure.Name, ["parts"] = new JArray(structure.Parts.Select(part => part.Pack()))
        };

        private static string RecipeHash(JObject recipe) => HeadPacket.Hash(Utf8.GetBytes(recipe.ToString(Formatting.None)));

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
}
