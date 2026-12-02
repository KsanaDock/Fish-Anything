using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorToolBridge;
using static GullSync.DirectorWorldRecipe;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal sealed partial class DirectorWorld : IDisposable
    {
        private const int InspectionPageSize = 20;
        private static readonly float[] Distances = { 4, 7, 11, 16, 23, 32, 44 };
        private static readonly float[] Bearings = { 0, -30, 30, -60, 60, -100, 100, -145, 145, 180 };
        private static readonly float[] LiftHeights = { .24f, .44f, .74f, .94f };
        private static readonly float[] SupportWidths = { 1f, .42f, .18f };
        private readonly Collider[] overlaps = new Collider[96];
        private RaycastHit[] selectionHits = new RaycastHit[32];
        private object selectionEpoch = new object();
        private Dictionary<string, BuiltStructure> world = new Dictionary<string, BuiltStructure>(StringComparer.Ordinal);
        private Mesh rampCollider;
        private JObject snapshot;
        private bool snapshotDirty;

        internal JObject Snapshot
        {
            get
            {
                if (!snapshotDirty) return snapshot;
                snapshot = Pack(world.Values.Select(entry => entry.Spec));
                snapshotDirty = false;
                return snapshot;
            }
        }

        internal bool ContainsStructure(string id) => id != null && world.ContainsKey(id);
        internal string StructureName(string id) => id != null && world.TryGetValue(id, out var entry) ? entry.Spec.Name : null;

        internal DirectorSelection Pick(Player player, float groundSize = 8f)
        {
            if (!player || !player.Transform || !player.Camera || IslandManager.IsLoading) return null;
            Camera camera = player.Camera.Cam;
            if (!camera || !camera.isActiveAndEnabled ||
                (player.CurCam && player.CurCam != camera && player.CurCam.isActiveAndEnabled)) return null;
            if (!ThirdPersonPreview.TryGetRenderedAim(player, out Ray ray))
                ray = camera.ViewportPointToRay(new Vector3(.5f, .5f));

            int count;
            do
            {
                count = Physics.RaycastNonAlloc(ray, selectionHits, 100f,
                    camera.cullingMask & Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                if (count < selectionHits.Length) break;
                if (selectionHits.Length >= 256) return null;
                Array.Resize(ref selectionHits, selectionHits.Length * 2);
            } while (true);

            RaycastHit nearest = default;
            float distance = float.PositiveInfinity;
            for (int i = 0; i < count; ++i)
            {
                var hit = selectionHits[i];
                if (hit.distance >= distance || !hit.collider || hit.collider.transform.IsChildOf(player.transform)) continue;
                nearest = hit;
                distance = hit.distance;
            }
            Vector3 forward = ray.direction;
            if (forward.x * forward.x + forward.z * forward.z < .001f) forward = player.Transform.forward;
            float yaw = Angle(Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg);
            float width = float.IsNaN(groundSize) ? 8f : Mathf.Clamp(groundSize, 3f, 220f);
            if (TryPickWater(ray, distance, width, yaw, out var water)) return water;
            if (!nearest.collider) return null;

            Transform part = nearest.collider.transform;
            foreach (var entry in world.Values)
            {
                if (!entry.Root || part.parent != entry.Root.transform) continue;
                int index = part.GetSiblingIndex();
                if (nearest.normal.y >= .8f && index < entry.Spec.Parts.Length && IsPlatform(entry.Spec.Parts[index]))
                    return Select(entry, index);
                return Select(entry, null);
            }

            if ((GameInfo.LevelLayer.value & (1 << nearest.collider.gameObject.layer)) == 0 ||
                !CanAnchorAt(nearest))
                return null;
            var anchor = new Vector3(Quantize(nearest.point.x), Quantize(nearest.point.y), Quantize(nearest.point.z));
            return new DirectorSelection(null, "这块地面", null, anchor, anchor + Vector3.up * .06f,
                new Vector3(width, .12f, width), yaw, selectionEpoch, nearest.collider);
        }

        internal DirectorSelection SelectWhole(DirectorSelection selection)
        {
            if (selection == null || selection.IsGround || !IsCurrent(selection)) return null;
            return Select(world[selection.Id], null);
        }

        internal DirectorSelection SelectTop(DirectorSelection selection)
        {
            if (selection == null || selection.IsGround || !IsCurrent(selection)) return null;
            if (selection.IsSurface) return selection;
            var entry = world[selection.Id];
            var platforms = entry.Spec.Parts.Select((part, index) => (part, index))
                .Where(item => IsPlatform(item.part)).ToArray();
            if (platforms.Length == 0) return null;
            float highest = platforms.Max(item => item.part.Base.y + item.part.Size.y);
            int best = platforms.Where(item => item.part.Base.y + item.part.Size.y >= highest - 1.25f)
                .OrderByDescending(item => item.part.Size.x * item.part.Size.z)
                .ThenByDescending(item => item.part.Base.y + item.part.Size.y).First().index;
            return Select(entry, best);
        }

        private static bool IsPlatform(Part part) =>
            part.Shape == "box" && part.Size.x >= 1f && part.Size.z >= 1f;

        internal bool IsCurrent(DirectorSelection selection)
        {
            if (selection == null || IslandManager.IsLoading) return false;
            if (!selection.IsGround)
                return world.TryGetValue(selection.Id, out var entry) && entry.Root &&
                    ReferenceEquals(entry, selection.Identity);
            if (!ReferenceEquals(selectionEpoch, selection.Identity)) return false;
            if (selection.IsWater) return IsValidWaterAnchor(selection);
            var ground = selection.GroundCollider;
            if (!ground || !ground.enabled ||
                !ground.gameObject.activeInHierarchy) return false;
            var ray = new Ray(selection.Anchor + Vector3.up * .24f, Vector3.down);
            return ground.Raycast(ray, out var hit, .48f) && CanAnchorAt(hit) &&
                Mathf.Abs(hit.point.y - selection.Anchor.y) <= .045f;
        }

        private static DirectorSelection Select(BuiltStructure entry, int? index)
        {
            var spec = entry.Spec;
            Quaternion rotation = Quaternion.Euler(0f, spec.Yaw, 0f);
            if (index.HasValue)
            {
                Part part = spec.Parts[index.Value];
                Vector3 bottom = spec.Anchor + rotation * part.Base;
                Vector3 center = bottom + Vector3.up * (part.Size.y / 2f);
                return new DirectorSelection(spec.Id, spec.Name, index, bottom + Vector3.up * part.Size.y,
                    center, part.Size, Angle(spec.Yaw + part.Yaw), entry);
            }
            Bounds bounds = entry.Mesh.bounds;
            return new DirectorSelection(spec.Id, spec.Name, null, spec.Anchor, spec.Anchor + rotation * bounds.center,
                bounds.size, spec.Yaw, entry);
        }

        internal JObject Inspect(string id = null, string query = "", int offset = 0)
        {
            if (!string.IsNullOrEmpty(id))
            {
                if (!world.TryGetValue(id, out var entry)) return Outcome(false, "当前场景中没有这个结构。", status: "not_found");
                return Outcome(true, "已读取当前结构。", Describe(new[] { entry.Spec }, true), "ready");
            }
            var matching = world.Values.Select(entry => entry.Spec).Where(spec => query.Length == 0 ||
                spec.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                spec.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            int matched = query.Length == 0 ? world.Count : matching.Count();
            var page = matching.OrderBy(spec => spec.Id, StringComparer.Ordinal).Skip(offset).Take(InspectionPageSize).ToArray();
            var data = Describe(page, false);
            data["matchedStructures"] = matched;
            if (page.Length > 0 && page.Length < matched - offset) data["nextOffset"] = offset + page.Length;
            return Outcome(true, world.Count == 0 ? "当前场景为空，可以添加结构。" : "已读取当前场景。", data,
                world.Count == 0 ? "empty" : "ready");
        }

        internal JObject Apply(Player requester, Operation[] operations, DirectorSelection selection)
        {
            if (!ReadyToBuild(requester))
                return Outcome(false, "请等角色和岛屿加载完成再搭建场景。");
            return ApplyOperations(requester, operations, selection);
        }

        internal JObject PlaceArchived(Player requester, Structure spec, DirectorSelection selection)
        {
            if (!ReadyToBuild(requester)) return Outcome(false, "请等角色和岛屿加载完成再搭建场景。");
            if (spec == null) return Outcome(false, "没有可用的建筑存档。");
            if (selection == null || (!selection.IsGround && !selection.IsSurface))
                return Outcome(false, "请选择开阔地面或建筑顶面。");

            string id;
            do { id = "saved-" + Guid.NewGuid().ToString("N"); } while (ContainsStructure(id));
            spec.Id = id;
            var operation = new Operation
            {
                Id = id,
                Spec = spec,
                Placement = selection.IsGround ? "aim" : FormattableString.Invariant($"top:{selection.StructureId}:{selection.PartIndex}"),
                SupportId = selection.IsSurface ? selection.StructureId : null,
                SupportPart = selection.PartIndex ?? -1
            };
            return ApplyOperations(requester, new[] { operation }, selection);
        }

        private static bool ReadyToBuild(Player requester) => requester && requester.Transform && !IslandManager.IsLoading;

        private JObject ApplyOperations(Player requester, Operation[] operations, DirectorSelection selection)
        {
            if (selection != null && !IsCurrent(selection)) return Outcome(false, "目标位置已变化，请重新选中后再试。");
            if (!TryLevelLayer(out int layer)) return Outcome(false, "当前游戏版本无法创建带行走碰撞的场景。");

            var changes = new HashSet<string>(operations.Select(op => op.Id), StringComparer.Ordinal);
            var oldRoots = new HashSet<GameObject>();
            var kept = world.Values.Where(entry => !changes.Contains(entry.Spec.Id)).Select(entry => entry.Spec).ToList();
            foreach (var operation in operations)
            {
                if (!world.TryGetValue(operation.Id, out var old))
                {
                    if (operation.Spec == null) return Outcome(false, $"找不到要撤下的结构 {operation.Id}。");
                    continue;
                }
                oldRoots.Add(old.Root);
                bool keepsGeometry = operation.Spec != null && old.Spec.Parts.All(part =>
                    operation.Spec.Parts.Any(other => part.SameGeometry(other)));
                if (!keepsGeometry && IsSupportingSomeone(old.Root, layer))
                    return Outcome(false, $"结构 {operation.Id} 上还有玩家。请先离开，或保留可站立的现有部件。");
            }

            var staged = new List<Structure>();
            float foundationHeight = 0f, placementShift = 0f;
            foreach (var operation in operations)
            {
                Structure spec = operation.Spec;
                if (spec == null) continue;
                if (world.TryGetValue(spec.Id, out var old))
                {
                    if (operation.SupportId != null)
                        return Outcome(false, $"结构 {spec.Id} 已存在。修改原结构时请保留原落点，新增顶台建筑时请使用新的结构 ID。");
                    spec.Name ??= old.Spec.Name;
                    spec.Anchor = old.Spec.Anchor;
                    spec.Yaw = old.Spec.Yaw;
                    if (!Fits(spec, oldRoots, staged, old.Spec, out _))
                        return Outcome(false, $"修改后的结构 {spec.Id} 会挡住地形、其他结构或玩家。");
                }
                else
                {
                    spec.Name ??= spec.Id;
                    if (selection?.IsGround == true)
                    {
                        if (operation.Placement != "aim")
                            return Outcome(false, "请在选定的落点使用 aim 放置。", status: "outside_selection");
                        int supportBudget = MaxParts - spec.Parts.Length;
                        var problem = AnchorSelectedGround(spec, selection, oldRoots, staged, supportBudget,
                            out foundationHeight, out placementShift);
                        if (problem != null) return problem;
                    }
                    else if (operation.SupportId != null)
                    {
                        if (!TryAnchorOnTop(spec, operation.SupportId, operation.SupportPart, changes, oldRoots, staged,
                            selection?.IsSurface == true, out foundationHeight, out string failure))
                            return Outcome(false, failure);
                    }
                    else if (!Locate(requester, spec, operation.Placement, oldRoots, staged))
                        return Outcome(false, operation.Placement == "aim" ? $"结构 {spec.Id} 无法放在准星附近。请瞄准开阔陆地。"
                            : $"附近找不到结构 {spec.Id} 的落点。请移动到空地，或缩小靠近地面的部件。");
                }
                staged.Add(spec);
            }

            kept.AddRange(staged);
            if (!Commit(kept, layer, out string commitFailure)) return Outcome(false, commitFailure);
            int placed = staged.Count;
            int removed = operations.Length - placed;
            string message = placed == 1 && removed == 0
                ? $"已搭建或更新「{staged[0].Name}」，{DescribeDirection(requester, staged[0].Anchor)}。"
                : $"已新增或更新 {placed} 个结构，撤下 {removed} 个。";
            if (selection != null)
            {
                if (selection.IsWater) message += "已放置在水面。";
                if (placementShift > .05f) message += $"已避开碰撞，平移约 {placementShift:0.#} 米。";
                if (foundationHeight > 0f) message += $"底座抬高 {foundationHeight:0.##} 米。";
                var result = Outcome(true, message);
                if (placementShift > .05f) result["placementShiftMeters"] = placementShift;
                if (foundationHeight > 0f) result["foundationHeight"] = foundationHeight;
                return result;
            }
            return Outcome(true, message + $"当前共 {world.Count} 个结构。",
                Describe(staged, false), world.Count == 0 ? "empty" : "ready");
        }

        private float TryRaiseOnSurface(Structure spec, Vector3 anchor, IReadOnlyList<Vector2> supportSizes,
            IReadOnlyList<float> heights, HashSet<GameObject> oldRoots, List<Structure> staged,
            ref (int Part, Collider Item) blockage)
        {
            var original = spec.Parts;
            Vector3 originalAnchor = spec.Anchor;
            spec.Anchor = anchor;
            foreach (float height in heights)
            {
                foreach (var size in supportSizes)
                {
                    if (!TryMakeRaisedFoundation(original, size.x, size.y, height, out var raised))
                        continue;
                    spec.Parts = raised;
                    if (Fits(spec, oldRoots, staged, null, out var failed)) return height;
                    if (failed.Part >= 0) blockage = failed;
                    // Narrowing the support only helps when the support itself intersects.
                    if (failed.Part < original.Length) break;
                }
            }
            spec.Parts = original;
            spec.Anchor = originalAnchor;
            return 0f;
        }

        internal bool TryApply(JObject snapshot, out string failure)
        {
            failure = null;
            if (snapshot == null) { Clear(); return true; }
            if (!ReadSnapshot(snapshot, out var specs)) { failure = "收到的场景规格无效。"; return false; }
            if (IslandManager.IsLoading || !TryLevelLayer(out int layer)) { failure = "游戏场景尚未就绪。"; return false; }
            return Commit(specs, layer, out failure);
        }

        private JObject Describe(IEnumerable<Structure> specs, bool includeParts) => new JObject
        {
            ["structures"] = new JArray(specs.Select(spec => spec.Describe(includeParts))),
            ["totalStructures"] = world.Count,
            ["limits"] = new JObject { ["maxPartsPerStructure"] = MaxParts }
        };

        private static string DescribeDirection(Player requester, Vector3 anchor)
        {
            Vector3 offset = anchor - requester.Transform.position;
            offset.y = 0;
            if (offset.sqrMagnitude < 2.25f) return "就在你附近";
            Transform camera = requester.CamObject;
            Vector3 facing = camera ? camera.forward : requester.Transform.forward;
            facing.y = 0;
            float angle = Vector3.SignedAngle(facing, offset, Vector3.up);
            string side = Mathf.Abs(angle) < 40 ? "前方" : Mathf.Abs(angle) > 140 ? "后方" : angle > 0 ? "右侧" : "左侧";
            return $"在你{side}约 {Mathf.RoundToInt(offset.magnitude)} 米";
        }

        private bool Locate(Player requester, Structure spec, string placement, HashSet<GameObject> oldRoots, List<Structure> staged)
        {
            Transform camera = requester.CamObject;
            Vector3 facing = camera ? camera.forward : requester.Transform.forward;
            facing.y = 0;
            if (facing.sqrMagnitude < .001f) facing = Vector3.forward;
            float yaw = Angle(Mathf.Atan2(facing.x, facing.z) * Mathf.Rad2Deg);
            if (placement == "aim")
            {
                if (!camera || !Physics.Raycast(camera.position, camera.forward, out var hit, 50,
                    GameInfo.LevelLayer.value, QueryTriggerInteraction.Ignore)) return false;
                return TryAnchor(spec, hit, yaw, oldRoots, staged);
            }

            foreach (float distance in Distances)
                foreach (float bearing in Bearings)
                {
                    var direction = Quaternion.Euler(0, yaw + bearing, 0) * Vector3.forward;
                    var probe = requester.Transform.position + direction * distance + Vector3.up * 14f;
                    if (!Physics.Raycast(probe, Vector3.down, out var ground, 30f, GameInfo.LevelLayer.value,
                        QueryTriggerInteraction.Ignore)) continue;
                    if (TryAnchor(spec, ground, yaw, oldRoots, staged)) return true;
                }
            return false;
        }

        private bool TryAnchorOnTop(Structure spec, string supportId, int index, HashSet<string> changes,
            HashSet<GameObject> oldRoots, List<Structure> staged, bool mayRaise, out float foundationHeight, out string failure)
        {
            foundationHeight = 0f;
            if (!world.TryGetValue(supportId, out var support))
            {
                failure = $"找不到可承托结构的 {supportId}。请先在单独一步搭好承托结构，再查看它的部件。";
                return false;
            }
            if (changes.Contains(supportId))
            {
                failure = $"当前方案也会改动承托结构 {supportId}。请先完成承托结构的变更，再把新建筑搭到上面。";
                return false;
            }
            if (index < 0 || index >= support.Spec.Parts.Length || support.Spec.Parts[index].Shape != "box")
            {
                failure = $"结构 {supportId} 的第 {index} 号部件没有可用于搭建的水平顶面。";
                return false;
            }

            Part floor = support.Spec.Parts[index];
            bool fitsBase = FitsBaseOnTop(spec.Parts, floor.Size);
            if (!fitsBase && (!mayRaise || !TryGroundFoundationArea(spec.Parts, out _)))
            {
                failure = FormattableString.Invariant($"新建筑的底部必须从 y=0 开始，并落在 {supportId} 的 {floor.Size.x:0.##}×{floor.Size.z:0.##} 米顶面内。请选择更宽的顶面或缩小底座。");
                return false;
            }

            Vector3 position = support.Spec.Anchor + Quaternion.Euler(0, support.Spec.Yaw, 0) * floor.Base + Vector3.up * floor.Size.y;
            if (Mathf.Abs(position.x) > 40000f || Mathf.Abs(position.y) > 2048f || Mathf.Abs(position.z) > 40000f)
            {
                failure = "选中的顶面超出可建造范围。";
                return false;
            }
            spec.Anchor = new Vector3(Quantize(position.x), Quantize(position.y), Quantize(position.z));
            spec.Yaw = Angle(support.Spec.Yaw + floor.Yaw);
            failure = null;
            if (fitsBase && Fits(spec, oldRoots, staged, null, out _)) return true;
            (int Part, Collider Item) blockage = (-1, null);
            if (!fitsBase)
            {
                var supports = SupportWidths.Where(size => size <= floor.Size.x && size <= floor.Size.z)
                    .Select(size => new Vector2(size, size)).ToArray();
                foundationHeight = TryRaiseOnSurface(spec, spec.Anchor, supports, LiftHeights, oldRoots, staged, ref blockage);
                if (foundationHeight > 0f) return true;
                if (blockage.Part < 0)
                {
                    failure = $"建筑的地基超出这处顶面，中心也无法加底座承托。请改选较大的顶面。";
                    return false;
                }
            }
            failure = $"建筑或底座会碰到顶台附近的护栏、其他结构或玩家。请改选位置，或让玩家先离开落点。";
            return false;
        }

        private bool TryAnchor(Structure spec, RaycastHit hit, float yaw, HashSet<GameObject> oldRoots, List<Structure> staged)
        {
            if (!CanAnchorAt(hit)) return false;
            var position = hit.point;
            spec.Anchor = new Vector3(Quantize(position.x), Quantize(position.y + .06f), Quantize(position.z));
            spec.Yaw = yaw;
            return Fits(spec, oldRoots, staged, null, out _);
        }

        private static bool CanAnchorAt(RaycastHit hit)
        {
            var point = hit.point;
            return hit.normal.y >= .4f && Mathf.Abs(point.x) <= 39999f && Mathf.Abs(point.y) <= 2047f &&
                Mathf.Abs(point.z) <= 39999f && (!TrySeaLevel(out float seaLevel) || point.y >= seaLevel - .02f);
        }

        private bool Fits(Structure spec, HashSet<GameObject> changing, List<Structure> staged, Structure previous,
            out (int Part, Collider Item) blockage)
        {
            blockage = (-1, null);
            Quaternion rotation = Quaternion.Euler(0, spec.Yaw, 0);
            int mask = GameInfo.LevelLayer.value | GameInfo.BoatLayer.value | GameInfo.PlayerLayers.value | GameInfo.NpcLayer.value;
            for (int index = 0; index < spec.Parts.Length; index++)
            {
                Part part = spec.Parts[index];
                if (previous != null && previous.Parts.Any(existing => existing.SameGeometry(part))) continue;
                Quaternion orientation = rotation * Quaternion.Euler(0, part.Yaw, 0);
                Vector3 origin = spec.Anchor + rotation * part.Base;
                if (ClearPart(origin, orientation, part, mask, changing, out var item)) continue;
                blockage = (index, item);
                return false;
            }

            if (staged.Count == 0) return true;
            Bounds bounds = WorldBounds(spec);
            bounds.Expand(-.05f);
            return staged.All(other => !WorldBounds(other).Intersects(bounds));
        }

        private bool ClearPart(Vector3 origin, Quaternion orientation, Part part, int mask, HashSet<GameObject> changing,
            out Collider blockingItem)
        {
            blockingItem = null;
            // Sample the sloped shape in sections so empty space over a ramp remains usable.
            int slices = part.Shape == "ramp" ? 4 : 1;
            float sliceDepth = part.Size.z / slices;
            for (int i = 0; i < slices; ++i)
            {
                float h = part.Size.y * (i + 1) / slices;
                var local = new Vector3(0, h / 2f, -part.Size.z / 2 + sliceDepth * (i + .5f));
                Vector3 half = new Vector3(Mathf.Max(.02f, part.Size.x / 2f - .035f),
                    Mathf.Max(.015f, h / 2f - .035f), Mathf.Max(.015f, sliceDepth / 2f - .02f));
                int count = Physics.OverlapBoxNonAlloc(origin + orientation * local, half, overlaps, orientation, mask,
                    QueryTriggerInteraction.Ignore);
                bool open = count < overlaps.Length;
                for (int j = 0; j < count; ++j)
                {
                    var item = overlaps[j];
                    if (item && !changing.Any(root => item.transform.IsChildOf(root.transform)))
                    {
                        open = false;
                        if (!blockingItem) blockingItem = item;
                    }
                    overlaps[j] = null;
                }
                if (!open) return false;
            }
            return true;
        }

        private static Bounds WorldBounds(Structure spec)
        {
            Quaternion rotation = Quaternion.Euler(0, spec.Yaw, 0);
            bool first = true;
            var bounds = new Bounds();
            foreach (Part part in spec.Parts)
            {
                Quaternion orientation = rotation * Quaternion.Euler(0, part.Yaw, 0);
                Vector3 origin = spec.Anchor + rotation * part.Base;
                foreach (Vector3 corner in BoxVertices)
                {
                    Vector3 point = origin + orientation * Vector3.Scale(corner, part.Size);
                    if (first) { bounds = new Bounds(point, Vector3.zero); first = false; }
                    else bounds.Encapsulate(point);
                }
            }
            return bounds;
        }

        private static bool IsSupportingSomeone(GameObject root, int layer)
        {
            foreach (Player player in PlayerManager.AlivePlayers)
            {
                if (!player) continue;
                Transform rig = player == Player.LocalPlayer ? player.Transform :
                    player.Other && player.Other.Transform ? player.Other.Transform : player.Transform;
                if (rig && Physics.Raycast(rig.position + Vector3.up * .55f, Vector3.down, out var hit, 3f,
                    1 << layer, QueryTriggerInteraction.Ignore) && hit.collider.transform.IsChildOf(root.transform)) return true;
            }
            return false;
        }

        private static bool TryLevelLayer(out int layer)
        {
            layer = LayerMask.NameToLayer("Level");
            return layer >= 0 && (GameInfo.LevelLayer.value & GameInfo.CanJumpOnLayers.value & (1 << layer)) != 0;
        }

        private bool Commit(IReadOnlyList<Structure> specs, int layer, out string failure, PartHit brokenPart = default)
        {
            var next = new Dictionary<string, BuiltStructure>(StringComparer.Ordinal);
            var created = new List<BuiltStructure>();
            var retired = new List<BuiltStructure>();
            bool deferSnapshot = brokenPart.Owner != null;
            JObject nextSnapshot = deferSnapshot ? null : Pack(specs);
            try
            {
                foreach (Structure spec in specs)
                {
                    if (world.TryGetValue(spec.Id, out var existing) &&
                        (ReferenceEquals(spec, existing.Spec) || JToken.DeepEquals(spec.Pack(), existing.Spec.Pack())))
                        next.Add(spec.Id, existing);
                    else
                    {
                        var built = new BuiltStructure { Spec = spec };
                        created.Add(built);
                        SetPartHitPoints(built, existing, brokenPart);
                        CreateGeometry(built, layer);
                        next.Add(spec.Id, built);
                    }
                }
                foreach (var entry in world)
                    if (!next.TryGetValue(entry.Key, out var replacement) || replacement != entry.Value)
                    {
                        retired.Add(entry.Value);
                        entry.Value.Root.SetActive(false);
                    }
                foreach (var entry in created) entry.Root.SetActive(true);
                Physics.SyncTransforms();
            }
            catch (Exception error)
            {
                foreach (var entry in created) entry.Dispose();
                foreach (var entry in retired) if (entry.Root) entry.Root.SetActive(true);
                Physics.SyncTransforms();
                Debug.LogWarning("GullSync scene creation failed: " + error.Message);
                failure = "无法在游戏中生成场景的模型或碰撞。";
                return false;
            }
            world = next;
            snapshot = nextSnapshot;
            snapshotDirty = deferSnapshot;
            foreach (var entry in retired)
            {
                foreach (var collider in entry.PartColliders) partTargets.Remove(collider);
                entry.Dispose();
            }
            foreach (var entry in created)
                for (int index = 0; index < entry.PartColliders.Length; ++index)
                    partTargets.Add(entry.PartColliders[index], new PartHit(entry, index));
            failure = null;
            return true;
        }

        internal void Clear()
        {
            foreach (var entry in world.Values) entry.Dispose();
            world.Clear();
            partTargets.Clear();
            snapshot = null;
            snapshotDirty = false;
            selectionEpoch = new object();
        }

        public void Dispose()
        {
            Clear();
            if (rampCollider) Object.Destroy(rampCollider);
            rampCollider = null;
        }

        private sealed class BuiltStructure : IDisposable
        {
            internal Structure Spec;
            internal GameObject Root;
            internal Mesh Mesh;
            internal Collider[] PartColliders;
            internal float[] PartHitPoints;
            internal List<Material> Materials = new List<Material>();

            public void Dispose()
            {
                if (Root) { Root.SetActive(false); Object.Destroy(Root); }
                if (Mesh) Object.Destroy(Mesh);
                foreach (Material material in Materials) if (material) Object.Destroy(material);
            }
        }

        private static readonly Vector3[] BoxVertices =
        {
            new Vector3(-.5f,0,-.5f), new Vector3(.5f,0,-.5f), new Vector3(.5f,0,.5f), new Vector3(-.5f,0,.5f),
            new Vector3(-.5f,1,-.5f), new Vector3(.5f,1,-.5f), new Vector3(.5f,1,.5f), new Vector3(-.5f,1,.5f)
        };
        private static readonly int[][] BoxFaces =
        {
            new[] {0,1,2,3}, new[] {0,4,5,1}, new[] {3,2,6,7}, new[] {0,3,7,4}, new[] {1,5,6,2}, new[] {4,7,6,5}
        };
        private static readonly int[][] RampFaces =
        {
            new[] {0,1,2,3}, new[] {3,2,6,7}, new[] {0,3,7}, new[] {1,6,2}, new[] {0,7,6,1}
        };

        private void CreateGeometry(BuiltStructure entry, int layer)
        {
            var root = new GameObject("GullSync 场景 · " + entry.Spec.Id) { layer = layer };
            entry.Root = root;
            root.SetActive(false);
            root.transform.SetPositionAndRotation(entry.Spec.Anchor, Quaternion.Euler(0, entry.Spec.Yaw, 0));
            var vertices = new List<Vector3>();
            var triangles = new List<List<int>>();
            var colorSlots = new Dictionary<string, int>(StringComparer.Ordinal);
            entry.PartColliders = new Collider[entry.Spec.Parts.Length];
            for (int index = 0; index < entry.Spec.Parts.Length; ++index)
            {
                Part part = entry.Spec.Parts[index];
                if (!colorSlots.TryGetValue(part.Color, out int slot))
                {
                    slot = colorSlots.Count;
                    colorSlots.Add(part.Color, slot);
                    triangles.Add(new List<int>());
                    entry.Materials.Add(MakeMaterial(part.Color));
                }

                Quaternion rotation = Quaternion.Euler(0, part.Yaw, 0);
                bool isRamp = part.Shape == "ramp";
                AddPrimitive(vertices, triangles[slot], isRamp ? RampFaces : BoxFaces, part.Base, rotation, part.Size);
                var child = new GameObject("场景碰撞") { layer = layer };
                child.transform.SetParent(root.transform, false);
                // Native projectiles treat Level as a fixed surface in local and remote simulation.
                child.tag = "Level";
                child.transform.localPosition = part.Base;
                child.transform.localRotation = rotation;
                if (isRamp)
                {
                    child.transform.localScale = part.Size;
                    var collider = child.AddComponent<MeshCollider>();
                    collider.sharedMesh = GetRampMesh();
                    entry.PartColliders[index] = collider;
                }
                else
                {
                    var collider = child.AddComponent<BoxCollider>();
                    collider.center = Vector3.up * (part.Size.y / 2);
                    collider.size = part.Size;
                    entry.PartColliders[index] = collider;
                }
            }

            entry.Mesh = MakeMesh("GullSync 场景几何", vertices, triangles);
            root.AddComponent<MeshFilter>().sharedMesh = entry.Mesh;
            root.AddComponent<MeshRenderer>().sharedMaterials = entry.Materials.ToArray();
        }

        private Mesh GetRampMesh()
        {
            if (rampCollider) return rampCollider;
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            AddPrimitive(vertices, triangles, RampFaces, Vector3.zero, Quaternion.identity, Vector3.one);
            rampCollider = MakeMesh("GullSync 斜坡碰撞", vertices, new[] { triangles });
            return rampCollider;
        }

        private static void AddPrimitive(List<Vector3> vertices, List<int> triangles, int[][] faces,
            Vector3 origin, Quaternion rotation, Vector3 scale)
        {
            foreach (var face in faces)
            {
                int from = vertices.Count;
                foreach (int corner in face) vertices.Add(origin + rotation * Vector3.Scale(BoxVertices[corner], scale));
                for (int i = 2; i < face.Length; ++i)
                {
                    triangles.Add(from);
                    triangles.Add(from + i - 1);
                    triangles.Add(from + i);
                }
            }
        }

        private static Mesh MakeMesh(string name, List<Vector3> vertices, IReadOnlyList<List<int>> surfaces)
        {
            var mesh = new Mesh { name = name, subMeshCount = surfaces.Count };
            mesh.SetVertices(vertices);
            for (int i = 0; i < surfaces.Count; ++i) mesh.SetTriangles(surfaces[i], i, false);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Material MakeMaterial(string color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (!shader || !shader.isSupported) shader = Shader.Find("Standard");
            if (!shader || !shader.isSupported) shader = Shader.Find("Unlit/Color");
            if (!shader || !shader.isSupported) throw new InvalidOperationException("没有可用的场景材质着色器。");
            if (!ColorUtility.TryParseHtmlString(color, out var tint)) throw new InvalidOperationException("场景部件颜色不可用。");
            var material = new Material(shader) { name = "GullSync 场景 " + color };
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", tint);
            else material.color = tint;
            return material;
        }
    }
}
