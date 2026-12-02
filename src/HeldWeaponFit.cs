using UnityEngine;

namespace GullSync
{
    internal static class HeldWeaponFit
    {
        private const float NearMargin = 0.035f;
        private const float MaxScreenFraction = 0.36f;
        private const float ReticleMargin = 0.06f;
        private const float MinVisibleScaleRatio = 0.30f;
        private const float MaxForwardAdjustment = 0.12f;

        internal static Quaternion AlongBarrel(Vector3 size)
        {
            if (size.x > size.z && size.x >= size.y) return Quaternion.Euler(0f, -90f, 0f);
            if (size.y > size.z) return Quaternion.Euler(90f, 0f, 0f);
            return Quaternion.identity;
        }

        internal static bool TryFitCamera(Camera camera, Quaternion rotation, Vector3 extents,
            ref Vector3 center, ref float scale, float fraction = MaxScreenFraction)
        {
            if (!camera || !camera.isActiveAndEnabled || camera.orthographic) return false;
            var view = Quaternion.Inverse(camera.transform.rotation);
            Vector3 position = view * (center - camera.transform.position);
            Quaternion modelInView = view * rotation;
            Vector3 sizeInView = Abs(modelInView * new Vector3(extents.x, 0f, 0f)) +
                Abs(modelInView * new Vector3(0f, extents.y, 0f)) +
                Abs(modelInView * new Vector3(0f, 0f, extents.z));
            float tanVertical = Mathf.Tan(0.5f * camera.fieldOfView * Mathf.Deg2Rad);
            float fitted = LimitScale(position, sizeInView, camera.nearClipPlane, tanVertical, camera.aspect, scale, fraction);
            if (!(fitted > 0f) && position.z > 0f)
            {
                // Some stock hold poses put the back of the replacement inside the lens.
                // Try a small forward adjustment of this local visual before yielding to stock.
                float depth = camera.nearClipPlane + NearMargin + sizeInView.z * scale + 0.04f;
                float shift = depth - position.z;
                if (shift > 0f && shift <= MaxForwardAdjustment)
                {
                    position.z = depth;
                    fitted = LimitScale(position, sizeInView, camera.nearClipPlane, tanVertical, camera.aspect, scale, fraction);
                    if (fitted > 0f) center += camera.transform.forward * shift;
                }
            }
            if (!(fitted > 0f)) return false;
            scale = fitted;
            return true;
        }

        private static Vector3 Abs(Vector3 v) => new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));

        // The limits use the nearest face of the oriented bounding box to keep even a broad skin
        // clear of the camera and the reticle. A nearly invisible fit yields to the stock weapon.
        internal static float LimitScale(Vector3 position, Vector3 halfSize, float near, float tanVertical,
            float aspect, float requested, float fraction = MaxScreenFraction)
        {
            if (!(position.z > near + NearMargin && tanVertical > 0f && aspect > 0f && requested > 0f)) return 0f;
            var ext = Vector3.Max(halfSize, Vector3.one * 0.0001f);
            float tanHorizontal = tanVertical * aspect;
            float maxX = tanHorizontal * fraction;
            float maxY = tanVertical * fraction;
            float limit = Mathf.Min(requested, (position.z - near - NearMargin) / ext.z);
            limit = Mathf.Min(limit, position.z * maxX / (ext.x + ext.z * maxX));
            limit = Mathf.Min(limit, position.z * maxY / (ext.y + ext.z * maxY));

            float xClearance = Mathf.Abs(position.x) - (position.z + ext.z * limit) * tanHorizontal * ReticleMargin;
            float yClearance = Mathf.Abs(position.y) - (position.z + ext.z * limit) * tanVertical * ReticleMargin;
            limit = Mathf.Min(limit, Mathf.Max(xClearance / ext.x, yClearance / ext.y));
            return limit >= requested * MinVisibleScaleRatio ? limit : 0f;
        }
    }
}
