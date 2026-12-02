using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace GullSync
{
    internal sealed class CatchJob
    {
        internal readonly string ItemKey;
        internal readonly string DisplayName;
        internal readonly string Flair;
        internal readonly float SizeMeters;
        internal readonly Mesh Mesh;
        internal readonly Material Material;
        internal readonly byte[] ModelBytes;

        internal CatchJob(string itemKey, string displayName, string flair, float sizeMeters,
            Mesh mesh, Material material, byte[] modelBytes)
        {
            ItemKey = itemKey;
            DisplayName = displayName;
            Flair = flair;
            SizeMeters = sizeMeters;
            Mesh = mesh;
            Material = material;
            ModelBytes = modelBytes;
        }
    }

    // Both the game and FishDesk publish a directory only once the full job is ready.
    // Unity object creation and ownership transfer take place on the game thread.
    internal sealed class CatchQueue : IDisposable
    {
        internal const int MaxQueuedJobs = 32;
        internal static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GullSync", "FishDesk");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly string jobs = Path.Combine(Root, "jobs");
        private readonly Func<Material> getMaterial;
        private readonly Action<string> notify;
        private FileStream lease;
        private string directory, receipt;
        private string lastCatalog;
        internal CatchJob Pending { get; private set; }

        internal CatchQueue(Func<Material> getMaterial, Action<string> notify)
        {
            this.getMaterial = getMaterial;
            this.notify = notify;
            Directory.CreateDirectory(jobs);
        }

        internal void PublishCatalog(IEnumerable<KeyValuePair<string, string>> items)
        {
            var rows = items.Where(row => !string.IsNullOrWhiteSpace(row.Key)
                    && row.Key.IndexOfAny(new[] { '\t', '\r', '\n' }) == -1)
                .OrderBy(row => row.Key, StringComparer.Ordinal)
                .Select(row => row.Key + "\t" + (row.Value ?? row.Key)
                    .Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '));
            string contents = string.Join("\n", rows);
            if (contents.Length == 0 || lastCatalog == contents) return;
            string dest = Path.Combine(Root, "items.tsv");
            string stage = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(stage, contents + "\n", Utf8);
                if (File.Exists(dest)) File.Replace(stage, dest, null);
                else File.Move(stage, dest);
                lastCatalog = contents;
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }

        internal string Enqueue(string itemKey, string displayName, float sizeMeters, byte[] modelBytes)
        {
            if (string.IsNullOrEmpty(itemKey) || !FishingCatchHook.GetCatalog().ContainsKey(itemKey))
                throw new InvalidOperationException("当前游戏没有可上钩的此种原版物品。");
            if (!CatchLibrary.ValidName(displayName))
                throw new InvalidDataException("钓获名称无效，请使用 1 至 32 个字符的纯文本。");
            if (!CatchAppearance.IsValidSize(sizeMeters))
                throw new InvalidDataException(CatchAppearance.SizeRangeMessage);
            ValidateModel(modelBytes);

            if (Directory.EnumerateDirectories(jobs).Where(path => !HasResult(path)).Take(MaxQueuedJobs).Count() >= MaxQueuedJobs)
                throw new InvalidOperationException("已有 32 项等待钓起，请先消耗部分队列。");

            string id = DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
            string stage = Path.Combine(Path.GetDirectoryName(jobs), "staging", id);
            Directory.CreateDirectory(stage);
            try
            {
                File.WriteAllBytes(Path.Combine(stage, "model.gull"), modelBytes);
                File.WriteAllText(Path.Combine(stage, "item.txt"), itemKey, Utf8);
                File.WriteAllText(Path.Combine(stage, "name.txt"), displayName, StrictUtf8);
                File.WriteAllText(Path.Combine(stage, "display-name.txt"), displayName, StrictUtf8);
                File.WriteAllText(Path.Combine(stage, "size-meters.txt"), sizeMeters.ToString("R", CultureInfo.InvariantCulture), Utf8);
                Directory.Move(stage, Path.Combine(jobs, id));
                return id;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stage))
                    {
                        foreach (string file in Directory.EnumerateFiles(stage)) File.Delete(file);
                        Directory.Delete(stage);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static void ValidateModel(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 12 || bytes.Length > GullModel.MaxBytes)
                throw new InvalidDataException("模型大小超限");
            if (BitConverter.ToUInt32(bytes, 0) != HeadPacket.MeshMagic)
                throw new InvalidDataException("需要 GUL1 钓获物模型");
        }

        private static bool HasResult(string path) => File.Exists(Path.Combine(path, "result.txt"));

        internal void Poll()
        {
            if (receipt != null) WriteReceipt();
            if (Pending != null || lease != null) return;
            foreach (string candidate in Directory.EnumerateDirectories(jobs).OrderBy(path => path, StringComparer.Ordinal))
            {
                if (HasResult(candidate)) continue;
                try { lease = new FileStream(Path.Combine(candidate, "game.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
                catch (IOException) { return; }
                directory = candidate;
                if (HasResult(candidate)) { Release(); continue; }
                Mesh mesh = null;
                Material material = null;
                try
                {
                    string itemFile = Path.Combine(candidate, "item.txt");
                    if (new FileInfo(itemFile).Length > 1024) throw new InvalidDataException("物品标识太长");
                    string key = File.ReadAllText(itemFile, Utf8).Trim();
                    if (key.Length == 0 || key.Any(char.IsControl)) throw new InvalidDataException("无效的物品标识");
                    string displayName = ReadOption(candidate, "display-name.txt");
                    if (displayName.Length > 32 || displayName.Any(char.IsControl) ||
                        displayName.IndexOfAny(new[] { '<', '>', '\u2028', '\u2029', '\ufffd' }) >= 0)
                        throw new InvalidDataException("钓获名称无效，请使用 1 至 32 个字符的纯文本。");
                    displayName = displayName.Trim();
                    string flair = ReadOption(candidate, "flair.txt");
                    if (flair.Length == 0) flair = "normal";
                    if (flair != "normal" && flair != "rare" && flair != "prized")
                        throw new InvalidDataException("未知的钓获特效。");
                    float sizeMeters = ReadSizeMeters(candidate);
                    string modelFile = Path.Combine(candidate, "model.gull");
                    long size = new FileInfo(modelFile).Length;
                    if (size < 12 || size > GullModel.MaxBytes) throw new InvalidDataException("模型大小超限");
                    byte[] bytes = File.ReadAllBytes(modelFile);
                    ValidateModel(bytes);
                    mesh = GullModel.DecodeCatch(bytes, getMaterial(), out material);
                    Pending = new CatchJob(key, displayName, flair, sizeMeters, mesh, material, bytes);
                    notify("自定义钓获已就绪 · " + (displayName.Length == 0 ? key : displayName));
                }
                catch (Exception error)
                {
                    if (mesh) UnityEngine.Object.Destroy(mesh);
                    CatchColors.DestroyMaterial(material);
                    Pending = null;
                    SetResult("error: " + error.GetBaseException().Message);
                }
                return;
            }
        }

        internal void Applied(CatchJob job)
        {
            if (Pending == null || Pending != job) return;
            Pending = null; // The spawned catch now owns the mesh.
            SetResult("applied");
            notify("自定义钓获已应用 · " + (job.DisplayName.Length == 0 ? job.ItemKey : job.DisplayName));
        }

        private static float ReadSizeMeters(string directory)
        {
            const string filename = "size-meters.txt";
            if (!File.Exists(Path.Combine(directory, filename))) return 0f;
            if (!float.TryParse(ReadOption(directory, filename), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out float meters) || !CatchAppearance.IsValidSize(meters))
                throw new InvalidDataException(CatchAppearance.SizeRangeMessage);
            return meters;
        }

        private static string ReadOption(string directory, string filename)
        {
            var file = new FileInfo(Path.Combine(directory, filename));
            if (!file.Exists) return "";
            if (file.Length > 256) throw new InvalidDataException("钓获选项过长。");
            return File.ReadAllText(file.FullName, StrictUtf8);
        }

        internal void Reject(CatchJob job, string reason, bool meshTransferred = false)
        {
            if (Pending == null || Pending != job) return;
            if (!meshTransferred)
            {
                if (job.Mesh) UnityEngine.Object.Destroy(job.Mesh);
                CatchColors.DestroyMaterial(job.Material);
            }
            Pending = null;
            SetResult("error: " + reason);
            notify("自定义钓获失败 · " + reason);
        }

        private void SetResult(string value)
        {
            receipt = value;
            try { WriteReceipt(); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Debug.LogWarning("FishDesk 将重试写入回执：" + error.Message);
            }
        }

        private void WriteReceipt()
        {
            string dest = Path.Combine(directory, "result.txt");
            if (!File.Exists(dest))
            {
                string stage = Path.Combine(directory, "result.tmp");
                File.WriteAllText(stage, receipt, Utf8);
                File.Move(stage, dest);
            }
            receipt = null;
            Release();
        }

        private void Release()
        {
            lease?.Dispose();
            lease = null;
            directory = null;
        }

        public void Dispose()
        {
            if (Pending != null)
            {
                if (Pending.Mesh) UnityEngine.Object.Destroy(Pending.Mesh);
                CatchColors.DestroyMaterial(Pending.Material);
            }
            Pending = null;
            try { if (receipt != null) WriteReceipt(); }
            finally { Release(); }
        }
    }
}
