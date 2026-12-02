using System;
using System.Collections.Generic;
using UnityEngine;
using static GullSync.DirectorWorldRecipe;

namespace GullSync
{
    internal sealed partial class DirectorWorld
    {
        private readonly Dictionary<Collider, PartHit> partTargets = new Dictionary<Collider, PartHit>();

        private readonly struct PartHit
        {
            internal readonly BuiltStructure Owner;
            internal readonly int Index;

            internal PartHit(BuiltStructure owner, int index)
            {
                Owner = owner;
                Index = index;
            }
        }

        internal bool TryDamagePart(Collider hit, float damage, Vector3 point, Vector3 normal, out DirectorBuildingImpact impact)
        {
            impact = default;
            if (!hit || !hit.enabled || !hit.gameObject.activeInHierarchy || !(damage > 0f) || float.IsInfinity(damage) ||
                !partTargets.TryGetValue(hit, out var target) || IslandManager.IsLoading) return false;

            var owner = target.Owner;
            var spec = owner.Spec;
            var part = spec.Parts[target.Index];
            Vector3 center = owner.Root.transform.TransformPoint(part.Base + Vector3.up * (part.Size.y / 2f));
            float yaw = Angle(spec.Yaw + part.Yaw);
            if (!ColorUtility.TryParseHtmlString(part.Color, out Color tint)) tint = Color.gray;
            float reduced = owner.PartHitPoints[target.Index] - Mathf.Min(damage, MaxPartHealth(part) * .45f);
            bool broken = false;
            if (reduced > 0f)
            {
                owner.PartHitPoints[target.Index] = reduced;
            }
            else
            {
                var specs = new List<Structure>(world.Count);
                foreach (var entry in world.Values)
                {
                    if (entry != owner) specs.Add(entry.Spec);
                    else if (spec.Parts.Length > 1) specs.Add(WithoutPart(spec, target.Index));
                }
                broken = Commit(specs, owner.Root.layer, out _, target);
            }
            impact = new DirectorBuildingImpact(point, normal, center, part.Size, yaw, tint, broken);
            return true;
        }

        private static Structure WithoutPart(Structure spec, int index)
        {
            var remaining = new Part[spec.Parts.Length - 1];
            Array.Copy(spec.Parts, remaining, index);
            Array.Copy(spec.Parts, index + 1, remaining, index, remaining.Length - index);
            return new Structure { Id = spec.Id, Name = spec.Name, Anchor = spec.Anchor, Yaw = spec.Yaw, Parts = remaining };
        }

        private static float MaxPartHealth(Part part)
        {
            float thickness = Mathf.Min(part.Size.x, Mathf.Min(part.Size.y, part.Size.z));
            return Mathf.Clamp(44f + thickness * 32f, 48f, 120f);
        }

        private static void SetPartHitPoints(BuiltStructure current, BuiltStructure previous, PartHit brokenPart)
        {
            var parts = current.Spec.Parts;
            var hitPoints = new float[parts.Length];
            current.PartHitPoints = hitPoints;
            if (previous != null && ReferenceEquals(previous, brokenPart.Owner))
            {
                Array.Copy(previous.PartHitPoints, hitPoints, brokenPart.Index);
                Array.Copy(previous.PartHitPoints, brokenPart.Index + 1, hitPoints, brokenPart.Index,
                    hitPoints.Length - brokenPart.Index);
                return;
            }

            var oldParts = previous?.Spec.Parts;
            var matched = oldParts == null ? null : new bool[oldParts.Length];
            for (int index = 0; index < parts.Length; ++index)
            {
                var part = parts[index];
                hitPoints[index] = MaxPartHealth(part);
                if (oldParts == null) continue;
                for (int oldIndex = 0; oldIndex < oldParts.Length; ++oldIndex)
                {
                    if (matched[oldIndex] || !part.SameGeometry(oldParts[oldIndex])) continue;
                    hitPoints[index] = previous.PartHitPoints[oldIndex];
                    matched[oldIndex] = true;
                    break;
                }
            }
        }
    }
}
