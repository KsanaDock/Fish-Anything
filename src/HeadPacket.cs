using System;
using System.IO;
using System.Security.Cryptography;

namespace GullSync
{
    internal static class HeadPacket
    {
        internal const uint HeadMagic = 0x44414548; // HEAD
        internal const uint MeshMagic = 0x314C5547; // GUL1

        internal static byte[] Load(string folder, string stem)
        {
            using var file = File.OpenRead(Path.Combine(folder, stem + ".gull"));
            if (file.Length < 12 || file.Length > PeerLink.MaxModelBytes - 4)
                throw new InvalidDataException("Invalid head mesh size.");
            using var packet = new MemoryStream((int)file.Length + 4);
            using var writer = new BinaryWriter(packet);
            writer.Write(HeadMagic);
            file.CopyTo(packet);
            byte[] bytes = packet.ToArray();
            if (BitConverter.ToUInt32(bytes, 4) != MeshMagic)
                throw new InvalidDataException("Expected a GUL1 head mesh.");
            return bytes;
        }

        internal static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
    }
}
