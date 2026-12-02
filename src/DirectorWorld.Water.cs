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
        private const float WaterPickDistance = 100f;
        private const float WaterDeckHeight = .55f;
        private const float WaterDeckClearance = .35f;

        private bool TryPickWater(Ray ray, float maxDistance, float width, float yaw, out DirectorSelection selection)
        {
            selection = null;
            if (!TrySeaLevel(out float seaLevel) ||
                !TryWaterHit(ray, seaLevel, Mathf.Min(maxDistance, WaterPickDistance), out var hit))
                return false;
            selection = new DirectorSelection(null, "这片水面", null, hit, hit + Vector3.up * .06f,
                new Vector3(width, .12f, width), yaw, selectionEpoch, isWater: true);
            return true;
        }

        private static bool TryWaterHit(Ray ray, float seaLevel, float maxDistance, out Vector3 hit)
        {
            hit = default;
            if (Mathf.Abs(ray.direction.y) < .001f) return false;
            float distance = (seaLevel - ray.origin.y) / ray.direction.y;
            if (!(distance > 0f && distance < maxDistance)) return false;
            var position = ray.GetPoint(distance);
            if (!ValidWaterPosition(position)) return false;
            hit = new Vector3(Quantize(position.x), Quantize(seaLevel), Quantize(position.z));
            return true;
        }

        private static bool TrySeaLevel(out float seaLevel)
        {
            seaLevel = 0f;
            try
            {
                // The visible waves are animated locally. Anchor scenes to the fixed ocean plane.
                seaLevel = WaterManager.WaterHeight;
                return Mathf.Abs(seaLevel) <= 2042f;
            }
            catch (NullReferenceException) { return false; }
            catch (MissingReferenceException) { return false; }
        }

        private static bool ValidWaterPosition(Vector3 position) =>
            Mathf.Abs(position.x) <= 39999f && Mathf.Abs(position.z) <= 39999f;

        private static bool IsValidWaterAnchor(DirectorSelection selection) =>
            ValidWaterPosition(selection.Anchor) && TrySeaLevel(out float seaLevel) &&
            Mathf.Abs(seaLevel - selection.Anchor.y) <= .06f;

        private JObject AnchorSelectedWater(Structure spec, DirectorSelection selection, HashSet<GameObject> changing,
            List<Structure> staged, bool hasRoomForSupport)
        {
            var original = spec.Parts;
            float bottom = original.Min(part => part.Base.y);
            var (center, size) = GroundFootprint(original);
            var deck = hasRoomForSupport ? MakeWaterDeck(original, bottom, center, size) : null;
            var rotation = Quaternion.Euler(0f, selection.Yaw, 0f);
            spec.Yaw = selection.Yaw;
            (int Part, Collider Item) blockage = (-1, null);
            foreach (Vector3 surface in WaterAnchors(selection))
            {
                if (Physics.Raycast(surface + Vector3.up * 12f, Vector3.down, 11.98f,
                    GameInfo.LevelLayer.value, QueryTriggerInteraction.Ignore))
                    continue;

                // Both variants put the original feet above the water. The larger deck
                // can be omitted in shallow water or when the recipe is at its part cap.
                var place = surface + Vector3.up * (WaterDeckClearance - bottom);
                spec.Anchor = PlacementAnchor(place, rotation, center);
                if (!ValidPlacementAnchor(spec.Anchor)) continue;
                if (deck != null)
                {
                    spec.Parts = deck;
                    if (Fits(spec, changing, staged, null, out blockage)) return null;
                }
                spec.Parts = original;
                if (Fits(spec, changing, staged, null, out blockage)) return null;
            }
            spec.Parts = original;
            int layer = blockage.Item ? 1 << blockage.Item.gameObject.layer : 0;
            var (kind, obstacle) =
                (GameInfo.BoatLayer.value & layer) != 0 ? ("boat", "船") :
                (GameInfo.PlayerLayers.value & layer) != 0 ? ("player", "玩家") :
                (GameInfo.NpcLayer.value & layer) != 0 ? ("npc", "生物") :
                ("environment", "地形或现有建筑");
            string message = "附近水面没有足够的空位。";
            if (blockage.Part >= 0) message += $"建筑与{obstacle}重叠。";
            return Outcome(false, message, new JObject
            {
                ["water"] = true,
                ["obstacle"] = kind
            }, "selection_obstructed");
        }

        private static Part[] MakeWaterDeck(Part[] original, float bottom, Vector3 center, Vector2 size)
        {
            float deckBottom = Quantize(bottom - WaterDeckHeight);
            float width = Quantize(size.x), depth = Quantize(size.y);
            if (original.Length >= MaxParts || deckBottom < -4f || width < .1f || depth < .1f ||
                width > 60f || depth > 60f || Mathf.Abs(center.x) > 64f || Mathf.Abs(center.z) > 64f)
                return null;
            var result = new Part[original.Length + 1];
            Array.Copy(original, result, original.Length);
            string color = original.First(part => part.Base.y == bottom).Color;
            result[original.Length] = new Part("box", new Vector3(Quantize(center.x), deckBottom, Quantize(center.z)),
                new Vector3(width, WaterDeckHeight, depth), 0f, color);
            return result;
        }

        private static IEnumerable<Vector3> WaterAnchors(DirectorSelection selection)
        {
            yield return selection.Anchor;
            foreach (float distance in GroundSearchDistances)
                for (int direction = 0; direction < 8; direction++)
                {
                    float radians = (selection.Yaw + direction * 45f) * Mathf.Deg2Rad;
                    Vector3 point = selection.Anchor + new Vector3(Mathf.Sin(radians), 0f, Mathf.Cos(radians)) * distance;
                    if (ValidWaterPosition(point)) yield return point;
                }
        }
    }
}
