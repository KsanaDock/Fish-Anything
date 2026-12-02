using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorToolBridge;
using static GullSync.DirectorWorldRecipe;

namespace GullSync
{
    internal sealed partial class DirectorWorld
    {
        private const float GroundSearchRadius = 18f;
        private const float MaxGroundLift = 8f;
        private const int MaxRaisedGroundCandidates = 12;
        private static readonly float[] GroundSearchDistances = { .75f, 1.5f, 2.75f, 4f, 6f, 8f, 11f, 14f, GroundSearchRadius };
        private static readonly float[] ExtraGroundLifts = { 0f, .35f, .9f, 2f, 4f };

        private JObject AnchorSelectedGround(Structure spec, DirectorSelection selection, HashSet<GameObject> oldRoots,
            List<Structure> staged, int supportBudget, out float groundLift, out float shift)
        {
            groundLift = shift = 0f;
            if (!NormalizeGroundBase(spec))
                return Outcome(false, "建筑从底部落地后会超过可建造高度。", status: "selection_no_foundation");

            var footprint = GroundFootprint(spec.Parts);
            JObject failure = selection.IsWater
                ? AnchorSelectedWater(spec, selection, oldRoots, staged, supportBudget > 0)
                : AnchorSelectedLand(spec, selection, footprint.Center, oldRoots, staged, supportBudget, out groundLift);
            if (failure == null)
            {
                var position = spec.Anchor + Quaternion.Euler(0, spec.Yaw, 0) * footprint.Center;
                var offset = position - selection.Anchor;
                offset.y = 0f;
                shift = Quantize(offset.magnitude);
            }
            return failure;
        }

        private JObject AnchorSelectedLand(Structure spec, DirectorSelection selection, Vector3 localCenter,
            HashSet<GameObject> oldRoots, List<Structure> staged, int supportBudget, out float groundLift)
        {
            groundLift = 0f;
            spec.Yaw = selection.Yaw;
            Quaternion rotation = Quaternion.Euler(0, spec.Yaw, 0);
            var feet = spec.Parts.Where(part => part.Base.y <= .01f)
                .OrderByDescending(part => part.Size.x * part.Size.z).Take(5).ToArray();
            (int Part, Collider Item) blockage = (-1, null);
            int raisedCandidates = 0;
            foreach (var (surface, ground) in GroundAnchors(selection))
            {
                spec.Anchor = PlacementAnchor(surface + Vector3.up * .06f, rotation, localCenter);
                if (!ValidPlacementAnchor(spec.Anchor)) continue;
                if (Fits(spec, oldRoots, staged, null, out var rejected))
                {
                    if (supportBudget > 0)
                    {
                        var samples = SampleGroundFeet(spec.Anchor, ground, rotation, feet);
                        AddGroundSupports(spec, ground, rotation, samples, 0f, supportBudget, oldRoots);
                    }
                    return null;
                }
                if (blockage.Part < 0) blockage = rejected;

                bool intersectsTerrain = rejected.Part >= 0 && rejected.Item &&
                    spec.Parts[rejected.Part].Base.y <= 2f && IsNativeGround(rejected.Item);
                if (!intersectsTerrain || supportBudget <= 0 || raisedCandidates >= MaxRaisedGroundCandidates) continue;
                raisedCandidates++;
                spec.Anchor = PlacementAnchor(surface, rotation, localCenter);
                groundLift = TrySeatOnSlope(spec, ground, rotation, feet, supportBudget, oldRoots, staged);
                if (groundLift > 0f) return null;
            }

            int layer = blockage.Item ? 1 << blockage.Item.gameObject.layer : 0;
            var (kind, obstacle) = blockage.Item && blockage.Item == selection.GroundCollider ? ("terrain", "地形") :
                (GameInfo.PlayerLayers.value & layer) != 0 ? ("player", "玩家") :
                (GameInfo.BoatLayer.value & layer) != 0 ? ("boat", "船") :
                (GameInfo.NpcLayer.value & layer) != 0 ? ("npc", "生物") :
                ("environment", "已有物体或地形");
            var area = new JObject { ["width"] = selection.Width, ["depth"] = selection.Depth,
                ["searchRadius"] = GroundSearchRadius, ["obstacle"] = kind };
            string message = $"附近 {GroundSearchRadius:0} 米内没有合适的地面落点。";
            if (blockage.Part >= 0)
            {
                area["part"] = spec.Parts[blockage.Part].Describe(blockage.Part);
                message += $"建筑第 {blockage.Part + 1} 个部件碰到了{obstacle}。";
            }
            return Outcome(false, message, area, "selection_obstructed");
        }

