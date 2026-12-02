using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;
using UnityEngine;

namespace GullSync
{
    internal sealed partial class CatchCommand
    {
        private sealed class DirectorAppearanceJob
        {
            internal string Appearance;
            internal float ArchiveMeters;
            internal Player Player;
            internal Server Server;
            internal ulong Lobby;
            internal Action<string, byte[]> OnReady;
            internal Func<bool> GuestAllowed;
            internal Func<bool> StillRelevant;
            internal Task<(string Name, byte[] Model)> Cache;
        }

        private readonly List<DirectorAppearanceJob> directorAppearanceQueue = new List<DirectorAppearanceJob>();
        private DirectorAppearanceJob directorAppearanceJob;
        private Task<(string Name, byte[] Model)> directorAppearanceResult;
        private CancellationTokenSource directorAppearanceCancellation;

        internal string QueueDirectorAppearance(string appearance, float archiveMeters, Action<string, byte[]> onReady,
            bool forceNew = false, Func<bool> guestAllowed = null, Func<bool> stillRelevant = null)
        {
            if (string.IsNullOrWhiteSpace(appearance) || onReady == null) return "请描述要使用的外观。";
            if (!CatchSpawn.IsHost && guestAllowed?.Invoke() != true) return "外观生成需要房主授权。";
            if (directorAppearanceQueue.Count >= 2) return "外观队列已满，请等一个生成结束后再试。";
            string query = appearance.Trim();
            directorAppearanceQueue.Add(new DirectorAppearanceJob
            {
                Appearance = query, ArchiveMeters = archiveMeters, OnReady = onReady, GuestAllowed = guestAllowed,
                StillRelevant = stillRelevant,
                Player = Player.LocalPlayer, Server = Server.Instance,
                Lobby = SteamManager.CurrentLobbyID.m_SteamID,
                Cache = forceNew ? Task.FromResult<(string, byte[])>(default) : Task.Run(() => FindDirectorAppearance(query))
            });
            return null;
        }

        private static bool IsCurrentDirectorAppearanceRoom(DirectorAppearanceJob job) =>
            (CatchSpawn.IsHost || job.GuestAllowed?.Invoke() == true) &&
            job.Player && job.Player == Player.LocalPlayer && job.Server && job.Server == Server.Instance &&
            job.Lobby == SteamManager.CurrentLobbyID.m_SteamID && job.StillRelevant?.Invoke() != false;

        internal void TickDirectorAppearance()
        {
            if (directorAppearanceResult?.IsCompleted == true)
            {
                var finished = directorAppearanceResult;
                var job = directorAppearanceJob;
                directorAppearanceResult = null;
                directorAppearanceJob = null;
                directorAppearanceCancellation.Dispose();
                directorAppearanceCancellation = null;
                CompleteDirectorAppearance(job, finished);
            }

            for (int index = 0; index < directorAppearanceQueue.Count;)
            {
                var next = directorAppearanceQueue[index];
                if (!IsCurrentDirectorAppearanceRoom(next))
                {
                    ObserveDirectorFailure(next.Cache);
                    directorAppearanceQueue.RemoveAt(index);
                    continue;
                }
                if (!next.Cache.IsCompleted || (next.Cache.Status == TaskStatus.RanToCompletion && next.Cache.Result.Model == null &&
                    (pendingGeneration != null || directorAppearanceResult != null)))
                {
                    index++;
                    continue;
                }
                directorAppearanceQueue.RemoveAt(index);
                if (next.Cache.Status != TaskStatus.RanToCompletion || next.Cache.Result.Model != null)
                {
                    CompleteDirectorAppearance(next, next.Cache);
                    continue;
                }
                directorAppearanceJob = next;
                directorAppearanceCancellation = new CancellationTokenSource();
                var token = directorAppearanceCancellation.Token;
                directorAppearanceResult = Task.Run(() => GenerateDirectorAppearance(next, token), token);
            }
        }

        private void CompleteDirectorAppearance(DirectorAppearanceJob job, Task<(string Name, byte[] Model)> finished)
        {
            bool current = IsCurrentDirectorAppearanceRoom(job);
            try
            {
                var result = finished.GetAwaiter().GetResult();
                if (current) job.OnReady(result.Name, result.Model);
            }
            catch (Exception error)
            {
                if (current) notify("外观未应用 · " + error.GetBaseException().Message);
            }
        }

        private (string Name, byte[] Model) FindDirectorAppearance(string appearance)
        {
            try
            {
                var cached = CatchLibrary.MatchGenerated(archive.ReadAll(), appearance, 8)
                    .Where(match => match.Score == CatchLibrary.ExactArchiveScore)
                    .OrderByDescending(match => match.Record.CreatedUtc).FirstOrDefault().Record;
                if (cached != null) return (cached.Entry.Name, cached.Entry.ReadModel());
                var localAsset = library.MatchDirect(appearance);
                if (localAsset?.HasLocalModel == true) return (localAsset.Name, localAsset.ReadModel());
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException) { }
            return default;
        }

