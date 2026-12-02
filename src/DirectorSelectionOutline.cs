using System;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal sealed class DirectorSelectionOutline : IDisposable
    {
        private const float Padding = .035f;
        private static readonly Color SurfaceTint = new Color(.72f, .89f, 1f, .105f);
        private static readonly Color EdgeTint = new Color(.91f, .97f, 1f, .95f);
        private static readonly Vector3[] Corners =
        {
            new Vector3(-.5f, -.5f, -.5f), new Vector3(.5f, -.5f, -.5f),
            new Vector3(.5f, -.5f, .5f), new Vector3(-.5f, -.5f, .5f),
            new Vector3(-.5f, .5f, -.5f), new Vector3(.5f, .5f, -.5f),
            new Vector3(.5f, .5f, .5f), new Vector3(-.5f, .5f, .5f)
        };
        private static readonly int[] Faces =
        {
            0, 1, 2, 0, 2, 3, 4, 7, 6, 4, 6, 5,
            0, 4, 5, 0, 5, 1, 3, 2, 6, 3, 6, 7,
            0, 3, 7, 0, 7, 4, 1, 5, 6, 1, 6, 2
        };
        private static readonly int[] Edges =
        {
            0, 1, 1, 2, 2, 3, 3, 0, 4, 5, 5, 6, 6, 7, 7, 4,
            0, 4, 1, 5, 2, 6, 3, 7
        };

        private GameObject box;
        private Mesh mesh;
        private Material surface, edges;
        private bool unavailable;

        internal void Show(Vector3 center, Vector3 size, Quaternion rotation)
        {
            if (!box && !CreateBox()) return;
            var transform = box.transform;
            if (transform.position != center || transform.rotation != rotation)
                transform.SetPositionAndRotation(center, rotation);
            var padded = size + Vector3.one * (2f * Padding);
            if (transform.localScale != padded) transform.localScale = padded;
            if (!box.activeSelf) box.SetActive(true);
        }

        internal void Hide()
        {
            if (box && box.activeSelf) box.SetActive(false);
        }

        private bool CreateBox()
        {
            if (unavailable) return false;
            // A scene unload can destroy the renderer before this controller releases its assets.
            Dispose();
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (!shader || !shader.isSupported) shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (!shader || !shader.isSupported)
            {
                unavailable = true;
                return false;
            }

            // The GPU clips the 3D box to the active camera, including when the player is inside it.
            mesh = new Mesh { name = "GullSync selection bounds", hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = Corners;
            mesh.colors32 = new Color32[] { Color.white, Color.white, Color.white, Color.white,
                Color.white, Color.white, Color.white, Color.white };
            mesh.subMeshCount = 2;
            mesh.SetTriangles(Faces, 0, false);
            mesh.SetIndices(Edges, MeshTopology.Lines, 1, false);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one);
            surface = CreateTint(shader, SurfaceTint, CullMode.Back, (int)RenderQueue.Transparent);
            edges = CreateTint(shader, EdgeTint, CullMode.Off, (int)RenderQueue.Transparent + 1);

            int layer = LayerMask.NameToLayer("Level");
            box = new GameObject("GullSync 选择框") { layer = layer >= 0 ? layer : 0, hideFlags = HideFlags.HideAndDontSave };
            box.SetActive(false);
            box.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = box.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = new[] { surface, edges };
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            return true;
        }

        private static Material CreateTint(Shader shader, Color tint, CullMode cull, int queue)
        {
            var material = new Material(shader) { name = "GullSync selection tint", hideFlags = HideFlags.HideAndDontSave };
            material.SetOverrideTag("RenderType", "Transparent");
            material.SetColor(material.HasProperty("_BaseColor") ? "_BaseColor" : "_Color", tint);
            if (material.HasProperty("_Surface"))
            {
                material.SetFloat("_Surface", 1f);
                material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            }
            material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            material.SetInt("_ZWrite", 0);
            material.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            material.SetInt("_Cull", (int)cull);
            material.renderQueue = queue;
            return material;
        }

        public void Dispose()
        {
            Hide();
            if (box) Object.Destroy(box);
            if (mesh) Object.Destroy(mesh);
            if (surface) Object.Destroy(surface);
            if (edges) Object.Destroy(edges);
            box = null;
            mesh = null;
            surface = edges = null;
        }
    }
}
