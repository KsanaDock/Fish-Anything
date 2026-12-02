using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GullSync
{
    internal static class CatchPromptSize
    {
        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string ChineseDigits = "零〇一二两三四五六七八九";
        private const string ChineseUnits = "十百千";
        private static readonly char[] ChineseUnitCharacters = ChineseUnits.ToCharArray();
        private static readonly Regex Measurement = new Regex(
            @"(?<![a-z0-9_.,+\-" + ChineseDigits + ChineseUnits + @"点负])" +
            @"(?<number>[+\-]?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)|负?[" + ChineseDigits + ChineseUnits +
            @"]+(?:点[" + ChineseDigits + @"]+)?)\s*-?\s*" +
            @"(?<unit>毫米|厘米|公分|公尺|米|millimet(?:er|re)s?|centimet(?:er|re)s?|met(?:er|re)s?|mm|cm|m)(?![a-z0-9])", Options);

        private static readonly Regex PositionPrefix = new Regex(
            @"(?:\b(?:from|at|above|below|within|altitude\s+of|distance\s+of|range\s+of|radius\s+of)|" +
            @"\b(?:from|at)\s+(?:a\s+)?height\s+of|" +
            @"从(?:空中|天空)?|距离|离(?:开)?(?:我|玩家|地面|海面|这里)|距(?:我|玩家|地面|海面)|" +
            @"(?:我|玩家)的?(?:前方|前面|后方|后面|上方|上面|下方|下面)|相隔|射程|半径|飞行高度|海拔)" +
            @"\s*(?:为|约为|约|大约|大概|about\s+)?\s*$", Options);

        private static readonly Regex PositionSuffix = new Regex(
            @"^\s*(?:远|开外|之外|以外|外|处|的地方|高空|高处|高的空中|高的地方|空中|上方|下方|前方|后方|距离|" +
            @"(?:away|off|above|below|altitude|from|out|in\s+the\s+air)\b)", Options);

        private static readonly Regex DimensionPrefix = new Regex(
            @"(?:[长宽高厚]|长度|宽度|高度|厚度|尺寸|直径|[×x]|\b(?:length|width|height|thickness|diameter))" +
            @"\s*(?:为|约为|约|是|of\b|[:=])?\s*$", Options);

        private static readonly Regex DimensionSuffix = new Regex(
            @"^\s*-?\s*(?:[长宽高厚]|[×x]\s*(?=[0-9" + ChineseDigits + @"])|(?:long|wide|high|tall|thick|in diameter)\b)", Options);

        // Infer only from stated lengths. Placement and scale comparisons belong to the caller's fallback.
        internal static float? Read(string prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt)) return null;
            string text;
            try { text = prompt.Normalize(NormalizationForm.FormKC).Replace('\u2212', '-'); }
            catch (ArgumentException) { return null; }

            float? longest = null;
            bool allDimensions = true;
            foreach (Match match in Measurement.Matches(text))
            {
                string before = text.Substring(0, match.Index);
                string after = text.Substring(match.Index + match.Length);
                if (PositionPrefix.IsMatch(before) || PositionSuffix.IsMatch(after) ||
                    !TryNumber(match.Groups["number"].Value, out double value)) continue;

                string unit = match.Groups["unit"].Value.ToLowerInvariant();
                float meters = (float)(value * MetersPerUnit(unit));
                bool dimension = DimensionPrefix.IsMatch(before) || DimensionSuffix.IsMatch(after);
                if (longest.HasValue && longest.Value != meters && !(allDimensions && dimension)) return null;
                longest = longest.HasValue ? Math.Max(longest.Value, meters) : meters;
                allDimensions &= dimension;
            }
            return longest;
        }

        private static double MetersPerUnit(string unit) => unit switch
        {
            "毫米" or "mm" or "millimeter" or "millimeters" or "millimetre" or "millimetres" => .001d,
            "厘米" or "公分" or "cm" or "centimeter" or "centimeters" or "centimetre" or "centimetres" => .01d,
            _ => 1d
        };

        private static bool TryNumber(string number, out double value)
        {
            if (double.TryParse(number, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out value)) return true;

            bool negative = number[0] == '负';
            int start = negative ? 1 : 0;
            int point = number.IndexOf('点', start);
            int end = point < 0 ? number.Length : point;
            if (!TryChineseWhole(number, start, end, out value)) return false;
            if (point >= 0)
            {
                double place = .1d;
                for (int index = point + 1; index < number.Length; index++)
                {
                    value += Digit(number[index]) * place;
                    place *= .1d;
                }
            }
            if (negative) value = -value;
            return true;
        }

        private static bool TryChineseWhole(string number, int start, int end, out double value)
        {
            value = 0d;
            if (number.IndexOfAny(ChineseUnitCharacters, start, end - start) < 0)
            {
                for (int i = start; i < end; i++) value = value * 10d + Digit(number[i]);
                return true;
            }

            int previousUnit = int.MaxValue;
            int next = -1;
            bool skippedZero = false;
            for (int i = start; i < end; i++)
            {
                int digit = Digit(number[i]);
                if (digit >= 0)
                {
                    if (next >= 0) return false;
                    if (digit == 0) skippedZero = true;
                    else next = digit;
                    continue;
                }

                int unit = number[i] switch { '十' => 10, '百' => 100, '千' => 1000, _ => 0 };
                if (unit <= 0 || unit >= previousUnit || next < 0 && !(i == start && unit == 10)) return false;
                value += unit * Math.Max(1, next);
                previousUnit = unit;
                next = -1;
                skippedZero = false;
            }
            // A colloquial trailing digit after 百/千 may stand for tens/hundreds.
            if (next >= 0 && previousUnit >= 100 && !skippedZero) return false;
            value += Math.Max(0, next);
            return true;
        }

        private static int Digit(char value) => value switch
        {
            '零' or '〇' => 0,
            '一' => 1,
            '二' or '两' => 2,
            '三' => 3,
            '四' => 4,
            '五' => 5,
            '六' => 6,
            '七' => 7,
            '八' => 8,
            '九' => 9,
            _ => -1
        };
    }
}
