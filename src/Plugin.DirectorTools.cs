using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private static readonly Regex FormerProviderCommand = new Regex(
            @"^(?:登录\s*Codex|Codex\s*登录|连接\s*ChatGPT|登录时空码头|登录积分|时空码头登录|时空码头余额|积分余额|退出时空码头|导演状态|AI状态|导演用\s*(?:Codex|Gemini|OpenAI|积分|时空码头))$",
            RegexOptions.IgnoreCase);
        private DirectorToolBridge directorBridge;
        private Task<JObject> directorAgentTask;
        private CancellationTokenSource directorAgentCancel;
        private string directorAgentProvider;
        private long directorAgentStartedAt;
        private DirectorSelection directorAgentSelection;
        private readonly DirectorSelectionOutline directorSelectionOutline = new DirectorSelectionOutline();
        private BepInEx.Configuration.ConfigEntry<string> directorProvider;
        private int directorNoticeVersion;
        private float nextDirectorBridge, nextSpawnTool;

        private void StartDirectorTools()
        {
            directorProvider = Config.Bind("Director", "AgentProvider", "codex", "Assistant used for F11 commands: codex, gemini, openai or credits.");
            directorCodexModel = Config.Bind("Director", "CodexModel", "", "Model used by the Codex director. Leave blank to use Codex's default.");
        }

        private void TickDirectorTools()
        {
            if (!DirectorHost && !GuestCanCreate)
            {
                if (directorBridge != null) ResetDirectorTools();
                return;
            }
            if (directorBridge == null && Time.unscaledTime >= nextDirectorBridge)
            {
                nextDirectorBridge = Time.unscaledTime + 5f;
                try { directorBridge = new DirectorToolBridge(); }
                catch (Exception error) { ReportDirectorError(error); }
            }
            directorBridge?.Tick(ExecuteDirectorTool);
        }

        private void ResetDirectorTools()
        {
            directorBridge?.Dispose();
            directorBridge = null;
            nextDirectorBridge = nextSpawnTool = 0f;
            StopDirectorAgent();
        }

        private void StopDirectorAgent()
        {
            directorAgentCancel?.Cancel();
            ForgetTask(directorAgentTask);
            directorAgentCancel?.Dispose();
            directorAgentCancel = null;
            directorAgentTask = null;
            directorAgentProvider = null;
            directorAgentStartedAt = 0;
            directorAgentSelection = null;
            EndDirectorSelectionScope();
            EndDirectorEquipmentScope();
        }

        private bool CanSelectDirectorBuild() => DirectorWorldCurrent() && (DirectorHost || GuestCanCreate) && !IslandManager.IsLoading;

        private void RefreshDirectorSelectionOutline()
        {
            var selection = catchCommand?.VisibleSelection ?? directorAgentSelection;
            if (selection == null || !Application.isFocused || open || !CanSelectDirectorBuild() || !directorWorld.IsCurrent(selection))
                directorSelectionOutline.Hide();
            else
                directorSelectionOutline.Show(selection.Center, selection.Size, selection.Rotation);
        }

        private static string DirectorProviderKey(string value) => value?.Trim().ToLowerInvariant() switch
        {
            "积分" or "时空码头" or "credits" => "credits",
            "gemini" or "google" => "gemini",
            "openai" => "openai",
            "codex" => "codex",
            _ => null
        };

        private bool SubmitDirectorToolPrompt(string text, DirectorSelection selection)
        {
            if (selection != null)
            {
                if (!CanSelectDirectorBuild() || directorBridge == null)
                {
                    Notify("请等待岛屿和导演连接就绪。好友建造需要房主授权。");
                    return true;
                }
                return BeginDirectorAgent(text.Trim(), selection);
            }
            string trimmed = text.Trim().TrimEnd('。', '！', '!', '.', '？', '?').TrimEnd();
            // Give old shortcuts a local redirect without starting any provider process.
            if (FormerProviderCommand.IsMatch(trimmed))
            {
                Notify("请按 F10 打开「导演设置」。");
                return true;
            }
            if (trimmed is "允许场景" or "同意场景" or "停止场景同步")
            {
                AllowDirectorScenes(trimmed != "停止场景同步");
                return true;
            }
            if (trimmed is "取消导演" or "停止游戏助手")
            {
                bool pending = directorAgentTask != null;
                StopDirectorAgent();
                Notify(pending ? "已取消等待中的游戏助手请求。" : "当前没有运行中的游戏助手。");
                return true;
            }
            if (!DirectorHost) return false;
            if (!DirectorWorldCurrent()) Notify("请等房间加载完成后再使用导演。");
            else if (directorBridge == null)
                Notify("游戏助手尚未连接，请稍后再试。");
            else
                BeginDirectorAgent(text.Trim(), null);
            return true;
        }

        private bool BeginDirectorAgent(string prompt, DirectorSelection target, bool equipment = false)
        {
            if (directorAgentTask != null)
            {
                Notify("游戏助手正在处理上一项请求。");
                return target == null;
            }
            string provider = SelectedDirectorProvider;
            if (directorAccountTask != null && directorAccountProvider == provider && directorAccountMode is "login" or "logout")
            {
                Notify("请先完成导演服务的登录操作。");
                return target == null;
            }
            var scope = equipment ? BeginDirectorEquipmentScope() : target == null ? null : BeginDirectorSelectionScope(target);
            if (target != null && scope == null) return false;
            directorAgentCancel = new CancellationTokenSource(TimeSpan.FromSeconds(80));
            directorAgentProvider = provider;
            directorAgentSelection = target;
            directorAgentStartedAt = Stopwatch.GetTimestamp();
            string model = SelectedDirectorModel(provider);
            string directory = Path.GetDirectoryName(Info.Location);
            var token = directorAgentCancel.Token;
            directorAgentTask = Task.Run(() => DirectorAgentProcess.Run(directory, provider, "turn", prompt, token, model, selection: scope), token);
            Notify(equipment ? "正在匹配原版道具…" : target == null ? "正在处理玩法指令…" : "正在为「" + target.Name + "」生成建造方案…");
            return true;
        }

        private void PollDirectorAgent()
        {
            if (directorAgentTask?.IsCompleted != true) return;
            var completed = directorAgentTask;
            string provider = directorAgentProvider;
            long started = directorAgentStartedAt;
            bool archiveSaved = directorScopeArchiveSaved;
            string guestSceneMessage = directorScopeGuestMessage;
            directorAgentTask = null;
            directorAgentProvider = null;
            directorAgentStartedAt = 0;
            directorAgentSelection = null;
            EndDirectorSelectionScope();
            EndDirectorEquipmentScope();
            directorAgentCancel?.Dispose();
            directorAgentCancel = null;
            JObject result = null;
            string message;
            try
            {
                result = completed.GetAwaiter().GetResult();
                message = (string)result["message"] ?? (string)result["text"];
                string failure = ReadAgentDiagnostic(result, "error");
                string diagnostic = failure ?? ReadAgentDiagnostic(result, "warning");
                if (diagnostic != null)
                {
                    string stage = ReadAgentDiagnostic(result, "stage");
                    Logger.LogWarning("F11 Director " + provider + " · " + diagnostic + (stage == null ? "" : " · " + stage));
                }
                if (failure is "codex_login_required" or "login_required" or "auth_expired" or "api_key_required")
                {
                    InvalidateDirectorAccountUsage(provider, started);
                    message = I18n.T("请按 F10 打开「导演设置」，检查当前服务的连接。", "Press F10 -> Director Settings to check your provider connection.");
                }
            }
            catch (OperationCanceledException)
            {
                message = I18n.T("游戏助手请求超时或已取消。", "Director request timed out or was cancelled.");
            }
            catch (InvalidOperationException error)
            {
                message = error.Message;
            }
            catch (Exception error)
            {
                ReportDirectorError(error);
                message = I18n.T("无法启动游戏助手，请检查本机 Node.js 或所选服务。", "Unable to start director. Please check Node.js and your selected provider.");
            }
            if (guestSceneMessage != null) message = guestSceneMessage;
            else if (archiveSaved && !(result?["ok"]?.Type == JTokenType.Boolean && (bool)result["ok"]))
                message = KeepDirectorArchiveNotice(message);
            string summary = RecordDirectorTurn(provider, started, result);
            message = CleanDirectorNotice(message ?? "游戏助手已结束。");
            Notify(summary == null ? message : message + "\n" + summary);
        }

        private static string KeepDirectorArchiveNotice(string message) =>
            message?.StartsWith(DirectorArchivedNotice, StringComparison.Ordinal) == true ? message : DirectorArchivedNotice + message;

        private static string ReadAgentDiagnostic(JObject result, string key)
        {
            string value = result?[key]?.Type == JTokenType.String ? (string)result[key] : null;
            return value != null && Regex.IsMatch(value, @"\A[a-z][a-z0-9_]{0,47}\z") ? value : null;
        }

        private static string CleanDirectorNotice(string text, int maxLength = 100)
        {
            string message = new string(text.Where(c => !char.IsControl(c) && c != '<' && c != '>').Take(maxLength).ToArray()).Trim();
            return message.Length == 0 ? "游戏助手已结束。" : message;
        }

        private JObject ExecuteDirectorTool(JObject request)
        {
            if (!DirectorWorldCurrent()) return Outcome(false, "当前游戏房间尚未就绪。");
            if (directorEquipmentToken != null) return ExecuteDirectorEquipmentScope(request);
            if ((DirectorHost || GuestCanCreate) && TryExecuteDirectorSelectionTool(request, out var scoped)) return scoped;
            if (!DirectorHost) return Outcome(false, "这项工具需要房主权限。");
            if (request["tool"]?.Type != JTokenType.String || !(request["args"] is JObject args))
                return Outcome(false, "工具调用参数无效。");
            string name = (string)request["tool"];
            switch (name)
            {
                case "inspect_room":
                    return Outcome(true, "已读取当前房间。", new JObject
                    {
                        ["players"] = DirectorPlayers().Length,
                        ["roomPlayers"] = directorLobby == 0 ? 1 : DirectorSteamMembers().Length,
                        ["island"] = OnlineIslandManager.CurIsland,
                        ["loading"] = IslandManager.IsLoading,
                        ["duelActive"] = directorDuel.Active,
                        ["hasScene"] = worldSnapshot != null
                    });
                case "search_items": return SearchDirectorItems(args);
                case "search_equipment": return SearchDirectorEquipment(args);
                case "search_heads":
                    string query = ReadToolString(args, "query", 40, optional: true);
                    return Outcome(true, "已读取可佩戴的头套。", new JObject
                    {
                        ["heads"] = new JArray(catalog.Ids.Select(id => catalog.Label(id)).Where(label =>
                            query.Length == 0 || label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).Take(40))
                    });
                case "inspect_world": return InspectDirectorWorld(args);
            }
            if (IslandManager.IsLoading) return Outcome(false, "岛屿加载期间不能修改游戏。");
            if (directorDuel.Active && name is not ("equip_head" or "play_action")) return Outcome(false, "请先结束当前单挑。");
            switch (name)
            {
                case "teleport_self":
                    string destination = ReadToolString(args, "destination", 20);
                    bool moved = DirectorTravel.TryTeleport(directorPlayer, new[] { directorPlayer }, destination, null, out string failure);
                    return Outcome(moved, moved ? "已向本机玩家调度原版传送。" : failure);
                case "equip_head":
                    string head = ResolveDirectorHead(ReadToolString(args, "appearance", 36));
                    if (head == null) return Outcome(false, "没有找到这个本地头套。");
                    directorHeadRevision++;
                    queuedDirectorHead = null;
                    bool equipped = TryEquipDirectorHead(head);
                    return Outcome(equipped, equipped ? "已佩戴 " + catalog.Label(head) : "头套还没有就绪。");
                case "ask_duel":
                    if (directorOffer != null) return Outcome(false, "已有一个玩法邀请在等待答复。");
                    OfferDirectorAction(DirectorIntent.FromJson(new JObject
                    {
                        ["action"] = "DuelStart", ["subject"] = "Self", ["destination"] = JValue.CreateNull(),
                        ["appearance"] = JValue.CreateNull(), ["create"] = false
                    }), directorPlayer);
                    return directorOffer != null ? Outcome(true, "已发出单挑邀请，等待好友同意。", status: "awaiting_consent")
                        : Outcome(false, "需要两人在同一个私人房间，且好友已装导演版。");
                case "spawn_item": return SpawnDirectorToolItem(args);
                case "apply_scene": return ApplyDirectorWorld(args);
                case "skin_equipment": return QueueDirectorEquipment(args);
                case "play_action": return RunDirectorPlayAction(args);
                case "create_creature":
                    string creaturePrompt = ReadToolString(args, "prompt", 128);
                    string behaviorName = ReadToolString(args, "behavior", 12, optional: true);
                    CatchBehavior? behavior = null;
                    if (behaviorName.Length > 0)
                    {
                        if (!CatchBehaviorInfo.TryParse(behaviorName, out var parsed) || parsed is not
                            (CatchBehavior.Fish or CatchBehavior.Dash or CatchBehavior.Bite or CatchBehavior.Fly))
                            return Outcome(false, "请选择原版生物行为。");
                        behavior = parsed;
                    }
                    string error = catchCommand.TryGenerateFromDirector(creaturePrompt, creatureOnly: true, creatureBehavior: behavior);
                    return error == null ? Outcome(true, "已开始创建生物。", status: "pending") : Outcome(false, error);
                case "create_custom_prop":
                    string prompt = ReadToolString(args, "prompt", 128);
                    string problem = catchCommand.TryGenerateFromDirector(prompt);
                    return problem == null ? Outcome(true, "已开始生成可拾取道具。", status: "pending") : Outcome(false, problem);
                default: return Outcome(false, "未公开这个游戏工具。");
            }
        }

        private JObject RunDirectorPlayAction(JObject args)
        {
            var intent = DirectorIntent.FromJson(new JObject
            {
                ["action"] = args["action"], ["subject"] = args["subject"] ?? new JValue("Self"),
                ["destination"] = args["destination"] ?? JValue.CreateNull(),
                ["appearance"] = args["appearance"] ?? JValue.CreateNull(),
                ["create"] = args["create"] ?? new JValue(false)
            });
            if (intent == null) return Outcome(false, "玩法操作参数无效。");
            if (directorDuel.Active && intent.Action is not (DirectorAction.DuelStop or DirectorAction.Head))
                return Outcome(false, "请先结束当前单挑。");
            int before = directorNoticeVersion;
            var existingOffer = directorOffer;
            ExecuteHostDirector(intent, directorPlayer);
            if (directorOffer != null && existingOffer != directorOffer)
                return Outcome(true, "已发出邀请，等待队友答复。", status: "awaiting_consent");
            return Outcome(true, before != directorNoticeVersion ? notice : "游戏已接收操作。", status: "pending");
        }

        private static JObject SearchDirectorItems(JObject args)
        {
            string query = ReadToolString(args, "query", 48, optional: true);
            int offset = (int)ReadToolNumber(args, "offset", 0, 0, 255);
            query = query switch { "手枪" => "pistol", "炸药" or "炸弹" => "dynamite", "鱼竿" => "rod", _ => query };
            var spawnable = FishingCatchHook.GetCatalog();
            var items = Enumerable.Range(0, 256).Select(value => ((byte)value, prefab: GameInfo.GetSpawnable((byte)value)))
                .Where(pair => pair.prefab).Select(pair =>
                {
                    string name = pair.prefab.name;
                    string stable = name.Replace(" ", "").ToLowerInvariant();
                    string key = stable == "dynamite" ? "bomb" : "item:" + stable;
                    string category = pair.prefab switch
                    {
                        Weapon => "weapon", Creature => "creature", Explosive => "explosive", Tool => "tool", _ => "item"
                    };
                    return (id: pair.Item1, key, name, category);
                })
                .Where(item => query.Length == 0 || item.key.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    item.name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    item.id.ToString(System.Globalization.CultureInfo.InvariantCulture) == query)
                .OrderBy(item => item.key, StringComparer.Ordinal).ToArray();
            var page = new JArray(items.Skip(offset).Take(30).Select(item => new JObject
            {
                ["id"] = item.id, ["key"] = item.key, ["name"] = item.name, ["category"] = item.category,
                ["canSpawn"] = spawnable.ContainsKey(item.key)
            }));
            var data = new JObject { ["items"] = page, ["total"] = items.Length };
            if (offset + page.Count < items.Length) data["nextOffset"] = offset + page.Count;
            return Outcome(true, "已读取原版物品注册表，canSpawn 标记可通过工具生成的物品。", data);
        }

        private JObject SpawnDirectorToolItem(JObject args)
        {
            string key = ReadToolString(args, "key", 64);
            if (Time.unscaledTime < nextSpawnTool) return Outcome(false, "请间隔两秒再生成道具。");
            if (!FishingCatchHook.GetCatalog().TryGetValue(key, out string label)) return Outcome(false, "这个物品不在可生成目录里。");
            if (key == "item:pistol")
            {
                var pistol = GiveDirectorPistol(directorPlayer);
                nextSpawnTool = Time.unscaledTime + 2f;
                return Outcome(pistol, pistol ? "原版手枪已装备。" : "未能装备原版手枪。");
            }
            if (!key.StartsWith("item:", StringComparison.Ordinal) && key != "bomb") return Outcome(false, "物品键无效。");
            var prefab = GameInfo.GetSpawnable(key == "bomb" ? "dynamite" : key.Substring(5));
            var camera = directorPlayer.CamObject;
            if (!prefab || !camera) return Outcome(false, "当前物品或玩家没有就绪。");
            Vector3 facing = Vector3.ProjectOnPlane(camera.forward, Vector3.up).normalized;
            if (facing.sqrMagnitude < .5f) return Outcome(false, "请将镜头稍微放平。");
            Vector3 position = camera.position + facing * 3.5f + Vector3.up;
            if (Physics.CheckSphere(position, .75f, GameInfo.LevelLayer.value | GameInfo.BoatLayer.value |
                GameInfo.PlayerLayers.value, QueryTriggerInteraction.Ignore))
                return Outcome(false, "前方没有安全空间来摆放道具。");
            var item = ItemManager.Instance.SpawnNewItem(prefab, position, Quaternion.LookRotation(-facing));
            if (!item || !item.IsServerInitialized) return Outcome(false, "未能生成原版道具。");
            nextSpawnTool = Time.unscaledTime + 2f;
            return Outcome(true, "已生成原版道具 " + label);
        }

        private static string ReadToolString(JObject args, string name, int max, bool optional = false)
        {
            if (args[name] == null && optional) return "";
            string value = args[name]?.Type == JTokenType.String ? ((string)args[name]).Trim() : null;
            if (value == null || (!optional && value.Length == 0) || value.Length > max || value.Any(char.IsControl))
                throw new InvalidOperationException("工具参数无效 · " + name);
            return value;
        }

        private static float ReadToolNumber(JObject args, string name, float fallback, float min, float max)
        {
            if (args[name] == null) return fallback;
            if (args[name].Type is not (JTokenType.Float or JTokenType.Integer))
                throw new InvalidOperationException("工具参数需要数字 · " + name);
            double value = (double)args[name];
            if (!(value >= min && value <= max)) throw new InvalidOperationException("工具参数超出范围 · " + name);
            return (float)value;
        }
    }
}
