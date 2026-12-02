using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FishNet;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Steamworks;
using UnityEngine;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private sealed class DirectorOffer
        {
            internal string Id;
            internal DirectorIntent Intent;
            internal ulong Requester;
            internal ulong[] Members;
            internal ulong[] SteamMembers;
            internal HashSet<ulong> Waiting;
            internal float Deadline;
        }

        private DirectorLink directorLink;
        private DirectorDuel directorDuel;
        private DirectorOffer directorOffer, incomingDirectorOffer;
        private readonly Dictionary<ulong, float> directorNextRequest = new Dictionary<ulong, float>();
        private readonly Dictionary<Item, int> directorSkinRequests = new Dictionary<Item, int>();
        private readonly HashSet<Weapon> directorDuelWeapons = new HashSet<Weapon>();
        private Player directorPlayer;
        private Server directorServer;
        private ulong directorLobby, directorHost;
        private string directorEpoch, approvedDirectorHead, queuedDirectorHead, directorDuelSkinName;
        private float approvedDirectorHeadUntil, queuedDirectorHeadUntil, nextDirectorInput;
        private byte[] directorDuelSkin;
        private int directorDuelId, directorRevision, directorHeadRevision, directorSkinRequestId;
        private bool directorActive;
        private float directorWarnAfter;

        private bool DirectorHost => CatchSpawn.IsHost && (directorLobby == 0 ||
            (InRoom && directorHost == local && IsCatchRoomHost));

        private void InitializeDirector()
        {
            directorDuel = new DirectorDuel(new Harmony("com.ksanadock.howtofish.gullsync.director-duel"),
                AnnounceDirectorDuel, ReportDirectorError, DirectorDuelWeaponIssued);
            directorLink = new DirectorLink(ReceiveDirector, () => DirectorHost && creationGrant != null);
            StartDirectorTools();
            try { DirectorProjectileHook.Install(RecordDirectorStructureHit); }
            catch (Exception error) { Logger.LogWarning("Director structure damage hook unavailable: " + error.Message); }
        }

        private bool DirectorWorldCurrent() =>
            directorActive && directorPlayer && directorPlayer == Player.LocalPlayer &&
            directorServer == Server.Instance && directorLobby == SteamManager.CurrentLobbyID.m_SteamID &&
            (directorLobby == 0 || (directorEpoch != null && IsDirectorRoomCurrent()));

        private bool IsDirectorRoomCurrent() => InRoom && directorLobby == lobby && directorEpoch == catchEpoch &&
            directorHost == SteamMatchmaking.GetLobbyOwner(new CSteamID(lobby)).m_SteamID;

        private void TickDirector()
        {
            if (directorLink == null) return;
            try
            {
                PollDirectorAgent();
                PollDirectorAccount();
                PollDirectorAssetReceipts();
                bool active = Player.LocalPlayer && InstanceFinder.IsClientStarted;
                ulong room = active ? SteamManager.CurrentLobbyID.m_SteamID : 0;
                ulong host = room != 0 && InRoom ? catchHost : 0;
                string epoch = host != 0 ? catchEpoch : null;
                var player = active ? Player.LocalPlayer : null;
                var server = active ? Server.Instance : null;
                if (active != directorActive || player != directorPlayer || server != directorServer ||
                    room != directorLobby || host != directorHost || epoch != directorEpoch)
                {
                    ResetDirector();
                    directorActive = active;
                    directorPlayer = player;
                    directorServer = server;
                    directorLobby = room;
                    directorHost = host;
                    directorEpoch = epoch;
                    directorLink.SetRoom(room, player ? player.SteamID : 0, host, epoch);
                }
                catchCommand.TickDirectorAppearance();
                if (!active) return;
                if (DirectorWorldCurrent())
                {
                    TickDirectorCreation();
                    if (directorLink.Ready && IsDirectorRoomCurrent()) directorLink.Tick();
                    TickDirectorScene();
                    TickDirectorTools();
                    directorDuel.Tick();
                    TickDirectorBoss();
                    TickDirectorSkins();
                    HandleDirectorOffers();
                    CompleteDirectorHead();
                }
                else if (directorDuel.Active)
                {
                    directorDuel.Stop();
                }
            }
            catch (Exception error) { ReportDirectorError(error); }
        }

        private static void ForgetTask(Task task)
        {
            task?.ContinueWith(faulted => { var ignored = faulted.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void ResetDirector()
        {
            ResetDirectorTools();
            ResetDirectorScene();
            ResetDirectorCreation();
            directorRevision++;
            directorHeadRevision++;
            directorSkinRequests.Clear();
            directorDuel?.Stop();
            ClearDirectorDuelSkin();
            ResetDirectorBoss();
            ResetDirectorSkins();
            RestoreDirectorHead();
            directorNextRequest.Clear();
            directorOffer = incomingDirectorOffer = null;
            approvedDirectorHead = queuedDirectorHead = null;
            nextDirectorInput = 0f;
        }

        private void DisposeDirector()
        {
            if (directorLink == null) return;
            DirectorProjectileHook.Uninstall();
            try { ResetDirector(); }
            catch (Exception error) { ReportDirectorError(error); }
            try { directorDuel.Dispose(); }
            catch (Exception error) { ReportDirectorError(error); }
            try { directorLink.Dispose(); }
            catch (Exception error) { ReportDirectorError(error); }
            StopDirectorAgent();
            StopDirectorAccount();
            directorLink = null;
        }

        private void ReportDirectorError(Exception error)
        {
            if (Time.unscaledTime < directorWarnAfter) return;
            directorWarnAfter = Time.unscaledTime + 3f;
            Logger.LogWarning("F11 Director: " + error.GetBaseException().Message);
        }

        private bool SubmitDirector(string text, DirectorSelection selection, QuickCreateMode mode)
        {
            if (directorLink == null) return false;
            if (mode == QuickCreateMode.Creature) return false;
            if (mode == QuickCreateMode.Item)
            {
                if (!DirectorWorldCurrent() || directorBridge == null || !(DirectorHost || GuestCanCreate))
                {
                    Notify("请等房间就绪。好友换皮需要房主开启共创。");
                    return true;
                }
                return BeginDirectorAgent(text.Trim(), null, equipment: true);
            }
            if (selection != null) return SubmitDirectorToolPrompt(text, selection);
            string answer = text.Trim().TrimEnd('。', '！', '!', '.');
            bool accept = answer is "同意" or "接受" or "确认" or "接受邀请";
            bool decline = answer is "拒绝" or "不接受" or "拒绝邀请";
            if (accept || decline)
            {
                AnswerDirectorOffer(accept);
                return true;
            }
            if (SubmitDirectorToolPrompt(text, null)) return true;
            DirectorIntent intent = DirectorIntent.ParseLocal(text);
            bool directorRequest = intent != null || DirectorIntent.IsDirectorRequest(text);
            if ((directorRequest || GuestCanCreate) && DirectorIntent.IsInstructionSuppressed(text))
            {
                Notify("这条玩法指令未执行。");
                return true;
            }
            if (!directorRequest) return false;
            if (!DirectorWorldCurrent())
            {
                Notify("房间正在加载，请稍后再试。");
                return true;
            }
            if (intent != null)
            {
                ExecuteDirectorSafely(() => SubmitDirectorIntent(intent));
                return true;
            }
            Notify("请由房主使用导演，或试试「传送到船上」「来一局手枪单挑」或「换成奶蛙」。");
            return true;
        }

        private void ExecuteDirectorSafely(Action command)
        {
            try { command(); }
            catch (Exception error)
            {
                ReportDirectorError(error);
                Notify(error is InvalidOperationException ? error.Message : "这条指令暂时执行失败。");
            }
        }

        private void SubmitDirectorIntent(DirectorIntent intent)
        {
            if (Time.unscaledTime < nextDirectorInput)
            {
                Notify("请稍等一下再执行下一条指令。");
                return;
            }
            nextDirectorInput = Time.unscaledTime + 0.3f;

            if (intent.Action == DirectorAction.Head && intent.Subject == DirectorSubject.Self && !intent.Create)
            {
                string head = ResolveDirectorHead(intent.Appearance);
                if (head != null)
                {
                    directorHeadRevision++;
                    queuedDirectorHead = null;
                    TryEquipDirectorHead(head);
                    return;
                }
                Notify("本地没有这个头套。房主可说「生成一个" + intent.Appearance + "头套」。");
                return;
            }
            if (DirectorHost)
            {
                ExecuteHostDirector(intent, directorPlayer);
                return;
            }
            if (!GuestCanRequest(intent))
            {
                Notify("这条指令需要房主发起。");
                return;
            }
            if (!SendDirector(directorHost, "request", ("intent", intent.ToJson())))
                Notify("房主尚未连接 F11 导演。");
        }

        private static bool GuestCanRequest(DirectorIntent intent) => intent.Action switch
        {
            DirectorAction.Go => intent.Subject == DirectorSubject.Self && intent.Destination != DirectorDestination.NextIsland,
            DirectorAction.DuelStart => intent.Appearance == null,
            DirectorAction.DuelStop => true,
            _ => false
        };

        private Player[] DirectorPlayers()
        {
            if (PlayerManager.Players == null) return Array.Empty<Player>();
            return PlayerManager.Players.Where(player => player && (directorLobby == 0 ||
                (player.SteamID != 0 && SteamManager.IsCurrentLobbyMember(new CSteamID(player.SteamID))))).ToArray();
        }

        private void ExecuteHostDirector(DirectorIntent intent, Player requester)
        {
            if (!DirectorHost || !DirectorWorldCurrent() || !requester) return;
            if (directorDuel.Active && intent.Action is not (DirectorAction.DuelStop or DirectorAction.Head))
            {
                ReplyDirector(requester, "单挑正在进行，结束后可执行这条指令。");
                return;
            }
            switch (intent.Action)
            {
                case DirectorAction.Go:
                    if (intent.Subject == DirectorSubject.Self && intent.Destination != DirectorDestination.NextIsland)
                        RunDirectorTravel(intent, requester);
                    else OfferDirectorAction(intent, requester);
                    return;
                case DirectorAction.DuelStart:
                    OfferDirectorAction(intent, requester);
                    return;
                case DirectorAction.DuelStop:
                    if (directorOffer?.Intent.Action == DirectorAction.DuelStart) directorOffer = null;
                    if (directorDuel.Active) AnnounceDirectorDuel(directorDuel.Stop());
                    else ReplyDirector(requester, "当前没有进行中的单挑。");
                    ClearDirectorDuelSkin();
                    return;
                case DirectorAction.Head:
                    if (intent.Subject == DirectorSubject.Self) RunDirectorHead(intent, null);
                    else OfferDirectorAction(intent, requester);
                    return;
                case DirectorAction.Weapon:
                    var gun = GiveDirectorPistol(requester);
                    Notify("已发放原版手枪，可以开火。");
                    if (intent.Appearance != null) QueueDirectorSkin(gun, intent.Appearance, 0.4f);
                    return;
                case DirectorAction.BossSkin:
                    var boss = GetDirectorBoss();
                    if (!boss) { Notify("附近没有可换装的 Boss。"); return; }
                    QueueDirectorSkin(boss, intent.Appearance, 2f);
                    return;
                case DirectorAction.BossSupport:
                    Notify(StartDirectorBossSupport());
                    return;
            }
        }

        private void RunDirectorTravel(DirectorIntent intent, Player requester)
        {
            if (intent.Destination == DirectorDestination.NextIsland)
            {
                if (!DirectorTravel.TryNextIsland(out string error)) ReplyDirector(requester, error);
                else ReplyDirector(requester, "已开始前往下一个岛。");
                return;
            }
            string destination = intent.Destination.Value.ToString().ToLowerInvariant();
            if (intent.Subject == DirectorSubject.Boat)
            {
                ReplyDirector(requester, DirectorTravel.TryMoveBoat(destination, out string error) ? "已移动船只。" : error);
                return;
            }
            Player[] players = DirectorPlayers();
            if (intent.Destination == DirectorDestination.Teammate && players.Length != 2)
            {
                ReplyDirector(requester, "请在双人房间使用这条队友传送指令。");
                return;
            }
            Player mate = players.FirstOrDefault(player => player != requester);
            Player[] movers = intent.Subject switch
            {
                DirectorSubject.Self => new[] { requester },
                DirectorSubject.Teammate => mate ? new[] { mate } : Array.Empty<Player>(),
                _ => players
            };
            Player target = intent.Destination == DirectorDestination.Teammate
                ? (intent.Subject == DirectorSubject.Teammate ? requester : mate) : null;
            bool sent = DirectorTravel.TryTeleport(requester, movers, destination, target, out string failure);
            ReplyDirector(requester, sent ? "已传送到安全落点。" : failure);
        }

        private void OfferDirectorAction(DirectorIntent intent, Player requester)
        {
            if (directorOffer != null)
            {
                ReplyDirector(requester, "已有一条玩法邀请在等待答复。");
                return;
            }
            Player[] players = DirectorPlayers();
            ulong[] steamMembers = DirectorSteamMembers();
            if (directorLobby != 0 && players.Length != steamMembers.Length)
            {
                ReplyDirector(requester, "房间成员正在进入或离开，请等两边都加载完毕。");
                return;
            }
            if (intent.Action == DirectorAction.DuelStart &&
                (directorLobby == 0 || SaveManager.CurServerSave == null || SaveManager.CurServerSave.IsPublic ||
                 players.Length != 2 || SteamMatchmaking.GetNumLobbyMembers(new CSteamID(lobby)) != 2))
            {
                ReplyDirector(requester, "手枪单挑需要两人都进入同一个私人房间。");
                return;
            }
            if (intent.Action == DirectorAction.Head && intent.Subject == DirectorSubject.Teammate && players.Length != 2 ||
                intent.Action == DirectorAction.Go && intent.Subject == DirectorSubject.Teammate &&
                (players.Length != 2 || intent.Destination == DirectorDestination.NextIsland))
            {
                ReplyDirector(requester, "请在双人房间指定队友。去下一座岛需要全房一起行动。");
                return;
            }
            if (intent.Action == DirectorAction.Go && intent.Subject == DirectorSubject.Boat &&
                intent.Destination is not (DirectorDestination.Island or DirectorDestination.NextIsland))
            {
                ReplyDirector(requester, "船只可以移到当前岛泊位，或全员去下一个岛。");
                return;
            }
            if (intent.Action == DirectorAction.Head && !intent.Create && ResolveDirectorHead(intent.Appearance) == null)
            {
                ReplyDirector(requester, "本地没有这个头套，可以明确说「生成一个新头套」。");
                return;
            }
            var waiting = players.Where(player => player != requester).Select(player => player.SteamID).ToHashSet();
            var offer = new DirectorOffer
            {
                Id = Guid.NewGuid().ToString("N"), Intent = intent, Requester = requester.SteamID,
                Members = players.Select(player => player.SteamID).OrderBy(id => id).ToArray(), SteamMembers = steamMembers,
                Waiting = waiting, Deadline = Time.unscaledTime + 20f
            };
            if (waiting.Count == 0) { PerformDirectorOffer(offer, requester); return; }
            foreach (ulong peer in waiting)
            {
                if (peer == local || directorLink.IsReadyPeer(peer)) continue;
                ReplyDirector(requester, "需要受影响的玩家安装带 F11 导演的版本。");
                return;
            }
            directorOffer = offer;
            foreach (ulong peer in waiting)
            {
                if (peer == local) continue;
                if (SendDirector(peer, "offer", ("id", offer.Id), ("intent", intent.ToJson()))) continue;
                directorOffer = null;
                ReplyDirector(requester, "邀请发送失败，请重试。");
                return;
            }
            if (waiting.Contains(local)) ShowDirectorOffer(offer);
            else ReplyDirector(requester, "已发出邀请，等待好友同意。");
        }

        private void ShowDirectorOffer(DirectorOffer offer)
        {
            string action = offer.Intent.Action switch
            {
                DirectorAction.DuelStart => "开始手枪单挑",
                DirectorAction.Head => "切换头套为「" + offer.Intent.Appearance + "」",
                _ when offer.Intent.Destination == DirectorDestination.NextIsland => "整房前往下一个岛",
                _ when offer.Intent.Subject == DirectorSubject.Boat => "把船移到岛边泊位",
                _ => "把你传到" + DirectorDestinationLabel(offer.Intent.Destination)
            };
            Notify("玩法邀请 · " + action + " · F11 输入「同意」或「拒绝」");
        }

        private void HandleDirectorOffers()
        {
            float now = Time.unscaledTime;
            if (incomingDirectorOffer != null && now >= incomingDirectorOffer.Deadline) incomingDirectorOffer = null;
            if (directorOffer == null) return;
            if (now < directorOffer.Deadline && DirectorOfferCurrent(directorOffer)) return;
            var offer = directorOffer;
            directorOffer = null;
            var requester = DirectorPlayers().FirstOrDefault(player => player.SteamID == offer.Requester);
            if (requester) ReplyDirector(requester, "玩法邀请已过期或玩家已变更。");
        }

        private static string DirectorDestinationLabel(DirectorDestination? destination) => destination switch
        {
            DirectorDestination.Teammate => "队友身边",
            DirectorDestination.Boat => "船上",
            DirectorDestination.Boss => "Boss 附近",
            DirectorDestination.Island => "岛上安全点",
            DirectorDestination.Aim => "房主瞄准的位置",
            _ => "安全落点"
        };

        private ulong[] DirectorSteamMembers()
        {
            if (directorLobby == 0) return Array.Empty<ulong>();
            var room = new CSteamID(directorLobby);
            int count = SteamMatchmaking.GetNumLobbyMembers(room);
            var members = new ulong[count];
            for (int i = 0; i < count; ++i) members[i] = SteamMatchmaking.GetLobbyMemberByIndex(room, i).m_SteamID;
            Array.Sort(members);
            return members;
        }

        private bool DirectorOfferCurrent(DirectorOffer offer) => offer.SteamMembers.SequenceEqual(DirectorSteamMembers()) &&
            offer.Members.SequenceEqual(DirectorPlayers().Select(player => player.SteamID).OrderBy(id => id));

        private void AnswerDirectorOffer(bool accept)
        {
            if (!DirectorWorldCurrent()) return;
            if (DirectorHost && directorOffer?.Waiting.Contains(local) == true)
            {
                ExecuteDirectorSafely(() => ReceiveDirectorAnswer(local, directorOffer.Id, accept));
                return;
            }
            var offer = incomingDirectorOffer;
            if (offer == null || Time.unscaledTime >= offer.Deadline)
            {
                Notify("没有待回复的玩法邀请。");
                return;
            }
            if (!SendDirector(directorHost, "answer", ("id", offer.Id), ("accept", accept)))
            {
                Notify("答复发送失败，请重试。");
                return;
            }
            incomingDirectorOffer = null;
            if (accept && offer.Intent.Action == DirectorAction.Head)
            {
                approvedDirectorHead = offer.Id;
                approvedDirectorHeadUntil = Time.unscaledTime + 155f;
            }
            Notify(accept ? "已同意。" : "已拒绝。");
        }

        private void ReceiveDirectorAnswer(ulong peer, string id, bool accept)
        {
            var offer = directorOffer;
            if (offer == null || id != offer.Id || Time.unscaledTime >= offer.Deadline ||
                !DirectorOfferCurrent(offer) || !offer.Waiting.Remove(peer)) return;
            var requester = DirectorPlayers().FirstOrDefault(player => player.SteamID == offer.Requester);
            if (!requester || !accept)
            {
                directorOffer = null;
                if (requester) ReplyDirector(requester, "玩法邀请被拒绝。");
                return;
            }
            if (offer.Waiting.Count > 0) return;
            directorOffer = null;
            PerformDirectorOffer(offer, requester);
        }

        private void PerformDirectorOffer(DirectorOffer offer, Player requester)
        {
            if (!DirectorHost || !DirectorOfferCurrent(offer)) return;
            switch (offer.Intent.Action)
            {
                case DirectorAction.Go:
                    if (!directorDuel.Active) RunDirectorTravel(offer.Intent, requester);
                    return;
                case DirectorAction.Head:
                    RunDirectorHead(offer.Intent, offer);
                    return;
                case DirectorAction.DuelStart:
                    var opponent = DirectorPlayers().FirstOrDefault(player => player != requester);
                    if (!opponent) return;
                    ClearDirectorDuelSkin();
                    string result = directorDuel.Start(requester, opponent);
                    if (result != null) ReplyDirector(requester, result);
                    if (directorDuel.Active && offer.Intent.Appearance != null) QueueDirectorDuelSkin(offer.Intent.Appearance);
                    return;
            }
        }

        private void QueueDirectorSkin(Item item, string appearance, float archiveMeters)
        {
            foreach (var expired in directorSkinRequests.Keys.Where(old => !old).ToArray())
                directorSkinRequests.Remove(expired);
            int objectId = item.ObjectId;
            int world = directorRevision;
            int requestId = ++directorSkinRequestId;
            string blocker = QueueDirectorAppearance(appearance, archiveMeters, (name, bytes) =>
            {
                if (world != directorRevision || !directorSkinRequests.TryGetValue(item, out int current) ||
                    current != requestId) return;
                directorSkinRequests.Remove(item);
                if (!DirectorHost || !DirectorWorldCurrent() || !item || item.ObjectId != objectId ||
                    !item.IsServerInitialized || (item is Creature && GetDirectorBoss() != item)) return;
                if (ApplyDirectorSkin(item, name, bytes)) Notify("已同步换皮 · " + name);
            });
            if (blocker != null) Notify(blocker);
            else
            {
                directorSkinRequests[item] = requestId;
                Notify(item is Weapon ? "手枪可正常使用 · 正在准备外观" : "正在准备 Boss 外观");
            }
        }

        private string QueueDirectorAppearance(string appearance, float archiveMeters, Action<string, byte[]> onReady) =>
            catchCommand.QueueDirectorAppearance(appearance, archiveMeters, onReady);

        private void RunDirectorHead(DirectorIntent intent, DirectorOffer offer)
        {
            string existing = ResolveDirectorHead(intent.Appearance);
            if (existing != null)
            {
                directorHeadRevision++;
                ApplyDirectorHeads(existing, offer);
                return;
            }
            if (!intent.Create) { Notify("本地没有这个头套。"); return; }
            int world = directorRevision;
            int headRevision = directorHeadRevision + 1;
            string blocker = QueueDirectorAppearance(intent.Appearance, 0.35f, (name, bytes) =>
            {
                if (world != directorRevision || headRevision != directorHeadRevision ||
                    !DirectorHost || !DirectorWorldCurrent() || (offer != null && !DirectorOfferCurrent(offer))) return;
                ApplyDirectorHeads(RegisterDirectorHead(name, bytes), offer);
            });
            if (blocker == null) directorHeadRevision = headRevision;
            Notify(blocker ?? "正在准备头套，完成后会自动佩戴。");
        }

        private void ApplyDirectorHeads(string id, DirectorOffer offer)
        {
            bool self = offer == null || offer.Intent.Subject != DirectorSubject.Teammate;
            if (self) TryEquipDirectorHead(id);
            if (directorLobby == 0) return;
            string hash = PublishDirectorHead(id);
            if (offer == null) return;
            foreach (ulong peer in offer.Members)
                if (peer != local) SendDirector(peer, "head", ("id", offer.Id), ("hash", hash));
        }

        private void CompleteDirectorHead()
        {
            if (queuedDirectorHead == null) return;
            if (Time.unscaledTime >= queuedDirectorHeadUntil)
            {
                queuedDirectorHead = null;
                Notify("头套同步超时，可在 F8 查看已收到的资产。");
            }
            else if (TryEquipDirectorHead(queuedDirectorHead)) queuedDirectorHead = null;
        }

        private void QueueDirectorDuelSkin(string appearance)
        {
            int run = directorDuelId;
            var blocker = QueueDirectorAppearance(appearance, 0.4f, (name, bytes) =>
            {
                if (run != directorDuelId || !directorDuel.Active || !DirectorWorldCurrent()) return;
                directorDuelSkin = bytes;
                directorDuelSkinName = name;
                directorDuelWeapons.RemoveWhere(weapon => !weapon || !weapon.IsServerInitialized);
                foreach (var weapon in directorDuelWeapons) ApplyDirectorSkin(weapon, name, bytes);
                Notify("单挑武器已换皮 · " + name);
            });
            if (blocker != null) Notify(blocker);
        }

        private void DirectorDuelWeaponIssued(Weapon weapon)
        {
            directorDuelWeapons.RemoveWhere(old => !old || !old.IsServerInitialized);
            directorDuelWeapons.Add(weapon);
            if (directorDuelSkin != null) ApplyDirectorSkin(weapon, directorDuelSkinName, directorDuelSkin);
        }

        private void ClearDirectorDuelSkin()
        {
            directorDuelId++;
            directorDuelSkin = null;
            directorDuelSkinName = null;
            directorDuelWeapons.Clear();
        }

        private void AnnounceDirectorDuel(string message)
        {
            if (!directorDuel.Active) ClearDirectorDuelSkin();
            if (!DirectorWorldCurrent() || string.IsNullOrEmpty(message)) return;
            Notify(message);
            foreach (var player in DirectorPlayers())
                if (player.SteamID != local) SendDirector(player.SteamID, "notice", ("text", message));
        }

        private void ReplyDirector(Player player, string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            if (player == directorPlayer) Notify(message);
            else SendDirector(player.SteamID, "notice", ("text", message));
        }

        private bool SendDirector(ulong peer, string kind, params (string Key, JToken Value)[] fields)
        {
            if (!IsDirectorRoomCurrent()) return false;
            var body = new JObject { ["kind"] = kind };
            foreach (var field in fields) body[field.Key] = field.Value;
            return directorLink.Send(peer, body);
        }

        private void ReceiveDirector(ulong peer, JObject message)
        {
            if (!DirectorWorldCurrent() || message["kind"]?.Type != JTokenType.String) return;
            ExecuteDirectorSafely(() =>
            {
                string kind = (string)message["kind"];
                if (ReceiveDirectorScene(peer, kind, message) || ReceiveDirectorCreation(peer, kind, message)) return;
                if (DirectorHost)
                {
                    if (kind == "request")
                    {
                        float now = Time.unscaledTime;
                        if (directorNextRequest.TryGetValue(peer, out float next) && now < next) return;
                        directorNextRequest[peer] = now + 0.75f;
                        var requester = DirectorPlayers().FirstOrDefault(player => player.SteamID == peer);
                        var intent = DirectorIntent.FromJson(message["intent"] as JObject);
                        if (requester && intent != null && GuestCanRequest(intent)) ExecuteHostDirector(intent, requester);
                    }
                    else if (kind == "answer" && message["id"]?.Type == JTokenType.String &&
                        message["accept"]?.Type == JTokenType.Boolean)
                        ReceiveDirectorAnswer(peer, (string)message["id"], (bool)message["accept"]);
                    return;
                }
                if (peer == directorHost) ReceiveDirectorHostMessage(kind, message);
            });
        }

        private void ReceiveDirectorHostMessage(string kind, JObject message)
        {
            if (kind == "notice" && message["text"]?.Type == JTokenType.String)
            {
                string text = (string)message["text"];
                if (text.Length <= 120) Notify(text);
                return;
            }
            if (message["id"]?.Type != JTokenType.String) return;
            string id = (string)message["id"];
            if (!Guid.TryParseExact(id, "N", out _)) return;
            if (kind == "offer")
            {
                var intent = DirectorIntent.FromJson(message["intent"] as JObject);
                if (intent == null || intent.Action is not (DirectorAction.DuelStart or DirectorAction.Go or DirectorAction.Head)) return;
                incomingDirectorOffer = new DirectorOffer { Id = id, Intent = intent, Deadline = Time.unscaledTime + 20f };
                ShowDirectorOffer(incomingDirectorOffer);
            }
            else if (kind == "head" && id == approvedDirectorHead && Time.unscaledTime < approvedDirectorHeadUntil &&
                message["hash"]?.Type == JTokenType.String)
            {
                string hash = (string)message["hash"];
                if (hash != Original && !SteamAvatarLink.IsHash(hash)) return;
                approvedDirectorHead = null;
                queuedDirectorHead = hash;
                queuedDirectorHeadUntil = Time.unscaledTime + 45f;
            }
        }
    }
}
