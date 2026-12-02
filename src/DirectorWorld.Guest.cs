using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorWorldRecipe;

namespace GullSync
{
    internal sealed partial class DirectorWorld
    {
        private const float GuestSelectionReach = 110f;

        internal string StructureFingerprint(string id) => world.TryGetValue(id, out var entry)
            ? HeadPacket.Hash(Encoding.UTF8.GetBytes(entry.Spec.Pack().ToString(Formatting.None))) : null;

        internal DirectorSelection ResolveGuestSelection(Player requester, JObject data, bool currentRevision)
        {
            if (!ReadyToBuild(requester) || requester.Dying.IsDead || data?["kind"]?.Type != JTokenType.String) return null;
            var position = requester.Other && requester.Other.Transform ? requester.Other.Transform.position : requester.Transform.position;
            var kind = (string)data["kind"];
            if (kind == "ground") return ResolveGuestGround(data, position);

            if (data["id"]?.Type != JTokenType.String) return null;
            string id = (string)data["id"];
            if (!world.TryGetValue(id, out var entry) || !entry.Root) return null;
            if (!currentRevision && (data["fingerprint"]?.Type != JTokenType.String ||
                (string)data["fingerprint"] != StructureFingerprint(id))) return null;
            DirectorSelection target;
            if (kind == "structure") target = Select(entry, null);
            else if (kind == "top" && data["part"]?.Type == JTokenType.Integer &&
                int.TryParse(data["part"].ToString(), out int part) && part >= 0 && part < entry.Spec.Parts.Length &&
                IsPlatform(entry.Spec.Parts[part])) target = Select(entry, part);
            else return null;

            var localPosition = Quaternion.Inverse(target.Rotation) * (position - target.Center);
            var bounds = new Bounds(Vector3.zero, target.Size);
            return bounds.SqrDistance(localPosition) <= GuestSelectionReach * GuestSelectionReach ? target : null;
        }

        private DirectorSelection ResolveGuestGround(JObject data, Vector3 requester)
        {
            if (data["anchor"] is not JArray anchor || anchor.Count != 3 || data["water"]?.Type != JTokenType.Boolean ||
                !GuestSceneNumber(anchor[0], -39999f, 39999f, out float x) ||
                !GuestSceneNumber(anchor[1], -2047f, 2047f, out float y) ||
                !GuestSceneNumber(anchor[2], -39999f, 39999f, out float z) ||
                !GuestSceneNumber(data["width"], 3f, 220f, out float width) ||
                !GuestSceneNumber(data["yaw"], 0f, 360f, out float yaw)) return null;

            var position = new Vector3(Quantize(x), Quantize(y), Quantize(z));
            if (!((position - requester).sqrMagnitude <= GuestSelectionReach * GuestSelectionReach)) return null;
            bool water = (bool)data["water"];
            Collider ground = null;
            if (!water)
            {
                var probe = position + Vector3.up * .24f;
                if (!Physics.Raycast(probe, Vector3.down, out var hit, .48f, GameInfo.LevelLayer.value,
                    QueryTriggerInteraction.Ignore) || !CanAnchorAt(hit)) return null;
                ground = hit.collider;
            }
            var target = new DirectorSelection(null, water ? "这片水面" : "这块地面", null, position,
                position + Vector3.up * .06f, new Vector3(width, .12f, width), Angle(yaw), selectionEpoch, ground, water);
            return IsCurrent(target) ? target : null;
        }

        private static bool GuestSceneNumber(JToken token, float min, float max, out float value)
        {
            value = 0f;
            return token?.Type is JTokenType.Integer or JTokenType.Float &&
                float.TryParse(token.ToString(Newtonsoft.Json.Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                value >= min && value <= max;
        }
    }
}
