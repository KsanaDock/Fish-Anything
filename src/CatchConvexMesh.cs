using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace GullSync
{
    internal static class CatchConvexMesh
    {
        internal const MeshColliderCookingOptions CookingOptions = MeshColliderCookingOptions.CookForFasterSimulation |
            MeshColliderCookingOptions.EnableMeshCleaning | MeshColliderCookingOptions.WeldColocatedVertices |
            MeshColliderCookingOptions.UseFastMidphase;

        private const int CacheCapacity = 48;
        private const float HullTolerance = 0.00001f;
        private static readonly Vector3[] Directions = MakeDirections();
        private static readonly Dictionary<string, Entry> Cache = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static long lastUse;

        internal sealed class Entry
        {
            internal readonly Mesh Mesh;
            internal readonly Bounds Bounds;
            internal int References;
            internal long LastUse;
            internal bool Cached;

            internal Entry(Mesh mesh, Bounds bounds)
            {
                Mesh = mesh;
                Bounds = bounds;
            }
        }

        internal sealed class Lease : IDisposable
        {
            private Entry entry;
            internal Mesh Mesh => entry?.Mesh;
            internal Bounds Bounds => entry?.Bounds ?? default;

            internal Lease(Entry entry)
            {
                this.entry = entry;
                entry.References++;
                entry.LastUse = ++lastUse;
            }

            // Clear the collider's sharedMesh before disposing its lease.
            public void Dispose()
            {
                if (entry == null) return;
                entry.References--;
                entry.LastUse = ++lastUse;
                DestroyIfUnused(entry);
                entry = null;
            }
        }

        // Main thread only. A caller-supplied hash must already have been verified against the payload.
        internal static Lease Acquire(byte[] modelBytes, string contentHash = null)
        {
            if (modelBytes == null) throw new ArgumentNullException(nameof(modelBytes));
            string key = string.IsNullOrEmpty(contentHash) ? HeadPacket.Hash(modelBytes) : contentHash;
            if (!Cache.TryGetValue(key, out var entry))
            {
                var mesh = CreateMesh(modelBytes, out var bounds);
                entry = new Entry(mesh, bounds);
                if (Cache.Count == CacheCapacity) EvictOldestIdle();
                if (Cache.Count < CacheCapacity)
                {
                    Cache.Add(key, entry);
                    entry.Cached = true;
                }
            }
            return new Lease(entry);
        }

        internal static void Clear()
        {
            foreach (var entry in Cache.Values)
            {
                entry.Cached = false;
                DestroyIfUnused(entry);
            }
            Cache.Clear();
        }

        private static void EvictOldestIdle()
        {
            string oldestKey = null;
            Entry oldest = null;
            foreach (var pair in Cache)
            {
                if (pair.Value.References != 0 || (oldest != null && pair.Value.LastUse >= oldest.LastUse)) continue;
                oldestKey = pair.Key;
                oldest = pair.Value;
            }
            if (oldest == null) return;
            Cache.Remove(oldestKey);
            oldest.Cached = false;
            DestroyIfUnused(oldest);
        }

        private static void DestroyIfUnused(Entry entry)
        {
            if (!entry.Cached && entry.References == 0 && entry.Mesh) UnityEngine.Object.Destroy(entry.Mesh);
        }

        private static Mesh CreateMesh(byte[] data, out Bounds bounds)
        {
            if (!TryBuildGeometry(data, out var vertices, out var triangles, out bounds)) return null;
            var mesh = new Mesh { name = "GullSync catch convex hull" };
            try
            {
                mesh.vertices = vertices;
                mesh.triangles = triangles;
                mesh.RecalculateBounds();
                // Physics owns the cooked data on the cached Mesh. Keep the geometry readable.
                Physics.BakeMesh(mesh.GetEntityId(), true, CookingOptions);
                return mesh;
            }
            catch (Exception error) when (error is UnityException || error is ArgumentException)
            {
                UnityEngine.Object.Destroy(mesh);
                Debug.LogWarning("GullSync catch collider: " + error.GetBaseException().Message);
                return null;
            }
        }

        private static bool TryBuildGeometry(byte[] data, out Vector3[] vertices, out int[] triangles, out Bounds bounds)
        {
            var supports = ReadSupports(data, out bounds);
            vertices = null;
            triangles = null;
            var size = bounds.size;
            float length = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            if (length < 0.001f) return false;

            // Compare in normalized coordinates to apply the same geometric tolerances at every scale.
            var points = new List<Vector3>(Directions.Length);
            var originals = new List<Vector3>(Directions.Length);
            foreach (var support in supports)
            {
                var normalized = (support - bounds.center) / length;
                if (points.Exists(point => (point - normalized).sqrMagnitude <= HullTolerance * HullTolerance)) continue;
                points.Add(normalized);
                originals.Add(support);
            }
            var faces = BuildHull(points);
            if (faces == null) return false;

            // Discard points on an edge or inside the finished hull.
            var remap = new int[points.Count];
            Array.Fill(remap, -1);
            var outerVertices = new List<Vector3>(points.Count);
            triangles = new int[faces.Count * 3];
            int index = 0;
            foreach (Face face in faces)
            {
                triangles[index++] = AddVertex(face.A);
                triangles[index++] = AddVertex(face.B);
                triangles[index++] = AddVertex(face.C);
            }
            vertices = outerVertices.ToArray();
            return true;

            int AddVertex(int source)
            {
                if (remap[source] < 0)
                {
                    remap[source] = outerVertices.Count;
                    outerVertices.Add(originals[source]);
                }
                return remap[source];
            }
        }

        private static Vector3[] MakeDirections()
        {
            var result = new List<Vector3>(26);
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (x != 0 || y != 0 || z != 0) result.Add(new Vector3(x, y, z));
            return result.ToArray();
        }

        private static Vector3[] ReadSupports(byte[] data, out Bounds bounds)
        {
            if (data.Length < 12 || data.Length > GullModel.MaxBytes)
                throw new InvalidDataException("Invalid catch collider model size.");
            using var input = new BinaryReader(new MemoryStream(data, false));
            if (input.ReadUInt32() != HeadPacket.MeshMagic)
                throw new InvalidDataException("Expected a GUL1 catch collider model.");
            int count = input.ReadInt32(), indexCount = input.ReadInt32();
            if (count < 3 || count > 65000 || indexCount < 3 || indexCount > 300000 || indexCount % 3 != 0 ||
                data.Length != 12L + count * 16L + indexCount * 4L)
                throw new InvalidDataException("Invalid catch collider model dimensions.");

            var points = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                var point = new Vector3(input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
                if (!(point.sqrMagnitude <= 16f)) throw new InvalidDataException("Invalid catch collider vertex.");
                points[i] = point;
                input.ReadUInt32(); // vertex color
            }

            var supports = new Vector3[Directions.Length];
            var maxDot = new float[Directions.Length];
            Array.Fill(maxDot, float.NegativeInfinity);
            var included = new bool[count];
            bounds = default;
            for (int i = 0; i < indexCount; i++)
            {
                int vertex = input.ReadInt32();
                if ((uint)vertex >= (uint)count) throw new InvalidDataException("Invalid catch collider triangle.");
                if (included[vertex]) continue;
                included[vertex] = true;
                var point = points[vertex];
                if (i == 0) bounds = new Bounds(point, Vector3.zero);
                else bounds.Encapsulate(point);
                for (int j = 0; j < Directions.Length; j++)
                {
                    float projection = Vector3.Dot(point, Directions[j]);
                    if (projection <= maxDot[j]) continue;
                    maxDot[j] = projection;
                    supports[j] = point;
                }
            }
            return supports;
        }

        private readonly struct Face
        {
            internal readonly int A, B, C;
            internal readonly Vector3 Normal;
            internal readonly float Distance;

            internal Face(int a, int b, int c, Vector3 normal, float distance)
            {
                A = a;
                B = b;
                C = c;
                Normal = normal;
                Distance = distance;
            }

            internal float Side(Vector3 point) => Vector3.Dot(Normal, point) - Distance;
        }

        // Start with a nondegenerate tetrahedron and fill the horizon of each newly visible point.
        private static List<Face> BuildHull(List<Vector3> points)
        {
            if (points.Count < 4) return null;
            var first = points[0];
            int b = Farthest(points, p => (p - first).sqrMagnitude, HullTolerance * HullTolerance);
            if (b < 0) return null;
            var axis = points[b] - first;
            int c = Farthest(points, p => Vector3.Cross(axis, p - first).sqrMagnitude, HullTolerance * HullTolerance);
            if (c < 0) return null;
            var normal = Vector3.Cross(axis, points[c] - first).normalized;
            int d = Farthest(points, p => Mathf.Abs(Vector3.Dot(normal, p - first)), HullTolerance);
            if (d < 0) return null;

            var center = (first + points[b] + points[c] + points[d]) / 4f;
            var faces = new List<Face>(Directions.Length * 2 - 4);
            if (!AddFace(faces, points, center, 0, b, c) || !AddFace(faces, points, center, 0, d, b) ||
                !AddFace(faces, points, center, 0, c, d) || !AddFace(faces, points, center, b, d, c)) return null;
            var horizon = new List<(int From, int To)>();
            for (int i = 1; i < points.Count; i++)
            {
                if (i == b || i == c || i == d) continue;
                horizon.Clear();
                for (int n = faces.Count - 1; n >= 0; n--)
                {
                    var face = faces[n];
                    if (face.Side(points[i]) <= HullTolerance) continue;
                    ToggleEdge(horizon, face.A, face.B);
                    ToggleEdge(horizon, face.B, face.C);
                    ToggleEdge(horizon, face.C, face.A);
                    faces.RemoveAt(n);
                }
                foreach (var edge in horizon)
                    if (!AddFace(faces, points, center, edge.From, edge.To, i)) return null;
            }

            if (faces.Count < 4 || faces.Count > Directions.Length * 2 - 4) return null;
            horizon.Clear();
            foreach (var face in faces)
            {
                if (points.Exists(point => face.Side(point) > 4f * HullTolerance)) return null;
                ToggleEdge(horizon, face.A, face.B);
                ToggleEdge(horizon, face.B, face.C);
                ToggleEdge(horizon, face.C, face.A);
            }
            return horizon.Count == 0 ? faces : null;
        }

        private static int Farthest(List<Vector3> points, Func<Vector3, float> distance, float minimum)
        {
            int best = -1;
            for (int i = 1; i < points.Count; i++)
            {
                float candidate = distance(points[i]);
                if (candidate <= minimum) continue;
                minimum = candidate;
                best = i;
            }
            return best;
        }

        private static bool AddFace(List<Face> faces, List<Vector3> points, Vector3 center, int a, int b, int c)
        {
            var normal = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
            float magnitude = normal.magnitude;
            if (magnitude <= HullTolerance * HullTolerance) return false;
            normal /= magnitude;
            if (Vector3.Dot(normal, center - points[a]) > 0f)
            {
                (b, c) = (c, b);
                normal = -normal;
            }
            faces.Add(new Face(a, b, c, normal, Vector3.Dot(normal, points[a])));
            return true;
        }

        private static void ToggleEdge(List<(int From, int To)> edges, int from, int to)
        {
            for (int i = 0; i < edges.Count; i++)
            {
                if (edges[i].From != to || edges[i].To != from) continue;
                edges.RemoveAt(i);
                return;
            }
            edges.Add((from, to));
        }
    }
}
