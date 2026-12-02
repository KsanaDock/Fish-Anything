using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace GullSync
{
    internal static class FishingCatchHook
    {
        private static readonly Harmony Patches = new Harmony("ksana.gullsync.nextcatch");
        private static readonly Dictionary<ulong, GuestCatchQueue> GuestCatches = new Dictionary<ulong, GuestCatchQueue>();
        private static CatchQueue queue;
        private static Action<Item, CatchJob, float> publishAppearance;

        private sealed class GuestCatchQueue
        {
            internal readonly Player Player;
            internal readonly Queue<CatchJob> Jobs = new Queue<CatchJob>();

            internal GuestCatchQueue(Player player) => Player = player;
        }

        private readonly struct HookedJob
        {
            internal readonly Player Holder;
            internal readonly CatchJob Job;

            internal HookedJob(Player holder, CatchJob job)
            {
                Holder = holder;
                Job = job;
            }
        }

        public static void Install(CatchQueue catchQueue, Action<Item, CatchJob, float> onApplied = null)
        {
            if (catchQueue == null) throw new ArgumentNullException(nameof(catchQueue));
            if (queue != null) throw new InvalidOperationException("钓获插件已启动。");
            try
            {
                CatchName.Install(Patches);
                Patches.Patch(AccessTools.DeclaredMethod(typeof(CreatureManager), "HookItem", new[] { typeof(Item), typeof(Bait) }),
                    new HarmonyMethod(typeof(FishingCatchHook), nameof(BeforeHook)),
                    new HarmonyMethod(typeof(FishingCatchHook), nameof(AfterHook)));
                var cleanup = new HarmonyMethod(typeof(FishingCatchHook), nameof(OnStopItem));
                Patches.Patch(AccessTools.DeclaredMethod(typeof(Item), "OnStopServer"), postfix: cleanup);
                Patches.Patch(AccessTools.DeclaredMethod(typeof(Item), "OnStopClient"),
                    prefix: new HarmonyMethod(typeof(FishingCatchHook), nameof(BeforeStopClient)), postfix: cleanup);
                queue = catchQueue;
                publishAppearance = onApplied;
            }
            catch
            {
                Patches.UnpatchSelf();
                throw;
            }
        }

        // The game's unregister method expects its original collider identities.
        private static void BeforeStopClient(Item __instance)
        {
            if (__instance is Bird bird) CatchFlight.RemoveSolid(bird);
            CatchAppearance.RemoveSolid(__instance);
        }

        public static void Uninstall()
        {
            ClearGuestCatches();
            queue = null;
            publishAppearance = null;
            Patches.UnpatchSelf();
            CatchName.RemoveAll();
            CatchAppearance.RemoveAll();
            CatchFlight.RemoveAll();
        }

        internal static void EnqueueGuestCatch(Player player, string key, string name, float sizeMeters, byte[] bytes,
            Material template)
        {
            if (queue == null || !CanAttach(Resolve(key)))
                throw new InvalidOperationException("当前游戏没有可上钩的此种原版物品。");
            int count = 0;
            foreach (var entry in new List<KeyValuePair<ulong, GuestCatchQueue>>(GuestCatches))
            {
                if (!entry.Value.Player || !entry.Value.Player.IsServerInitialized ||
                    (entry.Key == player.SteamID && entry.Value.Player != player))
                    ClearGuestCatches(entry.Key);
                else count += entry.Value.Jobs.Count;
            }
            if (count >= CatchQueue.MaxQueuedJobs)
                throw new InvalidOperationException($"本房间已有 {CatchQueue.MaxQueuedJobs} 个访客道具等待钓起。");
            var mesh = GullModel.DecodeCatch(bytes, template, out var material);
            if (!GuestCatches.TryGetValue(player.SteamID, out var guest))
                GuestCatches.Add(player.SteamID, guest = new GuestCatchQueue(player));
            guest.Jobs.Enqueue(new CatchJob(key, name, "normal", sizeMeters, mesh, material, bytes));
        }

        internal static void ClearGuestCatches(ulong peer = 0)
        {
            if (peer != 0)
            {
                if (GuestCatches.Remove(peer, out var guest))
                    foreach (var job in guest.Jobs) ReleaseJob(job);
                return;
            }
            foreach (var guest in GuestCatches.Values)
                foreach (var job in guest.Jobs) ReleaseJob(job);
            GuestCatches.Clear();
        }

        private static void ReleaseJob(CatchJob job)
        {
            if (job.Mesh) UnityEngine.Object.Destroy(job.Mesh);
            CatchColors.DestroyMaterial(job.Material);
        }

        // The native spawn registry assigns byte IDs at build time. Persist the prefab
        // name in the queue so that a game update cannot silently change the selection.
        public static Dictionary<string, string> GetCatalog()
        {
            var items = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int id = 0; id <= byte.MaxValue; id++)
            {
                Item prefab = GameInfo.GetSpawnable((byte)id);
                if (!CanAttach(prefab)) continue;
                string key = prefab.name.Replace(" ", "").ToLowerInvariant();
                if (key == "dynamite") items["bomb"] = "炸弹（" + prefab.name + "）";
                else items["item:" + key] = prefab.name;
            }
            return items;
        }

        private static bool CanAttach(Item prefab)
        {
            // HookItem expects a networked Item; the custom model needs a replaceable world collider.
            // Bosses and player corpses have additional world-state/owner requirements.
            return prefab && !(prefab is DeadPlayer)
                && (!(prefab is Creature creature) || creature.BossType == BossType.None)
                && prefab.GetComponent<Rigidbody>() && prefab.GetComponent<RigidbodySync>()
                && CatchAppearance.Supports(prefab) && CatchSolid.Supports(prefab);
        }

        private static Item Resolve(string key)
        {
            if (string.Equals(key, "bomb", StringComparison.Ordinal)) return GameInfo.GetSpawnable("dynamite");
            if (key == null || !key.StartsWith("item:", StringComparison.Ordinal)) return null;
            return GameInfo.GetSpawnable(key.Substring(5));
        }

        private static CatchJob PendingFor(Player holder)
        {
            if (!holder) return null;
            if (holder == Player.LocalPlayer) return queue?.Pending;
            return GuestCatches.TryGetValue(holder.SteamID, out var guest) && guest.Player == holder &&
                guest.Jobs.TryPeek(out var job) ? job : null;
        }

        private static void Finish(HookedJob state, string reason = null, bool meshTransferred = false)
        {
            if (state.Holder == Player.LocalPlayer)
            {
                if (reason == null) queue.Applied(state.Job);
                else queue.Reject(state.Job, reason, meshTransferred);
                return;
            }
            ulong peer = state.Holder.SteamID;
            var guest = GuestCatches[peer];
            guest.Jobs.Dequeue();
            if (guest.Jobs.Count == 0) GuestCatches.Remove(peer);
            if (reason == null) return;
            if (!meshTransferred) ReleaseJob(state.Job);
            Debug.LogWarning("GullSync guest catch failed: " + reason);
        }

        private static void BeforeHook(CreatureManager __instance, Bait bait, ref Item itemPrefab, out HookedJob __state)
        {
            __state = default;
            if (!__instance.IsServerInitialized || !Player.LocalPlayer || !bait || bait.ServerItemOnBait || !bait.FishingRod)
                return;
            var holder = bait.FishingRod.Holder;
            var job = PendingFor(holder);
            if (job == null) return;
            var pending = new HookedJob(holder, job);
            Item selected = Resolve(job.ItemKey);
            if (!CanAttach(selected))
            {
                Finish(pending, "当前游戏没有可上钩的此种原版物品。");
                return;
            }
            __state = pending;
            itemPrefab = selected;
        }

        private static void AfterHook(Bait bait, HookedJob __state)
        {
            var job = __state.Job;
            if (job == null || PendingFor(__state.Holder) != job) return;
            // HookItem has attached and spawned this exact clone using native game logic.
            Item caught = bait.ServerItemOnBait;
            if (!caught) return;
            Item selected = Resolve(job.ItemKey);
            if (!selected || caught.ID != selected.ID)
            {
                Finish(__state, "游戏为这次上钩选择了其他物品。");
                return;
            }
            if (!CatchAppearance.Apply(caught.gameObject, job.Mesh, job.Material, job.SizeMeters))
            {
                Finish(__state, "原版物品已上钩，但模型无法挂载到此实例。");
                return;
            }
            float sizeMeters;
            try
            {
                sizeMeters = CatchAppearance.AddSolid(caught, job.ModelBytes);
                CatchFlair.Apply(caught, job.Flair);
                CatchName.Apply(caught, job.DisplayName, job.Flair);
            }
            catch (Exception error)
            {
                OnStopItem(caught);
                Finish(__state, "钓获展示失败：" + error.GetBaseException().Message, meshTransferred: true);
                return;
            }
            Finish(__state);
            try { publishAppearance?.Invoke(caught, job, sizeMeters); }
            catch (Exception error) { Debug.LogWarning("GullSync catch room: " + error.GetBaseException().Message); }
        }

        private static void OnStopItem(Item __instance)
        {
            if (!__instance) return;
            CatchName.Remove(__instance);
            if (__instance is Bird bird) CatchFlight.Remove(bird);
            CatchAppearance.Remove(__instance.gameObject);
        }
    }
}