        private IEnumerable<(Vector3 Surface, Collider Ground)> GroundAnchors(DirectorSelection selection)
        {
            yield return (selection.Anchor, selection.GroundCollider);
            foreach (float distance in GroundSearchDistances)
                for (int direction = 0; direction < 8; direction++)
                {
                    float radians = (selection.Yaw + direction * 45f) * Mathf.Deg2Rad;
                    var offset = new Vector3(Mathf.Sin(radians), 0f, Mathf.Cos(radians)) * distance;
                    if (TryGroundBelow(selection.Anchor + offset, selection.GroundCollider, false, out var hit))
                        yield return (hit.point, hit.collider);
                }
        }

        private bool TryGroundBelow(Vector3 point, Collider preferred, bool wetAllowed, out RaycastHit hit)
        {
            var ray = new Ray(point + Vector3.up * 9f, Vector3.down);
            if (preferred && preferred.Raycast(ray, out hit, 22f) && ValidGroundHit(hit, wetAllowed)) return true;
            return Physics.Raycast(ray, out hit, 22f, GameInfo.LevelLayer.value, QueryTriggerInteraction.Ignore) &&
                ValidGroundHit(hit, wetAllowed);
        }

        private bool ValidGroundHit(RaycastHit hit, bool wetAllowed) => IsNativeGround(hit.collider) &&
            (wetAllowed ? hit.normal.y > .2f : CanAnchorAt(hit));

        private bool IsNativeGround(Collider item) => item &&
            (GameInfo.LevelLayer.value & (1 << item.gameObject.layer)) != 0 &&
            !world.Values.Any(entry => entry.Root && item.transform.IsChildOf(entry.Root.transform));

        private List<(Vector3 Contact, float GroundY, float Width, string Color)> SampleGroundFeet(
            Vector3 anchor, Collider ground, Quaternion rotation, Part[] feet)
        {
            var samples = new List<(Vector3 Contact, float GroundY, float Width, string Color)>();
            for (int i = 0; i < feet.Length; i++)
            {
                var foot = feet[i];
                var heading = Quaternion.Euler(0f, foot.Yaw, 0f);
                float width = Quantize(Mathf.Clamp(Mathf.Min(foot.Size.x, foot.Size.z) * .16f, .1f, .75f));
                int radius = i == 0 ? 1 : 0;
                for (int z = -radius; z <= radius; z++)
                    for (int x = -radius; x <= radius; x++)
                    {
                        var contact = foot.Base + heading * new Vector3(x * foot.Size.x * .4f, 0f, z * foot.Size.z * .4f);
                        contact.x = Quantize(contact.x);
                        contact.z = Quantize(contact.z);
                        if (Mathf.Abs(contact.x) > 64f || Mathf.Abs(contact.z) > 64f) continue;
                        if (TryGroundBelow(anchor + rotation * contact, ground, true, out var surface))
                            samples.Add((contact, surface.point.y, width, foot.Color));
                    }
            }
            return samples;
        }

