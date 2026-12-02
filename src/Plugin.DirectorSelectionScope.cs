using System;
using Newtonsoft.Json.Linq;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private DirectorSelection directorScopeTarget;
        private string directorScopeToken;
        private JObject directorScopePlan;
        private JObject directorScopeReceipt;
        private string directorScopeGuestMessage;
        private bool directorScopeArchiveSaved;

        private JObject BeginDirectorSelectionScope(DirectorSelection target)
        {
            EndDirectorSelectionScope();
            if (target == null || !directorWorld.IsCurrent(target)) return null;
            directorScopeTarget = target;
            directorScopeToken = Guid.NewGuid().ToString("N");
            var data = DescribeSelectionScope(target);
            data["token"] = directorScopeToken;
            return data;
        }

        private void EndDirectorSelectionScope()
        {
            directorScopeTarget = null;
            directorScopeToken = null;
            directorScopePlan = null;
            directorScopeReceipt = null;
            directorScopeGuestMessage = null;
            directorScopeArchiveSaved = false;
        }

        private static JObject DescribeSelectionScope(DirectorSelection target)
        {
            var data = new JObject
            {
                ["kind"] = target.Kind,
                ["width"] = target.Width,
                ["depth"] = target.Depth
            };
            if (target.StructureId != null)
            {
                data["id"] = target.StructureId;
                data["name"] = target.Name;
            }
            if (target.PartIndex is int part) data["part"] = part;
            if (target.IsWater) data["water"] = true;
            return data;
        }

        private bool TryExecuteDirectorSelectionTool(JObject request, out JObject response)
        {
            response = null;
            JToken scope = request["scope"];
            if (directorScopeTarget == null && scope == null) return false;
            if (directorScopeTarget == null || scope?.Type != JTokenType.String ||
                !string.Equals((string)scope, directorScopeToken, StringComparison.Ordinal))
            {
                response = Outcome(false, "本次场景请求的选区已失效或正在由另一条指令使用。", status: "selection_required");
                return true;
            }
            if (request["tool"]?.Type != JTokenType.String || !(request["args"] is JObject args))
            {
                response = Outcome(false, "选区工具参数不正确。", status: "invalid_scope");
                return true;
            }
            string name = (string)request["tool"];
            if (name is not ("inspect_selection" or "apply_scene"))
            {
                response = Outcome(false, "本次指令只能查看和编辑选区。", status: "outside_selection");
                return true;
            }
            if (directorScopeReceipt != null)
            {
                response = name == "apply_scene" && JToken.DeepEquals(args, directorScopePlan)
                    ? (JObject)directorScopeReceipt.DeepClone()
                    : Outcome(false, "本次选区操作已经完成。", status: "selection_applied");
                return true;
            }
            var target = directorScopeTarget;
            if (!directorWorld.IsCurrent(target))
            {
                response = Outcome(false, "选中的结构或落点已经变化，请重新选择。", status: "selection_stale");
                return true;
            }
            if (name == "inspect_selection")
            {
                response = InspectSelectionScope(target, args);
                return true;
            }
            if (IslandManager.IsLoading || directorDuel.Active)
            {
                response = Outcome(false, "岛屿加载或单挑期间不能修改场景。", status: "scene_unavailable");
                return true;
            }
            response = ApplySelectionScope(target, args);
            return true;
        }

        private JObject InspectSelectionScope(DirectorSelection target, JObject args)
        {
            var data = DescribeSelectionScope(target);
            if (target.IsGround) return Outcome(true, target.IsWater ? "已读取锁定的水面区域。" : "已读取锁定的地面区域。", data);

            var report = directorWorld.Inspect(target.StructureId);
            if (report["data"]?["structures"] is not JArray structures || structures.First is not JObject structure)
                return Outcome(false, "选中的结构已找不到，请重新选择。", status: "selection_stale");
            if (target.PartIndex is int part)
            {
                if (structure["parts"] is not JArray parts || part < 0 || part >= parts.Count)
                    return Outcome(false, "选中的顶面已找不到，请重新选择。", status: "selection_stale");
                data["surface"] = parts[part].DeepClone();
            }
            else
            {
                if (args["details"]?.Type != JTokenType.Boolean || !(bool)args["details"])
                    structure.Remove("parts");
                data["structure"] = structure;
            }
            return Outcome(true, "已读取锁定的结构。", data);
        }

        private JObject ApplySelectionScope(DirectorSelection target, JObject args)
        {
            var invalid = ReadDirectorSelectionPlan(target, args, out var operations, assignNewIdOnHost: !DirectorHost);
            if (invalid != null) return invalid;

            var result = DirectorHost ? ApplyDirectorWorld(operations, target) : SubmitGuestScenePlan(target, args, operations[0]);
            directorScopeArchiveSaved |= (bool?)result["archiveSaved"] == true;
            string status = (string)result["status"];
            if (status is "selection_too_small" or "selection_obstructed" or "selection_no_foundation")
                Logger.LogInfo($"F11 ground placement · {status} · {(string)result["message"]}");
            else
                result.Remove("data");
            if ((bool?)result["ok"] == true)
            {
                directorScopePlan = (JObject)args.DeepClone();
                directorScopeReceipt = (JObject)result.DeepClone();
            }
            return result;
        }

        private JObject ReadDirectorSelectionPlan(DirectorSelection target, JObject args, out DirectorWorldRecipe.Operation[] operations,
            bool assignNewIdOnHost = false)
        {
            if (!DirectorWorldRecipe.ReadPlan(args, out operations, out string failure))
                return Outcome(false, failure, status: "invalid_plan");
            if (operations.Length != 1)
                return Outcome(false, "本次指令只能提交一项选区操作。", status: "outside_selection");
            var operation = operations[0];
            bool occupied = !assignNewIdOnHost && directorWorld.ContainsStructure(operation.Id);
            if (target.IsGround)
            {
                if (operation.Spec == null || operation.Placement != "aim" || occupied)
                    return Outcome(false, "请使用新的 ID 在选定落点附近搭建新结构。", status: "outside_selection");
            }
            else if (target.IsSurface)
            {
                if (operation.Spec == null || operation.SupportId != target.StructureId || operation.SupportPart != target.PartIndex ||
                    occupied)
                    return Outcome(false, "只能在锁定的顶面上搭建新结构。要修改原结构，请先选择整座。", status: "outside_selection");
            }
            else if (operation.Id != target.StructureId || operation.SupportId != null)
                return Outcome(false, "只能修改或撤除锁定的结构。", status: "outside_selection");

            return null;
        }
    }
}
