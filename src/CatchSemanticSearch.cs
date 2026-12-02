using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace GullSync
{
    internal sealed class CatchSemanticSearch : IDisposable
    {
        private readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri("http://127.0.0.1:18747/"),
            Timeout = TimeSpan.FromSeconds(25),
            MaxResponseContentBufferSize = GullModel.MaxBytes
        };
        private static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GullSync", "SemanticSearch");
        private static readonly string Interpreter = Path.Combine(Folder, "runtime", "pythonw.exe");
        private static readonly string Service = Path.Combine(Folder, "search_service.py");
        private readonly object startLock = new object();
        private DateTime lastStart;

        internal sealed class Match
        {
            [JsonProperty("id")]
            public string Id { get; set; }

            [JsonProperty("name")]
            public string Name { get; set; }

            [JsonProperty("description")]
            public string Description { get; set; }

            [JsonProperty("preview")]
            public byte[] Preview { get; set; }
        }

        internal sealed class Reply
        {
            [JsonProperty("results")]
            public Match[] Results { get; set; }
        }

        private sealed class ErrorReply
        {
            [JsonProperty("error")]
            public string Error { get; set; }
        }

        internal bool Available => File.Exists(Interpreter) && File.Exists(Service);

        internal async Task<Reply> Search(string query, CancellationToken cancel)
        {
            if (!await IsReady(cancel).ConfigureAwait(false))
            {
                if (!Available) throw new InvalidOperationException("请安装 GullSync 语义搜索包。");
                StartWorker();
                bool ready = false;
                for (int attempt = 0; attempt < 42 && !ready; attempt++)
                {
                    await Task.Delay(250, cancel).ConfigureAwait(false);
                    ready = await IsReady(cancel).ConfigureAwait(false);
                }
                if (!ready)
                {
                    throw new IOException("本机语义搜索未能启动，请再试一次。");
                }
            }

            using var body = new StringContent(JsonConvert.SerializeObject(new { query, previews = true }), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("search", body, cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new IOException("本机语义搜索暂时无法回答，请重试。");
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return JsonConvert.DeserializeObject<Reply>(json);
        }

        internal async Task<byte[]> LoadModel(string id, CancellationToken cancel)
        {
            using var response = await client.GetAsync("model/" + Uri.EscapeDataString(id), cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string error = null;
                if (response.Content.Headers.ContentType?.MediaType == "application/json")
                {
                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    error = JsonConvert.DeserializeObject<ErrorReply>(json)?.Error;
                }
                throw new IOException(string.IsNullOrWhiteSpace(error) ? "本机暂时无法读取这个模型。" : error);
            }
            var data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (data.Length < 12 || data.Length > GullModel.MaxBytes || BitConverter.ToUInt32(data, 0) != HeadPacket.MeshMagic)
                throw new InvalidDataException("这个模型的转换结果无效。");
            return data;
        }

        private void StartWorker()
        {
            lock (startLock)
            {
                if (DateTime.UtcNow - lastStart < TimeSpan.FromSeconds(4)) return;
                using var process = Process.Start(new ProcessStartInfo(Interpreter)
                {
                    Arguments = "\"" + Service + "\" serve",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Folder
                });
                lastStart = DateTime.UtcNow;
            }
        }

        private async Task<bool> IsReady(CancellationToken cancel)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(650));
            try
            {
                using var response = await client.GetAsync("health", timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return false;
                return (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Contains("gullsync-semantic");
            }
            catch (HttpRequestException) { return false; }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return false; }
        }

        public void Dispose() => client.Dispose();
    }
}
