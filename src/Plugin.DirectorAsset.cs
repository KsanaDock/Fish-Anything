using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private readonly SemaphoreSlim directorAssetSlot = new SemaphoreSlim(1, 1);
        private readonly ConcurrentQueue<(string Provider, long Started, JObject Receipt)> directorAssetReceipts =
            new ConcurrentQueue<(string, long, JObject)>();

        private string SelectedDirectorModel(string provider) => provider switch
        {
            "codex" => directorCodexModel?.Value,
            "credits" => SelectedDirectorCreditsModel,
            _ => null
        };

        private async Task<DirectorAsset> GenerateDirectorAsset(string prompt, bool creatureOnly, CancellationToken cancel)
        {
            string provider = SelectedDirectorProvider;
            string model = SelectedDirectorModel(provider);
            string directory = Path.GetDirectoryName(Info.Location);
            await directorAssetSlot.WaitAsync(cancel).ConfigureAwait(false);
            long started = Stopwatch.GetTimestamp();
            JObject result = null;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                deadline.CancelAfter(TimeSpan.FromSeconds(125));
                result = await DirectorAgentProcess.Run(directory, provider, "asset", prompt, deadline.Token,
                    model: model, creatureOnly: creatureOnly).ConfigureAwait(false);
                if ((bool?)result["ok"] != true)
                    throw new InvalidOperationException(CleanDirectorNotice((string)result["message"] ?? "建模失败，请在 F10 检查导演服务。", 180));
                return DirectorAsset.Read(result);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new InvalidOperationException("无法启动游戏助手，请检查本机 Node.js。");
            }
            finally
            {
                result?.Remove("modelBase64");
                directorAssetReceipts.Enqueue((provider, started, result));
                directorAssetSlot.Release();
            }
        }

        private void PollDirectorAssetReceipts()
        {
            while (directorAssetReceipts.TryDequeue(out var receipt))
            {
                string error = ReadAgentDiagnostic(receipt.Receipt, "error");
                if (error is "codex_login_required" or "login_required" or "auth_expired")
                    InvalidateDirectorAccountUsage(receipt.Provider, receipt.Started);
                RecordDirectorTurn(receipt.Provider, receipt.Started, receipt.Receipt);
            }
        }
    }
}
