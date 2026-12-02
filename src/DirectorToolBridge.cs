using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GullSync
{
    internal sealed class DirectorToolBridge : IDisposable
    {
        private const int MaxRequest = 64 * 1024, MaxHeaders = 4096, MaxClients = 4;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly string DefaultSessionFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GullSync", "Director", "session.json");
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<Work> requests = new ConcurrentQueue<Work>();
        private readonly CancellationTokenSource stopped = new CancellationTokenSource();
        private readonly string token;
        private readonly string sessionFile;
        private readonly int port;
        private int clients;

        private sealed class Work
        {
            internal JObject Request;
            internal readonly TaskCompletionSource<JObject> Result =
                new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal DirectorToolBridge(string sessionFile = null)
        {
            this.sessionFile = sessionFile ?? DefaultSessionFile;
            using var entropy = RandomNumberGenerator.Create();
            var bytes = new byte[32];
            entropy.GetBytes(bytes);
            token = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            listener.Start(MaxClients);
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try { PublishSession(); }
            catch { listener.Stop(); stopped.Dispose(); throw; }
            _ = Accept();
        }

        private void PublishSession()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sessionFile));
            string temp = sessionFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using var process = Process.GetCurrentProcess();
                var data = new JObject { ["version"] = 1, ["port"] = port, ["token"] = token, ["pid"] = process.Id };
                File.WriteAllText(temp, data.ToString(Formatting.None), Utf8);
                if (File.Exists(sessionFile)) File.Replace(temp, sessionFile, null);
                else File.Move(temp, sessionFile);
            }
            finally { File.Delete(temp); }
        }

        private async Task Accept()
        {
            while (!stopped.IsCancellationRequested)
            {
                TcpClient socket;
                try { socket = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception error) when (error is SocketException || error is ObjectDisposedException) { return; }
                if (Interlocked.Increment(ref clients) <= MaxClients) _ = Serve(socket);
                else { socket.Dispose(); Interlocked.Decrement(ref clients); }
            }
        }

        private async Task Serve(TcpClient socket)
        {
            try
            {
                using (socket)
                using (var timeout = new CancellationTokenSource(5000))
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, timeout.Token))
                {
                    var input = socket.GetStream();
                    // Closing the socket also cancels old Mono implementations which ignore read cancellation.
                    using var abort = limit.Token.Register(socket.Dispose);
                    var request = await ReadRequest(input, limit.Token).ConfigureAwait(false);
                    if (request == null)
                    {
                        await Reply(input, 403, Outcome(false, "本机游戏工具未授权。"), limit.Token).ConfigureAwait(false);
                        return;
                    }
                    var pending = new Work { Request = request };
                    using var cancel = limit.Token.Register(() => pending.Result.TrySetCanceled());
                    requests.Enqueue(pending);
                    var result = await pending.Result.Task.ConfigureAwait(false);
                    await Reply(input, 200, result, limit.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException || error is SocketException || error is
                OperationCanceledException || error is ObjectDisposedException || error is JsonException ||
                error is DecoderFallbackException) { }
            finally { Interlocked.Decrement(ref clients); }
        }

        private async Task<JObject> ReadRequest(NetworkStream input, CancellationToken cancel)
        {
            var bytes = new byte[MaxHeaders + MaxRequest];
            int offset = 0, body = -1;
            while (body < 0 && offset < MaxHeaders)
            {
                int count = await input.ReadAsync(bytes, offset, MaxHeaders - offset, cancel).ConfigureAwait(false);
                if (count == 0) return null;
                for (int i = Math.Max(3, offset); i < offset + count; i++)
                {
                    if (bytes[i - 3] == 13 && bytes[i - 2] == 10 && bytes[i - 1] == 13 && bytes[i] == 10)
                    { body = i + 1; break; }
                }
                offset += count;
            }
            if (body < 0) return null;
            string[] lines = Encoding.ASCII.GetString(bytes, 0, body - 4)
                .Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length < 2 || lines[0] != "POST /tool HTTP/1.1") return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0 || !headers.TryAdd(lines[i].Substring(0, colon), lines[i].Substring(colon + 1).Trim()))
                    return null;
            }
            if (headers.ContainsKey("Origin") || headers.ContainsKey("Transfer-Encoding") ||
                !headers.TryGetValue("Host", out string host) || host != "127.0.0.1:" + port ||
                !headers.TryGetValue("Authorization", out string authorization) || !Matches(authorization) ||
                !headers.TryGetValue("Content-Type", out string type) || !type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
                !headers.TryGetValue("Content-Length", out string contentLength) ||
                !int.TryParse(contentLength, out int length) || length <= 0 || length > MaxRequest ||
                offset > body + length) return null;

            while (offset < body + length)
            {
                int count = await input.ReadAsync(bytes, offset, body + length - offset, cancel).ConfigureAwait(false);
                if (count == 0) return null;
                offset += count;
            }
            using var reader = new JsonTextReader(new StringReader(Utf8.GetString(bytes, body, length))) { MaxDepth = 12 };
            var result = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            return reader.Read() ? null : result;
        }

        private bool Matches(string value)
        {
            if (value.Length != 7 + token.Length || !value.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
            int difference = 0;
            for (int i = 0; i < token.Length; i++) difference |= value[i + 7] ^ token[i];
            return difference == 0;
        }

        private static async Task Reply(Stream output, int code, JObject value, CancellationToken cancel)
        {
            byte[] bytes = Utf8.GetBytes(value.ToString(Formatting.None));
            byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + (code == 200 ? "200 OK" : "403 Forbidden") +
                "\r\nContent-Type: application/json\r\nContent-Length: " + bytes.Length +
                "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            await output.WriteAsync(headers, 0, headers.Length, cancel).ConfigureAwait(false);
            await output.WriteAsync(bytes, 0, bytes.Length, cancel).ConfigureAwait(false);
        }

        internal void Tick(Func<JObject, JObject> execute)
        {
            for (int i = 0; i < 3 && requests.TryDequeue(out var request); i++)
            {
                if (request.Result.Task.IsCompleted) continue;
                try { request.Result.TrySetResult(execute(request.Request)); }
                catch (InvalidOperationException error) { request.Result.TrySetResult(Outcome(false, error.Message)); }
                catch (Exception) { request.Result.TrySetResult(Outcome(false, "游戏未能完成这项操作。")); }
            }
        }

        internal static JObject Outcome(bool ok, string message, JObject data = null, string status = null)
        {
            var response = new JObject { ["ok"] = ok, ["message"] = message };
            if (data != null) response["data"] = data;
            if (status != null) response["status"] = status;
            return response;
        }

        public void Dispose()
        {
            stopped.Cancel();
            listener.Stop();
            while (requests.TryDequeue(out var request)) request.Result.TrySetCanceled();
            try
            {
                if (File.Exists(sessionFile) && new FileInfo(sessionFile).Length < 1024 &&
                    (string)JObject.Parse(File.ReadAllText(sessionFile, Utf8))["token"] == token)
                    File.Delete(sessionFile);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is JsonException) { }
        }
    }
}
