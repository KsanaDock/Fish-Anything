using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GullSync
{
    internal static class DirectorAgentProcess
    {
        private static readonly string HydrogenNode = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GullSync", "Hydrogen", "node-path.txt");

        internal static async Task<JObject> Run(string plugin, string provider, string mode, string prompt,
            CancellationToken cancel, string model = null, JObject selection = null, bool creatureOnly = false)
        {
            cancel.ThrowIfCancellationRequested();
            string script = Path.Combine(plugin, "director", provider == "codex" ? "director_codex.mjs" : "director_gemini.mjs");
            if (!File.Exists(script)) throw new InvalidOperationException("请安装带 MCP 的完整 GullSync 包。");
            var start = new ProcessStartInfo
            {
                FileName = FindNode(),
                Arguments = "\"" + script + "\" " + mode,
                WorkingDirectory = Path.GetDirectoryName(script),
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动游戏助手。");
            using var stop = cancel.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            });
            int limit = mode == "asset" ? ((GullModel.MaxBytes + 2) / 3 * 4) + 16384 : 16384;
            var output = ReadBounded(process.StandardOutput, limit);
            var errors = ReadBounded(process.StandardError, 0);
            var request = new JObject { ["prompt"] = prompt ?? "", ["provider"] = provider, ["lang"] = I18n.Code };
            if (!string.IsNullOrWhiteSpace(model)) request["model"] = model;
            if (selection != null) request["selection"] = selection;
            if (creatureOnly) request["creatureOnly"] = true;
            string json = request.ToString(Formatting.None);
            // Mono's redirected StreamWriter can use the current Windows code page.
            byte[] input = Encoding.UTF8.GetBytes(json + "\n");
            await process.StandardInput.BaseStream.WriteAsync(input, 0, input.Length, cancel).ConfigureAwait(false);
            process.StandardInput.Close();
            await Task.WhenAll(output, errors).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            string result = await output.ConfigureAwait(false);
            if (result == null || result.Length < 2)
                throw new InvalidOperationException("游戏助手没有返回可用结果。");
            try { return JObject.Parse(result); }
            catch (JsonException) { throw new InvalidOperationException("游戏助手返回了无法读取的结果。"); }
        }

        private static async Task<string> ReadBounded(StreamReader reader, int limit)
        {
            var buffer = new char[4096];
            var result = limit > 0 ? new StringBuilder() : null;
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (result == null) continue;
                if (count > limit - result.Length) result = null;
                else result.Append(buffer, 0, count);
            }
            return result?.ToString();
        }

        private static string FindNode()
        {
            try
            {
                var file = new FileInfo(HydrogenNode);
                if (file.Exists && file.Length < 4096)
                {
                    string path = File.ReadAllText(file.FullName).Trim();
                    if (Path.IsPathRooted(path) && File.Exists(path) &&
                        string.Equals(Path.GetFileName(path), "node.exe", StringComparison.OrdinalIgnoreCase))
                        return path;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return "node.exe";
        }
    }
}
