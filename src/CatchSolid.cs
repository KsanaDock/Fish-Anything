using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal sealed class CatchSolid : IDisposable
    {
        private static readonly System.Reflection.FieldInfo WorldField = AccessTools.Field(typeof(Item), "_worldColliders");
        private static readonly System.Reflection.FieldInfo PickupField = AccessTools.Field(typeof(Item), "_pickUpCollider");
        private readonly Item item;
        private readonly Rigidbody body;
        private readonly Transform anchor;
        private readonly Bounds bounds;
        private readonly float scale;
        private CatchConvexMesh.Lease geometry;
        private Collider collider;
        private readonly Collider nativePickup;
        private Collider fittedPickup;
        private Collider[] original;
        private Collider[] installed;
        private (Collider Collider, bool Enabled)[] replaced;
        private bool initiallyEnabled;
        private int initialLayer;
        private PhysicsMaterial initialMaterial;
        private Player lastHolder;
        private bool waitingForRodClearance;
        private static readonly Collider[] ReleaseOverlaps = new Collider[32];

        internal Transform WorldAnchor => installed != null ? anchor : null;

        internal static float Scale(Bounds bounds, float length) => length /
            Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z));

        internal static Vector3 BoxSize(Bounds bounds) => Vector3.Max(bounds.size, Vector3.one * 0.005f);

        internal static bool Supports(Item item) => TryGetBody(item, out _, out _);

        private static bool TryGetBody(Item item, out Rigidbody body, out Collider pickup)
        {
            body = item ? item.GetComponent<Rigidbody>() : null;
            pickup = item ? PickupField?.GetValue(item) as Collider : null;
            if (!body || !(WorldField?.GetValue(item) is Collider[] parts)) return false;
            var root = body;
            var trigger = pickup;
            return parts.Any(part => IsBodyCollider(part, root, trigger));
        }

        internal CatchSolid(Item item, byte[] data, string hash, Bounds visualBounds, float length)
        {
            this.item = item;
            if (!TryGetBody(item, out body, out nativePickup))
                throw new InvalidOperationException("这个道具无法挂载碰撞体。");

            bounds = visualBounds;
            scale = Scale(bounds, length);
            geometry = CatchConvexMesh.Acquire(data, hash);
            try
            {
                anchor = new GameObject("GullSync catch collision").transform;
                anchor.SetParent(body.transform, false);

                if (geometry.Mesh)
                {
                    var hull = anchor.gameObject.AddComponent<MeshCollider>();
                    collider = hull;
                    hull.enabled = false;
                    hull.convex = true;
                    hull.cookingOptions = CatchConvexMesh.CookingOptions;
                    hull.sharedMesh = geometry.Mesh;
                }
                else MakeBox();
                Refresh();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static bool OwnsBody(Rigidbody root, Rigidbody candidate) => candidate &&
            (candidate == root || candidate.transform.IsChildOf(root.transform));

        // Fish can have world colliders on both the main body and the tail's hinge body.
        private static bool IsBodyCollider(Collider candidate, Rigidbody root, Collider pickup)
        {
            if (!candidate || candidate.isTrigger || candidate == pickup) return false;
            var attached = candidate.attachedRigidbody;
            return OwnsBody(root, attached ? attached : candidate.GetComponentInParent<Rigidbody>(true));
        }

        private bool IsBodyCollider(Collider candidate) => IsBodyCollider(candidate, body, nativePickup);

        private bool FitWorldSize()
        {
            var current = body.transform.lossyScale;
            float x = Mathf.Abs(current.x), y = Mathf.Abs(current.y), z = Mathf.Abs(current.z);
            if (!(Mathf.Min(x, Mathf.Min(y, z)) > 0.00001f &&
                Mathf.Max(x, Mathf.Max(y, z)) <= float.MaxValue)) return false;

            var localScale = new Vector3(scale / x, scale / y, scale / z);
            var offset = -Vector3.Scale(bounds.center, localScale);
            if (anchor.localScale != localScale) anchor.localScale = localScale;
            if (anchor.localPosition != offset) anchor.localPosition = offset;
            return true;
        }

        private void MakeBox()
        {
            if (collider is MeshCollider oldHull && oldHull)
            {
                oldHull.enabled = false;
                oldHull.sharedMesh = null;
                Object.Destroy(oldHull);
            }
            var box = anchor.gameObject.AddComponent<BoxCollider>();
            box.enabled = false;
            box.center = bounds.center;
            box.size = BoxSize(bounds);
            collider = box;
        }

        internal void Refresh()
        {
            if (!item || !collider) return;
            var holder = item.Holder ? item.Holder : item.SyncedHolder;
            var rod = item.AttachedRod;
            if (holder) lastHolder = holder;
            if (rod)
            {
                waitingForRodClearance = true;
                if (!holder && rod.Holder) lastHolder = rod.Holder;
            }
            if (holder || rod || item.BirdHolder || item.IsInInventory || item.IsDestroying || !FitWorldSize())
            {
                Restore();
                return;
            }
            if (installed != null)
            {
                if (fittedPickup && nativePickup)
                {
                    fittedPickup.gameObject.layer = nativePickup.gameObject.layer;
                    fittedPickup.enabled = nativePickup.enabled && collider.enabled;
                }
                return;
            }
            if (lastHolder || waitingForRodClearance)
            {
                Vector3 half = BoxSize(bounds) * (scale * 0.5f);
                if (lastHolder)
                {
                    // Keep a giant prop from activating around the releasing player.
                    var holderRig = lastHolder.Transform ? lastHolder.Transform : lastHolder.transform;
                    var offset = Quaternion.Inverse(body.rotation) *
                        (holderRig.position + Vector3.up * 0.75f - body.position);
                    var safe = half + new Vector3(0.45f, 0.9f, 0.45f);
                    if (Mathf.Abs(offset.x) < safe.x && Mathf.Abs(offset.y) < safe.y && Mathf.Abs(offset.z) < safe.z) return;
                }
                bool canMove = item.RigidbodySync && item.RigidbodySync.IsSimulatedLocal && !body.isKinematic;
                if (!ClearRelease(half, canMove)) return;
            }
            Install();
            if (installed != null)
            {
                lastHolder = null;
                waitingForRodClearance = false;
            }
        }

        private bool ClearRelease(Vector3 half, bool canMove)
        {
            var position = canMove ? CatchSpawn.AboveGround(body.position, half, body.rotation) : body.position;
            int count = Physics.OverlapBoxNonAlloc(position, half, ReleaseOverlaps, body.rotation,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            bool clear = count < ReleaseOverlaps.Length;
            for (int index = 0; index < count; index++)
            {
                var hit = ReleaseOverlaps[index];
                if (hit && !OwnsBody(body, hit.attachedRigidbody)) clear = false;
                ReleaseOverlaps[index] = null;
            }
            if (clear && canMove && position != body.position) body.position = position;
            return clear;
        }

        private void Install()
        {
            if (!(WorldField.GetValue(item) is Collider[] parts)) return;
            var active = parts.FirstOrDefault(part => IsBodyCollider(part) && part.enabled && part.gameObject.activeInHierarchy);
            if (!active) return;

            MatchNativeCollider(active);
            collider.enabled = true;
            if (collider is MeshCollider)
            {
                Physics.SyncTransforms();
                if (collider.bounds.size.sqrMagnitude <= 0f)
                {
                    MakeBox();
                    MatchNativeCollider(active);
                    collider.enabled = true;
                }
            }

            original = parts;
            replaced = parts.Where(IsBodyCollider).Select(part => (part, part.enabled)).ToArray();
            installed = parts.Where(part => !IsBodyCollider(part)).Append(collider).ToArray();
            initiallyEnabled = collider.enabled;
            initialLayer = collider.gameObject.layer;
            initialMaterial = collider.sharedMaterial;
            // Keep the game's layer, material, and enable/disable updates on the current collider.
            WorldField.SetValue(item, installed);
            foreach (var part in replaced) part.Collider.enabled = false;
            RefreshPickup();
        }

        private void RefreshPickup()
        {
            if (!nativePickup || !nativePickup.isTrigger) return;
            if (!fittedPickup)
            {
                Vector3 size = BoxSize(bounds) * scale;
                Vector3 originalSize = nativePickup.bounds.size;
                if (size.x <= originalSize.x && size.y <= originalSize.y && size.z <= originalSize.z) return;

                // The native scanner recognizes the Item tag and resolves the attached Rigidbody.
                var sensor = new GameObject("GullSync catch pickup");
                sensor.transform.SetParent(anchor, false);
                sensor.layer = nativePickup.gameObject.layer;
                sensor.tag = nativePickup.gameObject.tag;
                if (collider is MeshCollider hull && hull.sharedMesh)
                {
                    var trigger = sensor.AddComponent<MeshCollider>();
                    trigger.convex = true;
                    trigger.cookingOptions = CatchConvexMesh.CookingOptions;
                    trigger.sharedMesh = hull.sharedMesh;
                    fittedPickup = trigger;
                }
                else
                {
                    var trigger = sensor.AddComponent<BoxCollider>();
                    trigger.center = bounds.center;
                    trigger.size = BoxSize(bounds);
                    fittedPickup = trigger;
                }
                fittedPickup.isTrigger = true;
            }
            fittedPickup.gameObject.layer = nativePickup.gameObject.layer;
            fittedPickup.enabled = collider.enabled && nativePickup.enabled;
        }

        private void MatchNativeCollider(Collider native)
        {
            collider.gameObject.layer = native.gameObject.layer;
            collider.gameObject.tag = native.gameObject.tag;
            collider.sharedMaterial = native.sharedMaterial;
            collider.contactOffset = native.contactOffset;
            collider.includeLayers = native.includeLayers;
            collider.excludeLayers = native.excludeLayers;
            collider.layerOverridePriority = native.layerOverridePriority;
        }

        internal void Suspend() => Restore();

        private void Restore()
        {
            if (installed == null) return;
            if (item && ReferenceEquals(WorldField.GetValue(item), installed))
            {
                WorldField.SetValue(item, original);
                bool worldEnabled = collider ? collider.enabled : initiallyEnabled;
                int worldLayer = collider ? collider.gameObject.layer : initialLayer;
                PhysicsMaterial worldMaterial = collider ? collider.sharedMaterial : initialMaterial;
                foreach (var part in replaced)
                {
                    if (!part.Collider) continue;
                    // Preserve per-part settings unless native item logic changed
                    // the replacement collider while it was installed.
                    if (worldLayer != initialLayer) part.Collider.gameObject.layer = worldLayer;
                    if (worldMaterial != initialMaterial) part.Collider.sharedMaterial = worldMaterial;
                    part.Collider.enabled = worldEnabled == initiallyEnabled ? part.Enabled : worldEnabled;
                }
            }
            if (collider) collider.enabled = false;
            if (fittedPickup) fittedPickup.enabled = false;
            original = installed = null;
            replaced = null;
        }

        public void Dispose()
        {
            Restore();
            if (collider is MeshCollider hull && hull) hull.sharedMesh = null;
            if (fittedPickup is MeshCollider pickupHull && pickupHull) pickupHull.sharedMesh = null;
            if (anchor) Object.Destroy(anchor.gameObject);
            geometry?.Dispose();
            geometry = null;
        }
    }
}
