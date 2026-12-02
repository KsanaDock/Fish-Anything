using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GullSync
{
    internal static class DirectorWorldRecipe
    {
        internal const int Version = 1, MaxOperations = 12, MaxParts = 100, MaxPlanParts = 400;
        private static readonly Regex IdPattern = new Regex(@"\A[a-z0-9][a-z0-9_-]{0,39}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ColorPattern = new Regex(@"\A#[0-9a-fA-F]{6}\z", RegexOptions.CultureInvariant);

        internal readonly struct Part
        {
            internal readonly string Shape, Color;
            internal readonly Vector3 Base, Size;
            internal readonly float Yaw;

            internal Part(string shape, Vector3 position, Vector3 size, float yaw, string color)
            {
                Shape = shape;
                Base = position;
                Size = size;
                Yaw = yaw;
                Color = color;
            }

            internal bool SameGeometry(Part other) => Shape == other.Shape && Base.Equals(other.Base) && Size.Equals(other.Size) && Yaw == other.Yaw;

            internal JArray Pack() => new JArray(Shape, Base.x, Base.y, Base.z, Size.x, Size.y, Size.z, Yaw, Color);

            internal JObject Describe(int index) => new JObject
            {
                ["index"] = index, ["shape"] = Shape, ["x"] = Base.x, ["y"] = Base.y, ["z"] = Base.z,
                ["width"] = Size.x, ["height"] = Size.y, ["depth"] = Size.z, ["yaw"] = Yaw, ["color"] = Color
            };
        }

        internal sealed class Structure
        {
            internal string Id, Name;
            internal Part[] Parts;
            internal Vector3 Anchor;
            internal float Yaw;

            internal JArray DescribeAnchor() => new JArray(Anchor.x, Anchor.y, Anchor.z, Yaw);

            internal JObject Describe(bool includeParts)
            {
                var result = new JObject { ["id"] = Id, ["name"] = Name, ["anchor"] = DescribeAnchor(), ["partCount"] = Parts.Length };
                if (includeParts) result["parts"] = new JArray(Parts.Select((part, index) => part.Describe(index)));
                // Nominate useful flat surfaces without suggesting narrow rails or every stair tread.
                var tops = Parts.Select((part, index) => (part, index))
                    .Where(entry => entry.part.Shape == "box" && entry.part.Size.x >= 1f && entry.part.Size.z >= 1f)
                    .OrderByDescending(entry => entry.part.Base.y + entry.part.Size.y)
                    .ThenByDescending(entry => entry.part.Size.x * entry.part.Size.z).Take(4);
                result["topSurfaces"] = new JArray(tops.Select(entry => new JObject
                {
                    ["index"] = entry.index, ["topY"] = Quantize(entry.part.Base.y + entry.part.Size.y),
                    ["width"] = entry.part.Size.x, ["depth"] = entry.part.Size.z
                }));
                return result;
            }

            internal JObject Pack() => new JObject
            {
                ["id"] = Id, ["name"] = Name, ["anchor"] = DescribeAnchor(), ["parts"] = new JArray(Parts.Select(part => part.Pack()))
            };
        }

        internal sealed class Operation
        {
            internal string Id, Placement, SupportId;
            internal int SupportPart;
            internal Structure Spec;
        }

        internal static JObject Pack(IEnumerable<Structure> structures)
        {
            var entries = new JArray(structures.OrderBy(spec => spec.Id, StringComparer.Ordinal).Select(spec => spec.Pack()));
            return entries.Count == 0 ? null : new JObject { ["version"] = Version, ["structures"] = entries };
        }

        internal static bool ReadPlan(JObject document, out Operation[] operations, out string failure)
        {
            operations = null;
            failure = "场景方案需要包含 1 至 12 项操作。";
            if (document == null || document.Count != 1 || !(document["operations"] is JArray list) || list.Count < 1 || list.Count > MaxOperations)
                return false;

            var result = new Operation[list.Count];
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int partCount = 0;
            for (int i = 0; i < list.Count; ++i)
            {
                failure = $"场景方案第 {i + 1} 项的操作或结构 ID 无效。";
                if (!(list[i] is JObject entry) || !String(entry["id"], 40, out string id) || !IdPattern.IsMatch(id) || !ids.Add(id) ||
                    !String(entry["op"], 6, out string kind)) return false;
                var operation = new Operation { Id = id };
                if (kind == "put")
                {
                    failure = $"结构 {id} 的名称、落点类型或部件参数无效。";
                    if (!Only(entry, "op", "id", "name", "placement", "parts") ||
                        !OptionalString(entry["name"], 40, null, out string name) ||
                        !OptionalString(entry["placement"], 47, "near", out string placement) ||
                        !ReadPlacement(placement, out operation.SupportId, out operation.SupportPart) ||
                        !ReadParts(entry["parts"], false, out var parts)) return false;
                    partCount += parts.Length;
                    if (partCount > MaxPlanParts) { failure = "这次场景方案的部件数量超过上限。"; return false; }
                    operation.Placement = placement;
                    operation.Spec = new Structure { Id = id, Name = name, Parts = parts };
                }
                else if (kind != "remove" || entry.Count != 2) return false;
                result[i] = operation;
            }
            operations = result;
            failure = null;
            return true;
        }

        private static bool ReadPlacement(string placement, out string supportId, out int supportPart)
        {
            supportId = null;
            supportPart = -1;
            if (placement is "near" or "aim") return true;
            if (!placement.StartsWith("top:", StringComparison.Ordinal)) return false;
            int separator = placement.LastIndexOf(':');
            if (separator < 5) return false;
            string index = placement.Substring(separator + 1);
            if (index.Length > 2 || (index.Length == 2 && index[0] == '0') ||
                !int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out supportPart) ||
                supportPart < 0 || supportPart >= MaxParts) return false;
            supportId = placement.Substring(4, separator - 4);
            return IdPattern.IsMatch(supportId);
        }

        internal static bool FitsBaseOnTop(Part[] parts, Vector3 surface)
        {
            return TryGroundFoundationArea(parts, out var area) &&
                area.x <= surface.x + .02f && area.y <= surface.z + .02f;
        }

        internal static bool TryGroundFoundationArea(Part[] parts, out Vector2 area)
        {
            area = default;
            if (parts.Any(part => part.Base.y < 0f)) return false;
            area = RequiredArea(parts, foundationOnly: true);
            return area.x > 0f;
        }

        internal static Vector2 RequiredGroundArea(Part[] parts) => RequiredArea(parts, foundationOnly: false);

        internal static (Vector3 Center, Vector2 Size) GroundFootprint(Part[] parts)
        {
            float y = parts.Min(part => part.Base.y);
            double minX = double.PositiveInfinity, minZ = minX;
            double maxX = double.NegativeInfinity, maxZ = maxX;
            foreach (var part in parts)
            {
                if (part.Base.y > y + .01f) continue;
                var (width, depth) = HorizontalSpans(part);
                minX = Math.Min(minX, part.Base.x - width / 2);
                maxX = Math.Max(maxX, part.Base.x + width / 2);
                minZ = Math.Min(minZ, part.Base.z - depth / 2);
                maxZ = Math.Max(maxZ, part.Base.z + depth / 2);
            }
            return (new Vector3((float)((minX + maxX) / 2), 0f, (float)((minZ + maxZ) / 2)),
                new Vector2((float)(maxX - minX), (float)(maxZ - minZ)));
        }

        private static Vector2 RequiredArea(Part[] parts, bool foundationOnly)
        {
            double width = 0, depth = 0;
            foreach (var part in parts)
            {
                if (foundationOnly && part.Base.y > .01f) continue;
                var (spanX, spanZ) = HorizontalSpans(part);
                width = Math.Max(width, 2 * Math.Abs(part.Base.x) + spanX);
                depth = Math.Max(depth, 2 * Math.Abs(part.Base.z) + spanZ);
            }
            return new Vector2((float)width, (float)depth);
        }

        internal static bool TryMakeRaisedFoundation(Part[] parts, float width, float depth, float height,
            out Part[] raisedParts)
        {
            raisedParts = null;
            if (parts.Length >= MaxParts || parts.Any(part => part.Base.y + height > 80f)) return false;
            foreach (var part in parts)
            {
                if (part.Base.y > .01f) continue;
                double radians = part.Yaw * Math.PI / 180;
                double sin = Math.Sin(radians), cos = Math.Cos(radians);
                double centerX = Math.Abs(part.Base.x * cos - part.Base.z * sin);
                double centerZ = Math.Abs(part.Base.x * sin + part.Base.z * cos);
                double halfX = (width * Math.Abs(cos) + depth * Math.Abs(sin)) / 2;
                double halfZ = (width * Math.Abs(sin) + depth * Math.Abs(cos)) / 2;
                if (centerX + halfX > part.Size.x / 2 + .005 || centerZ + halfZ > part.Size.z / 2 + .005)
                    continue;
                raisedParts = new Part[parts.Length + 1];
                for (int index = 0; index < parts.Length; index++)
                {
                    var item = parts[index];
                    var bottom = item.Base;
                    bottom.y = Quantize(bottom.y + height);
                    raisedParts[index] = new Part(item.Shape, bottom, item.Size, item.Yaw, item.Color);
                }
                raisedParts[parts.Length] = new Part("box", Vector3.zero,
                    new Vector3(width, Quantize(height + part.Base.y), depth), 0f, part.Color);
                return true;
            }
            return false;
        }

        private static (double Width, double Depth) HorizontalSpans(Part part)
        {
            double radians = part.Yaw * Math.PI / 180;
            double sin = Math.Abs(Math.Sin(radians)), cos = Math.Abs(Math.Cos(radians));
            return (part.Size.x * cos + part.Size.z * sin, part.Size.x * sin + part.Size.z * cos);
        }

        internal static bool ReadSnapshot(JObject document, out Structure[] structures)
        {
            structures = null;
            if (document == null) { structures = Array.Empty<Structure>(); return true; }
            if (document.Count != 2 || document["version"]?.Type != JTokenType.Integer ||
                !Number(document["version"], Version, Version, out _) || !(document["structures"] is JArray list)) return false;
            var result = new Structure[list.Count];
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; ++i)
            {
                if (!(list[i] is JObject entry) || entry.Count != 4 || !String(entry["id"], 40, out string id) ||
                    !IdPattern.IsMatch(id) || !ids.Add(id) || !String(entry["name"], 40, out string name) ||
                    !(entry["anchor"] is JArray anchor) || anchor.Count != 4 ||
                    !Number(anchor[0], -40000f, 40000f, out float x) || !Number(anchor[1], -2048f, 2048f, out float y) ||
                    !Number(anchor[2], -40000f, 40000f, out float z) || !Number(anchor[3], 0f, 359.99f, out float yaw) ||
                    !ReadParts(entry["parts"], true, out var parts)) return false;
                result[i] = new Structure { Id = id, Name = name, Anchor = new Vector3(x, y, z), Yaw = yaw, Parts = parts };
            }
            structures = result;
            return true;
        }

        private static bool ReadParts(JToken value, bool packed, out Part[] parts)
        {
            parts = null;
            if (!(value is JArray list) || list.Count < 1 || list.Count > MaxParts) return false;
            var result = new Part[list.Count];
            for (int i = 0; i < list.Count; ++i)
            {
                if (packed)
                {
                    if (!(list[i] is JArray row) || row.Count != 9 ||
                        !ReadPart(row[0], row[1], row[2], row[3], row[4], row[5], row[6], row[7], row[8], out result[i])) return false;
                }
                else if (!(list[i] is JObject entry) || !Only(entry, "shape", "x", "y", "z", "width", "height", "depth", "yaw", "color") ||
                    !ReadPart(entry["shape"], entry["x"], entry["y"], entry["z"], entry["width"], entry["height"], entry["depth"],
                        entry["yaw"], entry["color"], out result[i])) return false;
            }
            parts = result;
            return true;
        }

        private static bool ReadPart(JToken shape, JToken x, JToken y, JToken z, JToken width, JToken height, JToken depth,
            JToken yaw, JToken color, out Part part)
        {
            part = default;
            float degrees = 0;
            if (!String(shape, 4, out string kind) || kind is not ("box" or "ramp") ||
                !Number(x, -64f, 64f, out float px) || !Number(y, -4f, 80f, out float py) || !Number(z, -64f, 64f, out float pz) ||
                !Number(width, .1f, 60f, out float w) || !Number(height, .1f, 60f, out float h) || !Number(depth, .1f, 60f, out float d) ||
                (yaw != null && !Number(yaw, -3600f, 3600f, out degrees)) ||
                !OptionalString(color, 7, "#a3aeb6", out string paint) || !ColorPattern.IsMatch(paint)) return false;
            part = new Part(kind, new Vector3(px, py, pz), new Vector3(w, h, d), Angle(degrees), paint.ToLowerInvariant());
            return true;
        }

        internal static float Angle(float yaw) => Quantize((yaw % 360 + 360) % 360) % 360;

        internal static float Quantize(float value) => (float)Math.Round(value, 2);

        private static bool Only(JObject value, params string[] names) => value.Properties().All(prop => Array.IndexOf(names, prop.Name) >= 0);

        private static bool OptionalString(JToken token, int max, string fallback, out string value)
        {
            if (token != null) return String(token, max, out value);
            value = fallback;
            return true;
        }

        private static bool String(JToken token, int max, out string value)
        {
            value = token?.Type == JTokenType.String ? ((string)token).Trim() : null;
            return !string.IsNullOrEmpty(value) && value.Length <= max && !value.Any(character =>
                char.IsControl(character) || character is '<' or '>' || char.GetUnicodeCategory(character) == UnicodeCategory.Format);
        }

        private static bool Number(JToken token, float min, float max, out float value)
        {
            value = 0;
            if (token?.Type is not (JTokenType.Float or JTokenType.Integer) ||
                !double.TryParse(token.ToString(Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture, out double raw) ||
                !(raw >= (double)(decimal)min && raw <= (double)(decimal)max)) return false;
            value = Quantize((float)raw);
            return true;
        }
    }
}
