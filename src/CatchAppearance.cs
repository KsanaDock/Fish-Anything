using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GullSync
{
    internal sealed class CatchAppearance : MonoBehaviour
    {
        internal const float MinSizeMeters = 0.05f;
        internal const float MaxSizeMeters = 50f;
        internal const string SizeRangeMessage = "模型最长边需在 0.05 到 50 米之间。";

        internal static bool IsValidSize(float meters) => meters >= MinSizeMeters && meters <= MaxSizeMeters;

        // The item's own body list also controls its dropped, outlined and held layers.
        // A Dynamite has a separate lighter and fuse particles outside this list.
        private static readonly FieldInfo BodyField = AccessTools.Field(typeof(Item), "_renderers");
        private readonly Dictionary<Renderer, bool> originalVisibility = new Dictionary<Renderer, bool>();
        private MeshRenderer display;
        internal MeshRenderer Display => display;
        private Mesh ownedMesh;
        private Material ownedMaterial;
        private Renderer mainBody, attachedBody;
        private Transform joint;
        private Item nativeItem;
        private Weapon weapon;
        private BoxCollider weaponBody;
        private Vector3 centerInJoint, nativeSize;
        private Quaternion rotationInJoint;
        private float sizeMeters;
        private CatchSolid solid;
        private bool cosmetic, showingStockBody;

        internal static bool Supports(Item item)
        {
            if (!item || !(BodyField?.GetValue(item) is List<Renderer> parts)) return false;
            return parts.Exists(renderer => IsBodyOf(renderer, item.transform));
        }

        internal static bool Apply(GameObject instance, Mesh mesh, Material material, float sizeMeters)
            => Apply(instance, mesh, material, sizeMeters, false);

        internal static bool ApplyCosmetic(Item item, Mesh mesh, Material material)
        {
            if (!item || !mesh || !material) return false;
            var existing = item.GetComponent<CatchAppearance>();
            if (!existing) return Apply(item.gameObject, mesh, material, 0f, true);
            if (!existing.cosmetic || !existing.display) return false;
            existing.ReplaceCosmetic(mesh, material);
            return true;
        }

        private void ReplaceCosmetic(Mesh mesh, Material material)
        {
            var filter = display.GetComponent<MeshFilter>();
            filter.sharedMesh = mesh;
            display.sharedMaterial = material;
            try { RefreshVisibility(mesh); }
            catch
            {
                filter.sharedMesh = ownedMesh;
                display.sharedMaterial = ownedMaterial;
                throw;
            }
            if (ownedMesh) Destroy(ownedMesh);
            CatchColors.DestroyMaterial(ownedMaterial);
            ownedMesh = mesh;
            ownedMaterial = material;
        }

        private static bool Apply(GameObject instance, Mesh mesh, Material material, float sizeMeters, bool cosmetic)
        {
            if (!instance || !instance.scene.IsValid() || !mesh || !material) return false;
            var item = instance.GetComponent<Item>();
            if (!item || instance.GetComponent<CatchAppearance>() ||
                !(BodyField?.GetValue(item) is List<Renderer> parts)) return false;

            CatchAppearance appearance = null;
            try
            {
                appearance = instance.AddComponent<CatchAppearance>();
                appearance.sizeMeters = sizeMeters;
                appearance.cosmetic = cosmetic;
                if (cosmetic && (item is Weapon || item is FishingRod || item is Explosive))
                {
                    appearance.nativeItem = item;
                    appearance.weapon = item as Weapon;
                }
                if (appearance.Attach(parts, mesh, material, cosmetic && item is Creature)) return true;
            }
            catch (Exception error)
            {
                Debug.LogWarning("GullSync catch appearance: " + error.GetBaseException().Message);
            }
            if (appearance) appearance.Detach();
            return false;
        }

        internal static float AddSolid(Item item, byte[] model, string hash = null)
        {
            var appearance = item ? item.GetComponent<CatchAppearance>() : null;
            if (!appearance || !appearance.ownedMesh)
                throw new InvalidOperationException("碰撞体缺少道具模型。");

            float meters = appearance.sizeMeters;
            if (meters == 0f)
            {
                var renderer = appearance.display.enabled && appearance.attachedBody
                    ? appearance.attachedBody : appearance.mainBody;
                var source = renderer ? GetSourceMesh(renderer) : null;
                float nativeMeters = source ? WorldLength(renderer.transform, source.bounds.size) : 0f;
                if (!(nativeMeters > 0f) || float.IsInfinity(nativeMeters))
                    throw new InvalidOperationException("无法取得原版道具的尺寸。");
                meters = Mathf.Clamp(nativeMeters, MinSizeMeters, MaxSizeMeters);
            }
            if (!IsValidSize(meters)) throw new InvalidOperationException("碰撞体缺少有效的道具尺寸。");

            appearance.solid ??= new CatchSolid(item, model, hash, appearance.ownedMesh.bounds, meters);
            appearance.sizeMeters = meters;
            appearance.RefreshVisibility(appearance.ownedMesh);
            return meters;
        }

        internal static void RemoveSolid(Item item)
        {
            var appearance = item ? item.GetComponent<CatchAppearance>() : null;
            if (!appearance) return;
            appearance.solid?.Dispose();
            appearance.solid = null;
        }

        private static bool IsBodyOf(Renderer renderer, Transform root)
        {
            return renderer && (renderer is MeshRenderer || renderer is SkinnedMeshRenderer) &&
                renderer.transform.IsChildOf(root);
        }

        private bool Attach(List<Renderer> parts, Mesh mesh, Material material, bool mainBodyOnly)
        {
            float largest = -1f;
            foreach (var renderer in parts)
            {
                if (!IsBodyOf(renderer, transform) || originalVisibility.ContainsKey(renderer)) continue;
                if (nativeItem is Tool tool && renderer == tool.HandsMesh) continue;
                if (nativeItem && IsHandRenderer(renderer, nativeItem)) continue;
                if (mainBodyOnly && (!renderer.enabled || !renderer.gameObject.activeInHierarchy || renderer.forceRenderingOff))
                    continue;
                var source = GetSourceMesh(renderer);
                if (!source || MaxAxis(source.bounds.size) <= 0f) continue;
                originalVisibility.Add(renderer, renderer.forceRenderingOff);
                float length = WorldLength(renderer.transform, source.bounds.size);
                if (length > largest)
                {
                    largest = length;
                    mainBody = renderer;
                }
            }
            if (!mainBody) return false;
            if (mainBodyOnly)
            {
                bool wasHidden = originalVisibility[mainBody];
                originalVisibility.Clear();
                originalVisibility.Add(mainBody, wasHidden);
            }

            // A scene-root visual has orthogonal world axes even when a rotated gun
            // bone inherits non-uniform scale. The item owns its lifetime/visibility.
            var child = new GameObject("GullSync catch model");
            display = child.AddComponent<MeshRenderer>();
            if (child.scene != gameObject.scene) SceneManager.MoveGameObjectToScene(child, gameObject.scene);
            child.AddComponent<MeshFilter>().sharedMesh = mesh;
            display.sharedMaterial = material;
            foreach (var part in originalVisibility) part.Key.forceRenderingOff = true;
            RefreshVisibility(mesh);
            ownedMesh = mesh;
            ownedMaterial = material;
            return true;
        }

        private static bool IsHandRenderer(Renderer renderer, Item item) =>
            (item.HandModelLeft && renderer.transform.IsChildOf(item.HandModelLeft.transform)) ||
            (item.HandModelRight && renderer.transform.IsChildOf(item.HandModelRight.transform));

        private static Mesh GetSourceMesh(Renderer renderer)
        {
            if (renderer is SkinnedMeshRenderer skin) return skin.sharedMesh;
            var filter = renderer.GetComponent<MeshFilter>();
            return filter ? filter.sharedMesh : null;
        }

        private void Track(Renderer renderer)
        {
            var source = GetSourceMesh(renderer);
            nativeSize = source.bounds.size;
            var center = source.bounds.center;
            joint = renderer.transform;
            weaponBody = null;
            if (renderer is SkinnedMeshRenderer skin)
            {
                // localBounds covers the whole animation in culling/bone space. On the
                // shotgun it is 52 units across while the actual mesh is 0.456 m.
                // Sample the posed center once; follow the weapon's rigid collider
                // bone afterwards. Its rootBone can be the left hand IK controller.
                var posed = new Mesh();
                try
                {
                    skin.BakeMesh(posed, false);
                    if (posed.vertexCount != 0)
                    {
                        posed.RecalculateBounds();
                        center = posed.bounds.center;
                    }
                }
                finally { Destroy(posed); }
                if (skin.rootBone && skin.rootBone.IsChildOf(transform)) joint = skin.rootBone;
                foreach (var bone in skin.bones)
                {
                    if (!bone || !bone.IsChildOf(transform) || !bone.GetComponent<Collider>()) continue;
                    joint = bone;
                    break;
                }
                if (weapon) weaponBody = joint.GetComponent<BoxCollider>();
            }
            centerInJoint = joint.InverseTransformPoint(renderer.transform.TransformPoint(center));
            Quaternion bodyRotation = transform.rotation;
            if (nativeItem is FishingRod)
                bodyRotation = renderer.transform.rotation * Quaternion.Inverse(HeldWeaponFit.AlongBarrel(nativeSize));
            rotationInJoint = Quaternion.Inverse(joint.rotation) * bodyRotation;
            attachedBody = renderer;
        }

        private static float WorldLength(Transform frame, Vector3 localSize)
        {
            var scale = frame.lossyScale;
            return MaxAxis(new Vector3(Mathf.Abs(scale.x) * localSize.x,
                Mathf.Abs(scale.y) * localSize.y, Mathf.Abs(scale.z) * localSize.z));
        }

        private static float MaxAxis(Vector3 v) => Mathf.Max(v.x, Mathf.Max(v.y, v.z));

        private void FixedUpdate() => solid?.Refresh();

        private void LateUpdate() => RefreshVisibility(ownedMesh);

        private void RefreshVisibility(Mesh mesh)
        {
            if (!display || !mesh) return;
            Renderer visible = null;
            float longest = -1f;
            foreach (var part in originalVisibility)
            {
                var renderer = part.Key;
                if (!renderer || part.Value || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (renderer == mainBody) { visible = renderer; break; }
                var source = GetSourceMesh(renderer);
                if (!source) continue;
                float candidateLength = WorldLength(renderer.transform, source.bounds.size);
                if (candidateLength <= longest) continue;
                visible = renderer;
                longest = candidateLength;
            }
            display.enabled = visible;
            if (!visible) return;
            if (visible != attachedBody || !joint) Track(visible);
            float length = sizeMeters > 0f ? sizeMeters : WorldLength(visible.transform, nativeSize);
            float scale = length / MaxAxis(mesh.bounds.size);
            var rotation = joint.rotation * rotationInJoint;
            var center = joint.TransformPoint(centerInJoint);
            if (nativeItem)
            {
                var holder = nativeItem.Holder ? nativeItem.Holder : nativeItem.SyncedHolder;
                bool rod = nativeItem is FishingRod;
                if (rod || (weapon && holder))
                {
                    rotation *= HeldWeaponFit.AlongBarrel(mesh.bounds.size);
                    if (weaponBody)
                    {
                        // The native gun bone follows idle, recoil and reload even while its collider is disabled.
                        center = weaponBody.transform.TransformPoint(weaponBody.center);
                        scale = Mathf.Min(scale, WorldLength(weaponBody.transform, weaponBody.size) / MaxAxis(mesh.bounds.size));
                    }
                }
                bool firstPerson = holder && holder == Player.LocalPlayer && !ThirdPersonPreview.IsViewing(holder);
                var camera = firstPerson && holder.Camera ? holder.Camera.Cam : null;
                bool stock = firstPerson && ((weapon && weapon.IsAds) ||
                    !HeldWeaponFit.TryFitCamera(camera, rotation, mesh.bounds.extents, ref center, ref scale, rod ? .70f : .36f));
                ShowStockBody(stock);
                if (stock)
                {
                    display.enabled = false;
                    return;
                }
            }
            var child = display.transform;
            var worldAnchor = solid?.WorldAnchor;
            if (worldAnchor)
            {
                child.localScale = worldAnchor.lossyScale;
                child.SetPositionAndRotation(worldAnchor.position, worldAnchor.rotation);
            }
            else
            {
                child.localScale = Vector3.one * scale;
                child.SetPositionAndRotation(center - rotation * (mesh.bounds.center * scale), rotation);
            }
            display.gameObject.layer = visible.gameObject.layer;
            display.renderingLayerMask = visible.renderingLayerMask;
            display.shadowCastingMode = visible.shadowCastingMode;
        }

        private void ShowStockBody(bool show)
        {
            if (showingStockBody == show) return;
            foreach (var part in originalVisibility)
                if (part.Key) part.Key.forceRenderingOff = !show || part.Value;
            showingStockBody = show;
        }

        private void OnDisable()
        {
            if (display) display.gameObject.SetActive(false);
            solid?.Suspend();
        }

        private void OnEnable()
        {
            if (display) display.gameObject.SetActive(true);
        }

        internal static void Remove(GameObject instance)
        {
            var appearance = instance ? instance.GetComponent<CatchAppearance>() : null;
            if (appearance) appearance.Detach();
        }

        internal static void RemoveAll()
        {
            foreach (var appearance in Resources.FindObjectsOfTypeAll<CatchAppearance>())
                if (appearance) appearance.Detach();
        }

        private void Detach()
        {
            enabled = false;
            Release();
            Destroy(this);
        }

        private void OnDestroy() => Release();

        private void Release()
        {
            solid?.Dispose();
            solid = null;
            if (display)
            {
                display.enabled = false;
                Destroy(display.gameObject);
                display = null;
            }
            foreach (var part in originalVisibility)
                if (part.Key) part.Key.forceRenderingOff = part.Value;
            originalVisibility.Clear();
            if (ownedMesh)
            {
                Destroy(ownedMesh);
                ownedMesh = null;
            }
            CatchColors.DestroyMaterial(ownedMaterial);
            ownedMaterial = null;
        }
    }
}
