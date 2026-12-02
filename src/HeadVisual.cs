using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal sealed class HeadVisual
    {
        private const string HookId = "com.ksanadock.gullsync.native-view";
        private static Harmony hooks;
        private static LocalBody localBody;
        private static bool samplingLegs;
        private readonly Player player;
        private readonly MeshRenderer display;
        private readonly Dictionary<Renderer, bool> hidden = new Dictionary<Renderer, bool>();
        private SkinnedMeshRenderer nativeHead, hat, accessory;
        private GameObject beanHead;
        private Renderer[] beanFace;
        private bool reportedMissingBody;

        internal HeadVisual(Player player, MeshRenderer display)
        {
            this.player = player;
            this.display = display;
        }

        internal static void Install()
        {
            if (hooks != null) return;
            hooks = new Harmony(HookId);
            hooks.Patch(AccessTools.Method(typeof(Player), "InitializePlayer"),
                prefix: new HarmonyMethod(typeof(HeadVisual), nameof(BeforeSpawn)));
            // The native leg renderer also plays footsteps. The first-person
            // controller already provides this player's audio.
            hooks.Patch(AccessTools.Method(typeof(AudioManager), "PlayRandomPlayerClip"),
                prefix: new HarmonyMethod(typeof(HeadVisual), nameof(AllowNativeAudio)));
        }

        internal static void Uninstall()
        {
            if (localBody) Object.Destroy(localBody.gameObject);
            localBody = null;
            hooks?.UnpatchSelf();
            hooks = null;
        }

        private static bool AllowNativeAudio() => !samplingLegs;

        private static void BeforeSpawn(Player __instance)
        {
            if (__instance.Owner == null || !__instance.Owner.IsLocalClient || !__instance.Transform) return;
            if (localBody && localBody.Owner == __instance) return;
            var branches = Field<List<GameObject>>(__instance, "_otherObjects");
            var remote = branches?.Find(go => go && go.name == "OtherPlayer");
            if (!remote || !remote.transform.Find("Character")) return;
            // The native initializer destroys the local owner's OtherPlayer
            // capsule, including the visual rig. Save only its presentation
            // children. The remote rigidbody/collider still follow normal cleanup.
            var root = new GameObject("Native third-person appearance");
            root.SetActive(false);
            root.transform.SetParent(__instance.Transform, false);
            localBody = root.AddComponent<LocalBody>();
            localBody.Owner = __instance;
            foreach (string name in new[] { "Character", "Head", "Mesh", "ArmPole_R", "ArmPole_L",
                "LegTarget_R", "LegTarget_L", "LegPole_L", "LegPole_R" })
            {
                var child = remote.transform.Find(name);
                if (child) child.SetParent(root.transform, false);
            }
            foreach (var canvas in root.GetComponentsInChildren<Canvas>(true)) canvas.gameObject.SetActive(false);
            Debug.Log("GullSync retained the local player's native visual rig.");
        }

        private static T Field<T>(object owner, string name) where T : class =>
            owner == null ? null : AccessTools.Field(owner.GetType(), name)?.GetValue(owner) as T;

        internal void Draw(Mesh headMesh, bool preview)
        {
            bool local = player == Player.LocalPlayer;
            int layer = 0;
            if (local)
            {
                if (!preview || !ThirdPersonPreview.TryGetVisibleLayer(player, out layer) ||
                    !ThirdPersonPreview.TryGetBodyBounds(player, out var bodyBounds))
                {
                    Suspend();
                    return;
                }
                if (localBody && localBody.Owner == player) localBody.Draw(bodyBounds, layer);
                else if (!reportedMissingBody)
                {
                    Debug.LogWarning("GullSync preview: no native visual rig retained at player spawn.");
                    reportedMissingBody = true;
                }
            }
            if (!headMesh || !player.Body || !player.Skin)
            {
                display.enabled = false;
                Restore();
                return;
            }
            if (!nativeHead)
            {
                nativeHead = Field<SkinnedMeshRenderer>(player.Skin, "_bodyRenderer");
                hat = Field<SkinnedMeshRenderer>(player.Skin, "_hatRenderer");
                accessory = Field<SkinnedMeshRenderer>(player.Skin, "_accessoryRenderer");
                beanHead = Field<GameObject>(player.Body, "_oldHead");
                beanFace = beanHead ? beanHead.GetComponentsInChildren<Renderer>(true) : null;
            }
            var joint = player.Body.Head;
            bool bean = beanHead && beanHead.activeInHierarchy && player.IsBean;
            if (bean) joint = beanHead.transform;
            if (!joint || !joint.gameObject.activeInHierarchy ||
                (!bean && (!nativeHead || !nativeHead.enabled || !nativeHead.gameObject.activeInHierarchy)))
            {
                display.enabled = false;
                Restore();
                return;
            }

            // Measured on the shipping prefab relative to its animated Head
            // joint. Its CharacterHead mesh is 0.265 units tall in this space.
            var center = joint.TransformPoint(new Vector3(0f, 0.1433f, 0.0334f));
            float height = Mathf.Clamp(Mathf.Abs(joint.lossyScale.y) * 0.29f, 0.22f, 0.48f);
            if (bean && beanFace != null && beanFace.Length > 0 && beanFace[0])
            {
                center = beanFace[0].bounds.center;
                height = Mathf.Clamp(beanFace[0].bounds.size.y * 1.1f, 0.22f, 0.48f);
            }
            var t = display.transform;
            var bounds = AvatarPackage.FitOf(headMesh);
            t.rotation = joint.rotation;
            t.localScale = Vector3.one * (height / Mathf.Max(0.01f, bounds.size.y) /
                Mathf.Max(0.001f, Mathf.Abs(t.parent.lossyScale.y)));
            t.position = center - t.TransformVector(bounds.center);
            display.gameObject.layer = local ? layer : joint.gameObject.layer;
            display.renderingLayerMask = nativeHead ? nativeHead.renderingLayerMask : 1u;
            display.shadowCastingMode = ShadowCastingMode.On;
            display.enabled = true;
            Hide(nativeHead);
            Hide(hat);
            // The fitted body and head meshes use Blender's Z-up bind coordinates.
            // A torso accessory can share this slot with glasses and beards.
            if (accessory && accessory.sharedMesh && accessory.sharedMesh.bounds.center.z >= 1.0f) Hide(accessory);
            else Unhide(accessory);
            if (bean && beanFace != null) foreach (var face in beanFace) Hide(face);
        }

        private void Hide(Renderer renderer)
        {
            if (!renderer) return;
            if (!hidden.ContainsKey(renderer)) hidden.Add(renderer, renderer.forceRenderingOff);
            renderer.forceRenderingOff = true;
        }

        private void Unhide(Renderer renderer)
        {
            if (renderer && hidden.TryGetValue(renderer, out bool previous))
            {
                renderer.forceRenderingOff = previous;
                hidden.Remove(renderer);
            }
        }

        private void Restore()
        {
            foreach (var entry in hidden) if (entry.Key) entry.Key.forceRenderingOff = entry.Value;
            hidden.Clear();
        }

        internal void Suspend()
        {
            display.enabled = false;
            Restore();
            reportedMissingBody = false;
            if (localBody && localBody.Owner == player) localBody.gameObject.SetActive(false);
        }

        internal sealed class LocalBody : MonoBehaviour
        {
            internal Player Owner;
            private Action stepLegs, poseBody;
            private Renderer[] renderers;
            private bool failed;
            private bool reportedMissingParts;
            private readonly object[] saved = new object[6];
            private static readonly FieldInfo[] ObserverState = Array.ConvertAll(new[] {
                "_grounded", "<OnBoat>k__BackingField", "<Velocity>k__BackingField",
                "<FlatVelocity>k__BackingField", "<FlatLocalVelocity>k__BackingField", "<VelMag>k__BackingField"
            }, name => AccessTools.Field(typeof(OtherPlayer), name));

            internal void Draw(Bounds body, int layer)
            {
                if (failed) return;
                if (!Owner || !Owner.Other || !Owner.Movement || !Owner.Body || !Owner.Legs)
                {
                    if (!reportedMissingParts)
                        Debug.LogWarning("GullSync native preview is waiting for player, observer, movement, body and leg components.");
                    reportedMissingParts = true;
                    return;
                }
                reportedMissingParts = false;
                transform.position = body.center;
                bool opening = !gameObject.activeSelf;
                if (opening) gameObject.SetActive(true);
                try
                {
                    if (stepLegs == null)
                    {
                        stepLegs = (Action)Delegate.CreateDelegate(typeof(Action), Owner.Legs,
                            AccessTools.Method(typeof(PlayerLegs), "Update"));
                        poseBody = (Action)Delegate.CreateDelegate(typeof(Action), Owner.Body,
                            AccessTools.Method(typeof(PlayerBody), "LateUpdate"));
                        renderers = GetComponentsInChildren<Renderer>(true);
                    }
                    if (opening)
                    {
                        // This routine applies only the original outfit, accessory
                        // meshes and colors to the retained native renderers.
                        if (Owner.Skin) AccessTools.Method(typeof(PlayerSkin), "InitializeOther").Invoke(Owner.Skin, null);
                        if (Owner.Arms && Owner.Hands) Owner.Arms.SetIKTarget(Owner.Hands.HandBoneRight, Owner.Hands.HandBoneLeft);
                    }
                    foreach (var r in renderers) if (r) r.gameObject.layer = layer;
                    SampleNativePose(opening);
                    if (opening) Debug.Log("GullSync native preview visible. Native renderers: " + renderers.Length);
                }
                catch (Exception e)
                {
                    failed = true;
                    gameObject.SetActive(false);
                    Debug.LogWarning("GullSync native preview: " + e.GetBaseException().Message);
                }
            }

            private void SampleNativePose(bool reset)
            {
                // Native PlayerBody and PlayerLegs consume the observer's motion
                // snapshot, even for a local visual. Supply it only during these
                // synchronous presentation calls on the disabled OtherPlayer.
                var other = Owner.Other;
                for (int i = 0; i < saved.Length; i++) saved[i] = ObserverState[i].GetValue(other);
                try
                {
                    Vector3 v = Owner.Movement.Velocity;
                    Vector3 flat = new Vector3(v.x, 0f, v.z);
                    ObserverState[0].SetValue(other, Owner.Movement.Grounded);
                    ObserverState[1].SetValue(other, Owner.Movement.OnBoat);
                    ObserverState[2].SetValue(other, v);
                    ObserverState[3].SetValue(other, flat);
                    ObserverState[4].SetValue(other, Quaternion.Inverse(Owner.CurPlayerRot) * flat);
                    ObserverState[5].SetValue(other, flat.magnitude);
                    if (reset) { Owner.Body.Reset(); Owner.Legs.Reset(); }
                    samplingLegs = true;
                    stepLegs();
                    samplingLegs = false;
                    poseBody();
                }
                finally
                {
                    samplingLegs = false;
                    for (int i = 0; i < saved.Length; i++) ObserverState[i].SetValue(other, saved[i]);
                }
            }
        }
    }
}