        private async Task<(string Name, byte[] Model)> GenerateDirectorAppearance(DirectorAppearanceJob job,
            CancellationToken cancel)
        {
            var reply = await generateAsset(job.Appearance, false, cancel).ConfigureAwait(false);
            string name = reply.Name?.Trim();
            if (!CatchLibrary.ValidName(name)) name = HeadCatalog.CleanLabel(job.Appearance) ?? "自定义外观";
            float size = CatchAppearance.IsValidSize(job.ArchiveMeters) ? job.ArchiveMeters : 0.6f;
            try { archive.Save(name, job.Appearance, CatchBehavior.Prop, size, reply.Model); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException) { }
            return (name, reply.Model);
        }

        private void CancelDirectorAppearance()
        {
            foreach (var pending in directorAppearanceQueue) ObserveDirectorFailure(pending.Cache);
            directorAppearanceQueue.Clear();
            if (directorAppearanceResult == null) return;
            directorAppearanceCancellation.Cancel();
            ObserveDirectorFailure(directorAppearanceResult);
            directorAppearanceCancellation.Dispose();
            directorAppearanceCancellation = null;
            directorAppearanceResult = null;
            directorAppearanceJob = null;
        }

        private static void ObserveDirectorFailure(Task task) =>
            task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }

    public sealed partial class Plugin
    {
        private readonly HashSet<Item> directorSkins = new HashSet<Item>();
        private readonly Dictionary<string, RoomAssets.Entry> directorHeadAssets = new Dictionary<string, RoomAssets.Entry>();
        private string directorHead, directorPriorEquipped;

        private string ResolveDirectorHead(string appearance)
        {
            if (string.IsNullOrWhiteSpace(appearance) || catalog == null) return null;
            appearance = appearance.Trim();
            if (appearance == "奶娃") appearance = "奶蛙";
            string alias = I18n.ResolveEnglishHeadAlias(appearance);
            if (alias != null && catalog.Contains(alias)) return catalog.Resolve(alias);
            string id = catalog.Resolve(appearance);
            if (id != null) return id;
            return catalog.Ids.Reverse().FirstOrDefault(candidate => string.Equals(
                catalog.Label(candidate), appearance, StringComparison.OrdinalIgnoreCase));
        }

        private string RegisterDirectorHead(string name, byte[] model)
        {
            if (!IsCatchModel(model) || model.Length > PeerLink.MaxModelBytes - 4)
                throw new InvalidDataException("生成的头套模型大小无效。");
            var packet = new byte[model.Length + 4];
            Buffer.BlockCopy(BitConverter.GetBytes(HeadPacket.HeadMagic), 0, packet, 0, 4);
            Buffer.BlockCopy(model, 0, packet, 4, model.Length);
            var mesh = GullModel.Decode(packet);
            Destroy(mesh);
            return catalog.StoreReceived(packet, HeadPacket.Hash(packet), name);
        }

        private string PublishDirectorHead(string id)
        {
            if (id == Original) return Original;
            if (!InRoom) throw new InvalidOperationException("先进入联机房间，再给好友同步头套。");
            var bytes = catalog.Load(id);
            string hash = HeadPacket.Hash(bytes);
            if (publishedAssets.ContainsKey(hash) || directorHeadAssets.ContainsKey(hash)) return hash;
            directorHeadAssets.Add(hash, new RoomAssets.Entry(hash, catalog.Label(id), catalog.ReadCredit(id)));
            try { UpdatePublishedAssetList(publishedAssets); }
            catch { directorHeadAssets.Remove(hash); throw; }
            return hash;
        }

