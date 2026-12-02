using UnityEngine;

namespace GullSync
{
    internal sealed class DirectorSelection
    {
        internal DirectorSelection(string id, string name, int? partIndex, Vector3 anchor, Vector3 center,
            Vector3 size, float yaw, object identity, Collider groundCollider = null, bool isWater = false)
        {
            StructureId = id;
            Name = name;
            PartIndex = partIndex;
            Anchor = anchor;
            Center = center;
            Size = size;
            Yaw = yaw;
            Rotation = Quaternion.Euler(0f, yaw, 0f);
            Identity = identity;
            GroundCollider = groundCollider;
            IsWater = isWater;
        }

        internal string Id => StructureId;
        internal string Kind => IsGround ? "ground" : IsSurface ? "top" : "structure";
        internal string StructureId { get; }
        internal string Name { get; }
        internal int? PartIndex { get; }
        internal bool IsGround => StructureId == null;
        internal bool IsWater { get; }
        internal bool IsSurface => PartIndex.HasValue;
        internal Vector3 Anchor { get; }
        internal Vector3 Center { get; }
        internal Vector3 Size { get; }
        internal float Yaw { get; }
        internal Quaternion Rotation { get; }
        internal float Width => Size.x;
        internal float Depth => Size.z;
        internal object Identity { get; }
        internal Collider GroundCollider { get; }
    }
}
