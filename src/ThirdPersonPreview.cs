using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GullSync
{
    internal static class ThirdPersonPreview
    {
        private static readonly RaycastHit[] Hits = new RaycastHit[64];
        private static RaycastHit[] aimHits = new RaycastHit[16];
        private static readonly Collider[] Overlaps = new Collider[32];
        private static Camera moved;
        private static Vector3 savedLocalPosition;
        private static Quaternion savedLocalRotation;
        private static int preparedFrame = -1;
        private static Player preparedPlayer;
        private static Camera preparedCamera;
        private static Vector3 preparedRoot;
        private static Quaternion preparedLook;
        private static CapsuleCollider bodyCapsule;
        private static float rearDistance = -1f;
        private static float rearPitch, pitchVelocity, lastTargetPitch, settledPitch, depthChangedAt;
        private static bool hasRearPitch, headBlocked;
        private static Bounds body;
        private static Vector3 position;
        private static Quaternion rotation;
        private static bool hasRoom;

        public static bool Enabled { get; private set; }
        public static bool Front { get; private set; }

        public static void SwitchSide()
        {
            Front = !Front;
            preparedFrame = -1;
        }

        public static void SetEnabled(bool value)
        {
            if (Enabled == value) return;
            Enabled = value;
            preparedFrame = -1;
            preparedPlayer = null;
            preparedCamera = null;
            if (value)
            {
                RenderPipelineManager.beginCameraRendering += BeginSrp;
                RenderPipelineManager.endCameraRendering += EndSrp;
                RenderPipelineManager.endContextRendering += EndContext;
                Camera.onPreCull += BeginBuiltIn;
                Camera.onPostRender += EndBuiltIn;
            }
            else
            {
                RenderPipelineManager.beginCameraRendering -= BeginSrp;
                RenderPipelineManager.endCameraRendering -= EndSrp;
                RenderPipelineManager.endContextRendering -= EndContext;
                Camera.onPreCull -= BeginBuiltIn;
                Camera.onPostRender -= EndBuiltIn;
                Restore();
            }
        }

        public static bool IsViewing(Player player)
        {
            return Prepare(player);
        }

        internal static bool TryGetRenderedAim(Player player, out Ray aim)
        {
            if (Prepare(player))
            {
                var rig = preparedCamera.transform;
                var native = preparedCamera.ViewportPointToRay(new Vector3(.5f, .5f));
                aim = new Ray(position + rotation * rig.InverseTransformPoint(native.origin),
                    rotation * rig.InverseTransformDirection(native.direction));
                return true;
            }
            aim = default;
            return false;
        }

        public static bool TryGetBodyBounds(Player player, out Bounds bounds)
        {
            bool available = Prepare(player);
            bounds = available ? body : default;
            return available;
        }

        public static bool TryGetVisibleLayer(Player player, out int layer)
        {
            layer = 0;
            if (!Prepare(player)) return false;
            int mask = preparedCamera.cullingMask;
            if ((mask & 1) != 0) return true;
            int playerLayer = player.gameObject.layer;
            if ((mask & (1 << playerLayer)) != 0) { layer = playerLayer; return true; }
            for (int i = 1; i < 32; i++)
                if ((mask & (1 << i)) != 0) { layer = i; return true; }
            return false;
        }

        private static Camera GameplayCamera(Player player)
        {
            if (!Enabled || !player || player != Player.LocalPlayer || !player.Camera || !player.Transform) return null;
            var camera = player.Camera.Cam;
            if (!camera || !camera.isActiveAndEnabled || camera.cameraType != CameraType.Game) return null;
            // Yield to game-controlled spectator/death cameras.
            if (player.CurCam && player.CurCam != camera && player.CurCam.isActiveAndEnabled) return null;
            if (player.transform.IsChildOf(camera.transform)) return null;
            return camera;
        }

        private static bool Prepare(Player player, bool rendering = false)
        {
            var camera = GameplayCamera(player);
            if (!camera) return false;
            bool sameFrame = preparedFrame == Time.frameCount && camera == preparedCamera && player == preparedPlayer;
            if (sameFrame && (!rendering || (preparedRoot == player.Transform.position && preparedLook == camera.transform.rotation)))
                return hasRoom;
            if (player != preparedPlayer)
                bodyCapsule = player.Rigidbody ? player.Rigidbody.GetComponent<CapsuleCollider>() : null;
            if (!sameFrame && (camera != preparedCamera || player != preparedPlayer || preparedFrame != Time.frameCount - 1 || preparedFrame < 0))
            {
                rearDistance = -1f;
                hasRearPitch = false;
                headBlocked = false;
            }
            preparedCamera = camera;
            preparedPlayer = player;
            preparedFrame = Time.frameCount;
            preparedRoot = player.Transform.position;
            preparedLook = camera.transform.rotation;
            hasRoom = FindView(player, camera, sameFrame ? 0f : Time.unscaledDeltaTime);
            return hasRoom;
        }

        private static bool FindView(Player player, Camera camera, float dt)
        {
            // The local capsule is interpolated by Unity. Sample its rendered
            // transform for both the body and the boom, after native movement.
            var root = player.Transform.position;
            var eye = root + Vector3.up * player.Camera.CamHeight;
            float height = player.IsCrouching ? 1.05f : 1.65f;
            var feet = eye - Vector3.up * (height * 0.92f);
            if (bodyCapsule)
            {
                feet = root - Vector3.up * (bodyCapsule.height * 0.5f);
                height = Mathf.Clamp(eye.y - feet.y + 0.12f, 0.6f, 2.4f);
            }
            body = new Bounds(feet + Vector3.up * (height * 0.5f), new Vector3(height * 0.55f, height, height * 0.48f));
            var rig = camera.transform;
            var look = rig.forward;
            float distance = Mathf.Clamp(height * 2.15f, 2.25f, 5f);
            float tanHalfFov = Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            Vector3 pivot, direction;
            Quaternion level = Quaternion.identity;
            if (Front)
            {
                pivot = body.center + Vector3.up * (height * 0.19f);
                var flat = Vector3.ProjectOnPlane(look, Vector3.up);
                if (flat.sqrMagnitude < 0.001f) flat = Vector3.ProjectOnPlane(player.transform.forward, Vector3.up);
                if (flat.sqrMagnitude < 0.001f) flat = Vector3.forward;
                direction = (flat.normalized + Vector3.up * Mathf.Clamp(0.24f - look.y, -0.65f, 1.1f)).normalized;
            }
            else
            {
                // Keep native yaw and pitch, without rolling the boom from side
                // to side when the first-person rig leans into a strafe.
                pivot = eye;
                var angles = rig.eulerAngles;
                level = Quaternion.Euler(angles.x, angles.y, 0f);
                float lift = Mathf.Clamp(distance * tanHalfFov * 0.24f, height * 0.22f, height * 0.45f);
                var offset = level * new Vector3(0f, lift, -distance);
                distance = offset.magnitude;
                direction = offset / distance;
            }
            float near = camera.nearClipPlane;
            float halfHeight = near * tanHalfFov;
            float radius = Mathf.Max(0.14f, Mathf.Sqrt(near * near + halfHeight * halfHeight * (1f + camera.aspect * camera.aspect)));

            // A sphere cast starting inside a wall cannot report the entry hit.
            if (BlockedAt(player, pivot, radius)) { rearDistance = 0f; return false; }
            int count = Physics.SphereCastNonAlloc(pivot, radius, direction, Hits, distance,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            if (count == Hits.Length) { rearDistance = 0f; return false; }
            for (int i = 0; i < count; i++)
                if (IsObstacle(player, Hits[i].collider)) distance = Mathf.Min(distance, Hits[i].distance - 0.04f);
            if (!Front)
            {
                // Retract immediately for safety, ease back out across wall edges.
                if (rearDistance >= 0f) distance = Mathf.Min(distance, rearDistance + 4f * dt);
                rearDistance = Mathf.Max(0f, distance);
            }
            if (distance < Mathf.Max(0.65f, height * 0.64f)) return false;
            position = pivot + direction * distance;
            if (!Front) return TryAimRearView(player, camera, eye, level, height, dt);
            rotation = Quaternion.LookRotation(-direction, Vector3.up);
            return true;
        }

        private static bool TryAimRearView(Player player, Camera camera, Vector3 eye, Quaternion level, float height, float dt)
        {
            var look = level * Vector3.forward;
            int count;
            while ((count = Physics.RaycastNonAlloc(eye, look, aimHits, camera.farClipPlane,
                GameInfo.ProjectileHitLayer)) == aimHits.Length)
                System.Array.Resize(ref aimHits, count * 2); // A full, unsorted batch can omit the nearest hit.
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
                if (aimHits[i].distance < nearest && IsObstacle(player, aimHits[i].collider)) nearest = aimHits[i].distance;
            var toEye = eye - position;
            var up = level * Vector3.up;
            float targetPitch = Mathf.Atan2(-Vector3.Dot(toEye, up), Vector3.Dot(toEye, look) + nearest) * Mathf.Rad2Deg;
            // Debounce discontinuities at silhouette edges. Only damp the vertical
            // parallax correction; player look input still acts on this frame.
            if (!hasRearPitch)
            {
                rearPitch = settledPitch = targetPitch;
                pitchVelocity = 0f;
                hasRearPitch = true;
                depthChangedAt = Time.unscaledTime - 1f;
            }
            else
            {
                if (Mathf.Abs(targetPitch - lastTargetPitch) > 1f) depthChangedAt = Time.unscaledTime;
                if (Time.unscaledTime - depthChangedAt >= 0.08f) settledPitch = targetPitch;
                if (dt > 0f)
                    rearPitch = Mathf.SmoothDamp(rearPitch, settledPitch, ref pitchVelocity, 0.12f, Mathf.Infinity, dt);
            }
            lastTargetPitch = targetPitch;
            rotation = level * Quaternion.Euler(rearPitch, 0f, 0f);
            // Separate entry/exit clearances keep the native-view fallback
            // from flickering when a near target sits on the head silhouette.
            float headRadius = Mathf.Clamp(height * 0.12f, 0.17f, 0.22f);
            if (headBlocked) headRadius += 0.035f;
            headBlocked = Vector3.ProjectOnPlane(toEye, rotation * Vector3.forward).sqrMagnitude < headRadius * headRadius;
            return !headBlocked;
        }

        private static bool BlockedAt(Player player, Vector3 at, float radius)
        {
            int count = Physics.OverlapSphereNonAlloc(at, radius, Overlaps, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            if (count == Overlaps.Length) return true;
            for (int i = 0; i < count; i++)
                if (IsObstacle(player, Overlaps[i])) return true;
            return false;
        }

        private static bool IsObstacle(Player player, Collider collider)
        {
            return collider && !collider.transform.IsChildOf(player.transform);
        }

        // Change only the native gameplay camera's pose during its draw. Its
        // URP stack, post-processing, audio listener, input and aiming rig stay
        // in place for the simulation. No duplicate camera or listener is made.
        private static void Begin(Camera camera)
        {
            if (moved || camera != GameplayCamera(Player.LocalPlayer) || !Prepare(Player.LocalPlayer, true)) return;
            var rig = camera.transform;
            savedLocalPosition = rig.localPosition;
            savedLocalRotation = rig.localRotation;
            moved = camera;
            rig.SetPositionAndRotation(position, rotation);
        }

        private static void Restore()
        {
            if (moved)
            {
                var rig = moved.transform;
                rig.SetLocalPositionAndRotation(savedLocalPosition, savedLocalRotation);
            }
            moved = null;
        }

        private static void BeginSrp(ScriptableRenderContext context, Camera camera) => Begin(camera);
        private static void EndSrp(ScriptableRenderContext context, Camera camera)
        {
            if (camera == moved) Restore();
        }
        private static void EndContext(ScriptableRenderContext context, List<Camera> cameras) => Restore();
        private static void BeginBuiltIn(Camera camera)
        {
            if (!GraphicsSettings.currentRenderPipeline) Begin(camera);
        }
        private static void EndBuiltIn(Camera camera)
        {
            if (!GraphicsSettings.currentRenderPipeline && camera == moved) Restore();
        }
    }
}
