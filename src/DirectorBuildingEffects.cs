using System;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal sealed class DirectorBuildingEffects : IDisposable
    {
        private const int Capacity = 80;
        private const int HitCapacity = 24;
        private static readonly Vector3 Gravity = new Vector3(0f, -12f, 0f);
        private readonly Fragment[] fragments = new Fragment[Capacity];
        private readonly System.Random random = new System.Random();
        private Mesh cube;
        private Material material;
        private MaterialPropertyBlock properties;
        private int colorProperty, layer, nextChip, nextChunk = HitCapacity;
        private bool initialized, disposed, hasFragments;

        private struct Fragment
        {
            internal Vector3 Position, Velocity, SpinAxis;
            internal Quaternion Rotation;
            internal Color Tint;
            internal float SpawnTime, Duration, Size, SpinSpeed;
        }

        internal void Play(Vector3 point, Vector3 normal, Vector3 partCenter, Vector3 partSize, float partYaw,
            Color32 tint, bool broken)
        {
            if (disposed || !EnsureRenderer()) return;
            Vector3 outward = normal.sqrMagnitude > .0001f ? normal.normalized : Vector3.up;
            float span = Mathf.Max(partSize.x, Mathf.Max(partSize.y, partSize.z));
            float chunkSize = Mathf.Clamp(Mathf.Sqrt(Mathf.Max(0f, span)) * .12f, .055f, .58f);
            var rootRotation = Quaternion.Euler(0f, partYaw, 0f);
            float time = Time.time;

            int chips = broken ? 5 : 4;
            for (int index = 0; index < chips; ++index)
            {
                Vector3 jitter = RandomVector();
                float size = Mathf.Clamp(chunkSize * Range(.21f, .42f), .025f, .15f);
                Vector3 origin = point + outward * (size + .02f) + Vector3.ProjectOnPlane(jitter, outward) * .13f;
                var velocity = outward * Range(.65f, 2.15f) + jitter * .9f + Vector3.up * Range(.25f, 1.25f);
                Add(origin, velocity, size, Range(.20f, .43f), Color.Lerp(tint, Color.white, Range(.12f, .30f)), time, chunk: false);
            }
            if (!broken) return;

            int chunks = Mathf.Clamp(12 + Mathf.RoundToInt(Mathf.Sqrt(Mathf.Max(0f, span)) * 3.5f), 14, 26);
            for (int index = 0; index < chunks; ++index)
            {
                Vector3 jitter = RandomVector();
                Vector3 origin = partCenter + rootRotation * Vector3.Scale(jitter, partSize * .44f);
                var velocity = rootRotation * jitter * Range(.85f, 2.25f) +
                    outward * Range(.4f, 1.5f) + Vector3.up * Range(.4f, 2.35f);
                Add(origin, velocity, chunkSize * Range(.48f, 1.15f), Range(.58f, 1.28f), Shade(tint), time, chunk: true);
            }
        }

        internal void Tick()
        {
            if (!hasFragments || !cube || !material) return;
            hasFragments = false;
            float now = Time.time;
            foreach (ref Fragment fragment in fragments.AsSpan())
            {
                if (fragment.Duration <= 0f) continue;
                float age = Mathf.Max(0f, now - fragment.SpawnTime);
                if (age >= fragment.Duration)
                {
                    fragment.Duration = 0f;
                    continue;
                }

                hasFragments = true;
                float progress = age / fragment.Duration;
                float shrink = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(.45f, 1f, progress));
                Vector3 position = fragment.Position + fragment.Velocity * age + Gravity * (.5f * age * age);
                var rotation = Quaternion.AngleAxis(fragment.SpinSpeed * age, fragment.SpinAxis) * fragment.Rotation;
                var transform = Matrix4x4.TRS(position, rotation, Vector3.one * (fragment.Size * shrink));
                properties.SetColor(colorProperty, fragment.Tint);
                Graphics.DrawMesh(cube, transform, material, layer, null, 0, properties,
                    ShadowCastingMode.Off, false, null, LightProbeUsage.Off, null);
            }
        }

        internal void Clear()
        {
            Array.Clear(fragments, 0, fragments.Length);
            nextChip = 0;
            nextChunk = HitCapacity;
            hasFragments = false;
        }

        public void Dispose()
        {
            disposed = true;
            Clear();
            if (cube) Object.Destroy(cube);
            if (material) Object.Destroy(material);
            cube = null;
            material = null;
            properties = null;
        }

        private void Add(Vector3 position, Vector3 velocity, float size, float duration, Color tint, float time, bool chunk)
        {
            var axis = RandomVector();
            int slot = chunk ? nextChunk : nextChip;
            fragments[slot] = new Fragment
            {
                Position = position,
                Velocity = velocity,
                SpinAxis = axis.sqrMagnitude > .0001f ? axis.normalized : Vector3.up,
                Rotation = Quaternion.Euler(Range(0f, 360f), Range(0f, 360f), Range(0f, 360f)),
                Tint = tint,
                Size = size,
                Duration = duration,
                SpawnTime = time,
                SpinSpeed = Range(115f, 410f)
            };
            // Sustained chip effects should not replace visible fragments from a break.
            if (chunk) nextChunk = slot + 1 == fragments.Length ? HitCapacity : slot + 1;
            else nextChip = slot + 1 == HitCapacity ? 0 : slot + 1;
            hasFragments = true;
        }

        private Color Shade(Color tint)
        {
            float brightness = Range(-.16f, .15f);
            return brightness < 0f ? Color.Lerp(tint, Color.black, -brightness) : Color.Lerp(tint, Color.white, brightness);
        }

        private Vector3 RandomVector() => new Vector3(Range(-1f, 1f), Range(-1f, 1f), Range(-1f, 1f));
        private float Range(float min, float max) => min + (float)random.NextDouble() * (max - min);

        private bool EnsureRenderer()
        {
            if (initialized) return cube && material;
            initialized = true;
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (!shader || !shader.isSupported) shader = Shader.Find("Standard");
            if (!shader || !shader.isSupported) shader = Shader.Find("Unlit/Color");
            if (!shader || !shader.isSupported) return false;

            material = new Material(shader) { name = "GullSync 建筑碎屑" };
            colorProperty = Shader.PropertyToID(material.HasProperty("_BaseColor") ? "_BaseColor" : "_Color");
            if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", .08f);
            properties = new MaterialPropertyBlock();
            layer = LayerMask.NameToLayer("Level");
            if (layer < 0) layer = 0;
            cube = CreateCube();
            return true;
        }

        private static Mesh CreateCube()
        {
            Vector3[] corners =
            {
                new Vector3(-.5f,-.5f,-.5f), new Vector3(.5f,-.5f,-.5f),
                new Vector3(.5f,-.5f,.5f), new Vector3(-.5f,-.5f,.5f),
                new Vector3(-.5f,.5f,-.5f), new Vector3(.5f,.5f,-.5f),
                new Vector3(.5f,.5f,.5f), new Vector3(-.5f,.5f,.5f)
            };
            int[] faces = { 0,1,2,3, 0,4,5,1, 0,3,7,4, 1,5,6,2, 3,2,6,7, 4,7,6,5 };
            var vertices = new Vector3[faces.Length];
            var triangles = new int[36];
            for (int face = 0; face < 6; ++face)
            {
                int vertex = face * 4, triangle = face * 6;
                for (int corner = 0; corner < 4; ++corner) vertices[vertex + corner] = corners[faces[vertex + corner]];
                triangles[triangle] = vertex;
                triangles[triangle + 1] = vertex + 1;
                triangles[triangle + 2] = vertex + 2;
                triangles[triangle + 3] = vertex;
                triangles[triangle + 4] = vertex + 2;
                triangles[triangle + 5] = vertex + 3;
            }

            var mesh = new Mesh { name = "GullSync 碎屑方块", vertices = vertices, triangles = triangles };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            mesh.UploadMeshData(true);
            return mesh;
        }
    }
}
