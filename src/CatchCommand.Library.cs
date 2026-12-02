using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace GullSync
{
    internal sealed partial class CatchCommand
    {
        private const int CreaturesLibrary = 0, PropsLibrary = 1, BuildingsLibrary = 2;
        private const string BuildingSearchField = "GullSync.BuildingSearch";
        private static readonly string[] LocalLibraryLabelsZh = { "生物", "道具", "建筑" };
        private static readonly string[] LocalLibraryLabelsEn = { "Creatures", "Items", "Buildings" };
        private static readonly string[] LocalLibraryLabelsWithoutBuildingsZh = { "生物", "道具" };
        private static readonly string[] LocalLibraryLabelsWithoutBuildingsEn = { "Creatures", "Items" };
        private static string[] LocalLibraryLabels => I18n.Choice(LocalLibraryLabelsZh, LocalLibraryLabelsEn);
        private static string[] LocalLibraryLabelsWithoutBuildings => I18n.Choice(LocalLibraryLabelsWithoutBuildingsZh, LocalLibraryLabelsWithoutBuildingsEn);
        private readonly Func<IReadOnlyList<DirectorBuildingArchive.Record>> readBuildings;
        private readonly Func<DirectorBuildingArchive.Record, DirectorSelection, string> placeBuilding;
        private IReadOnlyList<DirectorBuildingArchive.Record> buildingRecords = Array.Empty<DirectorBuildingArchive.Record>();
        private IReadOnlyList<DirectorBuildingArchive.Record> visibleBuildings = Array.Empty<DirectorBuildingArchive.Record>();
        private int localLibrary = PropsLibrary;
        private string buildingQuery = "";
        private bool focusBuildingField;
        private Vector2 buildingScroll;

        private bool ShowsBuildingLibrary => readBuildings != null && localLibrary == BuildingsLibrary;
        private bool ShowsCreatureLibrary => localLibrary == CreaturesLibrary;
        private bool ShowsPropLibrary => localLibrary == PropsLibrary;

        private void OpenLocalLibrary()
        {
            if (!ShowsBuildingLibrary)
            {
                StartLocalSearch("");
                return;
            }
            buildingRecords = readBuildings() ?? Array.Empty<DirectorBuildingArchive.Record>();
            FilterBuildings();
            focusBuildingField = true;
        }

        private void ChangeLocalLibrary(int selected)
        {
            localLibrary = selected;
            ClearSearch();
            text = "";
            feedback = "";
            focusField = !ShowsBuildingLibrary;
            OpenLocalLibrary();
        }

        private void UpdateBuildingSearch(string draft)
        {
            if (draft == buildingQuery) return;
            buildingQuery = draft;
            buildingScroll = Vector2.zero;
            FilterBuildings();
        }

        private void FilterBuildings()
        {
            string query = buildingQuery.Trim();
            visibleBuildings = query.Length == 0 ? buildingRecords : buildingRecords
                .Where(record => record.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        }

        private DirectorBuildingArchive.Record DrawBuildingLibrary(bool composing, EventType eventType, out string draft)
        {
            GUI.SetNextControlName(BuildingSearchField);
            draft = GUILayout.TextField(buildingQuery, MaxTextLength, panel.Field, GUILayout.Height(40));
            if (eventType == EventType.Repaint)
            {
                if (draft.Length == 0 && !composing)
                {
                    var field = GUILayoutUtility.GetLastRect();
                    GUI.Label(new Rect(field.x + 12, field.y, field.width - 24, field.height), I18n.T("搜索建筑名称", "Search saved buildings"), panel.Muted);
                }
                if (focusBuildingField)
                {
                    GUI.FocusControl(BuildingSearchField);
                    focusBuildingField = false;
                }
            }

            GUILayout.Space(6);
            bool canBuild = CanSelectBuild && placeBuilding != null;
            if (!canBuild) GUILayout.Label(I18n.T("请等待岛屿加载完成。好友建造需要房主授权。", "Wait for island to load. Guests need host co-create permission."), panel.Status);
            buildingScroll = GUILayout.BeginScrollView(buildingScroll, GUILayout.ExpandHeight(true));
            if (visibleBuildings.Count == 0)
                GUILayout.Label(buildingRecords.Count == 0
                    ? I18n.T("还没有已保存的建筑。用 F11 建造后会保存在这里。", "No saved buildings yet. Structures built via F11 appear here.")
                    : I18n.T("没有找到这个名字的建筑。", "No buildings matched that name."), panel.Muted);

            DirectorBuildingArchive.Record picked = null;
            bool enabled = GUI.enabled;
            foreach (var record in visibleBuildings)
            {
                GUILayout.BeginHorizontal(panel.Result);
                GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                GUILayout.Label(record.Name, panel.Label);
                var area = record.GroundArea;
                string size = FormattableString.Invariant($"{area.x:0.##} × {area.y:0.##} ") + I18n.T("米", "m");
                GUILayout.Label($"{size}  ·  {record.PartCount} {I18n.T("个部件", "parts")}  ·  {record.CreatedUtc.ToLocalTime():MM-dd HH:mm}", panel.Muted);
                GUILayout.EndVertical();

                GUI.enabled = enabled && canBuild;
                if (GUILayout.Button(I18n.T("选位置建造", "Place"), panel.Secondary, GUILayout.Width(117), GUILayout.Height(32))) picked = record;
                GUI.enabled = enabled;
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
            return picked;
        }
    }
}
