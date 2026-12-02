using UnityEngine;
using UnityEngine.Rendering;

namespace GullSync
{
    // Native shiny fish have a separate species-specific mesh. Keep the uploaded
    // mesh, and highlight only its renderer using the game's colors and spark material.
    internal sealed class CatchFlair : MonoBehaviour
    {
        private static readonly int EmissionColor = Shader.PropertyToID("_EmissionColor");
        internal string Tier { get; private set; }
        private Item item;
        private MeshRenderer body;
        private Material original, glow, sparkMaterial;
        private ParticleSystemRenderer sparkRenderer;
        private ParticleSystem sparks;
        private Color tint;
        private Gradient drip;
        private float releaseTime = -1f;

        internal static void Apply(Item item, string tier)
        {
            if (tier != "rare" && tier != "prized") return;
            var display = item.GetComponent<CatchAppearance>()?.Display;
            if (!display) throw new System.InvalidOperationException("找不到钓获物的外观。");
            if (display.GetComponent<CatchFlair>()) return;
            var flair = display.gameObject.AddComponent<CatchFlair>();
            try { flair.Attach(item, display, tier); }
            catch
            {
                flair.enabled = false;
                Destroy(flair);
                throw;
            }
        }

        private void Attach(Item target, MeshRenderer display, string tier)
        {
            item = target;
            body = display;
            Tier = tier;
            tint = tier == "prized" ? GameInfo.LegendaryColor : GameInfo.RareColor;
            if (tier == "prized") drip = GameInfo.DripGradient;
            original = display.sharedMaterial;
            if (original.HasProperty(EmissionColor))
            {
                glow = new Material(original) { name = "GullSync catch glow" };
                glow.EnableKeyword("_EMISSION");
                body.sharedMaterial = glow;
            }

            var sparkPrefab = GameInfo.GetSpawnable("dynamite");
            var fuse = sparkPrefab ? sparkPrefab.transform.Find("Fuse") : null;
            var native = fuse ? fuse.GetComponent<ParticleSystemRenderer>() : null;
            if (native && native.sharedMaterial) CreateSparks(native.sharedMaterial);
            UpdateFlair(1f);
        }

        private void CreateSparks(Material source)
        {
            // Only borrow the material. The fuse and its ignition scripts stay on
            // the original explosive, and never run on this decorative child.
            var child = new GameObject("GullSync catch sparkle");
            child.transform.SetParent(transform, false);
            child.transform.localPosition = body.localBounds.center;
            child.layer = gameObject.layer;
            sparks = child.AddComponent<ParticleSystem>();
            sparks.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            float radius = Mathf.Max(.03f, body.localBounds.extents.magnitude);
            var main = sparks.main;
            main.startSize = new ParticleSystem.MinMaxCurve(radius * .035f, radius * .09f);
            main.startSpeed = radius * .28f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(.35f, .8f);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI);
            main.scalingMode = ParticleSystemScalingMode.Hierarchy;
            main.maxParticles = 32;
            var shape = sparks.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = radius * .85f;
            shape.radiusThickness = .23f;
            var emission = sparks.emission;
            emission.rateOverTime = Tier == "prized" ? 20f : 10f;
            var size = sparks.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 1f, 1f, 0f));
            sparkRenderer = child.GetComponent<ParticleSystemRenderer>();
            sparkMaterial = new Material(source) { name = "GullSync catch sparks" };
            sparkRenderer.sharedMaterial = sparkMaterial;
            sparkRenderer.shadowCastingMode = ShadowCastingMode.Off;
            sparkRenderer.receiveShadows = false;
            sparks.Play(false);
            sparks.Emit(Tier == "prized" ? 14 : 8);
        }

        private void LateUpdate()
        {
            if (!item || !body) { Destroy(this); return; }
            if (releaseTime < 0f && (!item.AttachedRod || item.Holder))
            {
                releaseTime = Time.time;
                if (sparks) sparks.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
            float fade = releaseTime < 0f ? 1f : Mathf.Clamp01(1f - (Time.time - releaseTime) / 2.5f);
            if (fade == 0f) { Destroy(this); return; }
            UpdateFlair(fade);
        }

        private void UpdateFlair(float fade)
        {
            float time = Time.time;
            var color = drip == null ? tint : Color.Lerp(tint, drip.Evaluate(Mathf.Repeat(time * .38f, 1f)), .55f);
            if (glow) glow.SetColor(EmissionColor, color * ((.22f + .11f * Mathf.Sin(time * 4.5f)) * fade));
            if (!sparkRenderer) return;
            if (sparkMaterial.HasProperty(EmissionColor)) sparkMaterial.SetColor(EmissionColor, color * (2.4f * fade));
            sparkRenderer.enabled = body.enabled && !body.forceRenderingOff;
            sparkRenderer.gameObject.layer = body.gameObject.layer;
            sparkRenderer.renderingLayerMask = body.renderingLayerMask;
        }

        private void OnDestroy()
        {
            if (body && glow && body.sharedMaterial == glow) body.sharedMaterial = original;
            if (glow) Destroy(glow);
            if (sparks) Destroy(sparks.gameObject);
            if (sparkMaterial) Destroy(sparkMaterial);
        }
    }
}
