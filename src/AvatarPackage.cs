using System;
using System.IO;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GullSync
{
    // A HEAD payload attaches its GUL1 mesh to a native head. Raw GUL1 is the
    // older whole-player costume and must retain that meaning when received.
    internal static class AvatarPackage
    {
        private sealed class HeadInfo
        {
            internal readonly Bounds Fit;
            internal HeadInfo(Bounds fit) { Fit = fit; }
        }

        private static readonly ConditionalWeakTable<Mesh, HeadInfo> Heads = new ConditionalWeakTable<Mesh, HeadInfo>();

        internal static bool IsHead(Mesh mesh) => mesh && Heads.TryGetValue(mesh, out _);
        internal static void MarkHead(Mesh mesh, Bounds fit) => Heads.Add(mesh, new HeadInfo(fit));
        internal static Bounds FitOf(Mesh mesh) => Heads.TryGetValue(mesh, out var info) ? info.Fit : mesh.bounds;

        internal static byte[] Geometry(byte[] data, out bool head)
        {
            head = false;
            if (data == null || data.Length < 12 || data.Length > PeerLink.MaxModelBytes)
                throw new InvalidDataException("Invalid appearance package.");
            using var reader = new BinaryReader(new MemoryStream(data, false));
            if (reader.ReadUInt32() != HeadPacket.HeadMagic) return data;
            head = true;
            return reader.ReadBytes(data.Length - 4);
        }
    }
}
