using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private const int WorldSyncVersion = 4;
        private const string DirectorArchivedNotice = "已存到 F10 → 已有 → 建筑。";
        private readonly DirectorWorld directorWorld = new DirectorWorld();
        private readonly DirectorBuildingArchive directorBuildingArchive = new DirectorBuildingArchive();
        private readonly Dictionary<ulong, string> sceneSubscribers = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, int> sceneReady = new Dictionary<ulong, int>();
        private readonly DirectorSceneTransfer sceneIncoming = new DirectorSceneTransfer();
        private readonly Dictionary<ulong, SceneUpload> sceneUploads = new Dictionary<ulong, SceneUpload>();
        private int sceneRevision, peerSceneRevision = -1, offeredSceneRevision = -1, failedSceneRevision = -1;
        private byte? sceneIsland;
        private bool sceneSubscribed, sceneNeedsSubscribe, sceneDamageDirty;
        private string sceneSubscription;
        private float nextSceneSync, nextSceneChunks;
        private JObject worldSnapshot;
        private byte[] encodedScene;

        private sealed class SceneUpload
        {
            internal int Offset;
            internal float RetryAt;
        }

        private void DrawDirectorSceneSync()
        {
            if (!DirectorWorldCurrent() || directorLink?.Ready != true) return;
            if (DirectorHost)
            {
                if (worldSnapshot == null) return;
                var guests = DirectorSteamMembers().Where(peer => peer != local).ToArray();
                if (guests.Length == 0) return;
                int ready = guests.Count(peer => sceneReady.TryGetValue(peer, out int revision) && revision == sceneRevision);
                GUILayout.Label(I18n.T($"场景同步  {ready}/{guests.Length} 位队友已加载", $"Scene Sync  {ready}/{guests.Length} friends ready"));
                if (ready < guests.Length) GUILayout.Label(I18n.T("队友安装同版后，可在 F8 允许接收场景。", "Friends can press F8 to accept scene sync."));
                return;
            }

            if (!sceneSubscribed)
            {
                if (GUILayout.Button(I18n.T("允许本房间接收房主场景", "Receive Host Buildings"))) Run(() => AllowDirectorScenes(true));
                return;
            }
            GUILayout.Label(sceneNeedsSubscribe ? I18n.T("场景同步 · 正在等待房主确认", "Scene Sync · Waiting for host") :
                failedSceneRevision > peerSceneRevision ? I18n.T("场景同步 · 最新场景加载失败", "Scene Sync · Latest load failed") :
                worldSnapshot != null ? I18n.T("场景同步 · 已加载当前岛屿的场景", "Scene Sync · Loaded") : I18n.T("场景同步 · 已允许，等待房主场景", "Scene Sync · Enabled, waiting"));
            if (GUILayout.Button(I18n.T("停止接收场景", "Stop Scene Sync"))) Run(() => AllowDirectorScenes(false));
        }

        private JObject InspectDirectorWorld(JObject args)
        {
            string id = ReadToolString(args, "id", 40, optional: true);
            string query = ReadToolString(args, "query", 40, optional: true);
            int offset = 0;
            if (args["offset"] != null && !ReadSceneInteger(args, "offset", out offset))
                return Outcome(false, "建筑列表的分页位置无效。", status: "invalid_offset");
            var report = directorWorld.Inspect(id, query, offset);
            if ((bool?)report["ok"] != true || !(report["data"] is JObject data)) return report;
            var members = DirectorSteamMembers();
            int total = directorLobby == 0 ? 1 : Math.Max(1, members.Length);
            int ready = worldSnapshot == null ? 0 : 1 + members.Count(peer => peer != local &&
                sceneReady.TryGetValue(peer, out int accepted) && accepted == sceneRevision);
            data["readyPlayers"] = ready;
            data["roomPlayers"] = total;
            report["status"] = worldSnapshot == null ? "empty" : ready >= total ? "ready" : "waiting_for_guests";
            return report;
        }

        private JObject ApplyDirectorWorld(JObject args)
        {
            if (!DirectorWorldRecipe.ReadPlan(args, out var operations, out string failure))
                return Outcome(false, failure, status: "invalid_plan");
            return ApplyDirectorWorld(operations, null);
        }

        private JObject ApplyDirectorWorld(DirectorWorldRecipe.Operation[] operations, DirectorSelection selection)
        {
            int designs = 0, saved = 0;
            foreach (var operation in operations)
            {
                var design = operation.Spec;
                if (design == null) continue;
                designs++;
                design.Name ??= directorWorld.StructureName(operation.Id) ?? operation.Id;
                if (TryArchiveDirectorBuilding(design)) saved++;
            }

            var result = directorWorld.Apply(directorPlayer, operations, selection);
            bool placed = (bool?)result["ok"] == true;
            if (placed) CompleteDirectorBuild(result);
            if (designs > 0)
            {
                result["archiveSaved"] = saved > 0;
                if (!placed && saved > 0)
                    result["message"] = DirectorArchivedNotice + (string)result["message"];
                if (saved < designs)
                    result["message"] = (string)result["message"] + " 有方案未能写入本地存档。";
            }
            return result;
        }

        private string PlaceArchivedDirectorBuilding(DirectorBuildingArchive.Record building, DirectorSelection selection)
        {
            if (!CanSelectDirectorBuild()) return "请等待岛屿加载完成。好友建造需要房主授权。";
            if (directorDuel.Active) return "请先结束当前单挑。";
            if (!DirectorHost)
            {
                if (building == null || !directorWorld.IsCurrent(selection)) return "建筑存档或选区已失效，请重新选择。";
                var request = GuestSceneRequest(selection);
                request["saved"] = building.CreateStructure().Pack();
                string error = SubmitGuestCreation("scene", request, completed: result => ReportGuestScene(result));
                if (error == null) Notify("已提交存档建筑，等待房主放置。");
                return error;
            }
            var result = directorWorld.PlaceArchived(directorPlayer, building?.CreateStructure(), selection);
            if ((bool?)result["ok"] != true)
            {
                string failure = (string)result["message"];
                Logger.LogInfo($"F10 建筑放置 · {(string)result["status"] ?? "blocked"} · {failure}");
                return failure;
            }
            CompleteDirectorBuild(result);
            float shift = (float?)result["placementShiftMeters"] ?? 0f;
            float lift = (float?)result["foundationHeight"] ?? 0f;
            if (shift > 0f || lift > 0f)
                Logger.LogInfo($"F10 建筑落点 · 平移 {shift:0.##} 米 · 底座 {lift:0.##} 米");
            Notify((string)result["message"]);
            return null;
        }

        private bool TryArchiveDirectorBuilding(DirectorWorldRecipe.Structure structure)
        {
            try
            {
                directorBuildingArchive.Save(structure);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Logger.LogWarning("Director building archive save failed: " + error.Message);
                return false;
            }
        }

        private void CompleteDirectorBuild(JObject result)
        {
            DirectorSceneChanged();
            if (worldSnapshot != null && DirectorSteamMembers().Length > 1)
            {
                result["status"] = "waiting_for_guests";
                result["message"] = (string)result["message"] + " 好友授权后可同步场景。";
            }
        }

        private void DirectorSceneChanged()
        {
            sceneDamageDirty = false;
            worldSnapshot = directorWorld.Snapshot;
            sceneRevision++;
            sceneReady.Clear();
            ResetSceneUploads();
            nextSceneSync = 0f;
        }

        private void RecordDirectorStructureHit(RaycastHit hit, int damage)
        {
            if (worldSnapshot == null || !DirectorHost || !DirectorWorldCurrent() || IslandManager.IsLoading ||
                sceneIsland != OnlineIslandManager.CurIsland)
                return;
            try
            {
                var collider = hit.collider;
                if (!directorWorld.TryDamagePart(collider, damage, hit.point, hit.normal, out var impact)) return;
                sceneDamageDirty |= impact.Broken;
                QueueBuildingImpact(collider, impact);
            }
            catch (Exception error) { ReportDirectorError(error); }
        }

        private void ResetDirectorScene()
        {
            ClearBuildingFeedback();
            directorWorld.Clear();
            worldSnapshot = null;
            sceneSubscribers.Clear();
            sceneReady.Clear();
            ResetSceneUploads();
            sceneIncoming.Reset();
            sceneRevision = 0;
            peerSceneRevision = offeredSceneRevision = failedSceneRevision = -1;
            sceneSubscribed = sceneNeedsSubscribe = false;
            sceneDamageDirty = false;
            sceneSubscription = null;
            nextSceneSync = 0f;
            sceneIsland = null;
        }

        private void TickDirectorScene()
        {
            if (IslandManager.IsLoading) return;
            byte island = OnlineIslandManager.CurIsland;
            if (sceneIsland.HasValue && sceneIsland.Value != island)
            {
                ClearBuildingFeedback();
                directorWorld.Clear();
                if (DirectorHost) DirectorSceneChanged();
                else
                {
                    worldSnapshot = null;
                    sceneIncoming.Reset();
                    failedSceneRevision = -1;
                }
            }
            sceneIsland = island;
            if (DirectorHost && sceneDamageDirty) DirectorSceneChanged();
            if (DirectorHost) FlushBuildingImpacts(island);
            if (!directorLink.Ready) return;
            if (DirectorHost) TickSceneUploads(island);
            if (Time.unscaledTime < nextSceneSync) return;
            nextSceneSync = Time.unscaledTime + 1.15f;
            if (!DirectorHost)
            {
                if (sceneNeedsSubscribe) SendSceneSubscription(sceneSubscribed);
                return;
            }

            var members = DirectorSteamMembers();
            foreach (ulong peer in sceneSubscribers.Keys.Where(peer => Array.IndexOf(members, peer) < 0).ToArray())
                sceneSubscribers.Remove(peer);
            foreach (ulong peer in sceneReady.Keys.Where(peer => Array.IndexOf(members, peer) < 0).ToArray())
                sceneReady.Remove(peer);
            foreach (ulong peer in sceneUploads.Keys.Where(peer => !sceneSubscribers.ContainsKey(peer)).ToArray())
                sceneUploads.Remove(peer);
            foreach (ulong peer in members)
            {
                if (peer == local || !directorLink.IsReadyPeer(peer)) continue;
                if (!sceneSubscribers.TryGetValue(peer, out string subscription))
                {
                    if (worldSnapshot != null) SendDirector(peer, "world_offer", ("revision", sceneRevision));
                    continue;
                }
                if (sceneReady.TryGetValue(peer, out int applied) && applied == sceneRevision) continue;
                if (worldSnapshot == null)
                    SendDirector(peer, "world_state", ("revision", sceneRevision), ("island", island),
                        ("subscription", subscription), ("world", JValue.CreateNull()));
            }
        }

        private void ResetSceneUploads()
        {
            encodedScene = null;
            sceneUploads.Clear();
            nextSceneChunks = 0f;
        }

        private void TickSceneUploads(byte island)
        {
            float now = Time.unscaledTime;
            if (worldSnapshot == null || sceneSubscribers.Count == 0 || now < nextSceneChunks) return;
            nextSceneChunks = now + 0.10f;
            foreach (var subscriber in sceneSubscribers)
            {
                ulong peer = subscriber.Key;
                if (!directorLink.IsReadyPeer(peer) || (sceneReady.TryGetValue(peer, out int applied) && applied == sceneRevision))
                    continue;

                encodedScene ??= DirectorSceneTransfer.Encode(worldSnapshot);
                int size = encodedScene.Length;
                if (!sceneUploads.TryGetValue(peer, out var upload)) sceneUploads[peer] = upload = new SceneUpload();
                if (upload.Offset == size)
                {
                    if (now < upload.RetryAt) continue;
                    upload.Offset = 0;
                }
                for (int i = 0; i < 4 && upload.Offset < size; i++)
                {
                    int offset = upload.Offset;
                    if (!SendDirector(peer, "world_chunk", ("revision", sceneRevision), ("island", island),
                        ("subscription", subscriber.Value), ("offset", offset), ("size", size),
                        ("data", DirectorSceneTransfer.Chunk(encodedScene, offset)))) break;
                    upload.Offset += Math.Min(DirectorSceneTransfer.ChunkBytes, size - offset);
                }
                if (upload.Offset == size) upload.RetryAt = now + 2f;
            }
        }

        private void AllowDirectorScenes(bool allow)
        {
            if (DirectorHost)
            {
                Notify("此选项供同房好友接收房主搭建的场景。");
                return;
            }
            if (!DirectorWorldCurrent() || directorLink?.Ready != true)
            {
                Notify("场景连接尚未就绪。请等双方进入同一 Steam 房间后再试。");
                return;
            }
            if (!allow && !directorWorld.TryApply(null, out string failure))
            {
                Notify(failure);
                return;
            }
            if (!allow)
            {
                worldSnapshot = null;
                ClearBuildingFeedback();
            }
            sceneIncoming.Reset();
            sceneSubscribed = allow;
            sceneNeedsSubscribe = true;
            sceneSubscription = Guid.NewGuid().ToString("N");
            peerSceneRevision = failedSceneRevision = -1;
            SendSceneSubscription(allow);
            nextSceneSync = 0f;
            Notify(allow ? "已允许本房间的场景同步。" : "已停止接收本房间的场景。");
        }

        private void SendSceneSubscription(bool allow) => SendDirector(directorHost, "scene_subscribe",
            ("allow", allow), ("sceneVersion", WorldSyncVersion), ("subscription", sceneSubscription));

        private bool ReceiveDirectorScene(ulong peer, string kind, JObject message)
        {
            if (!kind.StartsWith("scene_", StringComparison.Ordinal) && !kind.StartsWith("world_", StringComparison.Ordinal))
                return false;

            if (DirectorHost)
            {
                if (kind == "scene_subscribe" && message["allow"]?.Type == JTokenType.Boolean)
                {
                    bool allow = (bool)message["allow"];
                    if (!ReadSceneInteger(message, "sceneVersion", out int version) || version != WorldSyncVersion)
                    {
                        SendDirector(peer, "scene_subscribed", ("allow", false), ("sceneVersion", WorldSyncVersion));
                        return true;
                    }
                    string subscription = ReadSceneSubscription(message);
                    if (subscription == null) return true;
                    bool changed;
                    if (allow)
                    {
                        changed = !sceneSubscribers.TryGetValue(peer, out string prior) || prior != subscription;
                        sceneSubscribers[peer] = subscription;
                    }
                    else changed = sceneSubscribers.Remove(peer);
                    if (changed)
                    {
                        sceneReady.Remove(peer);
                        sceneUploads.Remove(peer);
                        nextSceneSync = 0f;
                    }
                    SendDirector(peer, "scene_subscribed", ("allow", allow), ("sceneVersion", WorldSyncVersion),
                        ("subscription", subscription));
                }
                if (kind == "world_ready" && sceneSubscribers.TryGetValue(peer, out string expected) &&
                    ReadSceneSubscription(message) == expected &&
                    ReadSceneInteger(message, "revision", out int applied) && applied == sceneRevision)
                {
                    sceneReady[peer] = sceneRevision;
                    sceneUploads.Remove(peer);
                }
                return true;
            }

            if (peer != directorHost) return true;
            if (kind == "world_impacts")
            {
                ReceiveBuildingImpacts(message);
                return true;
            }
            if (kind == "scene_subscribed" && sceneNeedsSubscribe && message["allow"]?.Type == JTokenType.Boolean)
            {
                if (!ReadSceneInteger(message, "sceneVersion", out int version) || version != WorldSyncVersion)
                {
                    sceneSubscribed = sceneNeedsSubscribe = false;
                    sceneSubscription = null;
                    sceneIncoming.Reset();
                    Notify("双方的场景版本不同。请安装同一版本的导演包。");
                }
                else if ((bool)message["allow"] == sceneSubscribed && ReadSceneSubscription(message) == sceneSubscription)
                    sceneNeedsSubscribe = false;
                return true;
            }
            if (!ReadSceneInteger(message, "revision", out int revision)) return true;
            if (kind == "world_offer" && !sceneSubscribed && revision > offeredSceneRevision)
            {
                offeredSceneRevision = revision;
                Notify("房主搭建了场景。按 F8 允许接收房主场景。");
            }
            if (kind is not ("world_state" or "world_chunk") || !sceneSubscribed || IslandManager.IsLoading ||
                !ReadSceneInteger(message, "island", out int island) || island != OnlineIslandManager.CurIsland ||
                sceneIsland != island || revision < peerSceneRevision || ReadSceneSubscription(message) != sceneSubscription) return true;

            if (kind == "world_chunk")
            {
                if (!ReadSceneInteger(message, "offset", out int offset)) return true;
                if (revision == peerSceneRevision)
                {
                    if (offset == 0) SendSceneReady(peer, revision);
                    return true;
                }
                if (ReadSceneInteger(message, "size", out int size) && message["data"]?.Type == JTokenType.String &&
                    sceneIncoming.TryAppend(revision, offset, size, (string)message["data"], out var snapshot) && snapshot != null)
                    ApplyIncomingScene(peer, revision, snapshot);
                return true;
            }
            if (message["world"]?.Type == JTokenType.Null)
            {
                sceneIncoming.Reset();
                ApplyIncomingScene(peer, revision, null);
            }
            return true;
        }

        private void ApplyIncomingScene(ulong peer, int revision, JObject snapshot)
        {
            if (revision > peerSceneRevision)
            {
                if (!directorWorld.TryApply(snapshot, out string failure))
                {
                    if (failedSceneRevision != revision)
                    {
                        failedSceneRevision = revision;
                        Logger.LogWarning("场景同步 · " + failure);
                        Notify("场景尚未同步。" + failure);
                    }
                    return;
                }
                worldSnapshot = snapshot;
                peerSceneRevision = revision;
                Notify(snapshot == null ? "当前岛屿上的自定义结构已清空。" : "场景和行走碰撞已同步。");
            }
            SendSceneReady(peer, revision);
        }

        private void SendSceneReady(ulong peer, int revision) => SendDirector(peer, "world_ready",
            ("revision", revision), ("subscription", sceneSubscription));

        private static string ReadSceneSubscription(JObject message)
        {
            string subscription = message["subscription"]?.Type == JTokenType.String ? (string)message["subscription"] : null;
            return subscription != null && subscription.Length == 32 && Guid.TryParseExact(subscription, "N", out _)
                ? subscription : null;
        }

        private static bool ReadSceneInteger(JObject message, string key, out int value)
        {
            value = -1;
            return message[key]?.Type == JTokenType.Integer &&
                int.TryParse(message[key].ToString(), out value) && value >= 0;
        }
    }
}
