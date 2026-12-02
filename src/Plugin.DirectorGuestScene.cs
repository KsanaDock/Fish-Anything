using System;
using Newtonsoft.Json.Linq;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private JObject SubmitGuestScenePlan(DirectorSelection target, JObject plan, DirectorWorldRecipe.Operation operation)
        {
            bool saved = false;
            if (operation.Spec != null)
            {
                operation.Spec.Name ??= target.IsGround || target.IsSurface ? operation.Id : directorWorld.StructureName(operation.Id) ?? operation.Id;
                saved = TryArchiveDirectorBuilding(operation.Spec);
            }

            var data = GuestSceneRequest(target);
            data["plan"] = plan.DeepClone();
            string scope = directorScopeToken;
            string error = SubmitGuestCreation("scene", data, completed: result => ReportGuestScene(result, saved, scope));
            var result = Outcome(error == null,
                error == null ? "已提交建造方案，等待房主放置。" : saved ? DirectorArchivedNotice + error : error,
                status: error == null ? "pending" : "rejected");
            result["archiveSaved"] = saved;
            return result;
        }

        private void ReportGuestScene(JObject result, bool saved = false, string scope = null)
        {
            string message = (string)result["message"];
            if ((bool)result["ok"])
            {
                if (!sceneSubscribed) message += " 按 F8 允许接收场景后可见。";
            }
            else if (saved) message = KeepDirectorArchiveNotice(message);

            if (scope != null && scope == directorScopeToken) directorScopeGuestMessage = message;
            Notify(message);
        }

        private JObject GuestSceneRequest(DirectorSelection target)
        {
            var selection = new JObject { ["kind"] = target.Kind };
            if (target.IsGround)
            {
                selection["anchor"] = new JArray(target.Anchor.x, target.Anchor.y, target.Anchor.z);
                selection["width"] = target.Width;
                selection["yaw"] = target.Yaw;
                selection["water"] = target.IsWater;
            }
            else
            {
                selection["id"] = target.StructureId;
                selection["fingerprint"] = directorWorld.StructureFingerprint(target.StructureId);
                if (target.PartIndex is int part) selection["part"] = part;
            }

            return new JObject
            {
                ["island"] = OnlineIslandManager.CurIsland,
                ["revision"] = peerSceneRevision,
                ["target"] = selection
            };
        }

        private JObject ApplyGuestScene(Player requester, JObject data)
        {
            if (!DirectorHost || !DirectorWorldCurrent() || IslandManager.IsLoading || directorDuel.Active)
                return Outcome(false, "当前房间无法放置建筑。请等岛屿加载或单挑结束后再试。");
            if (!ReadSceneInteger(data, "island", out int island) || island != OnlineIslandManager.CurIsland || sceneIsland != island ||
                data["target"] is not JObject target)
                return Outcome(false, "好友的建造选区已失效，请重新选择。");

            bool currentRevision = ReadSceneInteger(data, "revision", out int revision) && revision == sceneRevision;
            var selection = directorWorld.ResolveGuestSelection(requester, target, currentRevision);
            if (selection == null) return Outcome(false, "建造位置已变化或离得太远，请重新选择。", status: "selection_stale");

            JObject result;
            if (data["plan"] is JObject plan && data["saved"] == null)
            {
                var invalid = ReadDirectorSelectionPlan(selection, plan, out var operations, assignNewIdOnHost: true);
                if (invalid != null) return invalid;
                if (selection.IsGround || selection.IsSurface)
                {
                    // Generated names can repeat across contributors while the room IDs remain unique.
                    var operation = operations[0];
                    operation.Spec.Name ??= operation.Id;
                    operation.Id = operation.Spec.Id = "guest-" + Guid.NewGuid().ToString("N");
                }
                result = directorWorld.Apply(requester, operations, selection);
            }
            else if (data["saved"] is JObject saved && data["plan"] == null)
            {
                var snapshot = new JObject
                {
                    ["version"] = DirectorWorldRecipe.Version,
                    ["structures"] = new JArray(saved.DeepClone())
                };
                if (!DirectorWorldRecipe.ReadSnapshot(snapshot, out var structures)) return Outcome(false, "建筑存档无效。");
                result = directorWorld.PlaceArchived(requester, structures[0], selection);
            }
            else return Outcome(false, "建造方案无效。");

            if ((bool?)result["ok"] == true) CompleteDirectorBuild(result);
            result.Remove("data");
            return result;
        }
    }
}
