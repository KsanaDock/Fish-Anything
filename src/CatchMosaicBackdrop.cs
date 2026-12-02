using System;
using UnityEngine;
using UnityEngine.UI;

namespace GullSync
{
    internal static class CatchWheelGeometry
    {
        internal const int Count = 3;
        internal const float Inner = .28f, Outer = .94f, HalfGap = .027f;
        internal const float HalfSectorAngle = Mathf.PI / Count;
        private static readonly float Side = Mathf.Sin(HalfSectorAngle);
        private static readonly float Across = Mathf.Cos(HalfSectorAngle);

        internal static float Angle(int index) => Mathf.PI * .5f - 2f * HalfSectorAngle * index;

        internal static Vector2 Axis(int index)
        {
            float angle = Angle(index);
            return new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
        }

        internal static float Margin(Vector2 point, Vector2 axis)
        {
            float radial = point.magnitude;
            float lateral = axis.x * point.y - axis.y * point.x;
            float edge = Vector2.Dot(axis, point) * Side - Mathf.Abs(lateral) * Across - HalfGap;
            return Mathf.Min(Mathf.Min(radial - Inner, Outer - radial), edge);
        }

        internal static int Hit(Vector2 mouse, Rect dial)
        {
            if (dial.width <= 0f) return -1;
            var point = (mouse - dial.center) * (2f / dial.width);
            point.y = -point.y;
            for (int index = 0; index < Count; index++)
                if (Margin(point, Axis(index)) > 0f) return index;
            return -1;
        }
    }

    internal sealed class CatchMosaicBackdrop : IDisposable
    {
        private GameObject overlay;
        private RectTransform frame;
        private CatchMosaicImage image;
        private Material nativeMaterial;
        private float nextLookup;

        internal bool Show(Rect physicalFrame, float physicalRadius = 0f) =>
            Show(physicalFrame, physicalRadius, wheel: false);

        internal bool ShowWheel(Rect physicalFrame) => Show(physicalFrame, 0f, wheel: true);

        private bool Show(Rect physicalFrame, float physicalRadius, bool wheel)
        {
            if (physicalFrame.width <= 0f || physicalFrame.height <= 0f)
            {
                Hide();
                return false;
            }

            if (!overlay || !nativeMaterial)
            {
                Hide();
                if (Time.unscaledTime < nextLookup) return false;
                nextLookup = Time.unscaledTime + 1f;
                nativeMaterial = FindNativeMaterial();
                if (!nativeMaterial) return false;
                Create();
            }

            var position = new Vector2(physicalFrame.x, -physicalFrame.y);
            if (frame.anchoredPosition != position) frame.anchoredPosition = position;
            if (frame.sizeDelta != physicalFrame.size) frame.sizeDelta = physicalFrame.size;
            if (wheel) image.SetWheel();
            else image.SetRadius(physicalRadius);
            if (!overlay.activeSelf) overlay.SetActive(true);
            return true;
        }

        internal void Hide()
        {
            if (overlay && overlay.activeSelf) overlay.SetActive(false);
        }

        public void Dispose()
        {
            DestroyOverlay();
            nativeMaterial = null;
            nextLookup = 0f;
        }

        private static Material FindNativeMaterial()
        {
            foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (!material || material.name != "UIBlur") continue;
                var shader = material.shader;
                if (shader && shader.isSupported && shader.name == "Shader Graphs/UIBlur") return material;
            }
            return null;
        }

        private void Create()
        {
            DestroyOverlay();
            overlay = new GameObject("GullSync Mosaic", typeof(RectTransform), typeof(Canvas));
            overlay.hideFlags = HideFlags.HideAndDontSave;
            overlay.SetActive(false);

            var canvas = overlay.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 10;
            canvas.scaleFactor = 1f;

            var graphic = new GameObject("Backdrop", typeof(RectTransform), typeof(CatchMosaicImage));
            graphic.hideFlags = HideFlags.HideAndDontSave;
            image = graphic.GetComponent<CatchMosaicImage>();
            frame = image.rectTransform;
            frame.SetParent(overlay.transform, false);
            frame.anchorMin = Vector2.up;
            frame.anchorMax = Vector2.up;
            frame.pivot = Vector2.up;

            image.texture = Texture2D.whiteTexture;
            image.material = nativeMaterial;
            image.color = Color.white;
            image.maskable = false;
            image.raycastTarget = false;
        }

