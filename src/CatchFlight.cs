using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GullSync
{
    internal sealed class CatchFlight : MonoBehaviour
    {
        private const float GiantHalfExtent = 10f;
        private const float ElevatedClearance = 1.25f;
        private static readonly FieldInfo BodyField = AccessTools.Field(typeof(Item), "_renderers");
        private Bird bird;
        private SkinnedMeshRenderer living;
        private MeshRenderer corpse;
        private bool livingPreviouslyHidden, corpsePreviouslyHidden;
        private MeshRenderer display;
        private Mesh ownedMesh;
        private Material ownedMaterial;
        private CatchSolid solid;
        private Bounds bounds;
        private float scale;

        internal static Item Create(byte[] data, string label, Material template, float sizeMeters, Player requester = null)
        {
            if (!CatchAppearance.IsValidSize(sizeMeters)) throw new ArgumentOutOfRangeException(nameof(sizeMeters));
            if (!CatchSpawn.IsHost) throw new InvalidOperationException("请在你主持的房间里使用。");
            if (!(GameInfo.GetSpawnable("seagull") is Bird prefab) || !prefab || !BirdManager.Instance)
                throw new InvalidOperationException("房间还未准备好生成飞鸟。");

            CatchSpawn.GetLaunchPose(requester ?? Player.LocalPlayer, out var origin, out var eye, out var facing);
            var right = Vector3.Cross(Vector3.up, facing);
            var rotation = Quaternion.LookRotation((right + facing * .25f).normalized, Vector3.up);

            var mesh = GullModel.DecodeCatch(data, template, out Material material);
            Bird spawned = null;
            bool attached = false;
            try
            {
                var half = CatchSolid.BoxSize(mesh.bounds) * (CatchSolid.Scale(mesh.bounds, sizeMeters) * .5f);
                var position = FindLaunch(origin, eye, facing, right, rotation, half, sizeMeters);
                spawned = ItemManager.Instance.SpawnNewItem(prefab, position, rotation) as Bird;
                attached = Apply(spawned, mesh, material, sizeMeters, data);
                if (!attached) throw new InvalidOperationException("飞鸟已出现，但无法附加生成的模型。");
                CatchName.Apply(spawned, label, "normal", announce: false);
                return spawned;
            }
            catch
            {
                if (spawned && spawned.NetworkObject && spawned.IsSpawned)
                    ItemManager.Instance.Despawn(spawned.gameObject);
                if (!attached)
                {
                    Destroy(mesh);
                    CatchColors.DestroyMaterial(material);
                }
                throw;
            }
        }

        private static Vector3 FindLaunch(Vector3 origin, Vector3 eye, Vector3 facing, Vector3 right,
            Quaternion rotation, Vector3 half, float meters)
        {
            var localFacing = Quaternion.Inverse(rotation) * facing;
            float footprint = Mathf.Abs(localFacing.x) * half.x + Mathf.Abs(localFacing.z) * half.z;
            float distance = Mathf.Max(footprint + 1.5f, Mathf.Clamp(5f + meters * .30f, 5f, 12f));
            float rise = Mathf.Max(half.y + .5f, Mathf.Clamp(1.4f + meters * .12f, 1.4f, 4f));
            int obstacles = GameInfo.LevelLayer.value | GameInfo.BoatLayer.value;
            Vector3 front = origin + facing * distance;
            Vector3 left = front - right * 1.3f;
            Vector3 rightSide = front + right * 1.3f;
            // Start a little left of the view, so the initial native flight crosses it.
            if (TryLaunch(left, eye, rise, obstacles, rotation, half, out var position) ||
                TryLaunch(front, eye, rise, obstacles, rotation, half, out position) ||
                TryLaunch(rightSide, eye, rise, obstacles, rotation, half, out position)) return position;

            if (Mathf.Max(half.x, Mathf.Max(half.y, half.z)) > GiantHalfExtent)
            {
                Vector3? firstClear = null;
                foreach (var target in new[] { left, front, rightSide })
                {
                    if (!TryElevatedLaunch(target, eye.y, rise, rotation, half, out position)) continue;
                    if (!Physics.Linecast(eye, position, obstacles, QueryTriggerInteraction.Ignore)) return position;
                    firstClear ??= position;
                }
                // A roof over the player can hide a valid launch above it.
                if (firstClear.HasValue) return firstClear.Value;
            }
            throw new InvalidOperationException("前上方没有可见的飞行空间，朝空旷处再试一次。");
        }

        private static bool TryLaunch(Vector3 target, Vector3 eye, float rise, int obstacles,
            Quaternion rotation, Vector3 half, out Vector3 position)
        {
            target.y = LaunchBaseline(target, eye.y) + rise;
            position = target;
            return HasLaunchSpace(position, rotation, half) &&
                !Physics.Linecast(eye, position, obstacles, QueryTriggerInteraction.Ignore);
        }

        private static bool TryElevatedLaunch(Vector3 target, float eyeHeight, float rise,
            Quaternion rotation, Vector3 half, out Vector3 position)
        {
            float baseline = LaunchBaseline(target, eyeHeight);
            float probeHeight = Mathf.Max(80f, rise + half.y * 2f + 8f);
            var top = new Vector3(target.x, baseline + probeHeight, target.z);
            var footprint = new Vector3(half.x + .05f, .04f, half.z + .05f);
            const int layers = Physics.DefaultRaycastLayers;
            position = target;
            if (Physics.CheckBox(top, footprint, rotation, layers, QueryTriggerInteraction.Ignore)) return false;

            position.y = baseline + rise + ElevatedClearance;
            if (Physics.BoxCast(top, footprint, Vector3.down, out var surface, rotation, probeHeight,
                    layers, QueryTriggerInteraction.Ignore))
            {
                // Use the topmost contact across the footprint, including other spawned props.
                float surfaceHeight = top.y - surface.distance - footprint.y;
                position.y = Mathf.Max(position.y, surfaceHeight + half.y + ElevatedClearance);
            }

            return HasLaunchSpace(position, rotation, half);
        }

        private static float LaunchBaseline(Vector3 target, float eyeHeight)
        {
            float water = WaterManager.GetWaterHeight(target);
            return float.IsNaN(water) || float.IsInfinity(water) ? eyeHeight : Mathf.Max(eyeHeight, water);
        }

        private static bool HasLaunchSpace(Vector3 position, Quaternion rotation, Vector3 half) =>
            !Physics.CheckBox(position, half + Vector3.one * .05f, rotation,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);

        // The native Item renderer list contains the corpse, not the live skinned bird.
        // Success transfers mesh/material ownership to this one appearance instance.
        internal static bool Apply(Bird bird, Mesh mesh, Material material, float sizeMeters,
            byte[] modelBytes, string hash = null)
        {
            if (!bird || !bird.gameObject.scene.IsValid() || !mesh || !material || modelBytes == null ||
                !CatchAppearance.IsValidSize(sizeMeters) || bird.GetComponent<CatchFlight>() || !CatchSolid.Supports(bird) ||
                !TryGetRenderers(bird, out var liveBody, out var deadBody)) return false;

            var appearance = bird.gameObject.AddComponent<CatchFlight>();
            try
            {
                appearance.Attach(bird, liveBody, deadBody, mesh, material, sizeMeters, modelBytes, hash);
                return true;
            }
            catch
            {
                appearance.Detach();
                throw;
            }
        }

        private static bool TryGetRenderers(Bird bird, out SkinnedMeshRenderer live, out MeshRenderer dead)
        {
            live = null;
            dead = null;
            foreach (var candidate in bird.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!candidate || !candidate.sharedMesh) continue;
                live = candidate;
                if (candidate.gameObject.activeInHierarchy) break;
            }
            if (BodyField?.GetValue(bird) is List<Renderer> parts)
            {
                foreach (var part in parts)
                {
                    if (!(part is MeshRenderer candidate) || !candidate || !candidate.transform.IsChildOf(bird.transform)) continue;
                    dead = candidate;
                    if (candidate.gameObject.activeInHierarchy) break;
                }
            }
            return live && dead;
        }

        private void Attach(Bird target, SkinnedMeshRenderer liveBody, MeshRenderer deadBody,
            Mesh mesh, Material material, float meters, byte[] modelBytes, string hash)
        {
            bird = target;
            living = liveBody;
            corpse = deadBody;
            livingPreviouslyHidden = living.forceRenderingOff;
            corpsePreviouslyHidden = corpse.forceRenderingOff;
            bounds = mesh.bounds;
            scale = CatchSolid.Scale(bounds, meters);
            var child = new GameObject("GullSync flying model", typeof(MeshFilter), typeof(MeshRenderer));
            display = child.GetComponent<MeshRenderer>();
            child.transform.SetParent(bird.transform, false);
            child.GetComponent<MeshFilter>().sharedMesh = mesh;
            display.sharedMaterial = material;
            solid = new CatchSolid(bird, modelBytes, hash, bounds, meters);
            living.forceRenderingOff = true;
            corpse.forceRenderingOff = true;
            RefreshDisplay();
            ownedMesh = mesh;
            ownedMaterial = material;
        }

        private void FixedUpdate() => solid?.Refresh();

        private void LateUpdate()
        {
            if (!bird || !living || !corpse || !display)
            {
                Detach();
                return;
            }
            RefreshDisplay();
        }

        private void RefreshDisplay()
        {
            // Native activation switches between the animated bird and the corpse.
            Renderer source = corpse.enabled && corpse.gameObject.activeInHierarchy ? corpse : living;
            var current = bird.transform.lossyScale;
            float x = Mathf.Abs(current.x), y = Mathf.Abs(current.y), z = Mathf.Abs(current.z);
            display.enabled = source.enabled && source.gameObject.activeInHierarchy &&
                Mathf.Min(x, Mathf.Min(y, z)) > .00001f && Mathf.Max(x, Mathf.Max(y, z)) <= float.MaxValue;
            if (!display.enabled) return;
            display.gameObject.layer = source.gameObject.layer;
            display.renderingLayerMask = source.renderingLayerMask;
            display.shadowCastingMode = source.shadowCastingMode;
            var localScale = new Vector3(scale / x, scale / y, scale / z);
            var frame = display.transform;
            if (frame.localScale != localScale) frame.localScale = localScale;
            Vector3 center = -Vector3.Scale(bounds.center, localScale);
            if (frame.localPosition != center) frame.localPosition = center;
        }

        internal static void Remove(Bird bird)
        {
            var appearance = bird ? bird.GetComponent<CatchFlight>() : null;
            if (appearance) appearance.Detach();
        }

        internal static void RemoveAll()
        {
            foreach (var appearance in Resources.FindObjectsOfTypeAll<CatchFlight>())
                if (appearance) appearance.Detach();
        }

        internal static void RemoveSolid(Bird bird)
        {
            var appearance = bird ? bird.GetComponent<CatchFlight>() : null;
            if (appearance) appearance.ReleaseSolid();
        }

        private void OnDisable()
        {
            // FishNet can disable an instance before returning it to its spawn pool.
            if (bird) Detach();
        }

        private void Detach()
        {
            Release();
            enabled = false;
            Destroy(this);
        }

        private void OnDestroy() => Release();

        private void Release()
        {
            ReleaseSolid();
            if (living) living.forceRenderingOff = livingPreviouslyHidden;
            if (corpse) corpse.forceRenderingOff = corpsePreviouslyHidden;
            living = null;
            corpse = null;
            if (display)
            {
                display.enabled = false;
                Destroy(display.gameObject);
                display = null;
            }
            if (ownedMesh)
            {
                Destroy(ownedMesh);
                if (bird) CatchName.Remove(bird);
                ownedMesh = null;
            }
            CatchColors.DestroyMaterial(ownedMaterial);
            ownedMaterial = null;
            bird = null;
        }

        private void ReleaseSolid()
        {
            solid?.Dispose();
            solid = null;
        }
    }
}
