using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GullSync
{
    internal readonly struct DirectorBuildingImpact
    {
        internal readonly Vector3 Point, Normal, Center, Size;
        internal readonly float Yaw;
        internal readonly Color32 Tint;
        internal readonly bool Broken;

        internal DirectorBuildingImpact(Vector3 point, Vector3 normal, Vector3 center, Vector3 size, float yaw, Color32 tint, bool broken)
        {
            Point = point;
            Normal = normal;
            Center = center;
            Size = size;
            Yaw = yaw;
            Tint = tint;
            Broken = broken;
        }

        internal JArray Pack() => new JArray(Vector(Point), Vector(Normal), Vector(Center), Vector(Size),
            DirectorWorldRecipe.Quantize(Yaw), (Tint.r << 16) | (Tint.g << 8) | Tint.b, Broken);

        private static JArray Vector(Vector3 vector) => new JArray(DirectorWorldRecipe.Quantize(vector.x),
            DirectorWorldRecipe.Quantize(vector.y), DirectorWorldRecipe.Quantize(vector.z));

        internal static bool TryRead(JToken token, out DirectorBuildingImpact impact)
        {
            impact = default;
            if (token is not JArray row || row.Count != 7 || row[6].Type != JTokenType.Boolean ||
                !ReadVector(row[0], -42000f, 42000f, out var point) || !ReadVector(row[1], -1f, 1f, out var normal) ||
                !ReadVector(row[2], -42000f, 42000f, out var center) || !ReadVector(row[3], .0999f, 60f, out var size) ||
                !ReadNumber(row[4], 0f, 360f, out float yaw) || row[5].Type != JTokenType.Integer ||
                !int.TryParse(row[5].ToString(Formatting.None), NumberStyles.None, CultureInfo.InvariantCulture, out int rgb) ||
                (uint)rgb > 0xffffff || (point - center).sqrMagnitude > size.sqrMagnitude) return false;

            impact = new DirectorBuildingImpact(point, normal.normalized, center, size, yaw,
                new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255), (bool)row[6]);
            return true;
        }

        private static bool ReadVector(JToken token, float minimum, float maximum, out Vector3 vector)
        {
            vector = default;
            if (token is not JArray row || row.Count != 3 || !ReadNumber(row[0], minimum, maximum, out float x) ||
                !ReadNumber(row[1], minimum, maximum, out float y) || !ReadNumber(row[2], minimum, maximum, out float z)) return false;
            vector = new Vector3(x, y, z);
            return true;
        }

        private static bool ReadNumber(JToken token, float minimum, float maximum, out float number)
        {
            number = 0f;
            return token.Type is JTokenType.Integer or JTokenType.Float && float.TryParse(token.ToString(Formatting.None),
                NumberStyles.Float, CultureInfo.InvariantCulture, out number) && number >= minimum && number <= maximum;
        }
    }
}
