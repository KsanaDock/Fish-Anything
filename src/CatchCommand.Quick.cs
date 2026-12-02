using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal enum QuickCreateMode { Creature, Item, Build, Director }

    internal sealed partial class CatchCommand
    {
        internal const KeyCode QuickShortcut = KeyCode.F11;
        private const string QuickFieldName = "GullSync.CatchQuickPrompt";
        private enum QuickStage { Closed, Wheel, PickBuild, Prompt }
        private readonly DirectorWorld buildWorld;
        private readonly Func<bool> canSelectBuild;
        private QuickStage quickStage;
        private QuickCreateMode quickMode;
        private CursorLockMode quickSavedLock;
        private IMECompositionMode quickSavedIme;
        private bool quickSavedCursor, focusQuickField, preferWhole, wheelUsesMouse;
        private string quickText = "", quickFeedback;
        private GUIStyle quickField, wheelHeading, wheelHelp;
        private Texture2D[] wheelFill, wheelOutline;
        private int wheelChoice;
        private Vector2 wheelPointer;
        private float buildAreaSize = 8f;
        private DirectorSelection pointedSelection, buildSelection;
        private DirectorBuildingArchive.Record archivedBuilding;
        private float archiveAreaSize, archiveAreaLimit, archiveFeedbackUntil;

        private bool IsQuickOpen => quickStage is QuickStage.Wheel or QuickStage.Prompt;
        private bool IsBuildPicking => quickStage == QuickStage.PickBuild;
        private bool HasQuickActivity => quickStage != QuickStage.Closed;
        private bool CanSelectBuild => buildWorld != null && canSelectBuild?.Invoke() == true;
        internal DirectorSelection VisibleSelection => IsBuildPicking ? pointedSelection : buildSelection;

        private void ToggleQuick()
        {
            bool director = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (director && !(quickStage == QuickStage.Prompt && quickMode == QuickCreateMode.Director))
            {
                Close();
                pointedSelection = buildSelection = null;
                if (quickMode != QuickCreateMode.Director) quickText = "";
                quickMode = QuickCreateMode.Director;
                SetQuickStage(QuickStage.Prompt);
                return;
            }
            if (HasQuickActivity)
            {
                CloseQuick();
                return;
            }
            Close();
            wheelChoice = 0;
            SetQuickStage(QuickStage.Wheel);
        }

        private void CloseQuick()
        {
            if (!HasQuickActivity) return;
            pointedSelection = buildSelection = null;
            archivedBuilding = null;
            SetQuickStage(QuickStage.Closed);
        }

        private void SetQuickStage(QuickStage stage)
        {
            bool wasModal = IsQuickOpen;
            bool modal = stage is QuickStage.Wheel or QuickStage.Prompt;
            if (modal && !wasModal)
            {
                quickSavedLock = Cursor.lockState;
                quickSavedCursor = Cursor.visible;
                quickSavedIme = Input.imeCompositionMode;
                Input.imeCompositionMode = IMECompositionMode.On;
            }
            else if (!modal && wasModal)
            {
                Input.imeCompositionMode = quickSavedIme;
                Cursor.lockState = quickSavedLock;
                Cursor.visible = quickSavedCursor;
            }
            quickStage = stage;
            if (stage == QuickStage.Wheel) wheelUsesMouse = true;
            lastCompositionFrame = -2;
            focusQuickField = stage == QuickStage.Prompt;
            quickFeedback = null;
            mosaic.Hide();
            HoldCursor();
        }

        private void ChooseWheel(int option)
        {
            var mode = (QuickCreateMode)option;
            if (mode == QuickCreateMode.Build && !CanSelectBuild)
            {
                notify("请等待岛屿加载完成。好友建造需要房主授权。");
                return;
            }
            if (mode != quickMode) quickText = "";
            quickMode = mode;
            wheelChoice = option;
            if (mode == QuickCreateMode.Build) EnterBuildPick();
            else SetQuickStage(QuickStage.Prompt);
        }

        private void EnterBuildPick()
        {
            pointedSelection = buildSelection = null;
            preferWhole = false;
            SetQuickStage(QuickStage.PickBuild);
        }

        private void BeginArchivedBuildPick(DirectorBuildingArchive.Record record)
        {
            if (!CanSelectBuild || placeBuilding == null || record == null) return;
            Close();
            archivedBuilding = record;
            var footprint = record.FoundationArea;
            float required = Mathf.Ceil(Mathf.Max(footprint.x, footprint.y) / 2f) * 2f;
            archiveAreaSize = Mathf.Clamp(required, 4f, 20f);
            archiveAreaLimit = Mathf.Max(20f, required + 4f);
            archiveFeedbackUntil = 0f;
            EnterBuildPick();
        }

        private void UpdateBuildPick()
        {
            if (!CanSelectBuild)
            {
                CloseQuick();
                return;
            }
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                escapeFrame = Time.frameCount;
                if (archivedBuilding != null)
                {
                    CloseQuick();
                    Open();
                }
                else
                {
                    pointedSelection = null;
                    SetQuickStage(QuickStage.Wheel);
                }
                return;
            }
            var archive = archivedBuilding;
            float areaSize = archive == null ? buildAreaSize : archiveAreaSize;
            if (Input.GetKeyDown(KeyCode.LeftBracket)) areaSize = Mathf.Max(4f, areaSize - 2f);
            if (Input.GetKeyDown(KeyCode.RightBracket))
                areaSize = Mathf.Min(archive == null ? 20f : archiveAreaLimit, areaSize + 2f);
            if (archive == null)
            {
                buildAreaSize = areaSize;
                if (Input.GetKeyDown(KeyCode.Tab)) preferWhole = !preferWhole;
            }
            else archiveAreaSize = areaSize;

            var pick = buildWorld.Pick(Player.LocalPlayer, areaSize);
            pointedSelection = pick;
            if (pick != null && !pick.IsGround)
            {
                var top = preferWhole ? null : buildWorld.SelectTop(pick);
                pointedSelection = top ?? (archive == null ? buildWorld.SelectWhole(pick) : null);
            }
            if (!Input.GetKeyDown(QuickShortcut)) return;
            if (archive != null)
            {
                quickFeedback = pointedSelection == null ? "请瞄准地面、水面或已有建筑的顶面。" : placeBuilding(archive, pointedSelection);
                if (quickFeedback == null) CloseQuick();
                else archiveFeedbackUntil = Time.unscaledTime + 7f;
                return;
            }
            if (pointedSelection == null)
            {
                notify("请瞄准地面、水面或已有建筑。");
                return;
            }
            buildSelection = pointedSelection;
            pointedSelection = null;
            SetQuickStage(QuickStage.Prompt);
        }

        private void DrawQuick()
        {
            panel ??= new CatchPanelSkin(GUI.skin);
            switch (quickStage)
            {
                case QuickStage.Wheel: DrawWheel(); break;
                case QuickStage.PickBuild: DrawBuildPick(); break;
                case QuickStage.Prompt: DrawQuickPrompt(); break;
            }
        }

        private void DrawWheel()
        {
            var e = Event.current;
            float diameter = Mathf.Min(Screen.width * .64f, Screen.height * .49f, 420f);
            var dial = new Rect((Screen.width - diameter) * .5f, (Screen.height - diameter) * .5f, diameter, diameter);
            int hit = CatchWheelGeometry.Hit(e.mousePosition, dial);
            if (e.type == EventType.KeyDown)
            {
                switch (e.keyCode)
                {
                    case KeyCode.Escape:
                        e.Use();
                        escapeFrame = Time.frameCount;
                        CloseQuick();
                        return;
                    case KeyCode.LeftArrow:
                    case KeyCode.RightArrow:
                        int step = e.keyCode == KeyCode.LeftArrow ? -1 : 1;
                        wheelChoice = ((wheelUsesMouse && hit >= 0 ? hit : wheelChoice) + step + CatchWheelGeometry.Count) % CatchWheelGeometry.Count;
                        wheelPointer = e.mousePosition;
                        wheelUsesMouse = false;
                        e.Use();
                        break;
                    case KeyCode.Alpha1:
                    case KeyCode.Alpha2:
                    case KeyCode.Alpha3:
                        int option = e.keyCode - KeyCode.Alpha1;
                        e.Use();
                        ChooseWheel(option);
                        return;
                    case KeyCode.Return:
                    case KeyCode.KeypadEnter:
                        e.Use();
                        ChooseWheel(wheelUsesMouse && hit >= 0 ? hit : wheelChoice);
                        return;
                }
            }
            if (e.type == EventType.MouseUp && e.button == 0 && hit >= 0)
            {
                e.Use();
                ChooseWheel(hit);
                return;
            }

            if (e.type != EventType.Repaint) return;
            if (diameter < 140f) { mosaic.Hide(); return; }
            if (wheelFill == null)
            {
                wheelFill = new Texture2D[CatchWheelGeometry.Count];
                wheelOutline = new Texture2D[CatchWheelGeometry.Count];
                for (int index = 0; index < CatchWheelGeometry.Count; index++)
                    (wheelFill[index], wheelOutline[index]) = MakeWheelTextures(index);
                wheelHeading = new GUIStyle(panel.Title) { alignment = TextAnchor.MiddleCenter, wordWrap = false };
                wheelHelp = new GUIStyle(panel.Muted) { alignment = TextAnchor.MiddleCenter, wordWrap = false };
            }
            if ((e.mousePosition - wheelPointer).sqrMagnitude > 1f) wheelUsesMouse = true;
            int highlighted = wheelUsesMouse && hit >= 0 ? hit : wheelChoice;
            bool hasMosaic = mosaic.ShowWheel(dial);
            bool canBuild = CanSelectBuild;
            wheelHeading.fontSize = Mathf.Clamp(Mathf.RoundToInt(diameter / 17f), 14, 23);
            wheelHelp.fontSize = Mathf.Clamp(Mathf.RoundToInt(diameter / 27f), 10, 14);
            for (int index = 0; index < CatchWheelGeometry.Count; index++)
            {
                var mode = (QuickCreateMode)index;
                DrawWheelSector(dial, index, highlighted == index, mode != QuickCreateMode.Build || canBuild, hasMosaic);
                string detail = mode switch
                {
                    QuickCreateMode.Creature => I18n.T("鱼与怪物", "Fish & Mobs"),
                    QuickCreateMode.Item => I18n.T("武器与装备", "Gear & Skins"),
                    _ => canBuild ? I18n.T("选择落点", "Pick Spot") : I18n.T("等待授权或加载", "Waiting")
                };
                DrawWheelLabel(dial, index, QuickModeLabel(mode), detail);
            }
            float hintWidth = Mathf.Min(Screen.width - 20f, 390f);
            var hint = new Rect(dial.center.x - hintWidth * .5f, dial.yMax + 7f, hintWidth, 30f);
            GUI.Box(hint, GUIContent.none, panel.Panel);
            GUI.Label(hint, I18n.T(
                "1–3 快选    ← → 切换    Enter 确认    Shift+F11 导演",
                "1–3 Pick    ← → Switch    Enter Confirm    Shift+F11 Director"), wheelHelp);
        }

        private static string QuickModeLabel(QuickCreateMode mode) => mode switch
        {
            QuickCreateMode.Creature => I18n.T("生物", "Creature"),
            QuickCreateMode.Item => I18n.T("道具", "Item"),
            QuickCreateMode.Build => I18n.T("建造", "Build"),
            _ => I18n.T("导演", "Director")
        };

        private void DrawWheelSector(Rect bounds, int index, bool selected, bool available, bool hasMosaic)
        {
            var uv = new Rect(0f, 0f, 1f, 1f);
            Color32 fill = hasMosaic ? CatchPanelSkin.GlassFill : CatchPanelSkin.PanelFill;
            if (!available) fill = new Color32(16, 16, 16, 179);
            else if (selected) fill = hasMosaic ? new Color32(57, 57, 57, 130) : new Color32(52, 52, 52, 198);
            Color32 line = available ? CatchPanelSkin.GlassOutline : new Color32(247, 247, 247, 132);
            if (available && selected) line.a = 255;
            var previous = GUI.color;
            try
            {
                GUI.color = fill;
                GUI.DrawTextureWithTexCoords(bounds, wheelFill[index], uv);
                GUI.color = line;
                GUI.DrawTextureWithTexCoords(bounds, wheelOutline[index], uv);
            }
            finally { GUI.color = previous; }
        }

        private void DrawWheelLabel(Rect dial, int index, string label, string detail)
        {
            Vector2 axis = CatchWheelGeometry.Axis(index);
            Vector2 center = dial.center + new Vector2(axis.x, -axis.y) * (dial.width * .31f);
            float width = dial.width * .43f;
            float labelHeight = wheelHeading.fontSize + 3f;
            float detailHeight = wheelHelp.fontSize + 3f;
            float x = center.x - width * .5f;
            float y = center.y - (labelHeight + detailHeight) * .5f;
            GUI.Label(new Rect(x, y, width, labelHeight), label, wheelHeading);
            GUI.Label(new Rect(x, y + labelHeight, width, detailHeight), detail, wheelHelp);
        }

        private static (Texture2D Fill, Texture2D Outline) MakeWheelTextures(int index)
        {
            const int size = 384;
            const float pixel = 2f / size, stroke = .0105f;
            Vector2 axis = CatchWheelGeometry.Axis(index);
            var fill = new Color32[size * size];
            var outline = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    var point = new Vector2((x + .5f) * pixel - 1f, (y + .5f) * pixel - 1f);
                    float margin = CatchWheelGeometry.Margin(point, axis);
                    float coverage = Mathf.Clamp01(.5f + margin / pixel);
                    float edge = coverage - Mathf.Clamp01(.5f + (margin - stroke) / pixel);
                    fill[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(coverage * 255f));
                    outline[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(edge * 255f));
                }

            Texture2D Create(string name, Color32[] pixels)
            {
                var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
                {
                    name = name, hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp
                };
                texture.SetPixels32(pixels);
                texture.Apply(false, true);
                return texture;
            }
            return (Create("GullSync F11 wheel fill", fill), Create("GullSync F11 wheel outline", outline));
        }

        private void DrawBuildPick()
        {
            float width = Mathf.Min(Screen.width - 32f, 562f);
            if (width < 100f) return;
            if (archivedBuilding != null) { DrawArchiveBuildPick(width); return; }
            var frame = new Rect((Screen.width - width) * .5f, Screen.height * .78f, width, 67f);
            GUI.Box(frame, GUIContent.none, panel.Panel);
            string subject = pointedSelection == null ? I18n.T("瞄准地面、水面或已有建筑", "Aim at ground, water, or a structure") : SelectionLabel(pointedSelection);
            string keys = pointedSelection == null ? I18n.T("Esc 返回", "Esc Back") :
                pointedSelection.IsGround ? I18n.T("[ / ] 调整选框    F11 选中 · 自动避让    Esc 返回", "[ / ] Resize    F11 Lock · Auto-fit    Esc Back") :
                I18n.T("Tab 切换整座 / 顶面    F11 选中    Esc 返回", "Tab Whole / Top    F11 Lock    Esc Back");
            GUI.Label(new Rect(frame.x + 13f, frame.y + 7f, width - 26f, 24f), subject, panel.Label);
            GUI.Label(new Rect(frame.x + 13f, frame.y + 34f, width - 26f, 24f), keys, panel.Muted);
        }

        private void DrawArchiveBuildPick(float width)
        {
            string target = pointedSelection == null ? I18n.T("瞄准地面、水面或已有建筑的顶面", "Aim at ground, water, or a flat roof") : SelectionLabel(pointedSelection);
            string keys = pointedSelection == null ? I18n.T("Esc 返回已有", "Esc Back to Library") :
                pointedSelection.IsGround ? I18n.T("[ / ] 调整选框    F11 放置 · 自动避让    Esc 返回已有", "[ / ] Resize    F11 Place · Auto-fit    Esc Back") :
                I18n.T("F11 建在这里    Esc 返回已有", "F11 Place Here    Esc Back");
            bool hasFeedback = quickFeedback != null && Time.unscaledTime < archiveFeedbackUntil;
            float height = hasFeedback ? 124f : 87f;
            var frame = new Rect((Screen.width - width) * .5f, Mathf.Min(Screen.height * .78f, Screen.height - height - 12f),
                width, height);
            GUI.Box(frame, GUIContent.none, panel.Panel);
            GUI.Label(new Rect(frame.x + 13f, frame.y + 6f, width - 26f, 23f), I18n.T($"建造「{archivedBuilding.Name}」", $"Place \"{archivedBuilding.Name}\""), panel.Label);
            GUI.Label(new Rect(frame.x + 13f, frame.y + 30f, width - 26f, 22f), target, panel.Label);
            GUI.Label(new Rect(frame.x + 13f, frame.y + 54f, width - 26f, 22f), keys, panel.Muted);
            if (hasFeedback)
                GUI.Label(new Rect(frame.x + 13f, frame.y + 78f, width - 26f, 38f), quickFeedback, panel.Status);
        }

        private static string SelectionLabel(DirectorSelection selection)
        {
            if (selection.IsGround)
                return I18n.T(
                    $"{(selection.IsWater ? "水面" : "地面")}落点 · {selection.Width:0.#} × {selection.Depth:0.#} 米",
                    $"{(selection.IsWater ? "Water" : "Ground")} · {selection.Width:0.#} × {selection.Depth:0.#} m");
            return selection.IsSurface
                ? I18n.T($"{selection.Name} · 顶面 {selection.Width:0.#} × {selection.Depth:0.#} 米", $"{selection.Name} · Top {selection.Width:0.#} × {selection.Depth:0.#} m")
                : selection.Name;
        }

        private void DrawQuickPrompt()
        {
            var currentEvent = Event.current;
            bool composing = !string.IsNullOrEmpty(Input.compositionString);
            if (composing) lastCompositionFrame = Time.frameCount;
            bool acceptKeys = currentEvent.type == EventType.KeyDown && !composing &&
                Time.frameCount > lastCompositionFrame + 1;
            bool confirm = acceptKeys && (currentEvent.keyCode == KeyCode.Return || currentEvent.keyCode == KeyCode.KeypadEnter);
            if (acceptKeys && currentEvent.keyCode == KeyCode.Escape)
            {
                currentEvent.Use();
                escapeFrame = Time.frameCount;
                CloseQuick();
                return;
            }
            if (confirm) currentEvent.Use();

            if (quickField == null)
            {
                quickField = new GUIStyle(panel.Field) { fontSize = 20 };
                quickField.normal.background = null;
                quickField.hover.background = null;
                quickField.active.background = null;
                quickField.focused.background = null;
            }

            float scale = Mathf.Clamp(Screen.height / 900f, 0.78f, 1.30f);
            float availableWidth = Screen.width / scale;
            float availableHeight = Screen.height / scale;
            float width = Mathf.Min(620f, availableWidth - 32f);
            const float height = 86f;
            if (width <= 32f || availableHeight < height)
            {
                mosaic.Hide();
                return;
            }
            var frame = new Rect((availableWidth - width) * .5f, (availableHeight - height) * .34f, width, height);
            bool hasMosaic = mosaic.Show(new Rect(frame.x * scale, frame.y * scale, frame.width * scale, frame.height * scale),
                CatchPanelSkin.PanelRadius * scale);
            var field = new Rect(frame.x + 9f, frame.yMax - 50f, frame.width - 18f, 48f);
            var previousMatrix = GUI.matrix;
            var previousSkin = GUI.skin;
            bool changeTarget = false;
            bool changeMode = false;
            try
            {
                GUI.matrix = previousMatrix * Matrix4x4.Scale(new Vector3(scale, scale, 1f));
                GUI.skin = panel.Skin;
                GUI.Box(frame, GUIContent.none, hasMosaic ? panel.MosaicPanel : panel.Panel);
                bool building = buildSelection != null;
                string heading = building ? I18n.T("建造 · ", "Build · ") + SelectionLabel(buildSelection) : QuickModeLabel(quickMode);
                GUI.Label(new Rect(frame.x + 17f, frame.y + 5f, frame.width - 113f, 30f), heading, panel.Label);
                var action = new Rect(frame.xMax - 90f, frame.y + 5f, 76f, 28f);
                if (building) changeTarget = GUI.Button(action, I18n.T("重选", "Repick"), panel.Secondary);
                else changeMode = GUI.Button(action, I18n.T("换类别", "Mode"), panel.Secondary);
                GUI.SetNextControlName(QuickFieldName);
                string draft = GUI.TextField(field, quickText, MaxTextLength, quickField);
                if (draft != quickText) quickFeedback = null;
                quickText = draft;
                if (quickFeedback != null)
                    GUI.Label(new Rect(frame.x + 9f, frame.yMax + 4f, frame.width - 18f, 28f), quickFeedback, panel.Status);
                if (currentEvent.type == EventType.Repaint)
                {
                    if (quickText.Length == 0 && !composing)
                        GUI.Label(new Rect(field.x + 9f, field.y, field.width - 18f, field.height),
                            quickMode switch
                            {
                                QuickCreateMode.Creature => I18n.T("描述想召唤的鱼或怪物", "Describe a fish or creature to summon"),
                                QuickCreateMode.Item => I18n.T("描述想生成的武器、鱼竿或道具", "Describe a weapon, rod, or prop skin"),
                                QuickCreateMode.Build => I18n.T("描述要在这里建造或修改什么", "Describe what to build or edit here"),
                                _ => I18n.T("输入玩法指令，如传送、单挑或换头套", "Enter a command (teleport, duel, head...)")
                            }, panel.Muted);
                    if (focusQuickField)
                    {
                        GUI.FocusControl(QuickFieldName);
                        focusQuickField = false;
                    }
                }
            }
            finally
            {
                GUI.skin = previousSkin;
                GUI.matrix = previousMatrix;
            }

            if (changeTarget) { EnterBuildPick(); return; }
            if (changeMode) { SetQuickStage(QuickStage.Wheel); return; }
            if (!confirm || string.IsNullOrWhiteSpace(quickText)) return;
            if (buildSelection != null && !buildWorld.IsCurrent(buildSelection))
            {
                quickFeedback = "目标已经变化。请选择「重选」。";
                return;
            }
            if (!SubmitQuick(quickText.Trim(), buildSelection, quickMode)) return;
            quickText = "";
            CloseQuick();
        }

        private void DisposeQuick()
        {
            CloseQuick();
            if (wheelFill != null)
                for (int index = 0; index < wheelFill.Length; index++)
                {
                    if (wheelFill[index]) Object.Destroy(wheelFill[index]);
                    if (wheelOutline[index]) Object.Destroy(wheelOutline[index]);
                }
            quickField = wheelHeading = wheelHelp = null;
        }
    }
}