        private void DestroyOverlay()
        {
            Hide();
            if (overlay) UnityEngine.Object.Destroy(overlay);
            overlay = null;
            frame = null;
            image = null;
        }
    }

    internal sealed class CatchMosaicImage : RawImage
    {
        private const int CornerSegments = 7;
        private const int WheelSegments = 42;
        private const float WheelInset = 1f;
        private const float QuarterTurn = Mathf.PI * .5f;
        private float radius;
        private bool wheel;

        internal void SetRadius(float value)
        {
            if (radius == value && !wheel) return;
            radius = value;
            wheel = false;
            SetVerticesDirty();
        }

        internal void SetWheel()
        {
            if (wheel) return;
            wheel = true;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper vertices)
        {
            var rect = GetPixelAdjustedRect();
            if (wheel)
            {
                PopulateWheel(vertices, rect);
                return;
            }
            float rounded = Mathf.Min(radius, Mathf.Min(rect.width, rect.height) * .5f);
            if (!(rounded > 0f))
            {
                base.OnPopulateMesh(vertices);
                return;
            }

            vertices.Clear();
            Color32 tint = color;
            var uv = uvRect;
            vertices.AddVert(rect.center, tint, uv.center);
            AddCorner(vertices, rect, uv, tint, new Vector2(rect.xMin + rounded, rect.yMax - rounded), rounded, 2f * QuarterTurn);
            AddCorner(vertices, rect, uv, tint, new Vector2(rect.xMax - rounded, rect.yMax - rounded), rounded, QuarterTurn);
            AddCorner(vertices, rect, uv, tint, new Vector2(rect.xMax - rounded, rect.yMin + rounded), rounded, 0f);
            AddCorner(vertices, rect, uv, tint, new Vector2(rect.xMin + rounded, rect.yMin + rounded), rounded, -QuarterTurn);

            int end = vertices.currentVertCount - 1;
            for (int i = 1; i < end; i++) vertices.AddTriangle(0, i, i + 1);
            vertices.AddTriangle(0, end, 1);
        }

        private void PopulateWheel(VertexHelper vertices, Rect rect)
        {
            vertices.Clear();
            float scale = Mathf.Min(rect.width, rect.height) * .5f;
            float inner = scale * CatchWheelGeometry.Inner + WheelInset;
            float outer = scale * CatchWheelGeometry.Outer - WheelInset;
            float gap = scale * CatchWheelGeometry.HalfGap + WheelInset;
            if (!(inner > gap && outer > inner)) return;
            float innerArc = CatchWheelGeometry.HalfSectorAngle - Mathf.Asin(gap / inner);
            float outerArc = CatchWheelGeometry.HalfSectorAngle - Mathf.Asin(gap / outer);
            var uv = uvRect;
            Color32 tint = color;
            for (int index = 0; index < CatchWheelGeometry.Count; index++)
                AddWheelSector(vertices, rect, uv, tint, inner, outer, innerArc, outerArc, CatchWheelGeometry.Angle(index));
        }

        private static void AddWheelSector(VertexHelper vertices, Rect rect, Rect uv, Color32 tint,
            float inner, float outer, float innerArc, float outerArc, float axis)
        {
            var center = rect.center;
            for (int segment = 0; segment <= WheelSegments; segment++)
            {
                float step = 1f - 2f * segment / WheelSegments;
                float outerAngle = axis + step * outerArc, innerAngle = axis + step * innerArc;
                int vertex = vertices.currentVertCount;
                AddVertex(vertices, rect, uv, tint, center + new Vector2(Mathf.Cos(outerAngle), Mathf.Sin(outerAngle)) * outer);
                AddVertex(vertices, rect, uv, tint, center + new Vector2(Mathf.Cos(innerAngle), Mathf.Sin(innerAngle)) * inner);
                if (segment == 0) continue;
                vertices.AddTriangle(vertex - 2, vertex, vertex - 1);
                vertices.AddTriangle(vertex, vertex + 1, vertex - 1);
            }
        }

        private static void AddCorner(VertexHelper vertices, Rect rect, Rect uv, Color32 tint,
            Vector2 center, float radius, float start)
        {
            for (int i = 0; i <= CornerSegments; i++)
            {
                float angle = start - i * (QuarterTurn / CornerSegments);
                var point = center + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
                AddVertex(vertices, rect, uv, tint, point);
            }
        }

        private static void AddVertex(VertexHelper vertices, Rect rect, Rect uv, Color32 tint, Vector2 point)
        {
            var texCoords = new Vector2(
                uv.x + (point.x - rect.xMin) * uv.width / rect.width,
                uv.y + (point.y - rect.yMin) * uv.height / rect.height);
            vertices.AddVert(point, tint, texCoords);
        }
    }
}
