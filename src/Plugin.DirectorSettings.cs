using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private const string DefaultCreditsModel = "gemini-4-hydrogen";
        private static readonly string[] DirectorProviderKeys = { "codex", "credits", "gemini", "openai" };
        private static readonly string[] DirectorProviderLabelsZh = { "Codex / ChatGPT", "时空码头积分", "Gemini API", "OpenAI API" };
        private static readonly string[] DirectorProviderLabelsEn = { "Codex / ChatGPT", "KsanaDock Credits", "Gemini API", "OpenAI API" };
        private static readonly string[] LanguageChoices = { "中文", "English" };

        private readonly Dictionary<string, string> directorAccountStatus = new Dictionary<string, string>();
        private (string Id, string Label)[] directorCodexModels = Array.Empty<(string, string)>();
        private BepInEx.Configuration.ConfigEntry<string> directorCodexModel;
        private string directorCodexModelsStatus;
        private bool directorCodexModelsOpen;
        private Task<JObject> directorAccountTask;
        private CancellationTokenSource directorAccountCancel;
        private string directorAccountProvider, directorAccountMode;
        private long directorAccountStartedAt;

        private string SelectedDirectorProvider => DirectorProviderKey(directorProvider?.Value) ?? DirectorProviderKeys[0];
        private string SelectedDirectorCreditsModel => DefaultCreditsModel;
        private static string DefaultCodexModelLabel => I18n.T("跟随 Codex 默认", "Use Codex Default");

        private void DrawDirectorSettings(CatchPanelSkin panel)
        {
            // Language selector row (live hot-switch!)
            GUILayout.BeginHorizontal();
            GUILayout.Label(I18n.T("语言 / Language", "Language / 语言"), panel.Label, GUILayout.Width(130), GUILayout.Height(30));
            int curLang = I18n.IsEnglish ? 1 : 0;
            int pickedLang = GUILayout.SelectionGrid(curLang, LanguageChoices, 2, panel.Choice, GUILayout.Height(30));
            if (pickedLang != curLang)
            {
                I18n.SetLanguage(pickedLang == 1 ? "en" : "zh");
                directorAccountStatus.Clear();
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(8);

            if (directorProvider == null)
            {
                GUILayout.Label(I18n.T("导演尚未初始化。", "Director is not initialized yet."), panel.Status);
                return;
            }

            string provider = SelectedDirectorProvider;
            bool enabled = GUI.enabled;
            bool busy = directorAccountTask != null;
            bool running = directorAgentProvider == provider;
            bool hasStatus = directorAccountStatus.TryGetValue(provider, out string status);
            GUILayout.Label(I18n.T("F11 导演服务", "F11 Director Service"), panel.Label);
            GUI.enabled = enabled && !busy;
            var providerLabels = I18n.Choice(DirectorProviderLabelsZh, DirectorProviderLabelsEn);
            int chosen = GUILayout.SelectionGrid(Array.IndexOf(DirectorProviderKeys, provider), providerLabels,
                2, panel.Tab, GUILayout.Height(74));
            GUI.enabled = enabled;
            GUILayout.Space(7);
            GUILayout.Label(status ?? (running
                ? I18n.T("指令结束后检查服务。", "Will check connection after current command.")
                : I18n.T("正在检查服务…", "Checking service...")), panel.Status, GUILayout.MinHeight(25));

            GUI.enabled = enabled && !busy;
            GUILayout.BeginHorizontal();
            GUI.enabled = enabled && !busy && !running;
            bool login = provider is "codex" or "credits" && GUILayout.Button(
                provider == "codex"
                    ? I18n.T("使用 ChatGPT 登录", "Sign in with ChatGPT")
                    : I18n.T("登录时空码头", "Sign in to KsanaDock"), panel.Primary, GUILayout.Height(34));
            string refreshLabel = provider switch
            {
                "credits" => I18n.T("刷新余额", "Refresh Balance"),
                "codex" => I18n.T("刷新额度", "Refresh Quota"),
                _ => I18n.T("检查配置", "Check Config")
            };
            bool refresh = GUILayout.Button(refreshLabel, panel.Secondary, GUILayout.Height(34));
            bool logout = provider == "credits" && GUILayout.Button(I18n.T("退出登录", "Sign Out"), panel.Secondary, GUILayout.Height(34));
            GUILayout.EndHorizontal();
            GUI.enabled = enabled;

            if (provider is "credits" or "gemini")
                GUILayout.Label(I18n.T(
                    (provider == "gemini" ? "Gemini 4 · " : "Hydrogen · ") + "召唤与快捷操作用低档思考，选区建造与编辑用中档。",
                    (provider == "gemini" ? "Gemini 4 · " : "Hydrogen · ") + "Fast thinking for quick summon, medium thinking for building."),
                    panel.Muted);

            DrawDirectorUsage(provider, panel);
            GUI.enabled = enabled && !busy;
            bool loadModels = provider == "codex" && DrawCodexModels(panel);
            GUI.enabled = enabled;
            GUILayout.Space(5);
            GUILayout.Label(I18n.T(
                "建造、生物、道具换皮和 F10 创建共用这里选择的模型服务。",
                "Build, creatures, item skins, and F10 creation all share this provider."), panel.Muted);

            string selected = DirectorProviderKeys[chosen];
            if (provider != selected)
            {
                directorProvider.Value = selected;
                BeginDirectorAccount(selected, "status");
            }
            else if (login) BeginDirectorAccount(provider, "login");
            else if (logout) BeginDirectorAccount(provider, "logout");
            else if (refresh || !hasStatus) BeginDirectorAccount(provider, "status");
            else if (loadModels) BeginDirectorAccount(provider, "models");
        }

        private bool DrawCodexModels(CatchPanelSkin panel)
        {
            if (directorCodexModel == null) return false;
            string selected = directorCodexModel.Value ?? "";
            string label = string.IsNullOrEmpty(selected) ? DefaultCodexModelLabel :
                directorCodexModels.FirstOrDefault(model => model.Id == selected).Label ?? selected;

            GUILayout.Space(5);
            GUILayout.BeginHorizontal();
            GUILayout.Label(I18n.T("Codex 模型", "Codex Model"), panel.Label, GUILayout.Width(96), GUILayout.Height(32));
            bool toggle = GUILayout.Button(directorCodexModelsOpen ? I18n.T("收起 · ", "Hide · ") + label : label, panel.Secondary, GUILayout.Height(32));
            bool refresh = GUILayout.Button(I18n.T("刷新列表", "Refresh"), panel.Secondary, GUILayout.Width(88), GUILayout.Height(32));
            GUILayout.EndHorizontal();

            if (directorCodexModelsOpen)
            {
                string choice = null;
                if (GUILayout.Button((selected.Length == 0 ? "✓  " : "") + DefaultCodexModelLabel,
                    panel.Choice, GUILayout.Height(29))) choice = "";
                foreach (var model in directorCodexModels)
                    if (GUILayout.Button((selected == model.Id ? "✓  " : "") + model.Label,
                        panel.Choice, GUILayout.Height(29))) choice = model.Id;
                if (!string.IsNullOrEmpty(directorCodexModelsStatus)) GUILayout.Label(directorCodexModelsStatus, panel.Status);
                if (choice != null)
                {
                    directorCodexModel.Value = choice;
                    directorCodexModelsOpen = false;
                }
            }

            if (toggle) directorCodexModelsOpen = !directorCodexModelsOpen;
            if (refresh) directorCodexModelsOpen = true;
            return refresh || (toggle && directorCodexModelsOpen && directorCodexModelsStatus == null);
        }

        private void BeginDirectorAccount(string provider, string mode)
        {
            if (directorAccountTask != null || (directorAgentProvider == provider && mode != "models")) return;
            string directory = Path.GetDirectoryName(Info.Location);
            directorAccountCancel = new CancellationTokenSource(TimeSpan.FromSeconds(mode == "login" ? 660 : 25));
            directorAccountProvider = provider;
            directorAccountMode = mode;
            directorAccountStartedAt = Stopwatch.GetTimestamp();
            if (mode == "models") directorCodexModelsStatus = I18n.T("正在读取 Codex 模型…", "Loading Codex models...");
            else
                directorAccountStatus[provider] = mode switch
                {
                    "login" => I18n.T("请在浏览器完成登录。回到游戏后可查看结果。", "Finish signing in via your browser, then return to the game."),
                    "logout" => I18n.T("正在退出时空码头…", "Signing out of KsanaDock..."),
                    _ => I18n.T("正在检查服务…", "Checking service...")
                };
            var token = directorAccountCancel.Token;
            directorAccountTask = Task.Run(() => DirectorAgentProcess.Run(directory, provider, mode, "", token), token);
        }

        private void PollDirectorAccount()
        {
            if (directorAccountTask?.IsCompleted != true) return;
            var task = directorAccountTask;
            string provider = directorAccountProvider;
            string mode = directorAccountMode;
            long started = directorAccountStartedAt;
            directorAccountTask = null;
            directorAccountStartedAt = 0;
            directorAccountCancel.Dispose();
            directorAccountCancel = null;

            string message;
            bool connected = false;
            try
            {
                var result = task.GetAwaiter().GetResult();
                connected = (bool?)result["ok"] == true;
                message = CleanDirectorNotice((string)result["message"] ?? I18n.T("无法读取当前连接状态。", "Unable to read connection status."), 180);
                if (connected && mode is "login" or "logout") directorUsage.Remove(provider);
                if (connected && mode != "models")
                    ReadDirectorAccountUsage(provider, result, started);
                if (!connected && ReadAgentDiagnostic(result, "error") is "codex_login_required" or "login_required" or "auth_expired")
                    InvalidateDirectorAccountUsage(provider, started);
                if (mode == "models" && connected && result["data"]?["models"] is JArray entries)
                    directorCodexModels = ReadCodexModels(entries);
            }
            catch (OperationCanceledException) { message = I18n.T("操作已超时，请重试。", "Request timed out. Please try again."); }
            catch (InvalidOperationException error) { message = CleanDirectorNotice(error.Message, 180); }
            catch (Exception error)
            {
                ReportDirectorError(error);
                message = I18n.T("无法检查连接，请确认本机已安装 Node.js。", "Unable to check connection. Please verify Node.js is installed.");
            }

            if (mode == "models")
            {
                directorCodexModelsStatus = connected && directorCodexModels.Length > 0 ? "" : message;
                return;
            }
            directorAccountStatus[provider] = message;
            if (mode != "status") Notify(message);
            if (connected && provider == "credits" && mode == "login")
            {
                BeginDirectorAccount(provider, "status");
                directorAccountStatus[provider] = I18n.T("已登录，正在读取积分余额…", "Signed in. Loading credit balance...");
            }
            if (connected && provider == "codex" && mode == "login")
            {
                directorCodexModels = Array.Empty<(string, string)>();
                directorCodexModelsStatus = null;
                if (directorCodexModelsOpen) BeginDirectorAccount(provider, "models");
            }
        }

        private static (string Id, string Label)[] ReadCodexModels(JArray entries)
        {
            var choices = new List<(string, string)>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries.OfType<JObject>().Take(80))
            {
                string id = (string)entry["id"];
                string name = (string)entry["displayName"];
                if (string.IsNullOrWhiteSpace(id) || id.Length > 96 ||
                    id.Any(c => !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c is '.' or '_' or '-')) ||
                    !ids.Add(id)) continue;
                string label = string.IsNullOrWhiteSpace(name) ? id : CleanDirectorNotice(name, 65);
                if ((bool?)entry["isDefault"] == true) label += I18n.T(" · 默认", " · Default");
                choices.Add((id, label));
            }
            return choices.ToArray();
        }

        private void StopDirectorAccount()
        {
            directorAccountCancel?.Cancel();
            ForgetTask(directorAccountTask);
            directorAccountCancel?.Dispose();
            directorAccountCancel = null;
            directorAccountTask = null;
            directorAccountStartedAt = 0;
        }
    }
}
