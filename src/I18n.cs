using System;
using System.Globalization;
using BepInEx.Configuration;

namespace GullSync
{
    internal static class I18n
    {
        private static ConfigEntry<string> setting;

        internal static bool IsEnglish { get; private set; }
        internal static string Code => IsEnglish ? "en" : "zh";

        internal static void Bind(ConfigFile config)
        {
            setting = config.Bind("General", "Language", "auto",
                "UI language: auto, zh (Chinese), or en (English).");
            Refresh();
        }

        internal static void Refresh()
        {
            string value = setting?.Value?.Trim().ToLowerInvariant();
            if (value == "en") IsEnglish = true;
            else if (value == "zh") IsEnglish = false;
            else IsEnglish = !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        }

        internal static void SetLanguage(string code)
        {
            string normalized = string.Equals(code, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
            IsEnglish = normalized == "en";
            if (setting != null) setting.Value = normalized;
        }

        internal static string T(string zh, string en) => IsEnglish ? en : zh;

        internal static string[] Choice(string[] zh, string[] en) => IsEnglish ? en : zh;

        internal static string HeadLabel(string canonicalId, string fallback)
        {
            if (!IsEnglish) return fallback;
            return canonicalId switch
            {
                "original" => "Original",
                "nai-wa" => "Milk Frog",
                "alien-cat" => "Alien Cat",
                "rice-cooker" => "Rice Cooker",
                "sweat-emoji" => "Sweat Emoji",
                "clown" => "Clown",
                "barrel-cactus" => "Cactus",
                "burger" => "Burger",
                _ => fallback
            };
        }

        internal static string ResolveEnglishHeadAlias(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return text.Trim().ToLowerInvariant() switch
            {
                "original" or "default" => "original",
                "milk frog" or "frog" or "nai-wa" or "naiwa" => "nai-wa",
                "alien cat" or "cat" or "alien-cat" => "alien-cat",
                "rice cooker" or "rice-cooker" => "rice-cooker",
                "sweat emoji" or "sweat" or "sweat-emoji" => "sweat-emoji",
                "clown" => "clown",
                "cactus" or "barrel cactus" or "barrel-cactus" => "barrel-cactus",
                "burger" or "hamburger" => "burger",
                _ => null
            };
        }
    }
}
