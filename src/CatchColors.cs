using UnityEngine;
using UnityEngine.Rendering;

namespace GullSync
{
    internal static class CatchColors
    {
        // The ordinary lit shader reads a color texture. Give each face its own
        // gradient so UV interpolation can only sample the colors of that face.
        private const int TileSize = 4;

        internal static Material Apply(Mesh mesh, Vector3[] points, Color32[] colors, int[] indices, Material template)
        {
            int faces = indices.Length / 3;
            int columns = Mathf.CeilToInt(Mathf.Sqrt(faces));
            int width = columns * TileSize;
            int height = ((faces + columns - 1) / columns) * TileSize;
            var pixels = new Color32[width * height];
            var normals = new Vector3[points.Length];
            for (int i = 0; i < indices.Length; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                var face = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
                normals[a] += face;
                normals[b] += face;
                normals[c] += face;
            }
            for (int i = 0; i < normals.Length; i++) normals[i] = normals[i].normalized;

            // UV seams must split vertices. Copy normals from the indexed mesh
            // so curved surfaces retain their original smoothing across each seam.
            var vertices = new Vector3[indices.Length];
            var smoothNormals = new Vector3[indices.Length];
            var uv = new Vector2[indices.Length];
            for (int face = 0; face < faces; face++)
            {
                int first = face * 3;
                int x = face % columns * TileSize, y = face / columns * TileSize;
                Color32 a = colors[indices[first]], b = colors[indices[first + 1]], c = colors[indices[first + 2]];
                for (int dy = 0; dy < TileSize; dy++)
                    for (int dx = 0; dx < TileSize; dx++)
                        pixels[(y + dy) * width + x + dx] = new Color32(
                            Channel(a.r, b.r, c.r, dx, dy), Channel(a.g, b.g, c.g, dx, dy),
                            Channel(a.b, b.b, c.b, dx, dy), 255);
                for (int corner = 0; corner < 3; corner++)
                {
                    int i = first + corner, source = indices[i];
                    vertices[i] = points[source];
                    smoothNormals[i] = normals[source];
                    uv[i] = new Vector2((x + 0.5f + (corner == 1 ? TileSize - 1 : 0)) / width,
                        (y + 0.5f + (corner == 2 ? TileSize - 1 : 0)) / height);
                    indices[i] = i;
                }
            }
            if (vertices.Length > 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = vertices;
            mesh.normals = smoothNormals;
            mesh.uv = uv;
            mesh.triangles = indices;

            Texture2D texture = null;
            Material material = null;
            try
            {
                texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
                texture.name = "GullSync catch colors";
                texture.filterMode = FilterMode.Bilinear;
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.anisoLevel = 0;
                texture.SetPixels32(pixels);
                texture.Apply(false, true);
                material = new Material(template);
                material.name = "GullSync catch surface";
                material.mainTexture = texture;
                return material;
            }
            catch
            {
                if (texture) Object.Destroy(texture);
                if (material) Object.Destroy(material);
                throw;
            }
        }

        private static byte Channel(int a, int b, int c, int x, int y)
        {
            const int span = TileSize - 1;
            int value = (a * span + (b - a) * x + (c - a) * y + span / 2) / span;
            return (byte)Mathf.Clamp(value, 0, 255);
        }

        internal static void DestroyMaterial(Material material)
        {
            if (!material) return;
            if (material.mainTexture) Object.Destroy(material.mainTexture);
            Object.Destroy(material);
        }
    }
}
