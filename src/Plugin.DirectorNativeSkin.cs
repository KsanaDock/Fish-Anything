using System;
using System.Collections.Generic;
using System.IO;
using FishNet;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private static bool IsDirectorNativeSkinItem(Item item) => item &&
            (item is Weapon || item is FishingRod || item is Explosive);

        private static string NativeSkinPrefabKey(Item prefab)
        {
            if (!IsDirectorNativeSkinItem(prefab) || !CatchAppearance.Supports(prefab)) return null;
            string key = prefab.name.Replace(" ", "").ToLowerInvariant();
            return key == "dynamite" ? "bomb" : "item:" + key;
        }

        private static string DirectorNativeSkinKey(Item item) => IsDirectorNativeSkinItem(item)
            ? NativeSkinPrefabKey(GameInfo.GetSpawnable(item.ID)) : null;

        private static Item DirectorNativeSkinPrefab(string key)
        {
            if (key == null || key.Length > 64) return null;
            string name = key == "bomb" ? "dynamite" : key.StartsWith("item:", StringComparison.Ordinal) ? key.Substring(5) : null;
            if (string.IsNullOrEmpty(name)) return null;
            var prefab = GameInfo.GetSpawnable(name);
            return NativeSkinPrefabKey(prefab) == key ? prefab : null;
        }

        private static IEnumerable<(string Key, string Name, Item Prefab)> DirectorNativeSkinCatalog()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int id = 0; id <= byte.MaxValue; id++)
            {
                var prefab = GameInfo.GetSpawnable((byte)id);
                string key = NativeSkinPrefabKey(prefab);
                if (key == null || !keys.Add(key)) continue;
                string name = prefab.GetName();
                if (string.IsNullOrWhiteSpace(name)) name = key == "bomb" ? "炸药" : prefab.name;
                yield return (key, name, prefab);
            }
        }

        private static string FindDirectorNativeSkinItem(Player requester, string key, bool spawn, out Item prefab, out Item target)
        {
            prefab = null;
            target = HeldDirectorItem(requester);
            if (key == "held")
            {
                prefab = DirectorNativeSkinPrefab(DirectorNativeSkinKey(target));
                return prefab ? null : "请先拿出要换外观的原版枪械、鱼竿或炸药。";
            }
            prefab = DirectorNativeSkinPrefab(key);
            if (!prefab) return "这个原版道具不支持换外观。";
            if (target && target.ID == prefab.ID) return null;
            target = null;
            return spawn ? null : "请先拿出这款原版道具，或明确选择领取一件。";
        }

        private string QueueDirectorNativeSkin(Player requester, string key, string appearance, bool spawn, bool forceNew = false)
        {
            if (NativeSkinBlocker(requester) is string blocker) return blocker;
            string failure = FindDirectorNativeSkinItem(requester, key, spawn, out var prefab, out var target);
            if (failure != null) return failure;
            bool host = DirectorHost;
            string grant = creationGrant;
            int revision = directorRevision;
            int objectId = target ? target.ObjectId : -1;
            byte island = OnlineIslandManager.CurIsland;
            string baseKey = NativeSkinPrefabKey(prefab);
            float archiveSize = prefab is FishingRod ? 1.5f : prefab is Explosive ? .25f : .4f;
            bool abandoned = false;
            int requestId = ++directorSkinRequestId;
            string queued = catchCommand.QueueDirectorAppearance(appearance, archiveSize, (name, bytes) =>
            {
                if (revision != directorRevision || island != OnlineIslandManager.CurIsland || !DirectorWorldCurrent()) return;
                if (objectId >= 0 && (!target || target.ObjectId != objectId))
                {
                    Notify("原版道具已变化，外观可从 F10 的已有道具中取回。");
                    return;
                }
                if (target)
                {
                    if (!directorSkinRequests.TryGetValue(target, out int latest) || latest != requestId) return;
                    directorSkinRequests.Remove(target);
                }
                string error = host ? ApplyResolvedNativeSkin(requester, prefab, target, name, bytes) :
                    SubmitGuestNativeSkin(baseKey, objectId, name, bytes, spawn);
                if (error != null) Notify(error);
                else if (host) Notify("道具外观已更新 · " + name);
            }, forceNew, host ? null : () => GuestCanCreate && creationGrant == grant, () => !abandoned);
            if (queued != null) return queued;
            if (target) directorSkinRequests[target] = requestId;
            if (!host || target) return null;

            // The stock item is usable while its optional replacement is generating.
            try
            {
                target = GiveDirectorNativeItem(requester, prefab);
                objectId = target.ObjectId;
                directorSkinRequests[target] = requestId;
                return null;
            }
            catch (InvalidOperationException error)
            {
                abandoned = true;
                return error.Message;
            }
            catch (Exception error)
            {
                abandoned = true;
                ReportDirectorError(error);
                return "未能领取原版道具。";
            }
        }

        private string ApplyDirectorNativeSkin(Player requester, string key, string name, byte[] bytes, bool spawn)
        {
            if (NativeSkinBlocker(requester) is string blocker) return blocker;
            string failure = FindDirectorNativeSkinItem(requester, key, spawn, out var prefab, out var target);
            if (failure != null) return failure;
            string error = DirectorHost ? ApplyResolvedNativeSkin(requester, prefab, target, name, bytes) :
                SubmitGuestNativeSkin(NativeSkinPrefabKey(prefab), target ? target.ObjectId : -1, name, bytes, spawn);
            if (error == null && target) directorSkinRequests.Remove(target);
            return error;
        }

        private string NativeSkinBlocker(Player requester)
        {
            if (!requester || !requester.Dying || requester.Dying.IsDead || !requester.Inventory ||
                !DirectorWorldCurrent() || IslandManager.IsLoading) return "请等角色和岛屿加载完成后再换外观。";
            if (directorDuel.Active) return "请先结束当前单挑。";
            return DirectorHost || (GuestCanCreate && requester == Player.LocalPlayer) ? null : "换外观需要房主授权。";
        }

        private static bool OwnsNativeSkinItem(Player player, Item item) => item && item.IsServerInitialized && item.IsSpawned &&
            (item.SyncedHolder == player || HeldDirectorItem(player) == item || player.Inventory.HasItemInInventory(item));

        private string ApplyResolvedNativeSkin(Player requester, Item prefab, Item target, string name, byte[] bytes)
        {
            if (NativeSkinBlocker(requester) is string blocker) return blocker;
            if (!DirectorHost || !prefab || !IsCatchModel(bytes) || !CatchLibrary.ValidName(name)) return "道具外观数据无效。";
            if (target && (target.ID != prefab.ID || !OwnsNativeSkinItem(requester, target))) return "这件原版道具已不在你手上或背包里。";
            Mesh mesh = null;
            Material material = null;
            bool attached = false;
            try
            {
                mesh = GullModel.DecodeCatch(bytes, GetCatchMaterial(), out material);
                if (!target) target = GiveDirectorNativeItem(requester, prefab);
                attached = AttachDirectorSkin(target, bytes, mesh, material);
                return attached ? null : "这件道具当前无法更换外观。";
            }
            catch (InvalidDataException) { return "无法读取这个道具模型。"; }
            catch (InvalidOperationException error) { return error.Message; }
            finally
            {
                if (!attached)
                {
                    if (mesh) Destroy(mesh);
                    CatchColors.DestroyMaterial(material);
                }
            }
        }

        private string SubmitGuestNativeSkin(string key, int objectId, string name, byte[] bytes, bool spawn)
        {
            if (!IsCatchModel(bytes) || !CatchLibrary.ValidName(name)) return "道具外观数据无效。";
            if (objectId < 0 && !spawn) return "这件原版道具尚未同步到房主。";
            var metadata = new JObject { ["mode"] = "native_skin", ["key"] = key, ["name"] = name, ["spawn"] = spawn };
            if (objectId >= 0) metadata["object"] = objectId;
            return SubmitGuestCreation("prop", metadata, bytes, result =>
            {
                string message = (string)result["message"];
                if ((bool)result["ok"] && !AcceptingRoomCatches) message += " 按 F8 允许接收道具后可见。";
                Notify(message);
            });
        }

        private JObject ApplyGuestNativeSkin(Player requester, JObject data, byte[] bytes)
        {
            var prefab = data["key"]?.Type == JTokenType.String ? DirectorNativeSkinPrefab((string)data["key"]) : null;
            string name = data["name"]?.Type == JTokenType.String ? (string)data["name"] : null;
            if (!prefab || !CatchLibrary.ValidName(name) || data["spawn"]?.Type != JTokenType.Boolean)
                return Outcome(false, "共创道具外观无效。");
            Item target = null;
            if (data["object"] != null)
            {
                var spawned = InstanceFinder.ServerManager?.Objects?.Spawned;
                if (!ReadSceneInteger(data, "object", out int objectId) || spawned == null ||
                    !spawned.TryGetValue(objectId, out var networkObject) || !networkObject ||
                    !(target = networkObject.GetComponent<Item>()) || target.ID != prefab.ID || !OwnsNativeSkinItem(requester, target))
                    return Outcome(false, "这件原版道具已不在你手上或背包里。");
            }
            else if (!(bool)data["spawn"]) return Outcome(false, "请先拿出要换外观的原版道具。");
            string error = ApplyResolvedNativeSkin(requester, prefab, target, name, bytes);
            return Outcome(error == null, error ?? "道具外观已更新 · " + name);
        }
    }
}
