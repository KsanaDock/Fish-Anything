using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace GullSync
{
    internal enum CatchDelivery { Front, NextCatch, Flight }

    internal sealed partial class CatchCommand : IDisposable
    {
        private const string FieldName = "GullSync.CatchCommand";
        private const string SizeFieldName = "GullSync.CatchSize";
        private const int MaxTextLength = 128;
        private const int DefaultSizeMode = 1;
        private const int CustomSizeMode = 3;
        private const int GenerateMode = 0;
        private const int ArchiveSearchResults = 12;
        private const float GeneratedFallbackSize = 0.6f;
        private const string InvalidSizeMessage = CatchAppearance.SizeRangeMessage;
        private static string[] SourceLabels => I18n.Choice(new[] { "创建", "已有" }, new[] { "Create", "Library" });
        private static string[] DeliveryLabels => I18n.Choice(new[] { "从天而降", "下一杆钓出" }, new[] { "Sky Drop", "Next Catch" });
        private static string[] CreatureDeliveryLabels => I18n.Choice(new[] { "自动", "从天而降", "下一杆钓出", "在天上飞" }, new[] { "Auto", "Sky Drop", "Next Catch", "Flying" });
        private static string[] SizeLabels => I18n.Choice(new[] { "0.5×", "1×", "3×", "自定义" }, new[] { "0.5×", "1×", "3×", "Custom" });
        private static string[] CreationSizeLabels => I18n.Choice(new[] { "0.5×", "自动", "3×", "自定义" }, new[] { "0.5×", "Auto", "3×", "Custom" });
        private static readonly float[] SizeMultipliers = { 0.5f, 1f, 3f };
        private static readonly CatchBehavior?[] BehaviorChoices =
        {
            null, CatchBehavior.Prop, CatchBehavior.Food, CatchBehavior.Explosion, CatchBehavior.Dash, CatchBehavior.Bite,
            CatchBehavior.Fly
        };
        private static string[] BehaviorLabels => LabelsFor(BehaviorChoices);
        private static readonly CatchBehavior?[] PropBehaviorChoices =
            { null, CatchBehavior.Prop, CatchBehavior.Food, CatchBehavior.Explosion };
        private static string[] PropBehaviorLabels => LabelsFor(PropBehaviorChoices);
        private static readonly CatchBehavior?[] CreatureBehaviorChoices =
            { null, CatchBehavior.Fish, CatchBehavior.Dash, CatchBehavior.Bite };
        private static string[] CreatureBehaviorLabels => I18n.Choice(
            new[] { "自动", "普通鱼类", "滚动或冲撞", "跳扑攻击" },
            new[] { "Auto", "Fish", "Roll Chase", "Leap Bite" });
        internal const KeyCode Shortcut = KeyCode.F10;
        private static CatchCommand active;
        private static int escapeFrame = -1;
        private readonly Harmony inputs = new Harmony("com.ksanadock.howtofish.gullsync.catch-command");
        private readonly CatchLibrary library;
        private readonly CatchGeneratedArchive archive;
        private readonly CatchSemanticSearch semanticSearch = new CatchSemanticSearch();
        private readonly Func<string, bool, CancellationToken, Task<DirectorAsset>> generateAsset;
        private readonly Func<CatchLibrary.Entry, byte[], float, CatchBehavior, CatchDelivery, string> spawn;
        private readonly Func<bool> canGuestCreate;
        private readonly Action<string> notify;
        private readonly Func<string, DirectorSelection, QuickCreateMode, bool> direct;
        private readonly Action<CatchPanelSkin> drawDirectorSettings;
        private readonly Func<CatchPanelSkin, bool> drawNativePropOptions;
        private readonly Func<CatchLibrary.Entry, byte[], float, CatchBehavior, CatchDelivery, string> spawnNativeProp;
        private CatchPanelSkin panel;
        private bool useNativeSkin = true;
        private readonly CatchMosaicBackdrop mosaic = new CatchMosaicBackdrop();
        private CursorLockMode savedLock;
        private bool savedCursor, focusField;
        private CancellationTokenSource searchCancellation;
        private Task<IReadOnlyList<CatchGeneratedArchive.Record>> pendingArchiveSearch;
        private string searchQuery;
        private IReadOnlyList<CatchGeneratedArchive.Record> searchArchive = Array.Empty<CatchGeneratedArchive.Record>();
        private Task<CatchSemanticSearch.Reply> pendingSearch;
        private CancellationTokenSource modelCancellation;
        private Task<byte[]> pendingModel;
        private CatchLibrary.Entry pendingEntry;
        private float pendingSizeMeters;
        private CatchBehavior pendingBehavior;
        private CatchDelivery delivery, pendingDelivery;
        private CatchDelivery? localCreatureDelivery;
        private CancellationTokenSource generationCancellation;
        private Task<GenerationResult> pendingGeneration;
        private Player generationPlayer;
        private Server generationServer;
        private ulong generationLobby, generationHost;
        private CatchLibrary.Entry generatedEntry;
        private byte[] generatedModel;
        private CatchBehavior generatedBehavior;
        private bool generatedSaved;
        private bool placedGenerated, generatedCreature;
        private CatchBehavior? manualBehavior, localPropBehavior, localCreatureBehavior;
        private (CatchLibrary.Entry Entry, string Description, Texture2D Preview)[] suggestions =
            Array.Empty<(CatchLibrary.Entry, string, Texture2D)>();
        private Vector2 suggestionScroll, settingsScroll;
        private IMECompositionMode savedIme;
        private int lastCompositionFrame = -2;
        private string text = "", feedback = "";
        private int sourceMode;
        private int sizeMode = DefaultSizeMode;
        private string sizeText = "";
        private bool focusSizeField, showLocalOptions, fullOpen, showingDirectorSettings;
        internal bool IsOpen => fullOpen || IsQuickOpen;
        internal bool DrawsOverlay => fullOpen || HasQuickActivity;
        private CatchDelivery CreationDelivery => manualBehavior == CatchBehavior.Fly ||
            (generatedCreature && manualBehavior == null && generatedBehavior == CatchBehavior.Fly)
                ? CatchDelivery.Flight : delivery;
        private CatchDelivery LocalDelivery => ShowsCreatureLibrary ? localCreatureDelivery ?? CatchDelivery.Front : delivery;
        private CatchBehavior? LocalBehavior => ShowsCreatureLibrary ? localCreatureBehavior : localPropBehavior;
        private bool UsesNativeSkin => sourceMode != GenerateMode && ShowsPropLibrary && useNativeSkin && spawnNativeProp != null;

        private readonly struct GenerationResult
        {
            internal readonly CatchLibrary.Entry Entry;
            internal readonly byte[] Model;
            internal readonly float SizeMeters;
            internal readonly CatchBehavior Behavior;
            internal readonly CatchDelivery Destination;
            internal readonly bool Saved;

            internal GenerationResult(CatchLibrary.Entry entry, byte[] model, float meters, CatchBehavior behavior,
                CatchDelivery destination, bool saved)
            {
                Entry = entry;
                Model = model;
                SizeMeters = meters;
                Behavior = behavior;
                Destination = destination;
                Saved = saved;
            }
        }

        internal CatchCommand(string libraryDirectory, Func<CatchLibrary.Entry, byte[], float, CatchBehavior, CatchDelivery, string> spawn,
            Action<string> notify, Func<string, bool, CancellationToken, Task<DirectorAsset>> generateAsset,
            string archiveDirectory = null, Func<string, DirectorSelection, QuickCreateMode, bool> direct = null,
            Action<CatchPanelSkin> drawDirectorSettings = null, DirectorWorld buildWorld = null, Func<bool> canSelectBuild = null,
            Func<IReadOnlyList<DirectorBuildingArchive.Record>> readBuildings = null,
            Func<DirectorBuildingArchive.Record, DirectorSelection, string> placeBuilding = null,
            Func<bool> canGuestCreate = null, Func<CatchPanelSkin, bool> drawNativePropOptions = null,
            Func<CatchLibrary.Entry, byte[], float, CatchBehavior, CatchDelivery, string> spawnNativeProp = null)
        {
            library = new CatchLibrary(libraryDirectory);
            archive = archiveDirectory == null ? new CatchGeneratedArchive() : new CatchGeneratedArchive(archiveDirectory);
            this.generateAsset = generateAsset ?? throw new ArgumentNullException(nameof(generateAsset));
            this.spawn = spawn ?? throw new ArgumentNullException(nameof(spawn));
            this.canGuestCreate = canGuestCreate;
            this.notify = notify ?? throw new ArgumentNullException(nameof(notify));
            this.direct = direct;
            this.drawDirectorSettings = drawDirectorSettings;
            this.drawNativePropOptions = drawNativePropOptions;
            this.spawnNativeProp = spawnNativeProp;
            this.buildWorld = buildWorld;
            this.canSelectBuild = canSelectBuild;
            this.readBuildings = readBuildings;
            this.placeBuilding = placeBuilding;
            var getter = AccessTools.PropertyGetter(typeof(Player), nameof(Player.BlockInputs));
            if (getter != null)
                inputs.Patch(getter, postfix: new HarmonyMethod(typeof(CatchCommand), nameof(BlockGameplayInput)));
            var pause = AccessTools.Method(typeof(PauseManager), "PauseInput");
            if (pause != null)
                inputs.Patch(pause, prefix: new HarmonyMethod(typeof(CatchCommand), nameof(AllowNativePause)));
            active = this;
        }

        private static void BlockGameplayInput(Player __instance, ref bool __result)
        {
            if (active?.IsOpen == true && __instance == Player.LocalPlayer) __result = true;
        }

        private static bool AllowNativePause() => active?.DrawsOverlay != true && escapeFrame != Time.frameCount;

        internal void Update(bool canOpen)
        {
            if ((pendingGeneration != null || generatedModel != null) && !GenerationStillInRoom())
            {
                CancelGeneration();
                feedback = "";
            }
            if (!canOpen)
            {
                CloseQuick();
                Close();
                return;
            }
            if (!Application.isFocused)
            {
                Close();
                if (IsQuickOpen) focusQuickField = true;
                return;
            }
            PollGeneration();
            if (IsOpen && !string.IsNullOrEmpty(Input.compositionString)) lastCompositionFrame = Time.frameCount;
            if (fullOpen)
            {
                PollSearch();
                PollModel();
            }
            if (Input.GetKeyDown(Shortcut))
            {
                if (fullOpen) Close();
                else Open();
            }
            else if (IsBuildPicking)
                UpdateBuildPick();
            else if (Input.GetKeyDown(QuickShortcut))
                ToggleQuick();
        }

        internal void Open()
        {
            if (fullOpen) return;
            CloseQuick();
            savedLock = Cursor.lockState;
            savedCursor = Cursor.visible;
            savedIme = Input.imeCompositionMode;
            Input.imeCompositionMode = IMECompositionMode.On;
            fullOpen = true;
            focusField = true;
            lastCompositionFrame = -2;
            if (pendingGeneration == null && generatedModel == null)
            {
                if (sourceMode != GenerateMode) feedback = "";
                sizeMode = DefaultSizeMode;
                sizeText = "";
            }
            focusSizeField = false;
            HoldCursor();
            if (sourceMode != GenerateMode) OpenLocalLibrary();
        }

        internal void HoldCursor()
        {
            if (!IsOpen || !Application.isFocused) return;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        internal void Close()
        {
            if (!fullOpen) return;
            fullOpen = false;
            showingDirectorSettings = false;
            mosaic.Hide();
            ClearSearch();
            Input.imeCompositionMode = savedIme;
            Cursor.lockState = savedLock;
            Cursor.visible = savedCursor;
        }

        internal void Draw()
        {
            if (HasQuickActivity) { DrawQuick(); return; }
            if (!fullOpen) return;
            var e = Event.current;
            bool composing = !string.IsNullOrEmpty(Input.compositionString);
            if (composing) lastCompositionFrame = Time.frameCount;
            bool acceptKeys = e.type == EventType.KeyDown && !composing && Time.frameCount > lastCompositionFrame + 1;
            bool confirm = acceptKeys &&
                (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter);
            bool escape = acceptKeys && e.keyCode == KeyCode.Escape;
            if (confirm || escape) e.Use();
            if (escape) escapeFrame = Time.frameCount;

            panel ??= new CatchPanelSkin(GUI.skin);
            float scale = Mathf.Clamp(Screen.height / 900f, 0.78f, 1.30f);
            float width = Mathf.Min(612, Screen.width / scale - 32);
            float availableHeight = Screen.height / scale;
            bool ai = sourceMode == GenerateMode;
            float contentHeight = ai ? (generatedEntry == null ? 384 : 428) : 546;
            if (sizeMode == CustomSizeMode && ai) contentHeight += 36;
            if (ai && CreationDelivery == CatchDelivery.NextCatch) contentHeight += 18;
            if (showingDirectorSettings) contentHeight = 494;
            float height = Mathf.Min(contentHeight, availableHeight - 32);
            var frame = new Rect((Screen.width / scale - width) * .5f,
                Mathf.Max(16, (availableHeight - height) * .38f), width, height);
            bool hasMosaic = mosaic.Show(new Rect(frame.x * scale, frame.y * scale, frame.width * scale, frame.height * scale),
                CatchPanelSkin.PanelRadius * scale);
            var previousMatrix = GUI.matrix;
            bool previouslyEnabled = GUI.enabled;
            var guiSkin = GUI.skin;
            bool close, toggleSettings, cancelJob = false, submit = false;
            bool buildingLibrary = !ai && ShowsBuildingLibrary;
            int selected = sourceMode;
            int selectedLibrary = localLibrary;
            bool nextNativeSkin = useNativeSkin;
            string draft = text;
            string buildingDraft = buildingQuery;
            DirectorBuildingArchive.Record pickedBuilding = null;
            CatchLibrary.Entry picked = null;
            try
            {
                GUI.matrix = previousMatrix * Matrix4x4.Scale(new Vector3(scale, scale, 1));
                GUI.skin = panel.Skin;
                GUILayout.BeginArea(frame, hasMosaic ? panel.MosaicPanel : panel.Panel);
                close = DrawHeading(out toggleSettings);
                if (showingDirectorSettings)
                {
                    settingsScroll = GUILayout.BeginScrollView(settingsScroll, GUILayout.ExpandHeight(true));
                    drawDirectorSettings(panel);
                    GUILayout.EndScrollView();
                }
                else
                {
                    GUI.enabled = previouslyEnabled && pendingGeneration == null;
                    selected = GUILayout.SelectionGrid(sourceMode, SourceLabels, SourceLabels.Length, panel.Tab, GUILayout.Height(38));
                    GUILayout.Space(6);
                    if (!ai)
                    {
                        var libraryLabels = readBuildings != null ? LocalLibraryLabels : LocalLibraryLabelsWithoutBuildings;
                        selectedLibrary = GUILayout.SelectionGrid(localLibrary, libraryLabels, libraryLabels.Length, panel.Choice,
                            GUILayout.Height(31));
                        GUILayout.Space(6);
                    }

                    if (buildingLibrary)
                    {
                        GUI.enabled = previouslyEnabled;
                        pickedBuilding = DrawBuildingLibrary(composing, e.type, out buildingDraft);
                    }
                    else
                    {
                        suggestionScroll = GUILayout.BeginScrollView(suggestionScroll, GUILayout.ExpandHeight(true));
                        draft = DrawPrompt(ai, composing, e.type);
                        GUI.enabled = previouslyEnabled;
                        if (!ai && ShowsPropLibrary && drawNativePropOptions != null)
                        {
                            GUI.enabled = previouslyEnabled && pendingModel == null;
                            nextNativeSkin = drawNativePropOptions(panel);
                            GUI.enabled = previouslyEnabled;
                        }
                        if (!UsesNativeSkin)
                        {
                            DrawDeliveryControls(ai);
                            if (ai || DrawLocalOptions())
                            {
                                DrawBehaviorControls(ai);
                                DrawSizeControls(e.type);
                            }
                        }
                        if (ai && generatedEntry != null)
                        {
                            GUILayout.Space(5);
                            var replayBehavior = BehaviorForDelivery(manualBehavior ?? generatedBehavior, CreationDelivery);
                            GUILayout.Label(generatedEntry.Name + "  /  " + CatchBehaviorInfo.Label(replayBehavior) +
                                "  /  " + FormatMeters(generatedEntry.DefaultSizeMeters) + "  /  " +
                                (generatedSaved ? "已保存" : "存档失败"), panel.Status);
                        }
                        picked = DrawResults(previouslyEnabled, width - panel.Panel.padding.horizontal - 24);
                        GUILayout.EndScrollView();
                        (submit, cancelJob) = DrawActions(ai, previouslyEnabled);
                    }
                }
                GUILayout.EndArea();
            }
            finally
            {
                GUI.skin = guiSkin;
                GUI.enabled = previouslyEnabled;
                GUI.matrix = previousMatrix;
            }

            if (escape || close) { Close(); return; }
            if (toggleSettings)
            {
                showingDirectorSettings = !showingDirectorSettings;
                settingsScroll = Vector2.zero;
                GUI.FocusControl(null);
                if (buildingLibrary) focusBuildingField = !showingDirectorSettings;
                else focusField = !showingDirectorSettings;
                return;
            }
            if (showingDirectorSettings) return;
            if (selected != sourceMode)
            {
                ChangeSource(selected);
                return;
            }
            if (selectedLibrary != localLibrary)
            {
                ChangeLocalLibrary(selectedLibrary);
                return;
            }
            if (nextNativeSkin != useNativeSkin)
            {
                useNativeSkin = nextNativeSkin;
                feedback = "";
                return;
            }
            if (buildingLibrary)
            {
                UpdateBuildingSearch(buildingDraft);
                if (pickedBuilding != null) BeginArchivedBuildPick(pickedBuilding);
                return;
            }
            if (draft != text)
            {
                text = draft;
                feedback = "";
                ClearSearch();
                CancelGeneration();
                if (!ai && string.IsNullOrWhiteSpace(text)) StartLocalSearch("");
            }
            if (cancelJob)
            {
                CancelGeneration();
                feedback = "已取消本次生成。";
            }
            else if (picked != null) Spawn(picked);
            else if (submit || confirm) Submit();
        }

        private bool DrawHeading(out bool toggleSettings)
        {
            GUILayout.BeginHorizontal();
            string title = showingDirectorSettings ? I18n.T("导演设置", "Director Settings")
                : sourceMode == GenerateMode ? I18n.T("召唤道具", "Fish Anything")
                : I18n.T("已有", "Saved ") + LocalLibraryLabels[localLibrary];
            GUILayout.Label(title, panel.Title, GUILayout.Height(33));
            GUILayout.FlexibleSpace();
            toggleSettings = drawDirectorSettings != null && GUILayout.Button(
                showingDirectorSettings ? I18n.T("返回", "Back") : I18n.T("导演设置", "Settings"),
                panel.Secondary, GUILayout.Width(96), GUILayout.Height(29));
            bool close = GUILayout.Button("[Esc]", panel.Key, GUILayout.Width(58), GUILayout.Height(29));
            GUILayout.EndHorizontal();
            GUILayout.Space(5);
            return close;
        }

        private void ChangeSource(int selected)
        {
            sourceMode = selected;
            feedback = "";
            ClearSearch();
            CancelGeneration();
            focusField = true;
            if (sourceMode == GenerateMode) return;
            sizeMode = DefaultSizeMode;
            sizeText = "";
            OpenLocalLibrary();
        }

        private string DrawPrompt(bool ai, bool composing, EventType eventType)
        {
            GUILayout.Label(ai ? I18n.T("描述要生成的道具", "Describe what to generate") : I18n.T("按名称或描述搜索", "Search by name or description"), panel.Label);
            GUI.SetNextControlName(FieldName);
            string draft = GUILayout.TextField(text, MaxTextLength, panel.Field, GUILayout.Height(40));
            if (eventType == EventType.Repaint)
            {
                if (string.IsNullOrEmpty(draft) && !composing)
                {
                    var field = GUILayoutUtility.GetLastRect();
                    GUI.Label(new Rect(field.x + 12, field.y, field.width - 24, field.height),
                        ai ? I18n.T("一棵会跳起来扑人的食人花", "A leaping piranha plant") : I18n.T("留空查看最近生成", "Leave blank to browse recent"), panel.Muted);
                }
                if (focusField)
                {
                    GUI.FocusControl(FieldName);
                    focusField = false;
                }
            }
            GUILayout.Space(6);
            return draft;
        }

        private bool DrawLocalOptions()
        {
            var selected = LocalDelivery == CatchDelivery.Flight ? CatchBehavior.Fly : LocalBehavior;
            string behavior = selected.HasValue ? CatchBehaviorInfo.Label(selected.Value) : I18n.T("自动", "Auto");
            string label = showLocalOptions ? I18n.T("收起召唤设置", "Hide Options") : I18n.T("召唤设置  ", "Options  ") + behavior + "  /  " + SizeLabels[sizeMode];
            bool expanded = showLocalOptions;
            if (GUILayout.Button(label, panel.Secondary, GUILayout.Height(29), GUILayout.ExpandWidth(false)))
                showLocalOptions = !showLocalOptions;
            GUILayout.Space(3);
            return expanded;
        }

        private void DrawDeliveryControls(bool ai)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(I18n.T("方式", "Mode"), panel.Label, GUILayout.Width(58));
            var current = ai ? CreationDelivery : LocalDelivery;
            if (ai && current == CatchDelivery.Flight)
                GUILayout.Label(I18n.T("在天上飞", "Flying"), panel.Label, GUILayout.Height(31));
            else
            {
                bool creatureLibrary = !ai && ShowsCreatureLibrary;
                var labels = creatureLibrary ? CreatureDeliveryLabels : DeliveryLabels;
                int index = creatureLibrary ? (localCreatureDelivery.HasValue ? (int)current + 1 : 0) : (int)current;
                bool enabled = GUI.enabled;
                GUI.enabled = enabled && pendingGeneration == null && pendingModel == null;
                int selected = GUILayout.SelectionGrid(index, labels, labels.Length,
                    panel.Choice, GUILayout.Height(31));
                GUI.enabled = enabled;
                if (selected != index)
                {
                    if (creatureLibrary)
                    {
                        localCreatureDelivery = selected == 0 ? null : (CatchDelivery)(selected - 1);
                        current = LocalDelivery;
                    }
                    else current = delivery = (CatchDelivery)selected;
                }
            }
            GUILayout.EndHorizontal();
            if (current == CatchDelivery.NextCatch)
                GUILayout.Label(!ai && ShowsCreatureLibrary
                    ? I18n.T("生物会按钓获队列顺序上钩。", "Creatures hook in queue order on your next catch.")
                    : I18n.T("道具会按钓获队列顺序上钩。", "Items hook in queue order on your next catch."), panel.Muted);
        }

        private (bool Submit, bool CancelJob) DrawActions(bool ai, bool enabled)
        {
            GUILayout.Space(6);
            if (feedback.Length != 0 && feedback != "最近生成") GUILayout.Label(feedback, panel.Status);
            GUILayout.BeginHorizontal();
            bool submit = false, cancelJob = false;
            if (pendingGeneration != null)
            {
                GUILayout.FlexibleSpace();
                cancelJob = GUILayout.Button(I18n.T("取消本次生成", "Cancel"), panel.Secondary, GUILayout.MinWidth(138), GUILayout.Height(34));
            }
            else
            {
                string action = string.IsNullOrWhiteSpace(text) ? I18n.T("最近生成", "Recent") : I18n.T("检索", "Search");
                if (ai && CreationDelivery == CatchDelivery.Flight)
                    action = generatedModel == null ? I18n.T("生成并飞行", "Generate & Fly") : I18n.T("让它飞起来", "Launch Flying");
                else if (ai && CreationDelivery == CatchDelivery.NextCatch)
                    action = generatedModel == null ? I18n.T("生成并加入钓获队列", "Generate for Next Catch") : I18n.T("加入钓获队列", "Queue Next Catch");
                else if (ai)
                    action = generatedModel == null ? I18n.T("生成并召唤", "Generate & Summon")
                        : placedGenerated ? I18n.T("再召唤一个", "Summon Another") : I18n.T("放置已生成的道具", "Place Generated");
                GUI.enabled = enabled && pendingArchiveSearch == null && pendingModel == null;
                GUILayout.FlexibleSpace();
                submit = GUILayout.Button(action, panel.Primary, GUILayout.MinWidth(144), GUILayout.Height(36));
                GUI.enabled = enabled;
            }
            GUILayout.EndHorizontal();
            return (submit, cancelJob);
        }

        private CatchLibrary.Entry DrawResults(bool enabled, float contentWidth)
        {
            if (suggestions.Length == 0) return null;
            GUILayout.Space(6);
            GUILayout.Label(feedback == "最近生成" ? I18n.T("最近生成", "Recent") : I18n.T("检索结果", "Results"), panel.Label);
            GUI.enabled = enabled && pendingModel == null;
            CatchLibrary.Entry picked = null;
            foreach (var suggestion in suggestions)
            {
                string caption = "<b>" + SafeMarkup(suggestion.Entry.Name) + "</b>";
                if (TryResolveSize(suggestion.Entry, out float meters))
                    caption += "  <color=#dddddd>" + meters.ToString("0.###", CultureInfo.InvariantCulture) + " 米</color>";
                if (!string.IsNullOrWhiteSpace(suggestion.Description))
                    caption += "\n<color=#dddddd>" + SafeMarkup(suggestion.Description) + "</color>";
                var content = new GUIContent(caption);
                float rowWidth = Mathf.Max(60, contentWidth - (suggestion.Preview ? 66 : 0));
                float rowHeight = Mathf.Max(59, panel.Result.CalcHeight(content, rowWidth) + 5);
                GUILayout.BeginHorizontal();
                if (suggestion.Preview)
                    GUILayout.Label(suggestion.Preview, GUILayout.Width(58), GUILayout.Height(52));
                if (GUILayout.Button(content, panel.Result, GUILayout.Height(rowHeight))) picked = suggestion.Entry;
                GUILayout.EndHorizontal();
            }
            GUI.enabled = enabled;
            return picked;
        }

        private static string SafeMarkup(string value) => value.Replace('<', '‹').Replace('>', '›');

        private static string[] LabelsFor(CatchBehavior?[] choices) =>
            choices.Select(choice => choice.HasValue ? CatchBehaviorInfo.Label(choice.Value) : I18n.T("自动", "Auto")).ToArray();

        private void DrawBehaviorControls(bool ai)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(I18n.T("行为", "AI"), panel.Label, GUILayout.Width(58));
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && pendingModel == null && pendingGeneration == null &&
                (ai || LocalDelivery != CatchDelivery.Flight);
            var labels = ai ? BehaviorLabels : ShowsCreatureLibrary ? CreatureBehaviorLabels : PropBehaviorLabels;
            var choices = ai ? BehaviorChoices : ShowsCreatureLibrary ? CreatureBehaviorChoices : PropBehaviorChoices;
            int current = Array.IndexOf(choices, ai ? manualBehavior : LocalBehavior);
            int selected = GUILayout.SelectionGrid(current, labels, 4, panel.Choice, GUILayout.Height(ai ? 62 : 31));
            if (selected != current && selected >= 0 && selected < labels.Length)
            {
                if (ai) manualBehavior = choices[selected];
                else if (ShowsCreatureLibrary) localCreatureBehavior = choices[selected];
                else localPropBehavior = choices[selected];
                if (feedback.StartsWith("召唤失败 · ", StringComparison.Ordinal)) feedback = "";
            }
            GUI.enabled = enabled;
            GUILayout.EndHorizontal();
        }

        private void DrawSizeControls(EventType eventType)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(I18n.T("尺寸", "Size"), panel.Label, GUILayout.Width(58));
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && pendingModel == null && pendingGeneration == null;
            var labels = sourceMode == GenerateMode ? CreationSizeLabels : SizeLabels;
            int selected = GUILayout.SelectionGrid(sizeMode, labels, labels.Length, panel.Choice, GUILayout.Height(31));
            if (selected != sizeMode)
            {
                sizeMode = selected;
                focusSizeField = sizeMode == CustomSizeMode;
                if (feedback == InvalidSizeMessage) feedback = "";
            }
            GUILayout.EndHorizontal();
            if (sizeMode == CustomSizeMode)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Space(58);
                GUI.SetNextControlName(SizeFieldName);
                string meters = GUILayout.TextField(sizeText, 12, panel.Field, GUILayout.Width(88), GUILayout.Height(32));
                if (meters != sizeText)
                {
                    sizeText = meters;
                    if (feedback == InvalidSizeMessage) feedback = "";
                }
                if (focusSizeField && eventType == EventType.Repaint)
                {
                    GUI.FocusControl(SizeFieldName);
                    focusSizeField = false;
                }
                GUILayout.Label(I18n.T("米（最长边）", "m (longest side)"), panel.Muted);
                GUILayout.EndHorizontal();
            }
            GUI.enabled = enabled;
        }

        private bool TryResolveSize(CatchLibrary.Entry entry, out float meters)
            => TryResolveSize(entry.DefaultSizeMeters, out meters);

        private bool TryResolveSize(float defaultMeters, out float meters)
        {
            if (sizeMode != CustomSizeMode)
            {
                meters = Mathf.Clamp(defaultMeters * SizeMultipliers[sizeMode],
                    CatchAppearance.MinSizeMeters, CatchAppearance.MaxSizeMeters);
                return true;
            }

            meters = 0f;
            string entered;
            try { entered = sizeText.Normalize(NormalizationForm.FormKC).Trim(); }
            catch (ArgumentException) { return false; }
            if (entered.EndsWith("米", StringComparison.Ordinal)) entered = entered.Substring(0, entered.Length - 1).TrimEnd();
            const NumberStyles style = NumberStyles.AllowDecimalPoint;
            return (float.TryParse(entered, style, CultureInfo.InvariantCulture, out meters) ||
                    float.TryParse(entered, style, CultureInfo.CurrentCulture, out meters)) && CatchAppearance.IsValidSize(meters);
        }

        private void Submit()
        {
            if (pendingArchiveSearch != null || pendingModel != null || pendingGeneration != null) return;
            if (sourceMode != GenerateMode)
            {
                StartLocalSearch(text.Trim());
                return;
            }
            if (generatedModel != null)
            {
                PlaceGenerated(CreationDelivery);
                return;
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                feedback = "请先输入道具名称或描述。";
                focusField = true;
                return;
            }
            StartGeneration();
        }

        private void StartLocalSearch(string query)
        {
            ClearSearch();
            searchQuery = query;
            feedback = ShowsCreatureLibrary ? "正在读取本地生物…" : "正在读取本地道具…";
            searchCancellation = new CancellationTokenSource();
            pendingArchiveSearch = Task.Run(archive.ReadAll, searchCancellation.Token);
        }

        private void StartGeneration()
        {
            string blocker = GenerationBlocker();
            if (blocker != null) { feedback = blocker; return; }
            float? manualMeters = null;
            float multiplier = 1f;
            if (sizeMode == CustomSizeMode)
            {
                if (!TryResolveSize(GeneratedFallbackSize, out float meters))
                {
                    feedback = InvalidSizeMessage;
                    focusSizeField = true;
                    return;
                }
                manualMeters = meters;
            }
            else multiplier = SizeMultipliers[sizeMode];
            BeginGeneration(text.Trim(), manualBehavior, manualMeters, multiplier, usePromptDelivery: false);
        }

        private bool SubmitQuick(string prompt, DirectorSelection selection, QuickCreateMode mode)
        {
            if (direct?.Invoke(prompt, selection, mode) == true) return true;
            quickFeedback = mode switch
            {
                QuickCreateMode.Build => "导演正在处理上一条指令，请稍后再按回车。",
                QuickCreateMode.Item => "暂时无法处理原版道具指令，请稍后再试。",
                QuickCreateMode.Creature => TryGenerateFromDirector(prompt, creatureOnly: true),
                _ => TryGenerateFromDirector(prompt)
            };
            return quickFeedback == null;
        }

        internal string TryGenerateFromDirector(string prompt, bool creatureOnly = false, CatchBehavior? creatureBehavior = null)
        {
            string blocker = GenerationBlocker();
            if (blocker != null) return blocker;
            if (creatureOnly && creatureBehavior.HasValue && !CatchBehaviorInfo.IsCreature(creatureBehavior.Value))
                return "生物行为可选普通鱼类、滚动或冲撞、跳扑攻击和飞行。";
            return BeginGeneration(prompt, creatureOnly ? creatureBehavior : null, null, 1f, usePromptDelivery: true,
                creatureOnly: creatureOnly) ? null : InvalidSizeMessage;
        }

        private string GenerationBlocker()
        {
            if (pendingGeneration != null) return "正在生成";
            if (!CatchSpawn.IsHost && canGuestCreate?.Invoke() != true)
                return "请让房主在 F8 开启好友共创。";
            return null;
        }

        private bool BeginGeneration(string prompt, CatchBehavior? behavior, float? manualMeters, float multiplier,
            bool usePromptDelivery, bool creatureOnly = false)
        {
            float? requestedMeters = manualMeters.HasValue ? null : CatchPromptSize.Read(prompt);
            if (requestedMeters.HasValue && !CatchAppearance.IsValidSize(requestedMeters.Value))
            {
                if (usePromptDelivery) quickFeedback = InvalidSizeMessage;
                else feedback = InvalidSizeMessage;
                return false;
            }
            if (usePromptDelivery)
            {
                ClearSearch();
                CancelGeneration();
                sourceMode = GenerateMode;
                text = prompt;
                if (creatureOnly) manualBehavior = null;
            }
            generatedCreature = creatureOnly;
            generationPlayer = Player.LocalPlayer;
            generationLobby = SteamManager.CurrentLobbyID.m_SteamID;
            bool isHost = CatchSpawn.IsHost;
            generationServer = isHost ? Server.Instance : null;
            generationHost = isHost ? 0 : SteamMatchmaking.GetLobbyOwner(new CSteamID(generationLobby)).m_SteamID;
            generationCancellation = new CancellationTokenSource();
            var destination = usePromptDelivery ? delivery : CreationDelivery;
            pendingGeneration = GenerateAndArchive(prompt, behavior, manualMeters, requestedMeters, multiplier, destination, usePromptDelivery,
                creatureOnly, generationCancellation.Token);
            feedback = "正在生成";
            Close();
            notify("正在生成");
            return true;
        }

        private async Task<GenerationResult> GenerateAndArchive(string prompt, CatchBehavior? behavior,
            float? manualMeters, float? requestedMeters, float multiplier, CatchDelivery destination,
            bool usePromptDelivery, bool creatureOnly, CancellationToken cancel)
        {
            var reply = await generateAsset(prompt, creatureOnly, cancel).ConfigureAwait(false);
            string name = reply.Name?.Trim();
            if (!CatchLibrary.ValidName(name)) name = creatureOnly ? "生物" : "AI 道具";
            float baseMeters = requestedMeters ?? reply.SizeMeters ?? GeneratedFallbackSize;
            float meters = manualMeters ?? Math.Clamp(baseMeters * multiplier, CatchAppearance.MinSizeMeters, CatchAppearance.MaxSizeMeters);
            CatchBehavior selectedBehavior = behavior ?? reply.Behavior;
            if (creatureOnly && !CatchBehaviorInfo.IsCreature(selectedBehavior)) selectedBehavior = CatchBehavior.Fish;
            if (usePromptDelivery)
                destination = reply.Delivery ?? ((creatureOnly ? selectedBehavior : reply.Behavior) == CatchBehavior.Fly
                    ? CatchDelivery.Flight : destination);
            CatchBehavior effectiveBehavior = BehaviorForDelivery(selectedBehavior, destination);
            if (creatureOnly && !CatchBehaviorInfo.IsCreature(effectiveBehavior)) effectiveBehavior = CatchBehavior.Fish;
            var entry = new CatchLibrary.Entry("generated", name, null, Array.Empty<string>(), baseMeters,
                creatureOnly ? effectiveBehavior : reply.Behavior);
            bool saved = false;
            try
            {
                archive.Save(name, prompt, effectiveBehavior, meters, reply.Model);
                saved = true;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
            {
                // A local archive failure should not discard a model that has finished generating.
            }
            return new GenerationResult(entry, reply.Model, meters, effectiveBehavior, destination, saved);
        }

        private bool GenerationStillInRoom()
        {
            if (!generationPlayer || generationPlayer != Player.LocalPlayer ||
                generationLobby != SteamManager.CurrentLobbyID.m_SteamID) return false;
            if (generationHost == 0)
                return CatchSpawn.IsHost && generationServer && generationServer == Server.Instance;
            return canGuestCreate?.Invoke() == true &&
                SteamMatchmaking.GetLobbyOwner(new CSteamID(generationLobby)).m_SteamID == generationHost;
        }

        private void PollGeneration()
        {
            if (pendingGeneration == null || !pendingGeneration.IsCompleted) return;
            if (!GenerationStillInRoom()) { CancelGeneration(); return; }
            var finished = pendingGeneration;
            pendingGeneration = null;
            generationCancellation.Dispose();
            generationCancellation = null;
            try
            {
                var result = finished.GetAwaiter().GetResult();
                generatedEntry = result.Entry;
                generatedModel = result.Model;
                generatedBehavior = result.Entry.DefaultBehavior;
                generatedSaved = result.Saved;
                DeliverGenerated(result.SizeMeters, result.Behavior, result.Destination);
            }
            catch (Exception error)
            {
                feedback = error is OperationCanceledException ? "生成超时，请再试一次。" : error.GetBaseException().Message;
                notify(feedback);
            }
        }

        private void PlaceGenerated(CatchDelivery destination)
        {
            if (!GenerationStillInRoom()) { CancelGeneration(); return; }
            if (!TryResolveSize(generatedEntry, out float meters))
            {
                feedback = InvalidSizeMessage;
                focusSizeField = true;
                return;
            }
            DeliverGenerated(meters, manualBehavior ?? generatedBehavior, destination);
        }

        private void DeliverGenerated(float meters, CatchBehavior behavior, CatchDelivery destination)
        {
            if (CompleteSpawn(generatedEntry, generatedModel, meters, behavior, destination, keepDraft: true))
                placedGenerated = CatchSpawn.IsHost;
            else if (!IsOpen) notify(generatedSaved ? $"模型已保存 · 按 F10 再试，或从「已有 → {(generatedCreature ? "生物" : "道具")}」找回"
                : "模型已生成 · 本地保存失败 · 按 F10 重试");
        }

        private void CancelGeneration()
        {
            generationCancellation?.Cancel();
            generationCancellation?.Dispose();
            generationCancellation = null;
            _ = pendingGeneration?.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            pendingGeneration = null;
            generatedEntry = null;
            generatedModel = null;
            generatedSaved = false;
            placedGenerated = generatedCreature = false;
            generationPlayer = null;
            generationServer = null;
            generationLobby = generationHost = 0;
        }

        private void PollArchiveSearch()
        {
            if (pendingArchiveSearch == null || !pendingArchiveSearch.IsCompleted) return;
            var finished = pendingArchiveSearch;
            pendingArchiveSearch = null;
            bool creatureLibrary = ShowsCreatureLibrary;
            try
            {
                searchArchive = finished.GetAwaiter().GetResult().Where(record =>
                    CatchBehaviorInfo.IsCreature(record.Behavior) == creatureLibrary).ToArray();
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                searchArchive = Array.Empty<CatchGeneratedArchive.Record>();
                feedback = "暂时无法读取生成档案。";
            }

            if (searchQuery.Length == 0)
            {
                suggestions = searchArchive.Select(ArchivedSuggestion).ToArray();
                FinishSearch();
                if (suggestions.Length != 0) feedback = "最近生成";
                else if (feedback is "正在读取本地道具…" or "正在读取本地生物…")
                    feedback = creatureLibrary ? "F11 生成的生物会保存在这里。" : "生成的道具会保存在这里。";
                return;
            }

            var matches = CatchLibrary.MatchGenerated(searchArchive, searchQuery, ArchiveSearchResults);
            if (creatureLibrary)
            {
                suggestions = matches.Select(match => ArchivedSuggestion(match.Record)).ToArray();
                FinishSearch();
                feedback = suggestions.Length > 0 ? "请选择一个生物。" : "没有找到这个生物。";
                return;
            }
            var direct = library.MatchDirect(searchQuery);
            bool exactArchive = matches.Any(match => match.Score == CatchLibrary.ExactArchiveScore);
            if (direct != null && !exactArchive)
            {
                FinishSearch();
                Spawn(direct);
                return;
            }

            suggestions = matches.Select(match => ArchivedSuggestion(match.Record)).ToArray();
            if (exactArchive)
            {
                if (direct != null) suggestions = suggestions.Append((direct, "内置道具", LoadPreview(direct, null))).ToArray();
                FinishSearch();
                feedback = "请选择一个道具。";
                return;
            }
            if (semanticSearch.Available)
            {
                feedback = suggestions.Length > 0 ? "已找到本地模型，正在匹配更多结果…" : "正在本机搜索道具…";
                pendingSearch = semanticSearch.Search(searchQuery, searchCancellation.Token);
                return;
            }

            var entry = library.Match(searchQuery, out bool ambiguous);
            FinishSearch();
            if (suggestions.Length == 0 && entry != null) { Spawn(entry); return; }
            if (entry != null) suggestions = suggestions.Append((entry, "内置道具", LoadPreview(entry, null))).ToArray();
            feedback = suggestions.Length > 0 ? "请选择一个道具。" : ambiguous ? "匹配到多个道具，请输入一个名称。"
                : "没有找到道具。可换个说法，或安装 GullSync 语义搜索包。";
        }

        private static (CatchLibrary.Entry Entry, string Description, Texture2D Preview) ArchivedSuggestion(CatchGeneratedArchive.Record record)
        {
            string date = record.CreatedUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            return (record.Entry, "已保存 · " + CatchBehaviorInfo.Label(record.Behavior) + " · " + date + "\n" + record.Prompt, null);
        }

        private void FinishSearch()
        {
            searchCancellation?.Dispose();
            searchCancellation = null;
        }

        private void PollSearch()
        {
            PollArchiveSearch();
            if (pendingSearch == null || !pendingSearch.IsCompleted) return;
            var finished = pendingSearch;
            pendingSearch = null;
            FinishSearch();
            try
            {
                var reply = finished.GetAwaiter().GetResult();
                var shown = new HashSet<string>(suggestions.Select(suggestion => suggestion.Entry.Id), StringComparer.Ordinal);
                foreach (var result in reply?.Results ?? Array.Empty<CatchSemanticSearch.Match>())
                {
                    if (result?.Id == null || !shown.Add(result.Id)) continue;
                    var saved = searchArchive.FirstOrDefault(record => record.Entry.Id == result.Id);
                    if (saved != null) suggestions = suggestions.Append(ArchivedSuggestion(saved)).ToArray();
                    else
                    {
                        var entry = library.FindSearchResult(result.Id, result.Name);
                        if (entry != null) suggestions = suggestions.Append((entry, result.Description, LoadPreview(entry, result.Preview))).ToArray();
                    }
                }
                feedback = suggestions.Length != 0 ? "请选择一个道具。" : "没有找到合适的道具，换个说法试试。";
            }
            catch (Exception error)
            {
                feedback = suggestions.Length > 0 ? "请选择一个道具。"
                    : error is OperationCanceledException ? "本机搜索超时，请再试一次。" : error.GetBaseException().Message;
            }
        }

        private static Texture2D LoadPreview(CatchLibrary.Entry entry, byte[] preview)
        {
            Texture2D image = null;
            try
            {
                var bytes = (entry.HasLocalModel ? entry.ReadPreview() : null) ?? preview;
                if (bytes == null || bytes.Length < 4 || bytes.Length > CatchLibrary.Entry.MaxPreviewBytes) return null;
                image = new Texture2D(2, 2, TextureFormat.RGB24, false);
                if (image.LoadImage(bytes, markNonReadable: true)) return image;
            }
            catch (Exception) { }
            if (image) UnityEngine.Object.Destroy(image);
            return null;
        }

        private void ClearSearch()
        {
            if (searchCancellation != null)
            {
                searchCancellation.Cancel();
                searchCancellation.Dispose();
                searchCancellation = null;
                _ = pendingArchiveSearch?.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                pendingArchiveSearch = null;
                _ = pendingSearch?.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                pendingSearch = null;
            }
            searchArchive = Array.Empty<CatchGeneratedArchive.Record>();
            if (modelCancellation != null)
            {
                modelCancellation.Cancel();
                modelCancellation.Dispose();
                modelCancellation = null;
                _ = pendingModel?.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                pendingModel = null;
                pendingEntry = null;
            }
            foreach (var suggestion in suggestions)
                if (suggestion.Preview) UnityEngine.Object.Destroy(suggestion.Preview);
            suggestions = Array.Empty<(CatchLibrary.Entry, string, Texture2D)>();
            suggestionScroll = Vector2.zero;
        }

        private void Spawn(CatchLibrary.Entry entry)
        {
            if (pendingModel != null) return;
            float meters = entry.DefaultSizeMeters;
            if (!UsesNativeSkin && !TryResolveSize(entry, out meters))
            {
                feedback = InvalidSizeMessage;
                focusSizeField = true;
                return;
            }
            var destination = LocalDelivery;
            var behavior = LocalBehavior ?? entry.DefaultBehavior;
            if (ShowsCreatureLibrary)
            {
                if (behavior == CatchBehavior.Fly && !localCreatureDelivery.HasValue) destination = CatchDelivery.Flight;
                if (behavior == CatchBehavior.Fly && destination != CatchDelivery.Flight) behavior = CatchBehavior.Fish;
            }
            if (entry.HasLocalModel)
            {
                CompleteSpawn(entry, null, meters, behavior, destination);
                return;
            }
            feedback = "正在准备模型 · " + entry.Name;
            pendingEntry = entry;
            pendingSizeMeters = meters;
            pendingBehavior = behavior;
            pendingDelivery = destination;
            modelCancellation = new CancellationTokenSource();
            pendingModel = semanticSearch.LoadModel(entry.Id, modelCancellation.Token);
        }

        private void PollModel()
        {
            if (pendingModel == null || !pendingModel.IsCompleted) return;
            var finished = pendingModel;
            var entry = pendingEntry;
            float meters = pendingSizeMeters;
            var behavior = pendingBehavior;
            var destination = pendingDelivery;
            pendingModel = null;
            pendingEntry = null;
            modelCancellation.Dispose();
            modelCancellation = null;
            try { CompleteSpawn(entry, finished.GetAwaiter().GetResult(), meters, behavior, destination); }
            catch (Exception error)
            {
                feedback = error is OperationCanceledException ? "准备模型超时，可以再点一次。" : error.GetBaseException().Message;
            }
        }

        private bool CompleteSpawn(CatchLibrary.Entry entry, byte[] model, float meters, CatchBehavior behavior,
            CatchDelivery destination, bool keepDraft = false)
        {
            behavior = BehaviorForDelivery(behavior, destination);
            bool skin = !keepDraft && UsesNativeSkin;
            var place = skin ? spawnNativeProp : spawn;
            try { feedback = place(entry, model, meters, behavior, destination) ?? ""; }
            catch (Exception error) { feedback = (skin ? "换皮失败 · " : "召唤失败 · ") + error.GetBaseException().Message; }
            if (feedback.Length == 0)
            {
                if (!keepDraft) text = "";
                Close();
                string action = destination switch
                {
                    CatchDelivery.NextCatch => "已加入钓获队列",
                    CatchDelivery.Flight => "已起飞",
                    _ => "从上方落下"
                };
                notify(skin ? (CatchSpawn.IsHost ? "道具外观已更新" : "已提交换皮给房主") + " · " + entry.Name :
                    (CatchSpawn.IsHost ? action : "已提交给房主") + " · " + entry.Name + " · " + CatchBehaviorInfo.Label(behavior) +
                    " · " + FormatMeters(meters) + (keepDraft && !generatedSaved ? " · 本地保存失败" : ""));
                return true;
            }
            focusField = true;
            return false;
        }

        public void Dispose()
        {
            DisposeQuick();
            Close();
            mosaic.Dispose();
            panel?.Dispose();
            CancelGeneration();
            CancelDirectorAppearance();
            semanticSearch.Dispose();
            if (active != this) return;
            active = null;
            inputs.UnpatchSelf();
        }

        private static CatchBehavior BehaviorForDelivery(CatchBehavior behavior, CatchDelivery destination)
        {
            if (destination == CatchDelivery.Flight) return CatchBehavior.Fly;
            return behavior == CatchBehavior.Fly ? CatchBehavior.Prop : behavior;
        }

        private static string FormatMeters(float meters) => meters.ToString("0.###", CultureInfo.InvariantCulture) + I18n.T(" 米", " m");
    }
}
