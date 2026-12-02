using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace GullSync
{
    internal sealed class CatchPanelSkin : IDisposable
    {
        internal const int PanelRadius = 12;
        private const int ControlRadius = 8;
        private static readonly Color32 White = Gray(250);
        private static readonly Color32 Quiet = Gray(222);
        internal static readonly Color32 PanelFill = Gray(22, 198);
        internal static readonly Color32 GlassFill = Gray(15, 120);
        internal static readonly Color32 GlassOutline = Gray(247, 230);
        private readonly List<Texture2D> textures = new List<Texture2D>();

        internal readonly GUISkin Skin;
        internal readonly GUIStyle Panel, MosaicPanel, Title, Label, Muted, Tab, Choice, Field;
        internal readonly GUIStyle Primary, Secondary, Result, Key, Status;

        internal CatchPanelSkin(GUISkin stock)
        {
            var body = NativeFont("NotoSansSC-VariableFont_wght", "SC_NotoSans", "召唤道具搜索生成")
                ?? stock.font;
            var keys = NativeFont("Underdog-Regular", "Latin_Underdog", "[Esc]") ?? stock.font;

            var panel = Frame(PanelFill, GlassOutline, PanelRadius, stroke: 2f);
            var mosaic = Frame(GlassFill, GlassOutline, PanelRadius, stroke: 2f);
            var neutral = Frame(Gray(23, 35), Gray(245, 157));
            var hover = Frame(Gray(144, 53), Gray(252, 220));
            var pressed = Frame(Gray(13, 83), Gray(252, 235));
            var selected = Frame(Gray(158, 62), Gray(250, 239), stroke: 1.5f);
            var selectedHover = Frame(Gray(174, 76), Gray(255, 252), stroke: 1.5f);
            var field = Frame(Gray(8, 66), Gray(237, 175));
            var focused = Frame(Gray(17, 57), Gray(254, 237), stroke: 1.5f);
            var action = Frame(Gray(38, 58), Gray(251, 236), stroke: 2f);
            var actionHover = Frame(Gray(147, 63), Gray(255, 249), stroke: 2f);
            var actionPressed = Frame(Gray(16, 91), Gray(255, 249), stroke: 2f);

            Panel = Text(body, 15, White, TextAnchor.UpperLeft, true, 17, 13);
            Panel.margin = new RectOffset(0, 0, 0, 0);
            SetFrame(Panel, panel, panel, panel, panel, White);
            MosaicPanel = new GUIStyle(Panel);
            SetFrame(MosaicPanel, mosaic, mosaic, mosaic, mosaic, White);
            Title = Text(body, 24, White, TextAnchor.MiddleLeft, false, 0, 0);
            Title.fontStyle = FontStyle.Bold;
            Label = Text(body, 15, White, TextAnchor.MiddleLeft, true, 0, 0);
            Muted = Text(body, 14, Quiet, TextAnchor.MiddleLeft, true, 0, 0);

            Tab = Text(body, 16, White, TextAnchor.MiddleCenter, false, 9, 5);
            Tab.fontStyle = FontStyle.Bold;
            SetFrame(Tab, neutral, hover, pressed, focused, White);
            SetSelection(Tab, selected, selectedHover, selected, focused);
            Choice = Text(body, 14, White, TextAnchor.MiddleCenter, false, 7, 4);
            SetFrame(Choice, neutral, hover, pressed, focused, White);
            SetSelection(Choice, selected, selectedHover, selected, focused);

            Field = Text(body, 16, White, TextAnchor.MiddleLeft, false, 9, 5);
            SetFrame(Field, field, neutral, focused, focused, White);

            Primary = Text(body, 15, White, TextAnchor.MiddleCenter, false, 12, 6);
            Primary.fontStyle = FontStyle.Bold;
            SetFrame(Primary, action, actionHover, actionPressed, actionHover, White);
            Secondary = Text(body, 14, White, TextAnchor.MiddleCenter, false, 11, 5);
            SetFrame(Secondary, neutral, hover, pressed, focused, White);

            Result = Text(body, 15, White, TextAnchor.UpperLeft, true, 10, 8);
            Result.richText = true;
            SetFrame(Result, field, hover, pressed, focused, White);
            Key = Text(keys, 14, White, TextAnchor.MiddleCenter, false, 6, 2);
            Key.stretchWidth = false;
            SetFrame(Key, neutral, hover, pressed, focused, White);
            Status = Text(body, 14, Quiet, TextAnchor.MiddleLeft, true, 0, 1);
            var scrollbar = new GUIStyle { fixedWidth = 10, margin = new RectOffset(4, 0, 0, 0) };
            var track = Frame(Gray(18, 55), Gray(242, 120), radius: 4);
            SetFrame(scrollbar, track, track, track, track, White);
            var scrollThumb = new GUIStyle { fixedWidth = 10, fixedHeight = 20 };
            var thumb = Frame(Gray(161, 100), Gray(248, 211), radius: 4);
            SetFrame(scrollThumb, thumb, thumb, thumb, thumb, White);
            Skin = UnityEngine.Object.Instantiate(stock);
            Skin.hideFlags = HideFlags.HideAndDontSave;
            Skin.settings.selectionColor = new Color(.65f, .65f, .65f, .42f);
            Skin.settings.cursorColor = White;
            Skin.verticalScrollbar = scrollbar;
            Skin.verticalScrollbarThumb = scrollThumb;
        }

        private static Font NativeFont(string fontName, string tmpName, string sample)
        {
            foreach (var font in Resources.FindObjectsOfTypeAll<Font>())
                if (font && font.name == fontName && CanRender(font, sample)) return font;
            foreach (var asset in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
                if (asset && asset.name == tmpName && CanRender(asset.sourceFontFile, sample)) return asset.sourceFontFile;
            return null;
        }

        private static bool CanRender(Font font, string sample)
        {
            if (!font) return false;
            foreach (char character in sample)
                if (!font.HasCharacter(character)) return false;
            return true;
        }

        private static GUIStyle Text(Font font, int size, Color color, TextAnchor alignment, bool wrap, int x, int y)
        {
            var style = new GUIStyle
            {
                font = font,
                fontSize = size,
                alignment = alignment,
                wordWrap = wrap,
                clipping = TextClipping.Clip,
                padding = new RectOffset(x, x, y, y),
                margin = new RectOffset(2, 2, 2, 2),
                stretchWidth = true,
            };
            style.normal.textColor = color;
            return style;
        }

        private static void SetFrame(GUIStyle style, Texture2D normal, Texture2D hover, Texture2D active,
            Texture2D focused, Color text)
        {
            int inset = normal.width / 2;
            style.border = new RectOffset(inset, inset, inset, inset);
            SetState(style.normal, normal, text);
            SetState(style.hover, hover, text);
            SetState(style.active, active, text);
            SetState(style.focused, focused, text);
        }

        private static void SetSelection(GUIStyle style, Texture2D normal, Texture2D hover, Texture2D active,
            Texture2D focused)
        {
            SetState(style.onNormal, normal, White);
            SetState(style.onHover, hover, White);
            SetState(style.onActive, active, White);
            SetState(style.onFocused, focused, White);
        }

        private static void SetState(GUIStyleState state, Texture2D background, Color text)
        {
            state.background = background;
            state.textColor = text;
        }

        private static Color32 Gray(byte value, byte alpha = 255) => new Color32(value, value, value, alpha);

        private Texture2D Frame(Color32 fill, Color32 line, int radius = ControlRadius, float stroke = 1f)
        {
            int size = radius * 2 + 3;
            float center = size * .5f;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "GullSync F10 frame",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            textures.Add(texture);
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = Mathf.Abs(x + .5f - center) - (center - radius);
                float dy = Mathf.Abs(y + .5f - center) - (center - radius);
                float outsideX = Mathf.Max(0f, dx), outsideY = Mathf.Max(0f, dy);
                float distance = Mathf.Sqrt(outsideX * outsideX + outsideY * outsideY) +
                    Mathf.Min(0f, Mathf.Max(dx, dy)) - radius;
                float coverage = Mathf.Clamp01(.5f - distance);
                float interior = Mathf.Clamp01(.5f - distance - stroke);
                float fillAlpha = interior * fill.a;
                float lineAlpha = (coverage - interior) * line.a;
                float alpha = fillAlpha + lineAlpha;
                byte value = alpha > 0f ? (byte)Mathf.RoundToInt((fill.r * fillAlpha + line.r * lineAlpha) / alpha) : line.r;
                pixels[y * size + x] = Gray(value, (byte)Mathf.RoundToInt(alpha));
            }
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

        public void Dispose()
        {
            if (Skin) UnityEngine.Object.Destroy(Skin);
            foreach (var texture in textures)
                if (texture) UnityEngine.Object.Destroy(texture);
            textures.Clear();
        }
    }
}
