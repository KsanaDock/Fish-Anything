using System;
using HarmonyLib;
using UnityEngine;

namespace GullSync
{
    internal static class DirectorProjectileHook
    {
        private static readonly Harmony Patches = new Harmony("com.ksanadock.howtofish.gullsync.structure-damage");
        private static Action<RaycastHit, int> damagePart;

        internal static void Install(Action<RaycastHit, int> onHit)
        {
            var hit = AccessTools.DeclaredMethod(typeof(ProjectileManager), "Hit",
                new[] { typeof(Projectile), typeof(ProjectileType), typeof(RaycastHit) });
            if (hit == null) throw new MissingMethodException(nameof(ProjectileManager), "Hit");
            Patches.Patch(hit, postfix: new HarmonyMethod(typeof(DirectorProjectileHook), nameof(OnHit)));
            damagePart = onHit;
        }

        internal static void Uninstall()
        {
            damagePart = null;
            Patches.UnpatchSelf();
        }

        private static void OnHit(ProjectileManager __instance, Projectile __0, RaycastHit __2)
        {
            if (!__instance.IsServerInitialized || __0 == null || __0.FromNpc || __0.IsArrow || __0.Damage <= 0 ||
                !__0.Owner || !__0.Owner.IsServerInitialized) return;
            if (__2.collider) damagePart?.Invoke(__2, __0.Damage);
        }
    }
}
