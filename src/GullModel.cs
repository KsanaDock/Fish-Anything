using System;
using System.IO;
using UnityEngine;

namespace GullSync
{
    internal static class GullModel
    {
        public const int MaxBytes = 2 * 1024 * 1024;

        // Each vertex has XYZ floats and four color bytes. Indices refer only to these vertices.
        internal static Mesh Decode(byte[] data) => Decode(data, null, out _);

        internal static Mesh DecodeCatch(byte[] data, Material template, out Material material)
        {
            if (!template) throw new InvalidOperationException("Missing catch material.");
            return Decode(data, template, out material);
        }

        private static Mesh Decode(byte[] data, Material catchTemplate, out Material catchMaterial)
        {
            catchMaterial = null;
            data = AvatarPackage.Geometry(data, out bool headOnly);
            if (data == null || data.Length < 12 || data.Length > MaxBytes)
                throw new InvalidDataException("Invalid model size.");
            using var input = new BinaryReader(new MemoryStream(data, false));
            if (input.ReadUInt32() != HeadPacket.MeshMagic) throw new InvalidDataException("Expected a GUL1 model.");
            int count = input.ReadInt32(), indices = input.ReadInt32();
            if (count < 3 || count > 65000 || indices < 3 || indices > 300000 || indices % 3 != 0 ||
                data.Length != 12L + count * 16L + indices * 4L)
                throw new InvalidDataException("Invalid model dimensions.");
            var positions = new Vector3[count];
            var colors = new Color32[count];
            for (int i = 0; i < count; i++)
            {
                var p = new Vector3(input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
                if (!(p.sqrMagnitude <= 16f)) throw new InvalidDataException("Invalid vertex.");
                positions[i] = p;
                colors[i] = new Color32(input.ReadByte(), input.ReadByte(), input.ReadByte(), input.ReadByte());
            }
            var triangles = new int[indices];
            for (int i = 0; i < indices; i++)
            {
                int vertex = input.ReadInt32();
                if ((uint)vertex >= (uint)count) throw new InvalidDataException("Invalid triangle.");
                triangles[i] = vertex;
            }
            var bounds = new Bounds(positions[0], Vector3.zero);
            foreach (var p in positions) bounds.Encapsulate(p);
            if (!catchTemplate && bounds.size.y < 0.05f) throw new InvalidDataException("Model has no usable height.");
            if (catchTemplate && bounds.size.sqrMagnitude < 0.000001f) throw new InvalidDataException("Model has no usable extent.");
            var mesh = new Mesh { name = catchTemplate ? "GullSync catch" : "GullSync avatar" };
            try
            {
                if (catchTemplate)
                    catchMaterial = CatchColors.Apply(mesh, positions, colors, triangles, catchTemplate);
                else
                {
                    var uv = new Vector2[count];
                    for (int i = 0; i < count; i++)
                    {
                        Color32 c = colors[i];
                        int color = ((c.r >> 3) << 10) | ((c.g >> 3) << 5) | (c.b >> 3);
                        uv[i] = new Vector2(((color & 255) + 0.5f) / 256f, ((color >> 8) + 0.5f) / 128f);
                    }
                    mesh.vertices = positions;
                    mesh.uv = uv;
                    mesh.triangles = triangles;
                    mesh.RecalculateNormals();
                }
                mesh.RecalculateBounds();
                if (!catchTemplate && headOnly) AvatarPackage.MarkHead(mesh, HeadFit(data, positions, triangles, bounds));
                mesh.UploadMeshData(true);
                return mesh;
            }
            catch
            {
                UnityEngine.Object.Destroy(mesh);
                CatchColors.DestroyMaterial(catchMaterial);
                catchMaterial = null;
                throw;
            }
        }

        // Long hair can extend well below the jaw. An optional pair of unused
        // GUL1 vertices records the box to fit to the native head joint. Older
        // readers ignore these two colors and draw the same indexed triangles.
        private static Bounds HeadFit(byte[] data, Vector3[] positions, int[] triangles, Bounds full)
        {
            int first = positions.Length - 2;
            int colorOffset = 12 + first * 16 + 12;
            if (BitConverter.ToUInt32(data, colorOffset) != 0x54494647 ||      // GFIT
                BitConverter.ToUInt32(data, colorOffset + 16) != 0x444E4547 || // GEND
                Array.Exists(triangles, index => index >= first)) return full;
            var min = positions[first];
            var max = positions[first + 1];
            if (min.x >= max.x || min.z >= max.z || max.y - min.y < full.size.y * 0.35f)
                return full;
            var visible = new Bounds(positions[0], Vector3.zero);
            for (int i = 1; i < first; i++) visible.Encapsulate(positions[i]);
            if (!visible.Contains(min) || !visible.Contains(max)) return full;
            var fit = new Bounds();
            fit.SetMinMax(min, max);
            return fit;
        }

        // Use an ordinary opaque lit material for the source model's solid face colors.
        internal static Material CreateMaterial(out Texture2D palette)
        {
            Shader shader = null;
            foreach (string name in new[] { "Universal Render Pipeline/Lit", "Universal Render Pipeline/Unlit", "Standard", "Unlit/Texture" })
            {
                shader = Shader.Find(name);
                if (shader && shader.isSupported) break;
            }
            if (!shader || !shader.isSupported) throw new InvalidOperationException("No supported avatar shader.");
            palette = new Texture2D(256, 128, TextureFormat.RGBA32, false, false)
            {
                name = "GullSync colors", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            var colors = new Color32[256 * 128];
            for (int i = 0; i < colors.Length; i++)
                colors[i] = new Color32(Channel(i >> 10), Channel(i >> 5), Channel(i), 255);
            palette.SetPixels32(colors);
            palette.Apply(false, true);
            var material = new Material(shader) { name = "GullSync feathers" };
            material.mainTexture = palette;
            if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", 0.12f);
            return material;
        }

        private static byte Channel(int value) => (byte)(((value & 31) * 255 + 15) / 31);
    }
}
