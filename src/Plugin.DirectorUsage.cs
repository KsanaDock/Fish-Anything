using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private sealed class DirectorUsageSession
        {
            internal int Turns, TokenTurns, DeltaTurns;
            internal decimal Tokens, BalanceDelta;
            internal double Seconds;
            internal string Last, Breakdown, Totals, Quota;
            internal JObject QuotaSnapshot;
            internal decimal? Balance;
            internal long AccountRead;
            internal bool PartialTokens;
        }

        private readonly Dictionary<string, DirectorUsageSession> directorUsage = new Dictionary<string, DirectorUsageSession>();

        private DirectorUsageSession UsageFor(string provider)
        {
            if (!directorUsage.TryGetValue(provider, out var usage))
                directorUsage[provider] = usage = new DirectorUsageSession();
            return usage;
        }

        private string RecordDirectorTurn(string provider, long started, JObject result)
        {
            if (provider == null || started == 0) return null;
            var session = UsageFor(provider);
            double seconds = Math.Max(0, (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);
            var usage = result?["usage"] as JObject;
            var credits = result?["credits"] as JObject;
            decimal? input = ReadCount(usage, "inputTokens");
            decimal? output = ReadCount(usage, "outputTokens");
            decimal? total = ReadCount(usage, "totalTokens");
            decimal? delta = ReadAmount(credits, "balanceDelta", signed: true);
            bool partialTokens = usage?["partial"]?.Type == JTokenType.Boolean && (bool)usage["partial"];
            session.Turns++;
            session.Seconds += seconds;
            if (total.HasValue)
            {
                session.Tokens += total.Value;
                session.TokenTurns++;
                session.PartialTokens |= partialTokens;
            }
            if (delta.HasValue)
            {
                session.BalanceDelta += delta.Value;
                session.DeltaTurns++;
            }
            if (result != null) ReadDirectorAccountUsage(provider, result, started, mergeQuota: true);

            var headline = new List<string> { I18n.T($"{seconds:0.0} 秒", $"{seconds:0.0}s") };
            if (total.HasValue)
                headline.Add((partialTokens ? I18n.T("已返回 ", "Partial ") : "") + $"{total.Value:N0} " + I18n.T("Token", "tokens"));
            if (delta.HasValue)
                headline.Add(I18n.T($"余额变化 {delta.Value:+0.##;-0.##;0} 积分", $"Credits {delta.Value:+0.##;-0.##;0}"));
            session.Last = string.Join("  ·  ", headline);

            var details = new List<string>();
            if (input.HasValue) details.Add(I18n.T($"输入 {input.Value:N0}", $"In {input.Value:N0}"));
            if (output.HasValue) details.Add(I18n.T($"输出 {output.Value:N0}", $"Out {output.Value:N0}"));
            if (ReadCount(usage, "cachedInputTokens") is decimal cached) details.Add(I18n.T($"缓存 {cached:N0}", $"Cached {cached:N0}"));
            if (ReadCount(usage, "reasoningOutputTokens") is decimal reasoning) details.Add(I18n.T($"推理 {reasoning:N0}", $"Reasoning {reasoning:N0}"));
            if (details.Count == 0 && !total.HasValue && !delta.HasValue) details.Add(I18n.T("服务未返回用量", "No usage reported"));
            session.Breakdown = string.Join("  ·  ", details);

            var totals = new List<string> { I18n.T($"本次开游戏 {session.Turns} 条", $"Session {session.Turns} runs"), I18n.T($"{session.Seconds:0.0} 秒", $"{session.Seconds:0.0}s") };
            if (session.TokenTurns > 0)
                totals.Add((session.TokenTurns < session.Turns || session.PartialTokens ? I18n.T("已统计 ", "Counted ") : "") + $"{session.Tokens:N0} " + I18n.T("Token", "tokens"));
            if (session.DeltaTurns > 0)
                totals.Add(I18n.T($"已统计余额净变化 {session.BalanceDelta:+0.##;-0.##;0} 积分", $"Net credits {session.BalanceDelta:+0.##;-0.##;0}"));
            session.Totals = string.Join("  ·  ", totals);
            return session.Last;
        }

        private void ReadDirectorAccountUsage(string provider, JObject result, long started, bool mergeQuota = false)
        {
            var session = UsageFor(provider);
            if (started < session.AccountRead) return;
            if (provider == "codex" && result["quota"] is JObject quota)
            {
                session.QuotaSnapshot = mergeQuota && session.QuotaSnapshot != null
                    ? MergeDirectorQuota(session.QuotaSnapshot, quota) : quota;
                session.Quota = FormatDirectorQuota(session.QuotaSnapshot);
                session.AccountRead = started;
            }
            else if (provider == "credits")
            {
                decimal? balance = ReadAmount(result["credits"] as JObject, "balance") ??
                    ReadAmount(result["data"] as JObject, "credits");
                if (balance.HasValue)
                {
                    session.Balance = balance;
                    session.AccountRead = started;
                }
            }
        }

        private void InvalidateDirectorAccountUsage(string provider, long started)
        {
            var session = UsageFor(provider);
            if (started < session.AccountRead) return;
            session.Quota = null;
            session.QuotaSnapshot = null;
            session.Balance = null;
            session.AccountRead = started;
        }

        private static JObject MergeDirectorQuota(JObject previous, JObject update)
        {
            var merged = (JObject)previous.DeepClone();
            if (update["windows"] is JArray updated)
            {
                var windows = merged["windows"] as JArray;
                if (windows == null) merged["windows"] = windows = new JArray();
                foreach (var window in updated.OfType<JObject>())
                {
                    string kind = (string)window["kind"];
                    if (kind is not ("primary" or "secondary")) continue;
                    var existing = windows.OfType<JObject>().FirstOrDefault(item => (string)item["kind"] == kind);
                    if (existing == null) windows.Add(window);
                    else existing.Merge(window);
                }
            }
            if (update["creditBalance"] != null) merged["creditBalance"] = update["creditBalance"];
            if (update["unlimited"] != null) merged["unlimited"] = update["unlimited"];
            return merged;
        }

        private static string FormatDirectorQuota(JObject quota)
        {
            var lines = new List<string>();
            if (quota["windows"] is JArray windows)
            {
                for (int i = 0; i < Math.Min(windows.Count, 2); i++)
                {
                    var window = windows[i] as JObject;
                    if (!(ReadAmount(window, "usedPercent") is decimal used)) continue;
                    var minutes = ReadCount(window, "windowMinutes");
                    string name = minutes switch
                    {
                        >= 1440m => $"{minutes.Value / 1440m:0.##} 天",
                        >= 60m => $"{minutes.Value / 60m:0.##} 小时",
                        > 0m => $"{minutes.Value:0} 分钟",
                        _ => "用量"
                    };
                    string line = $"{name}额度剩余 {100m - Math.Min(100m, used):0.#}%";
                    if (ReadCount(window, "resetsAt") is decimal reset && reset > 0m && reset < 253402214399m)
                    {
                        var when = DateTimeOffset.FromUnixTimeSeconds((long)reset).ToLocalTime();
                        line += $"  ·  {when:MM-dd HH:mm} 重置";
                    }
                    lines.Add(line);
                }
            }
            if (quota["unlimited"]?.Type == JTokenType.Boolean && (bool)quota["unlimited"])
                lines.Add("Codex 额外点数不限");
            else if (ReadAmount(quota, "creditBalance") is decimal balance)
                lines.Add($"Codex 额外点数余额 {balance:0.##}");
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }

        private void DrawDirectorUsage(string provider, CatchPanelSkin panel)
        {
            directorUsage.TryGetValue(provider, out var session);
            if (provider == "codex" && session?.Quota != null)
                GUILayout.Label(session.Quota, panel.Status);
            if (provider == "credits" && session?.Balance is decimal balance)
                GUILayout.Label(I18n.T($"积分余额 {balance:0.##}", $"Credit Balance: {balance:0.##}"), panel.Label);

            GUILayout.Space(7);
            if (session?.Last == null)
            {
                GUILayout.Label(I18n.T("执行一次 F11 指令后，这里会显示用量和耗时。", "Usage and latency appear here after running an F11 command."), panel.Muted);
                return;
            }

            GUILayout.Label(I18n.T("最近一条  ·  ", "Last run  ·  ") + session.Last, panel.Label);
            if (!string.IsNullOrEmpty(session.Breakdown)) GUILayout.Label(session.Breakdown, panel.Muted);
            GUILayout.Label(session.Totals, panel.Status);
            if (session.DeltaTurns > 0)
                GUILayout.Label(I18n.T("余额变化可能包含同账号其他设备的用量。", "Balance change may include usage from other devices on the same account."), panel.Muted);
        }

        private static decimal? ReadAmount(JObject source, string key, bool signed = false)
        {
            var token = source?[key];
            if (token?.Type is not (JTokenType.Float or JTokenType.Integer)) return null;
            return decimal.TryParse(token.ToString(Newtonsoft.Json.Formatting.None), NumberStyles.Float,
                CultureInfo.InvariantCulture, out decimal value) && (signed || value >= 0m) &&
                value >= -9007199254740991m && value <= 9007199254740991m ? value : null;
        }

        private static decimal? ReadCount(JObject source, string key) =>
            source?[key]?.Type == JTokenType.Integer ? ReadAmount(source, key) : null;
    }
}