        private float TrySeatOnSlope(Structure spec, Collider ground, Quaternion rotation, Part[] feet,
            int supportBudget, HashSet<GameObject> oldRoots, List<Structure> staged)
        {
            var original = spec.Parts;
            var samples = SampleGroundFeet(spec.Anchor, ground, rotation, feet);
            if (samples.Count == 0) return 0f;
            float sampledLift = samples.Max(sample => sample.GroundY - spec.Anchor.y - sample.Contact.y);
            foreach (float extra in ExtraGroundLifts)
            {
                float lift = Quantize(Mathf.Max(.12f, sampledLift + .12f) + extra);
                if (lift > MaxGroundLift || original.Any(part => part.Base.y + lift > 80f)) break;
                spec.Parts = MoveGroundParts(original, lift);
                if (Fits(spec, oldRoots, staged, null, out _) &&
                    AddGroundSupports(spec, ground, rotation, samples, lift, supportBudget, oldRoots)) return lift;
            }
            spec.Parts = original;
            return 0f;
        }

        private bool AddGroundSupports(Structure spec, Collider ground, Quaternion rotation,
            List<(Vector3 Contact, float GroundY, float Width, string Color)> samples, float lift,
            int budget, HashSet<GameObject> changing)
        {
            var supports = new List<Part>();
            int mask = GameInfo.LevelLayer.value | GameInfo.BoatLayer.value | GameInfo.PlayerLayers.value | GameInfo.NpcLayer.value;
            foreach (var sample in samples.OrderBy(sample => sample.GroundY).Take(13))
            {
                var foot = sample.Contact;
                foot.y = Quantize(sample.GroundY - spec.Anchor.y + .03f);
                float height = Quantize(sample.Contact.y + lift - foot.y);
                if (height < .1f || foot.y < -4f) continue;
                var world = spec.Anchor + rotation * foot;
                float width = sample.Width;
                var support = new Part("box", foot, new Vector3(width, height, width), 0f, sample.Color);
                if (!ClearPart(world, rotation, support, mask, changing, out _))
                {
                    width = Mathf.Min(width, .22f);
                    // A wider column can intersect the uphill face even when its center touches terrain.
                    // Seat a narrower column against the high corner of its local footprint.
                    float high = world.y;
                    for (int x = -1; x <= 1; x += 2)
                        for (int z = -1; z <= 1; z += 2)
                        {
                            var edge = rotation * new Vector3(x * width / 2f, 0f, z * width / 2f);
                            if (TryGroundBelow(world + edge, ground, true, out var hit))
                                high = Mathf.Max(high, hit.point.y + .03f);
                        }
                    foot.y = Quantize(high - spec.Anchor.y);
                    height = Quantize(sample.Contact.y + lift - foot.y);
                    if (height < .1f) continue;
                    support = new Part("box", foot, new Vector3(width, height, width), 0f, sample.Color);
                    if (!ClearPart(spec.Anchor + rotation * foot, rotation, support, mask, changing, out _)) continue;
                }
                supports.Add(support);
                if (supports.Count >= Math.Min(5, budget)) break;
            }
            if (supports.Count == 0) return false;
            spec.Parts = spec.Parts.Concat(supports).ToArray();
            return true;
        }

        private static bool NormalizeGroundBase(Structure spec)
        {
            float baseY = spec.Parts.Min(part => part.Base.y);
            if (spec.Parts.Any(part => part.Base.y - baseY > 80f)) return false;
            if (baseY != 0f) spec.Parts = MoveGroundParts(spec.Parts, -baseY);
            return true;
        }

        private static Part[] MoveGroundParts(Part[] parts, float lift) => parts.Select(part =>
            new Part(part.Shape, new Vector3(part.Base.x, Quantize(part.Base.y + lift), part.Base.z),
                part.Size, part.Yaw, part.Color)).ToArray();

        private static Vector3 PlacementAnchor(Vector3 surface, Quaternion rotation, Vector3 localFootCenter)
        {
            var origin = surface - rotation * localFootCenter;
            return new Vector3(Quantize(origin.x), Quantize(origin.y), Quantize(origin.z));
        }

        private static bool ValidPlacementAnchor(Vector3 anchor) =>
            Mathf.Abs(anchor.x) <= 40000f && Mathf.Abs(anchor.y) <= 2048f && Mathf.Abs(anchor.z) <= 40000f;
    }
}
