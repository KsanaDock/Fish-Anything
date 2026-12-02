using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private static readonly FieldInfo DirectorExplosionInfo = AccessTools.Field(typeof(Explosive), "_explosionInfo");
        private static readonly MethodInfo DirectorIgnite = AccessTools.Method(typeof(Explosive), "LocalActivate");
        private const float SupportRange = 35f;
        private Creature directorSupportedBoss;
        private uint directorSupportedBossTick;
        private BossSupport directorSupport;

        private sealed class BossSupport
        {
            internal Creature Boss;
            internal Collider[] HitBodies;
            internal Explosive Payload;
            internal float BlastRadius, Deadline;
            internal bool Lit;
        }

        private static Creature GetDirectorBoss()
        {
            var boss = BossManager.Boss;
            return boss && boss.IsSpawned && !boss.IsDead ? boss : null;
        }

        private string StartDirectorBossSupport()
        {
            if (!CatchSpawn.IsHost) throw new InvalidOperationException("请由当前房主派出支援。");
            var boss = GetDirectorBoss();
            if (!boss || !boss.IsServerInitialized) throw new InvalidOperationException("房间里没有正在战斗的 Boss。");
            if (BossManager.IsImmortal) throw new InvalidOperationException("Boss 正处于无敌阶段，等它露出破绽再派支援。");
            if (directorSupportedBoss == boss && directorSupportedBossTick == BossManager.BossSpawnTick)
                throw new InvalidOperationException("本场 Boss 战已派过一次支援。");

            var prefab = GameInfo.GetSpawnable("dynamite") as Explosive;
            var info = prefab ? DirectorExplosionInfo?.GetValue(prefab) as ExplosionInfo : null;
            if (!prefab || !prefab.GetComponent<Rigidbody>() || !prefab.GetComponent<RigidbodySync>() ||
                info == null || DirectorIgnite == null ||
                !(info.DamageRadius > 0.5f) || float.IsInfinity(info.DamageRadius) || float.IsInfinity(info.ForceRadius))
                throw new InvalidOperationException("当前游戏版本找不到原版炸药的引信或爆炸范围。");

            int explosionLayers = GameInfo.AffectedByExplosionLayer.value;
            var hitBodies = boss.GetComponentsInChildren<Collider>()
                .Where(c => c && c.enabled && !c.isTrigger && (explosionLayers & (1 << c.gameObject.layer)) != 0 &&
                    ItemManager.Get(c) == boss)
                .ToArray();
            var player = Player.LocalPlayer;
            var blastRadius = Mathf.Max(info.DamageRadius, info.ForceRadius);
            if (!player.Transform || hitBodies.Length == 0 || !TrySupportLaunchPosition(player.Transform.position,
                boss.transform.position, hitBodies, blastRadius, out var launch, out var direction))
                throw new InvalidOperationException("Boss 附近没有安全的投送路线。请靠近一些并让队友离开爆炸范围。");

            CancelBossSupport();
            var item = ItemManager.Instance.SpawnNewItem(prefab, launch, Quaternion.LookRotation(direction));
            try
            {
                var payload = item ? item.Explosive : null;
                if (!payload || !payload.IsServerInitialized || !payload.Rig || !payload.RigidbodySync)
                    throw new InvalidOperationException("未能部署原版炸药。");
                payload.RigidbodySync.StartSimulateLocal(Vector3.zero, Quaternion.identity);
                payload.Rig.useGravity = false;
                payload.Rig.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
                directorSupport = new BossSupport
                {
                    Boss = boss, HitBodies = hitBodies, Payload = payload,
                    BlastRadius = blastRadius, Deadline = Time.time + 7f
                };
                directorSupportedBoss = boss;
                directorSupportedBossTick = BossManager.BossSpawnTick;
                return "已派出一次炸药支援，请远离 Boss 身边。";
            }
            catch
            {
                if (item && item.IsSpawned) ItemManager.Instance.Despawn(item.gameObject);
                throw;
            }
        }

        private static int SupportTerrain => GameInfo.LevelLayer.value | GameInfo.BoatLayer.value;

        private static bool TrySupportLaunchPosition(Vector3 player, Vector3 boss, Collider[] bodies, float radius,
            out Vector3 launch, out Vector3 direction)
        {
            launch = direction = default;
            if ((boss - player).sqrMagnitude > SupportRange * SupportRange) return false;
            var away = Vector3.ProjectOnPlane(boss - player, Vector3.up).normalized;
            if (away.sqrMagnitude < 0.001f) away = Vector3.forward;
            // Probe from outside the largest body so the courier can visibly close distance.
            float extent = bodies.Max(c => Mathf.Max(c.bounds.extents.x, c.bounds.extents.z));
            for (int i = 0; i < 8; i++)
            {
                var approach = Quaternion.Euler(0f, i * 45f, 0f) * away;
                var probe = boss + approach * (extent + 6f) + Vector3.up;
                if (!TryNearestBossBody(bodies, probe, out var body)) continue;
                var start = body + approach * 4.5f + Vector3.up * 0.5f;
                Vector3 path = body - start;
                if (path.sqrMagnitude < 1f || !SafeFromPlayers(body, radius + 1f) || !AboveSupportWater(body) ||
                    !AboveSupportWater(start) || !SafeFromPlayers(start, 1.5f) ||
                    Physics.CheckSphere(start, 0.4f, SupportTerrain, QueryTriggerInteraction.Ignore) ||
                    Physics.SphereCast(start, 0.2f, path.normalized, out _, path.magnitude * 0.75f,
                        SupportTerrain, QueryTriggerInteraction.Ignore)) continue;
                launch = start;
                direction = path.normalized;
                return true;
            }
            return false;
        }

        private void TickDirectorBoss()
        {
            var support = directorSupport;
            if (support == null) return;
            var payload = support.Payload;
            if (!payload || !payload.IsSpawned)
            {
                directorSupport = null;
                return;
            }

            var position = payload.Rig.position;
            var target = GetDirectorBoss();
            if (!CatchSpawn.IsHost || target != support.Boss || BossManager.IsImmortal || Time.time > support.Deadline ||
                payload.SyncedHolder || payload.BirdHolder || !AboveSupportWater(position) ||
                !TryNearestBossBody(support.HitBodies, position, out var body))
            {
                CancelBossSupport();
                Notify("炸药支援已撤回。");
                return;
            }

            var path = body - position;
            const float standOff = 0.55f;
            if (support.Lit && (!SafeFromPlayers(position, support.BlastRadius) || path.magnitude > 2f))
            {
                CancelBossSupport();
                Notify("炸药支援已撤回 · 爆炸范围不再安全。");
                return;
            }

            if (payload.Rig.isKinematic)
            {
                payload.RigidbodySync.StartSimulateLocal(Vector3.zero, Quaternion.identity);
                return;
            }
            if (!support.Lit && path.sqrMagnitude < 1f && SafeFromPlayers(position, support.BlastRadius))
            {
                try { DirectorIgnite.Invoke(payload, null); }
                catch { CancelBossSupport(); throw; }
                support.Lit = true;
                support.Deadline = Time.time + 12f;
                Notify("炸药支援已就位 · 原版引信开始计时。");
            }

            // Only steer this temporary stock item. Native fuse, damage, knockback,
            // collision response and Boss phase checks still own the explosion.
            var velocity = path.sqrMagnitude <= standOff * standOff
                ? Vector3.zero : path.normalized * Mathf.Min(8f, (path.magnitude - standOff) * 5f);
            payload.Rig.linearVelocity = velocity;
        }

        private static bool TryNearestBossBody(Collider[] bodies, Vector3 from, out Vector3 point)
        {
            point = default;
            float distance = float.PositiveInfinity;
            foreach (var collider in bodies)
            {
                if (!collider || !collider.enabled || !collider.gameObject.activeInHierarchy) continue;
                var closest = collider is MeshCollider mesh && !mesh.convex
                    ? collider.bounds.ClosestPoint(from) : collider.ClosestPoint(from);
                float candidate = (closest - from).sqrMagnitude;
                if (candidate >= distance) continue;
                distance = candidate;
                point = closest;
            }
            return !float.IsInfinity(distance);
        }

        private static bool AboveSupportWater(Vector3 point)
        {
            float water = WaterManager.GetWaterHeight(point);
            return !float.IsNaN(water) && !float.IsInfinity(water) && point.y > water + 0.1f;
        }

        private static bool SafeFromPlayers(Vector3 center, float radius)
        {
            if (PlayerManager.Players == null) return false;
            float clearance = radius + 1f;
            foreach (var player in PlayerManager.Players)
            {
                if (!player || !player.IsServerInitialized || player.Dying.IsDead) continue;
                if (!player.Transform || (player.Transform.position - center).sqrMagnitude < clearance * clearance)
                    return false;
            }
            return true;
        }

        private void CancelBossSupport()
        {
            var payload = directorSupport?.Payload;
            directorSupport = null;
            if (payload && payload.IsServerInitialized && payload.IsSpawned && ItemManager.Instance)
                ItemManager.Instance.Despawn(payload.gameObject);
        }

        private void ResetDirectorBoss() => CancelBossSupport();
    }
}
