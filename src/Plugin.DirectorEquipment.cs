using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private string directorEquipmentToken;
        private JObject directorEquipmentArgs, directorEquipmentReceipt;
        private string libraryEquipmentKey = "held";
        private int libraryEquipmentAction;
        private static readonly string[] LibraryEquipmentActionsZh = { "换皮", "独立放置" };
        private static readonly string[] LibraryEquipmentActionsEn = { "Reskin", "Spawn Prop" };
        private static string[] LibraryEquipmentActions => I18n.Choice(LibraryEquipmentActionsZh, LibraryEquipmentActionsEn);
        private (string Key, string Name)[] libraryEquipmentTargets;
        private float refreshEquipmentTargets;

        private JObject BeginDirectorEquipmentScope()
        {
            directorEquipmentToken = Guid.NewGuid().ToString("N");
            return new JObject { ["kind"] = "equipment", ["token"] = directorEquipmentToken };
        }

        private void EndDirectorEquipmentScope()
        {
            directorEquipmentToken = null;
            directorEquipmentArgs = directorEquipmentReceipt = null;
        }

        private JObject ExecuteDirectorEquipmentScope(JObject request)
        {
            if (!(DirectorHost || GuestCanCreate) || request["scope"]?.Type != JTokenType.String ||
                (string)request["scope"] != directorEquipmentToken || request["tool"]?.Type != JTokenType.String ||
                request["args"] is not JObject args)
                return Outcome(false, "这次道具换皮会话已失效，请重新打开 F11。");
            string name = (string)request["tool"];
            if (name == "search_equipment") return SearchDirectorEquipment(args);
            if (name != "skin_equipment") return Outcome(false, "道具模式只会查找原版道具并换皮。");
            if (directorEquipmentReceipt != null)
                return JToken.DeepEquals(args, directorEquipmentArgs) ? (JObject)directorEquipmentReceipt.DeepClone()
                    : Outcome(false, "这次换皮已经提交。");
            var result = QueueDirectorEquipment(args);
            if ((bool?)result["ok"] == true)
            {
                directorEquipmentArgs = (JObject)args.DeepClone();
                directorEquipmentReceipt = (JObject)result.DeepClone();
            }
            return result;
        }

        private JObject QueueDirectorEquipment(JObject args)
        {
            if (IslandManager.IsLoading || directorDuel.Active) return Outcome(false, "请等岛屿加载完成或单挑结束后再换皮。");
            string key = ReadToolString(args, "key", 64);
            string appearance = ReadToolString(args, "appearance", 96);
            if (args["spawn"]?.Type is not (null or JTokenType.Boolean)) return Outcome(false, "道具生成选项无效。");
            string problem = QueueDirectorNativeSkin(directorPlayer, key, appearance, (bool?)args["spawn"] == true);
            return problem == null ? Outcome(true, "已开始准备道具外观。", status: "pending") : Outcome(false, problem);
        }

        private JObject SearchDirectorEquipment(JObject args)
        {
            string query = ReadToolString(args, "query", 48, optional: true);
            int offset = (int)ReadToolNumber(args, "offset", 0, 0, 255);
            string category = query switch
            {
                "钓竿" or "钓鱼竿" or "鱼竿" or "rod" => "rod",
                "枪" or "枪械" or "武器" or "gun" => "weapon",
                "爆炸物" => "explosive",
                _ => null
            };
            query = query switch
            {
                "手枪" => "pistol", "霰弹枪" or "散弹枪" => "shotgun", "狙击枪" => "sniper",
                "步枪" => "rifle", "炸弹" or "炸药" => "bomb", _ => query
            };
            var matches = DirectorNativeSkinCatalog().Select(item => (item.Key, item.Name, Category: EquipmentCategory(item.Prefab)))
                .Where(item => category != null ? item.Category == category : query.Length == 0 ||
                    item.Key.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    item.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            var results = new JArray(matches.Skip(offset).Take(25).Select(item => new JObject
            {
                ["key"] = item.Key, ["name"] = item.Name, ["category"] = item.Category
            }));
            var data = new JObject { ["items"] = results };
            if (offset + results.Count < matches.Length) data["nextOffset"] = offset + results.Count;
            var held = directorPlayer && directorPlayer.Holding ? directorPlayer.Holding.HeldItem : null;
            string heldKey = DirectorNativeSkinKey(held);
            if (heldKey != null) data["held"] = new JObject { ["key"] = "held", ["nativeKey"] = heldKey, ["name"] = held.GetName() };
            return Outcome(true, "已读取可换皮的原版道具。", data);
        }

        private static string EquipmentCategory(Item prefab) => prefab switch
        {
            FishingRod => "rod", Explosive => "explosive", Weapon => "weapon", _ => "tool"
        };

        private bool DrawLibraryEquipment(CatchPanelSkin panel)
        {
            int selected = GUILayout.SelectionGrid(libraryEquipmentAction, LibraryEquipmentActions,
                LibraryEquipmentActions.Length, panel.Choice, GUILayout.Height(30));
            if (libraryEquipmentAction == 0)
            {
                if (libraryEquipmentTargets == null || Time.unscaledTime >= refreshEquipmentTargets)
                {
                    refreshEquipmentTargets = Time.unscaledTime + 2f;
                    libraryEquipmentTargets = new[] { ("held", I18n.T("手持道具", "Held Item")) }.Concat(DirectorNativeSkinCatalog().Select(item => (item.Key, item.Name))).ToArray();
                }
                int current = Array.FindIndex(libraryEquipmentTargets, item => item.Key == libraryEquipmentKey);
                if (current < 0) current = 0;
                int count = libraryEquipmentTargets.Length;
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("‹", panel.Secondary, GUILayout.Width(36), GUILayout.Height(30))) current = (current + count - 1) % count;
                string targetName = libraryEquipmentTargets[current].Key == "held" ? I18n.T("手持道具", "Held Item") : libraryEquipmentTargets[current].Name;
                GUILayout.Label(I18n.T("换皮目标 · ", "Target · ") + targetName, panel.Label, GUILayout.ExpandWidth(true));
                if (GUILayout.Button("›", panel.Secondary, GUILayout.Width(36), GUILayout.Height(30))) current = (current + 1) % count;
                GUILayout.EndHorizontal();
                libraryEquipmentKey = libraryEquipmentTargets[current].Key;
            }
            libraryEquipmentAction = selected;
            return selected == 0;
        }

        private string ApplyLibraryEquipment(CatchLibrary.Entry entry, byte[] model, float size, CatchBehavior behavior, CatchDelivery delivery)
        {
            if (!DirectorWorldCurrent() || !(DirectorHost || GuestCanCreate)) return "好友换皮需要房主在 F8 开启共创。";
            if (IslandManager.IsLoading || directorDuel.Active) return "请等岛屿加载完成或单挑结束后再换皮。";
            return ApplyDirectorNativeSkin(directorPlayer, libraryEquipmentKey, entry.Name, model ?? entry.ReadModel(),
                spawn: libraryEquipmentKey != "held");
        }
    }
}
