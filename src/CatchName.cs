using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal static class CatchName
    {
        private sealed class Presentation
        {
            internal string Name;
            internal bool Shiny;
            internal bool Surfaced;
            internal float ShownAt = float.NegativeInfinity;
        }
        private static readonly Dictionary<Item, Presentation> catches = new Dictionary<Item, Presentation>();
        private static readonly FieldInfo PlayerUIInstance = AccessTools.Field(typeof(PlayerUI), "_instance");
        private static readonly FieldInfo FishingPanel = AccessTools.Field(typeof(PlayerUI), "fishingUI");
        private static readonly FieldInfo NameTemplate = AccessTools.Field(typeof(FishingUI), "_newFishNameText");
        private static readonly FieldInfo BiteShimmer = AccessTools.Field(typeof(FishingUI), "_caughtFishDripText");
        private static GameObject announcement;

        internal static void Install(Harmony patches)
        {
            patches.Patch(AccessTools.DeclaredMethod(typeof(Item), nameof(Item.GetName)),
                prefix: new HarmonyMethod(typeof(CatchName), nameof(UseCustomName)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(Item), "InitializeBait", new[] { typeof(FishingRod) }),
                postfix: new HarmonyMethod(typeof(CatchName), nameof(OnBaitInitialized)));
            patches.Patch(AccessTools.DeclaredMethod(typeof(Bait), "IncreaseAboveWaterTime"),
                postfix: new HarmonyMethod(typeof(CatchName), nameof(OnCatchAboveWater)));
        }

        private static bool UseCustomName(Item __instance, ref string __result)
        {
            if (!catches.TryGetValue(__instance, out var entry) || string.IsNullOrEmpty(entry.Name)) return true;
            __result = entry.Name;
            return false;
        }

        private static FishingUI LocalUI()
        {
            var playerUI = PlayerUIInstance?.GetValue(null) as PlayerUI;
            return playerUI ? FishingPanel?.GetValue(playerUI) as FishingUI : null;
        }

        internal static void Apply(Item caught, string name, string rarity, bool announce = true)
        {
            if (!caught) return;
            bool shiny = rarity == "rare" || rarity == "prized";
            if (string.IsNullOrEmpty(name) && !shiny) return;
            var entry = new Presentation { Name = name, Shiny = shiny, Surfaced = !announce };
            catches[caught] = entry;
            if (!announce) return;

            var ui = LocalUI();
            if (!ui) return;
            // InitializeBait may run inline during the host spawn, or later on the client.
            // The next ordinary bite resets this native effect in FishingUI.CaughtFishUI.
            if (shiny) SetBiteShimmer(ui);
            Announce(ui, caught, entry);
        }

        // Called by the game's water check only while a hooked item is above the surface.
        // A long reel can outlast the bite banner. Reveal the name once more on landing.
        private static void OnCatchAboveWater(Bait __instance)
        {
            var item = __instance.ItemOnBait;
            if (!item || !catches.TryGetValue(item, out var entry) || entry.Surfaced) return;
            if (!__instance.FishingRod || __instance.FishingRod.Holder != Player.LocalPlayer) return;
            var ui = LocalUI();
            if (!ui) return;
            entry.Surfaced = true;
            if (Time.time - entry.ShownAt >= 4f) Announce(ui, item, entry);
        }

        private static void Announce(FishingUI ui, Item item, Presentation entry)
        {
            ShowAnnouncement(ui, item.GetName(), entry.Shiny || (item is Creature creature && creature.IsDrip));
            entry.ShownAt = Time.time;
        }

        private static void OnBaitInitialized(Item __instance, FishingRod __0)
        {
            if (!catches.TryGetValue(__instance, out var entry) || !entry.Shiny ||
                !__0 || !__0.Holder || __0.Holder != Player.LocalPlayer) return;
            var ui = LocalUI();
            if (ui) SetBiteShimmer(ui);
        }

        private static void SetBiteShimmer(FishingUI ui)
        {
            var drip = BiteShimmer?.GetValue(ui) as DripText;
            if (drip) drip.SetDrip(true);
        }

        private static void ShowAnnouncement(FishingUI ui, string name, bool shiny)
        {
            var native = NameTemplate?.GetValue(ui) as TextMeshProUGUI;
            if (!native || string.IsNullOrWhiteSpace(name)) return;
            RemoveAnnouncement();
            // FishNameText lives on the screen-space discovery HUD. The original label
            // and its tweens remain owned by the journal, even for an unrelated catch.
            var label = Object.Instantiate(native, native.transform.parent, false);
            announcement = label.gameObject;
            announcement.name = "GullSync catch announcement";
            label.richText = false;
            label.raycastTarget = false;
            label.text = name;
            label.enableAutoSizing = true;
            var drip = label.GetComponent<DripText>();
            if (drip) drip.SetDrip(shiny);
            // Reserve a separate row so native fish discoveries can play concurrently.
            var rect = label.rectTransform;
            rect.anchoredPosition += Vector2.down * rect.rect.height;
            rect.SetAsLastSibling();
            rect.localScale = Vector3.zero;
            LeanTween.scale(announcement, Vector3.one, 0.25f).setEase(LeanTweenType.easeOutBack);
            LeanTween.scale(announcement, Vector3.zero, 0.25f).setDelay(3.75f).setEase(LeanTweenType.easeInBack);
            Object.Destroy(announcement, 4.1f);
        }

        private static void RemoveAnnouncement()
        {
            if (announcement)
            {
                LeanTween.cancel(announcement);
                announcement.SetActive(false);
                Object.Destroy(announcement);
            }
            announcement = null;
        }

        internal static void Remove(Item item)
        {
            catches.Remove(item);
        }

        internal static void RemoveAll()
        {
            catches.Clear();
            RemoveAnnouncement();
        }
    }
}
