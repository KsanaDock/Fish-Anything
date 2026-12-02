using System;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace GullSync
{
    internal enum DirectorAction { Go, DuelStart, DuelStop, Head, Weapon, BossSkin, BossSupport }
    internal enum DirectorSubject { Self, Teammate, All, Boat }
    internal enum DirectorDestination { Teammate, Boat, Boss, Island, NextIsland, Aim }

    internal sealed class DirectorIntent
    {
        private static readonly Regex HeadRequest = new Regex(
            @"(?:换成|换上|戴上|戴个|变成|做个|做一个|生成一个|生成个|生成|换头为|头套[：:])\s*(?<name>.+)", RegexOptions.IgnoreCase);
        private static readonly Regex PistolRequest = new Regex(
            @"(?:手枪|pistol)\s*(?:外观|皮肤)?\s*(?:换成|改成|换个|变成|做成|换皮[：:]?)\s*(?<name>.+)|(?:(?:给(?:我(?:们)?)?|发(?:我)?)\s*(?:一把|把|一支)?|(?:来|造|生成|做)\s*(?:一把|把|一支))(?<name>.*?)\s*(?:手枪|pistol)", RegexOptions.IgnoreCase);
        private static readonly Regex PistolCreation = new Regex(
            @"^(?:(?:请|帮我|给我|我想)\s*)*(?:生成|造|做|创建)\s*(?:一?(?:个|把|支))?(?<name>.*?)\s*(?:手枪|pistol)\s*(?:(?:来|去|用来)?打\s*(?:boss|首领))?$",
            RegexOptions.IgnoreCase);
        private static readonly Regex BossSkinRequest = new Regex(
            @"(?:boss|首领)\s*(?:的外观|的皮肤|外观|皮肤)?\s*(?:换成|变成|改成|做成|换皮[：:]?)\s*(?<name>.+)", RegexOptions.IgnoreCase);
        private static readonly Regex DuelSkinRequest = new Regex(
            @"(?:武器|手枪|枪)(?:都)?(?:的外观|的皮肤)?(?:换成|变成|改成|换皮[：:]?)\s*(?<name>.+)", RegexOptions.IgnoreCase);
        private static readonly Regex EndDuel = new Regex(@"结束|停止|关闭|退出|取消|不打了|stop|end|quit", RegexOptions.IgnoreCase);
        private static readonly Regex StartDuel = new Regex(@"开始|开启|开一局|开个|开场|来一|我要|想|模式|start", RegexOptions.IgnoreCase);
        private static readonly Regex SplitMovement = new Regex(@"(?:传送|移动|救|送|带|\bteleport\b)?(?<who>.*?)\s*(?:回到|传到|跳到|回|去|到|往|\b(?:at|to)\b)\s*(?<place>.+)", RegexOptions.IgnoreCase);
        private static readonly Regex TravelVerb = new Regex(@"传送|传到|移动到|移到|送到|救回|拉回|拉到|回船|上船|回到船|去船上|去队友身边|去下(?:一(?:个|座)?|个)岛|\bteleport\b", RegexOptions.IgnoreCase);
        private static readonly Regex BoardBoat = new Regex(@"^(?<who>.*?)(?:回船|上船)(?:上|去)?$");
        private static readonly Regex Suppressed = new Regex(@"^(?:(?:请|麻烦|帮我|先|暂时)\s*)*(?:别|不要|不用|不必|禁止|don.t\b|do not\b|never\b)", RegexOptions.IgnoreCase);
        private static readonly Regex GenericCreation = new Regex(@"^(?:(?:请|帮我|给我|我想)\s*)*(?:生成|召唤|做|造)\s*一?(?:个|只|条|架|栋)");
        internal DirectorAction Action { get; }
        internal DirectorSubject Subject { get; }
        internal DirectorDestination? Destination { get; }
        internal string Appearance { get; }
        internal bool Create { get; }

        private DirectorIntent(DirectorAction action, DirectorSubject subject = DirectorSubject.Self,
            DirectorDestination? destination = null, string appearance = null, bool create = false)
        {
            Action = action;
            Subject = subject;
            Destination = destination;
            Appearance = appearance;
            Create = create;
        }

        internal static bool IsDirectorRequest(string prompt) => !IsLegacyDelivery(prompt) &&
            (Contains(prompt, "导演", "裁判", "directive", "单挑", "1v1", "duel", "换头", "换皮", "头套", "枪皮", "武器皮") ||
            TravelVerb.IsMatch(prompt) || PistolRequest.IsMatch(prompt) || PistolCreation.IsMatch(prompt) ||
            (Contains(prompt, "boss", "首领") && Contains(prompt, "支援", "援兵", "炸", "外观", "皮肤", "打")));

        private static bool IsLegacyDelivery(string prompt) =>
            (Contains(prompt, "钓出", "钓上来", "钓一", "钓条", "钓个", "钓只", "下一杆", "从天而降", "从天上掉") &&
             !Contains(prompt, "换头", "换皮", "单挑", "1v1")) ||
            (GenericCreation.IsMatch(prompt) && !PistolCreation.IsMatch(prompt) &&
             !Contains(prompt, "头套", "枪皮", "武器皮", "支援", "援兵"));

        internal static bool IsInstructionSuppressed(string prompt) => Suppressed.IsMatch(prompt.Trim());

        internal static DirectorIntent ParseLocal(string input)
        {
            string prompt = input.Trim().TrimEnd('。', '！', '？', '.', '!', '?');
            if (IsLegacyDelivery(prompt) || IsInstructionSuppressed(prompt)) return null;
            bool duel = Contains(prompt, "单挑", "1v1", "duel");
            if (duel && EndDuel.IsMatch(prompt))
                return new DirectorIntent(DirectorAction.DuelStop);
            if (duel && (StartDuel.IsMatch(prompt) || prompt is "单挑" or "1v1" or "手枪单挑"))
            {
                string duelSkin = ExtractAppearance(DuelSkinRequest.Match(prompt)) ?? ExtractAppearance(PistolRequest.Match(prompt));
                return new DirectorIntent(DirectorAction.DuelStart, appearance: duelSkin, create: duelSkin != null);
            }

            if (TravelVerb.IsMatch(prompt))
            {
                var boarding = BoardBoat.Match(prompt);
                if (boarding.Success)
                    return new DirectorIntent(DirectorAction.Go, ParseSubject(boarding.Groups["who"].Value), DirectorDestination.Boat);
                var match = SplitMovement.Match(prompt);
                string who = match.Success ? match.Groups["who"].Value : prompt;
                string where = match.Success ? match.Groups["place"].Value : prompt;
                DirectorDestination? destination = Contains(where, "下一个岛", "下一座岛", "下一岛", "next island") ? DirectorDestination.NextIsland
                    : Contains(where, "准星", "指向", "瞄准", "aim", "这儿", "这里") ? DirectorDestination.Aim
                    : Contains(where, "boss", "首领") ? DirectorDestination.Boss
                    : Contains(where, "船", "boat") ? DirectorDestination.Boat
                    : Contains(where, "队友", "好友", "朋友", "teammate", "我身边", "我旁边") ? DirectorDestination.Teammate
                    : Contains(where, "岛", "island", "安全点") ? DirectorDestination.Island : null;
                if (destination.HasValue)
                    return new DirectorIntent(DirectorAction.Go, ParseSubject(who), destination);
            }

            string appearance = ExtractAppearance(BossSkinRequest.Match(prompt));
            if (appearance != null) return new DirectorIntent(DirectorAction.BossSkin, appearance: appearance, create: true);
            if (Contains(prompt, "boss", "首领") && Contains(prompt, "支援", "援兵", "帮我炸", "帮我们炸", "攻击单位", "帮手"))
                return new DirectorIntent(DirectorAction.BossSupport);

            var gun = PistolCreation.Match(prompt);
            if (!gun.Success) gun = PistolRequest.Match(prompt);
            if (gun.Success && (IsDirectorRequest(prompt) || Contains(prompt, "pistol")))
            {
                appearance = ExtractAppearance(gun);
                if (appearance is "原版" or "普通" or "默认") appearance = null;
                return new DirectorIntent(DirectorAction.Weapon, appearance: appearance, create: appearance != null);
            }

            bool knownHead = Contains(prompt, "奶蛙", "奶娃", "外星小猫", "流汗黄豆", "电饭煲", "小丑头", "仙人球", "汉堡", "原版",
                "milk frog", "alien cat", "rice cooker", "sweat emoji", "clown", "cactus", "burger", "original");
            if (Contains(prompt, "头套", "换头", "head") || (knownHead && Contains(prompt, "换", "戴", "equip", "wear", "switch")))
            {
                var head = HeadRequest.Match(prompt);
                appearance = ExtractAppearance(head);
                if (appearance == null && prompt.StartsWith("换头 ", StringComparison.Ordinal)) appearance = CleanAppearance(prompt.Substring(3));
                if (appearance != null)
                    return new DirectorIntent(DirectorAction.Head, ParseSubject(head.Success ? prompt.Substring(0, head.Index) : ""), appearance: appearance,
                        create: Contains(prompt, "生成", "新头套", "做一个", "做个"));
            }
            return null;
        }

        private static DirectorSubject ParseSubject(string text)
        {
            if (Contains(text, "全员", "全体", "大家", "我们", "两人", "两个人", "我俩", "我和队友", "everyone", "both"))
                return DirectorSubject.All;
            if (Contains(text, "船", "boat")) return DirectorSubject.Boat;
            if (Contains(text, "队友", "朋友", "好友", "teammate", "对方")) return DirectorSubject.Teammate;
            return DirectorSubject.Self;
        }

        private static string ExtractAppearance(Match match) => match.Success ? CleanAppearance(match.Groups["name"].Value) : null;

        private static string CleanAppearance(string value)
        {
            if (value == null) return null;
            value = value.Trim().Trim('「', '」', '"', '\'', '“', '”');
            value = Regex.Replace(value, @"(?:的)?(?:头套|皮肤|外观)$", "", RegexOptions.IgnoreCase).Trim();
            if (value.Length == 0 || value.Length > 96) return null;
            foreach (char character in value)
                if (char.IsControl(character) || char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format) return null;
            return value;
        }

        internal JObject ToJson() => new JObject
        {
            ["action"] = Action.ToString(),
            ["subject"] = Subject.ToString(),
            ["destination"] = Destination.HasValue ? new JValue(Destination.Value.ToString()) : JValue.CreateNull(),
            ["appearance"] = Appearance != null ? new JValue(Appearance) : JValue.CreateNull(),
            ["create"] = Create
        };

        internal static DirectorIntent FromJson(JObject value)
        {
            if (value == null || !EnumValue(value["action"], out DirectorAction action) ||
                !EnumValue(value["subject"], out DirectorSubject subject) || value["create"]?.Type != JTokenType.Boolean)
                return null;
            DirectorDestination? destination = null;
            if (value["destination"]?.Type != JTokenType.Null)
            {
                if (!EnumValue(value["destination"], out DirectorDestination parsed)) return null;
                destination = parsed;
            }
            string appearance = null;
            if (value["appearance"]?.Type != JTokenType.Null)
            {
                if (value["appearance"]?.Type != JTokenType.String) return null;
                appearance = CleanAppearance((string)value["appearance"]);
                if (appearance == null) return null;
            }
            bool create = (bool)value["create"];
            if ((action == DirectorAction.Go) != destination.HasValue || (create && appearance == null) ||
                (action is DirectorAction.Head or DirectorAction.BossSkin && appearance == null) ||
                (action is DirectorAction.Go or DirectorAction.DuelStop or DirectorAction.BossSupport && appearance != null) ||
                (action == DirectorAction.Head && subject == DirectorSubject.Boat) ||
                (action is not (DirectorAction.Go or DirectorAction.Head) && subject != DirectorSubject.Self))
                return null;
            return new DirectorIntent(action, subject, destination, appearance, create);
        }

        private static bool EnumValue<T>(JToken token, out T result) where T : struct, Enum
        {
            result = default;
            return token?.Type == JTokenType.String && Enum.TryParse((string)token, out result) &&
                Enum.IsDefined(typeof(T), result) && string.Equals(result.ToString(), (string)token, StringComparison.Ordinal);
        }

        private static bool Contains(string text, params string[] words)
        {
            foreach (string word in words)
                if (text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }
}
