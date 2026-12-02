using UnityEngine;

namespace GullSync
{
    internal static class CatchSpawn
    {
        private const float SkyProbeHeight = 64f;

        internal static bool IsHost => Player.LocalPlayer && Player.LocalPlayer.IsServerInitialized &&
            ItemManager.Instance && ItemManager.Instance.IsServerInitialized && Server.Instance;

        internal static Item Create(byte[] data, string label, Material template, float sizeMeters,
            CatchBehavior behavior = CatchBehavior.Prop, Player requester = null)
        {
            if (!CatchAppearance.IsValidSize(sizeMeters)) throw new System.ArgumentOutOfRangeException(nameof(sizeMeters));
            if (!IsHost) throw new System.InvalidOperationException("请在你主持的房间里使用。");
            Item prefab = GameInfo.GetSpawnable(CatchBehaviorInfo.ItemKey(behavior));
            if (!prefab || !CatchAppearance.Supports(prefab))
                throw new System.InvalidOperationException(behavior == CatchBehavior.Prop
                    ? "房间还未准备好生成道具。"
                    : "当前游戏无法生成「" + CatchBehaviorInfo.Label(behavior) + "」所用的原版道具。");

            GetLaunchPose(requester ?? Player.LocalPlayer, out var origin, out var eye, out var facing);
            origin.y = eye.y;

            var mesh = GullModel.DecodeCatch(data, template, out Material material);
            Item item = null;
            bool attached = false;
            try
            {
                var rotation = Quaternion.LookRotation(-facing, Vector3.up);
                Vector3 half = CatchSolid.BoxSize(mesh.bounds) * (CatchSolid.Scale(mesh.bounds, sizeMeters) * 0.5f);
                var position = SkyDropPosition(origin, facing, rotation, half, sizeMeters);

                item = ItemManager.Instance.SpawnNewItem(prefab, position, rotation);
                attached = item && CatchAppearance.Apply(item.gameObject, mesh, material, sizeMeters);
                if (!attached) throw new System.InvalidOperationException("本次道具外观无法挂载，请重试。");
                CatchAppearance.AddSolid(item, data);
                // A fast drop can miss a thin surface with the stock discrete collider step.
                var body = item.GetComponent<Rigidbody>();
                if (body && body.collisionDetectionMode == CollisionDetectionMode.Discrete)
                    body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
                CatchName.Apply(item, label, "normal", announce: false);
                return item;
            }
            catch
            {
                if (item && item.NetworkObject && item.IsSpawned) ItemManager.Instance.Despawn(item.gameObject);
                if (!attached)
                {
                    Object.Destroy(mesh);
                    CatchColors.DestroyMaterial(material);
                }
                throw;
            }
        }

        internal static void GetLaunchPose(Player player, out Vector3 origin, out Vector3 eye, out Vector3 facing)
        {
            if (!player) throw new System.InvalidOperationException("请进入游戏后再生成道具。");
            bool isLocal = player == Player.LocalPlayer;
            var body = !isLocal && player.Other && player.Other.Transform ? player.Other.Transform : player.Transform;
            var view = isLocal ? player.CamObject : player.Other ? player.Other.CamProxy : null;
            if ((!view && isLocal) || (!body && !view))
                throw new System.InvalidOperationException("请进入游戏后再生成道具。");
            // A remote player's server-side rig proxy tracks the playable body and aim.
            origin = body ? body.position : view.position;
            eye = view ? view.position : origin;
            facing = view ? Vector3.ProjectOnPlane(view.forward, Vector3.up) : Vector3.zero;
            if (facing.sqrMagnitude < 0.001f)
                facing = Vector3.ProjectOnPlane(player.CurPlayerRot * Vector3.forward, Vector3.up);
            facing = facing.sqrMagnitude < 0.001f ? Vector3.forward : facing.normalized;
        }

        private static int SpawnSurfaceLayers => Physics.DefaultRaycastLayers &
            ~(GameInfo.ItemLayer.value | GameInfo.ItemPartLayer.value);

        private static Vector3 SkyDropPosition(Vector3 origin, Vector3 facing, Quaternion rotation,
            Vector3 half, float sizeMeters)
        {
            // Give tall or wide models more room in view and keep the rear edge clear of the player.
            float clearance = Mathf.Max(1.5f, Mathf.Max(half.y * 1.65f, half.x * 1.25f));
            float distance = Mathf.Max(3.6f, half.z + clearance);
            var target = origin + facing * distance;
            float water = WaterManager.GetWaterHeight(target);
            float baseline = float.IsNaN(water) || float.IsInfinity(water) ? origin.y : Mathf.Max(origin.y, water);
            float dropClearance = 2.4f + 1.1f * sizeMeters;
            float probeHeight = Mathf.Max(SkyProbeHeight, dropClearance + 2f * half.y + 8f);
            var top = new Vector3(target.x, baseline + probeHeight, target.z);
            var footprint = new Vector3(half.x, 0.04f, half.z);

            // Sweep the full footprint so a roof edge outside the center line still raises the drop.
            const string blocked = "上方没有足够空间，换个方向或缩小道具后再试一次。";
            if (Physics.CheckBox(top, footprint, rotation, SpawnSurfaceLayers, QueryTriggerInteraction.Ignore))
                throw new System.InvalidOperationException(blocked);
            if (Physics.BoxCast(top, footprint, Vector3.down, out var surface, rotation,
                    probeHeight, SpawnSurfaceLayers, QueryTriggerInteraction.Ignore))
                baseline = Mathf.Max(baseline, top.y - surface.distance - footprint.y);

            target.y = baseline + half.y + dropClearance;
            if (Physics.CheckBox(target, half + Vector3.one * 0.05f, rotation,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                throw new System.InvalidOperationException(blocked);
            return target;
        }

        internal static Vector3 AboveGround(Vector3 position, Vector3 half, Quaternion rotation)
        {
            Vector3 up = Quaternion.Inverse(rotation) * Vector3.up;
            float vertical = Mathf.Abs(up.x) * half.x + Mathf.Abs(up.y) * half.y + Mathf.Abs(up.z) * half.z;
            if (Physics.Raycast(position + Vector3.up * 0.05f, Vector3.down, out var ground,
                    Mathf.Max(8f, vertical * 2f), SpawnSurfaceLayers, QueryTriggerInteraction.Ignore))
                position.y = Mathf.Max(position.y, ground.point.y + vertical + 0.08f);
            return position;
        }
    }
}
