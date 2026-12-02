using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GullSync
{
    internal static class DirectorTravel
    {
        private const float FloorClearance = .12f;
        private const float GroundSlopeDot = .88f;
        private const float AimRange = 90f;
        private const float BoatDeckSpeedLimit = 1.5f;
        private const string NoLanding = "附近没有安全落点，请换一个位置。";
        private static readonly FieldInfo MovementCapsule = AccessTools.Field(typeof(PlayerMovement), "_col");
        private static readonly FieldInfo StandingHeight = AccessTools.Field(typeof(PlayerMovement), "_origColHeight");
        private static readonly float[] NearbyRadii = { 0f, 1.4f, 2.7f, 4f };
        private static readonly Collider[] Obstructions = new Collider[40];

        private static int SurfaceLayers => GameInfo.LevelLayer.value | GameInfo.BoatLayer.value;
        private static int ObstructionLayers => SurfaceLayers | GameInfo.PlayerLayers.value |
            GameInfo.NpcLayer.value | GameInfo.ItemLayer.value | GameInfo.ItemPartLayer.value;

        internal static bool TryTeleport(Player requester, Player[] movers, string destination, Player target,
            out string error)
        {
            if (!TravelReady(out error)) return false;
            if (!IsAlive(requester) || movers == null || movers.Length == 0 ||
                movers.Length > PlayerManager.AlivePlayers.Count)
            {
                error = "请等玩家进入可操作状态后再传送。";
                return false;
            }

            Vector3 anchor;
            Vector3 facing = Forward(requester);
            Vector3? faceToward = null;
            Boat requiredBoat = null;
            bool landOnly = false;
            float minimumRadius = 0f;
            float maxDrop = 4f;
            Boat boat = BoatManager.Boat;
            Physics.SyncTransforms();
            switch (destination)
            {
                case "teammate":
                    if (ReferenceEquals(target, null)) target = OtherPlayerFor(requester);
                    if (!IsAlive(target))
                    {
                        error = "当前没有可传送到身边的好友。";
                        return false;
                    }
                    anchor = Position(target);
                    facing = Forward(target);
                    minimumRadius = 1.4f;
                    break;
                case "boat":
                    if (!boat || !boat.VisualBoat || boat.VelocityMag > BoatDeckSpeedLimit)
                    {
                        error = "没有可用的船只，或船速太快。请先停船。";
                        return false;
                    }
                    anchor = boat.DriverPos ? boat.DriverPos.position : boat.VisualBoat.position;
                    facing = Flat(boat.VisualBoat.forward);
                    requiredBoat = boat;
                    break;
                case "boss":
                    Creature boss = BossManager.Boss;
                    if (!boss || boss.IsDead || !boss.IsSpawned)
                    {
                        error = "当前没有在场的 Boss。";
                        return false;
                    }
                    anchor = boss.transform.position;
                    if (!Finite(anchor))
                    {
                        error = "当前无法定位 Boss。";
                        return false;
                    }
                    faceToward = anchor;
                    facing = Flat(Position(requester) - anchor);
                    anchor.y = Mathf.Min(anchor.y,
                        Mathf.Max(Position(requester).y, WaterManager.GetWaterHeight(anchor) + 12f));
                    minimumRadius = 8f;
                    maxDrop = 18f;
                    break;
                case "island":
                    if (!SpawnManager.TryGetInitialPlayerSpawn(out anchor, out float spawnYaw))
                    {
                        error = "当前岛屿的安全点还未准备好。";
                        return false;
                    }
                    facing = Quaternion.Euler(0f, spawnYaw, 0f) * Vector3.forward;
                    landOnly = true;
                    break;
                case "aim":
                    Transform aim = Aim(requester);
                    if (!aim || !Physics.Raycast(aim.position, aim.forward, out var hit, AimRange, SurfaceLayers,
                            QueryTriggerInteraction.Ignore))
                    {
                        error = "请把准星对准附近的地面或甲板。";
                        return false;
                    }
                    anchor = hit.point;
                    break;
                default:
                    error = "无法识别这个传送目的地。";
                    return false;
            }

            // Choose every landing before sending any native teleport RPC.
            var positions = new Vector3[movers.Length];
            var participantSet = new HashSet<Player>();
            for (int index = 0; index < movers.Length; index++)
            {
                Player mover = movers[index];
                if (!IsAlive(mover) || !participantSet.Add(mover) || (boat && boat.Driver == mover))
                {
                    error = "传送对象已经离开、阵亡或正在开船。";
                    return false;
                }
                if (!TryNearby(mover, anchor, facing, minimumRadius, maxDrop, requiredBoat, landOnly,
                        positions, index, out positions[index]))
                {
                    error = NoLanding;
                    return false;
                }
            }

            for (int index = 0; index < movers.Length; index++)
            {
                float yaw = Yaw(faceToward.HasValue ? faceToward.Value - positions[index] : facing);
                Server.Instance.TeleportPlayer(movers[index], positions[index], yaw);
            }
            return true;
        }

        internal static bool TryMoveBoat(string destination, out string error)
        {
            if (!TravelReady(out error)) return false;
            if (destination != "island")
            {
                error = "船只可以传送到当前岛屿的原版停泊点。";
                return false;
            }
            Boat boat = BoatManager.Boat;
            if (!BoatManager.Instance || !boat || !boat.HiddenPhysicsRig || boat.Driver)
            {
                error = "没有可移动的船只，请先离开驾驶位。";
                return false;
            }
            if (!SpawnManager.TryGetInitialPlayerSpawn(out var islandSpot, out _))
            {
                error = "当前岛屿的原版停泊点还未准备好。";
                return false;
            }
            Vector3 anchor = SpawnManager.GetBoatSpawnPos(islandSpot);
            Quaternion rotation = SpawnManager.GetBoatSpawnRot(islandSpot);
            if (!Finite(anchor) || anchor == Vector3.zero)
            {
                error = "当前岛屿没有可用的原版停泊点。";
                return false;
            }
            if ((boat.HiddenPhysicsRig.position - anchor).sqrMagnitude < 2.25f) return true;

            Physics.SyncTransforms();
            if (!TryBoatBounds(boat, out var hull))
            {
                error = "无法确认当前船只的物理尺寸。";
                return false;
            }
            float water = WaterManager.GetWaterHeight(anchor);
            // Include space for riders who move with the hull through the native boat code.
            Vector3 center = anchor + rotation * (hull.center + Vector3.up * .65f);
            Vector3 half = hull.extents + new Vector3(.2f, .85f, .2f);
            int layers = ObstructionLayers & ~GameInfo.BoatLayer.value;
            if (!Finite(water) || Mathf.Abs(anchor.y - water) > Mathf.Max(2.5f, hull.extents.y) ||
                Physics.CheckBox(center, half, rotation, layers, QueryTriggerInteraction.Ignore))
            {
                error = "停泊点水位不合适，或有障碍挡住船位。";
                return false;
            }
            BoatManager.Instance.TryMoveBoat(anchor, rotation);
            return true;
        }

        internal static bool TryNextIsland(out string error)
        {
            if (!TravelReady(out error)) return false;
            int current = OnlineIslandManager.CurIsland;
            int last = Mathf.Min(OnlineIslandManager.MaxIslandUnlocked, IslandManager.TotalIslands - 1);
            for (int index = current + 1; index <= last && index < byte.MaxValue; index++)
            {
                if (!IslandManager.IsMainIsland((byte)index)) continue;
                OnlineIslandManager.TpToSpecificIsland((byte)index);
                return true;
            }
            error = "前方没有已解锁的下一座主岛。";
            return false;
        }

        internal static bool TryFindDuelSpots(Player first, Player second, out Vector3 firstSpot, out float firstYaw,
            out Vector3 secondSpot, out float secondYaw)
        {
            firstSpot = secondSpot = default;
            firstYaw = secondYaw = 0f;
            if (!TravelReady(out _) || !IsAlive(first) || !IsAlive(second) ||
                (BoatManager.Boat && (BoatManager.Boat.Driver == first || BoatManager.Boat.Driver == second)))
                return false;

            Physics.SyncTransforms();
            Vector3 origin = Position(first);
            Vector3 facing = Forward(first);
            for (int offset = 0; offset < 9; offset++)
            {
                Vector3 center = offset == 0 ? origin : origin +
                    Quaternion.AngleAxis((offset - 1) * 45f, Vector3.up) * facing * 5f;
                for (int axis = 0; axis < 4; axis++)
                {
                    Vector3 spread = Quaternion.AngleAxis(axis * 45f, Vector3.up) * facing * 5f;
                    if (!TrySpot(first, center - spread, 4f, null, true, out firstSpot) ||
                        !TrySpot(second, center + spread, 4f, null, true, out secondSpot) ||
                        Mathf.Abs(firstSpot.y - secondSpot.y) > .7f ||
                        Physics.Linecast(firstSpot, secondSpot, SurfaceLayers, QueryTriggerInteraction.Ignore))
                        continue;
                    firstYaw = Yaw(secondSpot - firstSpot);
                    secondYaw = Yaw(firstSpot - secondSpot);
                    return true;
                }
            }
            return false;
        }

        private static bool TravelReady(out string error)
        {
            if (!CatchSpawn.IsHost || !OnlineIslandManager.Instance || !IslandManager.IsInitialized ||
                IslandManager.IsLoading)
            {
                error = "请等房主完成地图加载后再操作。";
                return false;
            }
            error = null;
            return true;
        }

        private static bool IsAlive(Player player) =>
            player && !player.IsDeinitializing && player.IsServerInitialized &&
            player.Transform && player.Dying && !player.Dying.IsDead && PlayerManager.AlivePlayers.Contains(player);

        private static Player OtherPlayerFor(Player requester)
        {
            Player found = null;
            foreach (Player player in PlayerManager.AlivePlayers)
            {
                if (player == requester || !IsAlive(player)) continue;
                if (found) return null;
                found = player;
            }
            return found;
        }

        private static Vector3 Position(Player player) => player == Player.LocalPlayer && player.Rigidbody
            ? player.Rigidbody.position
            : player.Other && player.Other.Transform ? player.Other.Transform.position : player.Transform.position;

        private static Transform Aim(Player player) => player == Player.LocalPlayer
            ? player.CamObject
            : player.Other ? player.Other.CamProxy : null;

        private static Vector3 Forward(Player player)
        {
            Transform aim = Aim(player);
            return Flat(aim ? aim.forward : player.CurPlayerRot * Vector3.forward);
        }

        private static Vector3 Flat(Vector3 vector)
        {
            vector.y = 0f;
            return vector.sqrMagnitude > .001f ? vector.normalized : Vector3.forward;
        }

        private static float Yaw(Vector3 vector) => Quaternion.LookRotation(Flat(vector)).eulerAngles.y;

        private static bool TryNearby(Player player, Vector3 anchor, Vector3 facing, float minimumRadius,
            float maxDrop, Boat requiredBoat, bool landOnly, Vector3[] chosen, int count, out Vector3 spot)
        {
            spot = default;
            foreach (float radius in NearbyRadii)
            {
                if (minimumRadius < 2f && radius < minimumRadius) continue;
                float distance = minimumRadius >= 2f ? minimumRadius + radius : radius;
                for (int direction = 0; direction < (distance == 0f ? 1 : 8); direction++)
                {
                    Vector3 candidate = anchor +
                        Quaternion.AngleAxis(direction * 45f, Vector3.up) * facing * distance;
                    if (!TrySpot(player, candidate, maxDrop, requiredBoat, landOnly, out spot)) continue;
                    bool free = true;
                    for (int index = 0; free && index < count; index++)
                        free = (chosen[index] - spot).sqrMagnitude >= 1.44f;
                    if (free) return true;
                }
            }
            return false;
        }

        private static bool TrySpot(Player player, Vector3 candidate, float maxDrop, Boat requiredBoat,
            bool landOnly, out Vector3 spot)
        {
            spot = default;
            if (!Finite(candidate) || !TryPlayerCapsule(player, out float radius, out float halfHeight))
                return false;
            Vector3 top = candidate + Vector3.up * 2.6f;
            if (!Physics.Raycast(top, Vector3.down, out var floor, maxDrop + 2.6f, SurfaceLayers,
                    QueryTriggerInteraction.Ignore) || floor.normal.y < GroundSlopeDot)
                return false;

            Boat floorBoat = SurfaceBoat(floor.collider);
            if ((requiredBoat && floorBoat != requiredBoat) ||
                (landOnly && (floorBoat || ((1 << floor.collider.gameObject.layer) & GameInfo.LevelLayer.value) == 0)) ||
                (floorBoat && floorBoat.VelocityMag > BoatDeckSpeedLimit))
                return false;

            float highest = floor.point.y;
            float lowest = highest;
            for (int index = 0; index < 4; index++)
            {
                Vector3 edge = floor.point + Quaternion.AngleAxis(index * 90f, Vector3.up) *
                    Vector3.forward * (radius * .85f);
                if (!Physics.Raycast(edge + Vector3.up * .55f, Vector3.down, out var support, 1.1f,
                        SurfaceLayers, QueryTriggerInteraction.Ignore) || support.normal.y < GroundSlopeDot ||
                    SurfaceBoat(support.collider) != floorBoat)
                    return false;
                highest = Mathf.Max(highest, support.point.y);
                lowest = Mathf.Min(lowest, support.point.y);
                float edgeWater = WaterManager.GetWaterHeight(edge);
                if (!Finite(edgeWater) || support.point.y - edgeWater < (floorBoat ? .05f : .20f))
                    return false;
            }
            float centerWater = WaterManager.GetWaterHeight(floor.point);
            if (!Finite(centerWater) || floor.point.y - centerWater < (floorBoat ? .05f : .20f) ||
                highest - lowest > .35f)
                return false;

            spot = new Vector3(floor.point.x, highest + halfHeight + FloorClearance, floor.point.z);
            Vector3 capsuleOffset = Vector3.up * Mathf.Max(0f, halfHeight - radius);
            int overlap = Physics.OverlapCapsuleNonAlloc(spot - capsuleOffset, spot + capsuleOffset,
                radius + .03f, Obstructions, ObstructionLayers, QueryTriggerInteraction.Ignore);
            if (overlap == Obstructions.Length) return false;
            for (int index = 0; index < overlap; index++)
            {
                Collider obstacle = Obstructions[index];
                if (obstacle && obstacle.GetComponentInParent<Player>() != player &&
                    (!player.Transform || !obstacle.transform.IsChildOf(player.Transform)) &&
                    (!player.Other || !player.Other.Transform || !obstacle.transform.IsChildOf(player.Other.Transform)))
                    return false;
            }
            return true;
        }

        private static Boat SurfaceBoat(Collider floor)
        {
            if (!floor) return null;
            if (BoatManager.ColToBoat.TryGetValue(floor, out var boat) && boat) return boat;
            return floor.GetComponentInParent<Boat>();
        }

        private static bool TryPlayerCapsule(Player player, out float radius, out float halfHeight)
        {
            radius = halfHeight = 0f;
            PlayerMovement movement = player.Movement;
            if (!movement || !(MovementCapsule?.GetValue(movement) is CapsuleCollider collider) ||
                !collider || collider.direction != 1)
                return false;
            Vector3 scale = collider.transform.lossyScale;
            float height = StandingHeight?.GetValue(movement) is float original
                ? Mathf.Max(original, collider.height) : collider.height;
            radius = collider.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z));
            // Native teleport sets the movement rigidbody; the ground probe uses half the standing height.
            halfHeight = Mathf.Max(radius, height * Mathf.Abs(scale.y) * .5f);
            return radius > .05f && radius < 2f && halfHeight < 3f;
        }

        private static bool TryBoatBounds(Boat boat, out Bounds hull)
        {
            hull = default;
            bool haveHull = false;
            Rigidbody body = boat.HiddenPhysicsRig;
            Quaternion inverseRotation = Quaternion.Inverse(body.rotation);
            foreach (var pair in BoatManager.ColToBoat)
            {
                Collider collider = pair.Key;
                if (pair.Value != boat || !collider || !collider.enabled || collider.isTrigger) continue;
                Bounds world = collider.bounds;
                if (world.size.sqrMagnitude < .01f) continue;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = world.center + Vector3.Scale(world.extents,
                        new Vector3((corner & 1) == 0 ? -1f : 1f, (corner & 2) == 0 ? -1f : 1f,
                            (corner & 4) == 0 ? -1f : 1f));
                    Vector3 local = inverseRotation * (point - body.position);
                    if (haveHull) hull.Encapsulate(local);
                    else
                    {
                        hull = new Bounds(local, Vector3.zero);
                        haveHull = true;
                    }
                }
            }
            return haveHull && Finite(hull.extents) && hull.extents.x > .2f && hull.extents.z > .2f;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
    }
}
