using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal static class GameAvatar
    {
        private static readonly Dictionary<Player, GullBodyVisual> Attached = new Dictionary<Player, GullBodyVisual>();
        private static readonly HashSet<Player> Wanted = new HashSet<Player>();
        private static readonly List<Player> Removed = new List<Player>();
        private static Mesh localPreview;
        private static bool nativePreview;

        public static void SetNativePreview(bool enabled)
        {
            nativePreview = enabled;
            if (enabled) localPreview = null;
        }

        public static void SetLocalPreview(Mesh mesh)
        {
            localPreview = mesh;
            if (mesh) nativePreview = false;
            var player = Player.LocalPlayer;
            if (!mesh && player && Attached.TryGetValue(player, out var visual) && visual && visual.IsPreview)
            {
                visual.Remove();
                Attached.Remove(player);
            }
        }

        public static string LocalPlayerId()
        {
            return IdOf(Player.LocalPlayer);
        }

        private static string IdOf(Player player)
        {
            if (!player || player.SteamID == 0)
                return null;
            return player.SteamID.ToString(CultureInfo.InvariantCulture);
        }

        public static void Refresh(IDictionary<string, Mesh> gulls, Material sharedMaterial)
        {
            Wanted.Clear();
            Player local = Player.LocalPlayer;
            if (nativePreview && local)
                Attach(local, null, null, true);
            else if (localPreview && local && sharedMaterial)
                Attach(local, localPreview, sharedMaterial, true);
            if (gulls != null && gulls.Count > 0 && sharedMaterial && PlayerManager.Players != null)
            {
                foreach (Player player in PlayerManager.Players)
                {
                    if ((nativePreview || localPreview) && player == local) continue;
                    string id = IdOf(player);
                    Mesh mesh;
                    if (id == null || !gulls.TryGetValue(id, out mesh) || !mesh || !player.Body || !player.Skin)
                        continue;
                    Attach(player, mesh, sharedMaterial, false);
                }
            }

            Removed.Clear();
            foreach (var pair in Attached)
            {
                if (!Wanted.Contains(pair.Key))
                {
                    if (pair.Value) pair.Value.Remove();
                    Removed.Add(pair.Key);
                }
            }
            foreach (var player in Removed)
                Attached.Remove(player);
        }

        private static void Attach(Player player, Mesh mesh, Material material, bool preview)
        {
            if (!Attached.TryGetValue(player, out var visual) || !visual)
            {
                var child = new GameObject("GullSync cosmetic");
                child.transform.SetParent(player == Player.LocalPlayer && player.Transform ? player.Transform : player.transform, false);
                visual = child.AddComponent<GullBodyVisual>();
                visual.Bind(player);
                Attached[player] = visual;
            }
            visual.SetAppearance(mesh, material, preview);
            Wanted.Add(player);
        }

        public static void Clear()
        {
            foreach (var visual in Attached.Values)
                if (visual) visual.Remove();
            Attached.Clear();
            Wanted.Clear();
            Removed.Clear();
        }
    }

    // This child has only rendering components. The game's Player, inventory,
    // colliders and network object retain their original hierarchy and behaviour.
    [DefaultExecutionOrder(3000)]
    internal sealed class GullBodyVisual : MonoBehaviour
    {
        private const BindingFlags Serialized = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly string[] SkinParts = {
            "_bodyRenderer", "_leftHand", "_rightHand", "_outfitRenderer", "_hatRenderer", "_accessoryRenderer"
        };

        private readonly Dictionary<Renderer, bool> originalVisibility = new Dictionary<Renderer, bool>();
        private readonly List<Renderer> legacyBody = new List<Renderer>();
        private readonly List<Renderer> feet = new List<Renderer>();
        private Renderer mainBody;
        private Player owner;
        private MeshFilter staticModel;
        private MeshRenderer staticDisplay;
        private Renderer display;
        private Mesh model;
        private HeadVisual head;
        private float nextDiscovery;
        private bool suppressed;
        internal bool IsPreview { get; private set; }

        public void Bind(Player player)
        {
            owner = player;
            staticModel = gameObject.AddComponent<MeshFilter>();
            staticDisplay = gameObject.AddComponent<MeshRenderer>();
            display = staticDisplay;
            display.enabled = false;
        }

        public void SetAppearance(Mesh mesh, Material material, bool preview)
        {
            bool wantsHead = !mesh || AvatarPackage.IsHead(mesh);
            if (IsPreview != preview || (head != null) != wantsHead)
            {
                head?.Suspend();
                Restore();
                originalVisibility.Clear();
                legacyBody.Clear();
                feet.Clear();
                nextDiscovery = 0;
                IsPreview = preview;
            }
            if (wantsHead && head == null) head = new HeadVisual(owner, staticDisplay);
            else if (!wantsHead) head = null;
            if (model != mesh)
            {
                display = staticDisplay;
                staticDisplay.enabled = false;
                staticModel.sharedMesh = mesh;
                model = mesh;
            }
            if (display.sharedMaterial != material) display.sharedMaterial = material;
        }

        private static T Read<T>(object instance, string name) where T : class
        {
            if (instance == null) return null;
            var field = instance.GetType().GetField(name, Serialized);
            return field == null ? null : field.GetValue(instance) as T;
        }

        private void Include(Renderer part)
        {
            if (part && !originalVisibility.ContainsKey(part))
                originalVisibility.Add(part, part.forceRenderingOff);
        }

        private void IncludeVisualTree(Transform root, List<Renderer> anchors)
        {
            if (!root) return;
            foreach (var part in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!(part is MeshRenderer) && !(part is SkinnedMeshRenderer)) continue;
                if (part == display || part.GetComponentInParent<Item>() || part.GetComponentInParent<Canvas>()) continue;
                Include(part);
                if (anchors != null && !anchors.Contains(part)) anchors.Add(part);
            }
        }

        private void Discover()
        {
            mainBody = Read<Renderer>(owner.Skin, "_bodyRenderer");
            foreach (var name in SkinParts) Include(Read<Renderer>(owner.Skin, name));
            if (IsPreview)
            {
                Include(Read<Renderer>(owner.Skin, "_localLeftHand"));
                Include(Read<Renderer>(owner.Skin, "_localRightHand"));
            }
            Include(Read<Renderer>(owner.Hands, "_handModelLeft"));
            Include(Read<Renderer>(owner.Hands, "_handModelRight"));

            // The legacy bean body has separate meshes. Restrict the search to
            // its visual objects so held tools, name tags and camera rigs survive.
            var oldBody = Read<GameObject>(owner.Body, "_oldCharacter");
            if (oldBody) IncludeVisualTree(oldBody.transform, legacyBody);
            var oldHead = Read<GameObject>(owner.Body, "_oldHead");
            if (oldHead) IncludeVisualTree(oldHead.transform, null);
            var eyes = Read<Transform[]>(owner.Body, "_eyes");
            if (eyes != null) foreach (var eye in eyes) IncludeVisualTree(eye, null);
            var footModels = Read<Transform[]>(owner.Legs, "_footModels");
            if (footModels != null) foreach (var foot in footModels) IncludeVisualTree(foot, feet);
        }

        private bool OriginallyVisible(Renderer renderer)
        {
            bool wasOff;
            return renderer && renderer.enabled && renderer.gameObject.activeInHierarchy &&
                   originalVisibility.TryGetValue(renderer, out wasOff) && !wasOff;
        }

        private void LateUpdate()
        {
            if (!owner || !display) return;
            if (head != null) { head.Draw(model, IsPreview); return; }
            if (!model) return;
            if (Time.unscaledTime >= nextDiscovery)
            {
                Discover();
                nextDiscovery = Time.unscaledTime + 2f;
            }

            Bounds body;
            int layer;
            if (IsPreview)
            {
                // First-person skins can be disabled, shadow-only or camera-culled.
                // The user's chase view supplies the body bounds and visible layer.
                if (!ThirdPersonPreview.IsViewing(owner) ||
                    !ThirdPersonPreview.TryGetBodyBounds(owner, out body) ||
                    !ThirdPersonPreview.TryGetVisibleLayer(owner, out layer))
                {
                    Hide();
                    return;
                }
                display.renderingLayerMask = 1u;
                display.shadowCastingMode = ShadowCastingMode.On;
            }
            else
            {
                Renderer anchor = mainBody;
                if (!OriginallyVisible(anchor))
                {
                    anchor = null;
                    foreach (var part in legacyBody)
                        if (OriginallyVisible(part)) { anchor = part; break; }
                }
                if (!anchor)
                {
                    Hide();
                    return;
                }
                body = anchor.bounds;
                // The visible torso mesh may end above the native feet. Fit the
                // full silhouette to the lowest foot that belongs to this body.
                float sole = body.min.y;
                foreach (Renderer foot in feet)
                {
                    if (!OriginallyVisible(foot)) continue;
                    float y = foot.bounds.min.y;
                    if (y < sole && y > body.center.y - 2.2f) sole = y;
                }
                if (sole < body.min.y) body.Encapsulate(new Vector3(body.center.x, sole, body.center.z));
                if (owner == Player.LocalPlayer)
                {
                    var cam = Camera.main;
                    if (!cam) cam = owner.CurCam;
                    float nativeHeight = Mathf.Clamp(body.size.y, 0.55f, 2.2f);
                    if (!cam || Vector3.Distance(cam.transform.position, body.center) < nativeHeight * 1.3f)
                    {
                        Hide();
                        return;
                    }
                }
                layer = anchor.gameObject.layer;
                display.renderingLayerMask = anchor.renderingLayerMask;
                display.shadowCastingMode = anchor.shadowCastingMode;
            }

            display.enabled = true;
            Bounds bird = model.bounds;
            float height = Mathf.Clamp(body.size.y, 0.55f, 2.2f);
            float parentScale = Mathf.Max(0.001f, Mathf.Abs(owner.transform.lossyScale.y));
            transform.localScale = Vector3.one * (height / Mathf.Max(0.01f, bird.size.y) / parentScale);
            Vector3 forward = owner.CurPlayerRot * Vector3.forward;
            forward.y = 0;
            if (forward.sqrMagnitude > 0.001f) transform.rotation = Quaternion.LookRotation(forward);
            transform.position = body.center - transform.TransformVector(bird.center);
            gameObject.layer = layer;
            display.gameObject.layer = layer;
            foreach (var pair in originalVisibility)
                if (pair.Key) pair.Key.forceRenderingOff = true;
            suppressed = true;
        }

        private void Hide()
        {
            display.enabled = false;
            Restore();
        }

        private void Restore()
        {
            if (!suppressed) return;
            foreach (var pair in originalVisibility)
                if (pair.Key) pair.Key.forceRenderingOff = pair.Value;
            suppressed = false;
        }

        public void Remove()
        {
            gameObject.SetActive(false);
            Object.Destroy(gameObject);
        }

        private void OnDisable() { head?.Suspend(); Restore(); }
    }
}