        private bool TryEquipDirectorHead(string idOrHash)
        {
            string id = SteamAvatarLink.IsHash(idOrHash) ? catalog.Resolve("peer-" + idOrHash) : catalog.Resolve(idOrHash);
            if (id == null) return false;
            byte[] bytes = id == Original ? null : catalog.Load(id);
            string hash = bytes == null ? Original : HeadPacket.Hash(bytes);
            if (SteamAvatarLink.IsHash(idOrHash) && idOrHash != hash) return false;
            if (InRoom && id != Original) PublishDirectorHead(id);

            if (InRoom)
            {
                if (id == Original) Forget(local);
                else ApplyModel(local, bytes, hash);
                SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), EquippedKey, hash);
            }
            if (directorHead == null) directorPriorEquipped = equippedHash;
            equippedHash = hash;
            directorHead = id;
            selectedCredit = catalog.ReadCredit(id);
            showCredit = false;
            if (ThirdPersonPreview.Enabled) PreparePreview(id);
            UpdateLegacyOffer();
            GameAvatar.Refresh(models, feathers);
            Notify("当前形象 · " + catalog.Label(id));
            return true;
        }

        private void ForgetDirectorHead()
        {
            directorHead = null;
            directorPriorEquipped = null;
        }

        private void RestoreDirectorHead()
        {
            if (directorHead == null && directorHeadAssets.Count == 0) return;
            bool restore = directorHead != null;
            string previous = directorPriorEquipped;
            ForgetDirectorHead();
            directorHeadAssets.Clear();
            if (InRoom)
            {
                UpdatePublishedAssetList(publishedAssets);
                if (restore)
                {
                    var bytes = SteamAvatarLink.IsHash(previous) ? catalog.LoadMatching(previous) : null;
                    equippedHash = bytes == null ? Original : previous;
                    if (bytes == null) Forget(local);
                    else ApplyModel(local, bytes, equippedHash);
                    SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), EquippedKey, equippedHash);
                    UpdateLegacyOffer();
                }
            }
            if (!restore) return;
            selectedCredit = catalog.ReadCredit(skin);
            showCredit = false;
            if (ThirdPersonPreview.Enabled) PreparePreview(skin);
            GameAvatar.Refresh(models, feathers);
        }

        private Item GiveDirectorPistol(Player player)
        {
            // Weapon.Awake sets Item.Weapon on instances. Registry prefabs are still uninitialized.
            if (GameInfo.GetSpawnable("pistol") is not Weapon prefab || !prefab)
                throw new InvalidOperationException("当前游戏没有可用的原版手枪。");
            return GiveDirectorNativeItem(player, prefab);
        }

        private static Item HeldDirectorItem(Player player) => player && player.Holding
            ? player.Holding.HeldItem ? player.Holding.HeldItem : player.Holding.UninitializedHeldItem : null;

        private static Item GiveDirectorNativeItem(Player player, Item prefab)
        {
            if (!CatchSpawn.IsHost || !player || !player.IsServerInitialized || player.Dying.IsDead || !player.Inventory)
                throw new InvalidOperationException("当前玩家无法领取原版道具。");
            if (!player.Transform || !player.Holding || !player.Hands)
                throw new InvalidOperationException("角色还未准备好领取道具。");
            var held = HeldDirectorItem(player);
            if (held && held.ID == prefab.ID && held.IsServerInitialized) return held;
            // The stock pickup path drops an unslotted item if the backpack is full.
            if (held && !player.Inventory.HasItemInInventory(held) && !player.Inventory.ServerTryStoreHeldItem(held))
                throw new InvalidOperationException("背包没有空位，先收起手上的物品再领取道具。");

            var position = player.Other && player.Other.Transform ? player.Other.Transform.position : player.Transform.position;
            Item item = ItemManager.Instance.SpawnNewItem(prefab, position + Vector3.up, player.CurPlayerRot);
            try
            {
                if (!item || !item.IsServerInitialized) throw new InvalidOperationException("未能生成原版道具。");
                if (player == Player.LocalPlayer) player.Hands.PrepareForItemPickup(item.ID);
                Server.Instance.RpcLogic___SetItemHolder___3876263354(item, player, held);
                if (item.SyncedHolder != player)
                    throw new InvalidOperationException("原版道具未能装备，请稍后重试。");
                return item;
            }
            catch
            {
                if (item && item.IsSpawned) ItemManager.Instance.Despawn(item.gameObject);
                throw;
            }
        }

        private bool ApplyDirectorSkin(Item item, string name, byte[] bytes)
        {
            if (!CatchSpawn.IsHost || !item || !item.IsServerInitialized || !IsCatchModel(bytes) ||
                (!IsDirectorNativeSkinItem(item) && item != GetDirectorBoss())) return false;

            Mesh mesh = null;
            Material material = null;
            bool attached = false;
            try
            {
                mesh = GullModel.DecodeCatch(bytes, GetCatchMaterial(), out material);
                attached = AttachDirectorSkin(item, bytes, mesh, material);
                return attached;
            }
            finally
            {
                if (!attached)
                {
                    if (mesh) Destroy(mesh);
                    CatchColors.DestroyMaterial(material);
                }
            }
        }

        private bool AttachDirectorSkin(Item item, byte[] bytes, Mesh mesh, Material material)
        {
            if (!CatchAppearance.ApplyCosmetic(item, mesh, material)) return false;
            directorSkins.Add(item);
            try { PublishCatchAppearance(item, bytes, "", "normal", 0f, solid: false); }
            catch (Exception error) { Logger.LogWarning("Native skin room sync: " + error.GetBaseException().Message); }
            return true;
        }

        private void TickDirectorSkins()
        {
            if (directorSkins.Count == 0) return;
            var boss = GetDirectorBoss();
            bool removed = directorSkins.RemoveWhere(item =>
            {
                if (!item || !item.IsServerInitialized || !item.IsSpawned) return true;
                if (!(item is Creature) || item == boss) return false;
                CatchAppearance.Remove(item.gameObject);
                return true;
            }) > 0;
            if (removed && publishedCatches.RemoveAll(record => IsDirectorSkinRecord(record) &&
                !directorSkins.Contains(record.Item)) > 0 && IsCatchRoomHost) UpdateCatchManifest();
        }

        private static bool IsDirectorSkinRecord(PublishedCatch record) => !record.Entry.Solid &&
            record.Entry.SizeMeters == 0f && record.Entry.Name.Length == 0;

        private void ResetDirectorSkins()
        {
            foreach (var item in directorSkins)
                if (item) CatchAppearance.Remove(item.gameObject);
            directorSkins.Clear();
            if (publishedCatches.RemoveAll(IsDirectorSkinRecord) > 0 && IsCatchRoomHost) UpdateCatchManifest();
        }
    }
}
