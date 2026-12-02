using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal sealed class DirectorDuel : IDisposable
    {
        private const float CountdownSeconds = 3f;
        private const float TradeWindowSeconds = 0.18f;
        private const float RoundPauseSeconds = 2.5f;
        private static readonly FieldInfo InvulnerableUntil = AccessTools.Field(typeof(PlayerVitals), "_invulnerableUntil");

        private enum Phase { Inactive, Countdown, Live, Settling, BetweenRounds }

        private sealed class Participant
        {
            internal Player Player;
            internal Vector3 Spot;
            internal float Yaw;
            internal int Score;
            internal bool DefeatedByOpponent;
            internal Weapon Pistol;

            internal readonly int OriginalHealth, OriginalFullness, OriginalPoison, OriginalFire;
            internal readonly float? OriginalProtection;

            internal Participant(Player player, Vector3 spot, float yaw)
            {
                Player = player;
                Spot = spot;
                Yaw = yaw;
                var vitals = player.Vitals;
                OriginalHealth = vitals.Health;
                OriginalFullness = vitals.Fullness;
                OriginalPoison = vitals._syncedPoison.Value;
                OriginalFire = vitals._syncedFire.Value;
                OriginalProtection = InvulnerableUntil?.GetValue(vitals) as float?;
            }
        }

        private static DirectorDuel installed;
        private readonly Harmony harmony;
        private readonly Action<string> announce;
        private readonly Action<Exception> report;
        private readonly Action<Weapon> weaponIssued;
        private readonly List<MethodInfo> patches = new List<MethodInfo>();
        private readonly HashSet<Item> temporary = new HashSet<Item>();
        private Participant first, second;
        private Server server;
        private ServerSettings settings;
        private Weapon pistolPrefab;
        private bool originalFriendlyFire;
        private bool originalFriendlyFireKnown;
        private byte island;
        private CSteamID room;
        private Phase phase;
        private float deadline;
        private int round, lastSecond;

        internal bool Active => phase != Phase.Inactive;

        internal DirectorDuel(Harmony harmony, Action<string> announce, Action<Exception> report,
            Action<Weapon> weaponIssued = null)
        {
            this.harmony = harmony;
            this.announce = announce;
            this.report = report;
            this.weaponIssued = weaponIssued;
            try
            {
                Patch(typeof(Server), nameof(Server.RpcLogic___RespawnPlayer___2210451296), nameof(AllowStockRespawn));
                Patch(typeof(Server), nameof(Server.RpcLogic___HitPlayer___2449261505), nameof(AllowPlayerHit), nameof(TrackPlayerHit));
                Patch(typeof(SaveManager), nameof(SaveManager.SavePlayer), nameof(FilterSavedPlayer), nameof(RestoreSavedVitals));
                Patch(typeof(SaveManager), "CanSaveWorldItem", nameof(FilterSavedWorldItem));
                Patch(typeof(MoneyManager), nameof(MoneyManager.SellItem), nameof(AllowSale));
                installed = this;
            }
            catch
            {
                RemovePatches();
                throw;
            }
        }

        internal string Start(Player firstPlayer, Player secondPlayer)
        {
            if (Active) return "单挑已经开始。";
            var currentRoom = SteamManager.CurrentLobbyID;
            if (!CatchSpawn.IsHost || !ServerSettings.Instance || !PrivateRoom || !OnlyPair(firstPlayer, secondPlayer) ||
                !SteamRoomMatchesPair(currentRoom, firstPlayer, secondPlayer))
                return "请在只有两人的私人房间里开启单挑。";
            if (IslandManager.IsLoading || !IsAlive(firstPlayer) || !IsAlive(secondPlayer))
                return "请等两人都存活且岛屿加载完毕后再开始。";
            if (ServerSettings.OneShotEnabled || PlayerManager.InGodMode)
                return "请先关闭一击必杀和无敌模式后再开单挑。";
            if (GameInfo.GetSpawnable("pistol") is not Weapon prefab || !prefab)
                return "当前游戏版本找不到原版手枪。";
            if (!CanStowHeld(firstPlayer) || !CanStowHeld(secondPlayer))
                return "请两人先空出一只手或一个背包格，再开始单挑。";
            if (!DirectorTravel.TryFindDuelSpots(firstPlayer, secondPlayer, out var firstSpot, out float firstYaw,
                    out var secondSpot, out float secondYaw))
                return "附近没有两个安全的单挑站位，请到开阔的陆地再试。";

            first = new Participant(firstPlayer, firstSpot, firstYaw);
            second = new Participant(secondPlayer, secondSpot, secondYaw);
            server = Server.Instance;
            settings = ServerSettings.Instance;
            pistolPrefab = prefab;
            island = OnlineIslandManager.CurIsland;
            room = currentRoom;
            originalFriendlyFire = ServerSettings.UseFriendlyFire;
            originalFriendlyFireKnown = true;
            round = 0;
            try
            {
                BeginCountdown();
                return "手枪单挑已就位。倒数结束后自动发枪。";
            }
            catch (Exception exception)
            {
                report?.Invoke(exception);
                Finish();
                return "未能开启单挑，请稍后重试。";
            }
        }

        internal string Stop()
        {
            if (!Active) return "当前没有单挑。";
            string result = "单挑结束 · " + ScoreText();
            Finish();
            return result;
        }

        internal void Tick()
        {
            if (!Active) return;
            try
            {
                if (!SessionValid())
                {
                    EndWithNotice("房间成员或场景已变化。");
                    return;
                }

                SetFriendlyFire(phase == Phase.Live || phase == Phase.Settling);
                if (phase == Phase.Countdown) TickCountdown();
                if (phase == Phase.Live) TickLive();
                if (phase == Phase.Settling && Time.unscaledTime >= deadline) EndRound();
                if (phase == Phase.BetweenRounds && Time.unscaledTime >= deadline) BeginCountdown();
            }
            catch (Exception exception)
            {
                report?.Invoke(exception);
                EndWithNotice("未能继续这局单挑。");
            }
        }

        private static bool PrivateRoom => SaveManager.CurServerSave != null && !SaveManager.CurServerSave.IsPublic;

        private static bool Available(Player player) => player && player.IsServerInitialized && !player.IsDeinitializing &&
            player.Vitals && player.Dying && player.Inventory && player.Holding;

        private static bool IsAlive(Player player) => Available(player) && player.Vitals.Health > 0;

        private static bool OnlyPair(Player first, Player second) => first && second && first != second &&
            PlayerManager.Players.Count == 2 && PlayerManager.Players.Contains(first) && PlayerManager.Players.Contains(second);

        private static bool SteamRoomMatchesPair(CSteamID lobby, Player first, Player second)
        {
            if (lobby.m_SteamID == 0 || lobby != SteamManager.CurrentLobbyID ||
                SteamMatchmaking.GetNumLobbyMembers(lobby) != 2) return false;
            ulong member = SteamMatchmaking.GetLobbyMemberByIndex(lobby, 0).m_SteamID;
            ulong other = SteamMatchmaking.GetLobbyMemberByIndex(lobby, 1).m_SteamID;
            return member != 0 && other != 0 &&
                ((member == first.SteamID && other == second.SteamID) || (member == second.SteamID && other == first.SteamID));
        }

        private bool SessionValid() => CatchSpawn.IsHost && server == Server.Instance && settings == ServerSettings.Instance &&
            PrivateRoom && !IslandManager.IsLoading && island == OnlineIslandManager.CurIsland &&
            !ServerSettings.OneShotEnabled && !PlayerManager.InGodMode &&
            Available(first.Player) && Available(second.Player) && OnlyPair(first.Player, second.Player) &&
            SteamRoomMatchesPair(room, first.Player, second.Player);

        private static bool CanStowHeld(Player player)
        {
            if (BoatManager.Boat && BoatManager.Boat.Driver == player) return false;
            var held = player.Holding.HeldItem;
            if (!held) return !player.Holding.UninitializedHeldItem;
            if (held.DeadPlayer || held.IsDeinitializing || held.SyncedHolder != player) return false;
            if (player.Inventory.HasItemInInventory(held)) return true;
            foreach (var slot in player.Inventory._items)
                if (!slot.Value) return true;
            return false;
        }

        private void BeginCountdown()
        {
            phase = Phase.Countdown;
            SetFriendlyFire(false);
            PrepareParticipant(first);
            PrepareParticipant(second);
            ++round;
            lastSecond = (int)CountdownSeconds;
            deadline = Time.unscaledTime + CountdownSeconds;
            announce?.Invoke($"第 {round} 局 · {ScoreText()} · {lastSecond}");
        }

        private void PrepareParticipant(Participant participant)
        {
            var player = participant.Player;
            RestoreAlive(player);
            if (!IsAlive(player)) throw new InvalidOperationException("Duel participant could not be revived.");
            player.Vitals.ServerResetVitals();
            // The stock reset clears poison but leaves fire running.
            player.Vitals._syncedFire.Value = 0;
            server.RpcLogic___TeleportPlayer___3852204532(player, participant.Spot, participant.Yaw);
            participant.DefeatedByOpponent = false;
        }

        private void TickCountdown()
        {
            if (!IsAlive(first.Player) || !IsAlive(second.Player))
            {
                EndWithNotice("倒数时有人阵亡。");
                return;
            }
            int seconds = Mathf.CeilToInt(deadline - Time.unscaledTime);
            if (seconds > 0)
            {
                if (seconds < lastSecond)
                {
                    lastSecond = seconds;
                    announce?.Invoke($"第 {round} 局 · {ScoreText()} · {seconds}");
                }
                return;
            }
            if (!CanStowHeld(first.Player) || !CanStowHeld(second.Player))
            {
                EndWithNotice("有人没有空余背包格收起手上的装备。");
                return;
            }
            if (IsProtected(first.Player) || IsProtected(second.Player)) return;

            // Fresh pistols are issued at the start signal so neither client can spend ammo during the countdown.
            server.RpcLogic___TeleportPlayer___3852204532(first.Player, first.Spot, first.Yaw);
            server.RpcLogic___TeleportPlayer___3852204532(second.Player, second.Spot, second.Yaw);
            IssuePistol(first);
            IssuePistol(second);
            SetFriendlyFire(true);
            phase = Phase.Live;
            announce?.Invoke($"开火 · 第 {round} 局 · {ScoreText()}");
        }

        private static bool IsProtected(Player player) => InvulnerableUntil?.GetValue(player.Vitals) is float until &&
            Time.time < until;

        private void IssuePistol(Participant participant)
        {
            Player player = participant.Player;
            Item held = player.Holding.HeldItem;
            if (held)
            {
                if (!player.Inventory.ServerTryStoreHeldItem(held))
                    throw new InvalidOperationException("Could not safely store the participant's held item.");
                player.Holding.SetHeldItem(null);
            }
            if (!player.Owner.IsLocalClient) player.Hands.PrepareForItemPickup(pistolPrefab.ID);
            Weapon pistol = Object.Instantiate(pistolPrefab, participant.Spot + Vector3.up,
                Quaternion.Euler(0f, participant.Yaw, 0f), server.DynamicObjectsHolder);
            temporary.Add(pistol);
            participant.Pistol = pistol;
            // Mirrors the shop's native held-item spawn without charging or incrementing purchase counts.
            pistol.SetSyncedHolder(player, false);
            server.Spawn(pistol.gameObject);
            player.Holding.SetHeldItem(pistol);
            try { weaponIssued?.Invoke(pistol); }
            catch (Exception exception) { report?.Invoke(exception); }
        }

        private void TickLive()
        {
            if (!IsAlive(first.Player) || !IsAlive(second.Player))
            {
                BeginSettlement();
                return;
            }
            if (!HoldingPistol(first) || !HoldingPistol(second))
                EndWithNotice("有人换下了单挑手枪。");
        }

        private void BeginSettlement()
        {
            phase = Phase.Settling;
            deadline = Time.unscaledTime + TradeWindowSeconds;
        }

        private static bool HoldingPistol(Participant participant) => participant.Pistol &&
            !participant.Pistol.IsDestroying && participant.Pistol.SyncedHolder == participant.Player &&
            participant.Player.Holding.HeldItem == participant.Pistol;

        private void EndRound()
        {
            SetFriendlyFire(false);
            bool firstAlive = IsAlive(first.Player);
            bool secondAlive = IsAlive(second.Player);
            string outcome = "平局";
            if (firstAlive && !secondAlive && second.DefeatedByOpponent)
            {
                ++first.Score;
                outcome = PlayerLabel(first.Player) + " 得分";
            }
            if (secondAlive && !firstAlive && first.DefeatedByOpponent)
            {
                ++second.Score;
                outcome = PlayerLabel(second.Player) + " 得分";
            }
            ReclaimPistols();
            phase = Phase.BetweenRounds;
            deadline = Time.unscaledTime + RoundPauseSeconds;
            announce?.Invoke($"{outcome} · {ScoreText()} · 即将开始下一局");
        }

        private void RestoreAlive(Player player)
        {
            if (!server || !server.IsServerInitialized || server.IsDeinitializing || !Available(player) || IsAlive(player)) return;
            var corpse = player.Dying.DeadPlayer;
            // The public wrapper queues a client-to-server RPC. The server handler heals synchronously.
            if (corpse && !corpse.IsDeinitializing) server.RpcLogic___ResurrectPlayer___2247010027(player, corpse);
            else player.Vitals.OnResurrect();
        }

        private void SetFriendlyFire(bool value)
        {
            if (settings && settings.IsServerInitialized && !settings.IsDeinitializing &&
                ServerSettings.UseFriendlyFire != value)
                settings.ToggleFriendlyFire(value);
        }

        private string ScoreText() => $"{PlayerLabel(first.Player)} {first.Score} : {second.Score} {PlayerLabel(second.Player)}";

        private static string PlayerLabel(Player player) => player && !string.IsNullOrWhiteSpace(player.SteamName)
            ? player.SteamName : "玩家";

        private void EndWithNotice(string reason)
        {
            string message = Stop();
            announce?.Invoke(message + " · " + reason);
        }

        private void ReclaimPistols()
        {
            foreach (Item item in temporary)
            {
                if (!item || item.IsDeinitializing) continue;
                try
                {
                    if (item.IsSpawned && item.IsServerInitialized)
                    {
                        if (server && server.IsServerInitialized && !server.IsDeinitializing)
                            server.RpcLogic___SetItemHolder___3876263354(item, null, null);
                        if (ItemManager.Instance && ItemManager.Instance.IsServerInitialized)
                            ItemManager.Instance.Despawn(item.gameObject);
                    }
                    else if (!item.IsSpawned) Object.Destroy(item.gameObject);
                }
                catch (Exception exception) { report?.Invoke(exception); }
            }
            temporary.RemoveWhere(item => !item || !item.IsSpawned || item.IsDeinitializing);
            if (first != null) first.Pistol = null;
            if (second != null) second.Pistol = null;
        }

        private void Finish()
        {
            phase = Phase.Inactive;
            if (originalFriendlyFireKnown)
            {
                try { SetFriendlyFire(originalFriendlyFire); }
                catch (Exception exception) { report?.Invoke(exception); }
                originalFriendlyFireKnown = false;
            }
            ReclaimPistols();
            try { RestoreParticipant(first); }
            catch (Exception exception) { report?.Invoke(exception); }
            try { RestoreParticipant(second); }
            catch (Exception exception) { report?.Invoke(exception); }
            first = second = null;
            server = null;
            settings = null;
            pistolPrefab = null;
            room = default;
        }

        private void RestoreParticipant(Participant participant)
        {
            if (participant == null || !Available(participant.Player)) return;
            RestoreAlive(participant.Player);
            var vitals = participant.Player.Vitals;
            vitals._syncedHealth.Value = participant.OriginalHealth;
            vitals._syncedFullness.Value = participant.OriginalFullness;
            vitals._syncedPoison.Value = participant.OriginalPoison;
            vitals._syncedFire.Value = participant.OriginalFire;
            if (participant.OriginalProtection.HasValue)
                InvulnerableUntil.SetValue(vitals, participant.OriginalProtection.Value);
        }

        private Participant Find(Player player)
        {
            if (!player || !Active) return null;
            if (player == first.Player) return first;
            return player == second.Player ? second : null;
        }

        private static bool AllowStockRespawn(Player __0) => installed?.Find(__0) == null;

        private static bool AllowPlayerHit(Player __0, int __1, byte __4, Player __5, out Participant __state)
        {
            __state = null;
            var duel = installed;
            if (duel?.Active != true || !__5 || __0 == __5) return true;
            var victim = duel.Find(__0);
            var attacker = duel.Find(__5);
            if (victim == null && attacker == null) return true;
            if (victim == null || attacker == null || !duel.SessionValid() || __1 <= 0 ||
                __4 != (byte)DamageType.Penetration || !IsAlive(victim.Player)) return false;
            // Keep a short window for crossing bullets dispatched before either player died.
            bool trade = duel.phase == Phase.Settling && Time.unscaledTime <= duel.deadline && !IsAlive(attacker.Player);
            if (!trade && (duel.phase != Phase.Live || !HoldingPistol(attacker))) return false;
            __state = victim;
            return true;
        }

        private static void TrackPlayerHit(Participant __state)
        {
            if (__state == null || IsAlive(__state.Player)) return;
            __state.DefeatedByOpponent = true;
            var duel = installed;
            if (duel?.phase == Phase.Live) duel.BeginSettlement();
        }

        private static bool Temporary(Item item) => item && installed?.temporary.Contains(item) == true;

        private static bool AllowSale(Item __0) => !Temporary(__0);

        private static bool FilterSavedWorldItem(Item __0, ref bool __result)
        {
            if (!Temporary(__0)) return true;
            __result = false;
            return false;
        }

        private static void FilterSavedPlayer(ref Item __1, Dictionary<byte, Item> __2)
        {
            if (Temporary(__1)) __1 = null;
            var duel = installed;
            if (duel == null || __2 == null) return;
            // SaveInventory passes a fresh dictionary, separate from live inventory.
            foreach (var item in duel.temporary)
            {
                foreach (var slot in __2)
                {
                    if (slot.Value != item) continue;
                    __2.Remove(slot.Key);
                    break;
                }
            }
        }

        private static void RestoreSavedVitals(Player __0)
        {
            var participant = installed?.Find(__0);
            if (participant == null) return;
            // Autosave and disconnect may occur before the live duel state is cleaned up.
            var save = SaveManager.GetSavedPlayer(__0.SteamID);
            if (save == null) return;
            save.Health = Mathf.Clamp(participant.OriginalHealth, 10, 100);
            save.Fullness = participant.OriginalFullness;
        }

        private void Patch(Type type, string method, string prefix, string postfix = null)
        {
            var original = AccessTools.Method(type, method) ?? throw new MissingMethodException(type.FullName, method);
            harmony.Patch(original, prefix: new HarmonyMethod(typeof(DirectorDuel), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(DirectorDuel), postfix));
            patches.Add(original);
        }

        private void RemovePatches()
        {
            foreach (var method in patches) harmony.Unpatch(method, HarmonyPatchType.All, harmony.Id);
            patches.Clear();
        }

        public void Dispose()
        {
            Finish();
            RemovePatches();
            if (installed == this) installed = null;
        }
    }
}
