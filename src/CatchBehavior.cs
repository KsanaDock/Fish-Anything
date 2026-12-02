using System;

namespace GullSync
{
    internal enum CatchBehavior
    {
        Prop,
        Food,
        Explosion,
        Dash,
        Bite,
        Fly,
        Fish
    }

    internal static class CatchBehaviorInfo
    {
        internal static bool TryParse(string value, out CatchBehavior behavior)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case "prop": behavior = CatchBehavior.Prop; return true;
                case "food": behavior = CatchBehavior.Food; return true;
                case "explosion": behavior = CatchBehavior.Explosion; return true;
                case "dash": behavior = CatchBehavior.Dash; return true;
                case "bite": behavior = CatchBehavior.Bite; return true;
                case "fly": behavior = CatchBehavior.Fly; return true;
                case "fish": behavior = CatchBehavior.Fish; return true;
                default: behavior = default; return false;
            }
        }

        internal static bool IsCreature(CatchBehavior behavior) => behavior is
            CatchBehavior.Fish or CatchBehavior.Dash or CatchBehavior.Bite or CatchBehavior.Fly;

        internal static string Label(CatchBehavior behavior) => behavior switch
        {
            CatchBehavior.Prop => I18n.T("普通道具", "Prop"),
            CatchBehavior.Food => I18n.T("可食用", "Edible"),
            CatchBehavior.Explosion => I18n.T("点燃爆炸", "Explosive"),
            CatchBehavior.Dash => I18n.T("贴地追击", "Roll Chase"),
            CatchBehavior.Bite => I18n.T("跳扑攻击", "Leap Bite"),
            CatchBehavior.Fly => I18n.T("飞行", "Flying"),
            CatchBehavior.Fish => I18n.T("普通鱼类", "Fish"),
            _ => throw new ArgumentOutOfRangeException(nameof(behavior))
        };

        internal static string ItemKey(CatchBehavior behavior) => behavior switch
        {
            CatchBehavior.Prop => "sponge",
            CatchBehavior.Food => "piranhameat",
            CatchBehavior.Explosion => "dynamite",
            CatchBehavior.Dash => "seaurchin",
            CatchBehavior.Bite => "piranha",
            CatchBehavior.Fly => "seagull",
            CatchBehavior.Fish => "goldfish",
            _ => throw new ArgumentOutOfRangeException(nameof(behavior))
        };
    }
}
