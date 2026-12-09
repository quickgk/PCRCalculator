using System;
using System.Collections.Generic;
using System.Linq;
using Elements.Battle;

namespace PCRCaculator.Guild
{
    internal enum GuildStrictSwitchStatus { Pending, Infeasible, WindowFeasible, Error }

    internal sealed class GuildStrictSwitchEvaluation
    {
        internal GuildStrictSwitchStatus Status { get; }
        // Only known once all requested samples have been validated.
        internal int? ViolationCount { get; }
        internal string Error { get; }
        // A candidate input, not a replay verification receipt.
        internal StrictSwitchInput Input { get; }
        internal string PlanError { get; }
        internal string ContextVersion { get; }

        internal GuildStrictSwitchEvaluation(GuildStrictSwitchStatus status,
            int? violationCount = null, string error = null, StrictSwitchInput input = null,
            string planError = null, string contextVersion = null)
        {
            Status = status;
            ViolationCount = violationCount;
            Error = error;
            Input = input;
            PlanError = planError;
            ContextVersion = contextVersion;
        }
    }

    internal static class GuildStrictSwitchSolver
    {
        private const int OpeningKey = 0;
        private const int SlotCount = 6;
        private const int StateCount = 64;

        // completedRuns is the contiguous prefix already received in request order. A missing
        // element of that prefix is an error, not a seed which legitimately missed an anchor.
        internal static GuildStrictSwitchEvaluation Evaluate(IReadOnlyList<int> seeds, IReadOnlyList<StrictSwitchRun> completedRuns)
        {
            if (seeds == null || seeds.Count == 0 || new HashSet<int>(seeds).Count != seeds.Count)
                return Failed("无目押评估需要非空且不重复的固定种子清单。");
            if (completedRuns == null || completedRuns.Count > seeds.Count)
                return Failed("无目押评估返回的样本数量无效。");

            var common = new Dictionary<int, ulong>();
            int[] binding = null;
            string contextVersion = null, planError = null;
            for (int i = 0; i < completedRuns.Count; i++)
            {
                int seed = seeds[i];
                var run = completedRuns[i];
                string sample = $"种子 {seed}（样本 {i + 1}）";
                if (run == null || run.Version != StrictSwitchRun.ProtocolVersion)
                    return Failed($"{sample} 缺少严格窗口记录或协议不匹配。");
                if (run.Seed != seed)
                    return Failed($"{sample} 未返回匹配的实际种子。");
                if (!string.IsNullOrEmpty(run.Error))
                    return Failed($"{sample}：{run.Error}");
                if (run.Anchors == null || run.Anchors.Count == 0 || run.Anchors[0] != OpeningKey ||
                    run.Windows == null || run.Windows.Count != run.Anchors.Count)
                    return Failed($"{sample} 缺少开场或锚点与窗口不完整。");

                ulong domain = ulong.MaxValue;
                if (run.Binding == null)
                    planError ??= $"{sample} 无法绑定开场角色与主 Boss。";
                else
                {
                    if (!TryGetDomain(run.Binding, out domain))
                        return Failed($"{sample} 的开场绑定无效。");
                    if (binding != null && !binding.SequenceEqual(run.Binding))
                        return Failed($"{sample} 的开场绑定与其他样本不符。");
                    binding ??= run.Binding;
                }
                if (string.IsNullOrWhiteSpace(run.ContextVersion))
                    planError ??= $"{sample} 缺少战斗上下文版本。";
                else
                {
                    if (contextVersion != null && !string.Equals(contextVersion, run.ContextVersion, StringComparison.Ordinal))
                        return Failed($"{sample} 的战斗上下文版本与其他样本不符。");
                    contextVersion ??= run.ContextVersion;
                }

                var occurrences = new int[SlotCount];
                for (int j = 0; j < run.Anchors.Count; j++)
                {
                    int key = run.Anchors[j];
                    if (j != 0)
                    {
                        if (key <= OpeningKey)
                            return Failed($"{sample} 的锚点 {key} 无效或重复。");
                        int slot = (key - 1) % SlotCount;
                        if ((key - 1) / SlotCount != occurrences[slot]++ || (run.Binding != null && run.Binding[slot] == 0))
                            return Failed($"{sample} 的锚点 {key} 未绑定、重复或发生次数不连续。");
                    }
                    if (!run.Windows.TryGetValue(key, out ulong choices) || (choices & ~domain) != 0)
                        return Failed($"{sample} 的锚点 {key} 缺少窗口或包含非法状态。");
                    common[key] = common.TryGetValue(key, out ulong previous) ? previous & choices : choices;
                }

                if (run.UbTrace == null)
                    planError ??= $"{sample} 缺少完整 UB 轨迹。";
                else if (!TraceMatchesAnchors(run))
                    return Failed($"{sample} 的 UB 轨迹与锚点顺序不符。");
            }

            int violations = common.Values.Count(choices => choices == 0);
            if (completedRuns.Count < seeds.Count)
                return new GuildStrictSwitchEvaluation(violations == 0 ? GuildStrictSwitchStatus.Pending : GuildStrictSwitchStatus.Infeasible);
            if (violations != 0)
                return new GuildStrictSwitchEvaluation(GuildStrictSwitchStatus.Infeasible, violations);
            if (planError != null)
                return new GuildStrictSwitchEvaluation(GuildStrictSwitchStatus.WindowFeasible, 0, planError: planError);

            // The first requested seed is the fixed chain, whether or not other seeds follow it.
            var referenceOrder = completedRuns[0].Anchors;
            var choicesByWindow = referenceOrder.Select(key => common[key]).ToArray();
            if (!GuildSwitchStateSolver.TrySolve(choicesByWindow, out var states))
                return new GuildStrictSwitchEvaluation(GuildStrictSwitchStatus.WindowFeasible, 0, planError: "公共窗口未能求得合法开关链。");
            var map = new Dictionary<int, byte>(common.Count);
            for (int i = 0; i < referenceOrder.Count; i++) map.Add(referenceOrder[i], states[i]);
            foreach (var window in common.OrderBy(entry => entry.Key))
                if (!map.ContainsKey(window.Key)) map.Add(window.Key, FewestEnabledSwitches(window.Value));
            var input = new StrictSwitchInput { Binding = binding.ToArray(), SwitchMap = map };
            return new GuildStrictSwitchEvaluation(GuildStrictSwitchStatus.WindowFeasible, 0,
                input: input, contextVersion: contextVersion);
        }

        private static GuildStrictSwitchEvaluation Failed(string message) =>
            new GuildStrictSwitchEvaluation(GuildStrictSwitchStatus.Error, error: message);

        private static bool TryGetDomain(int[] binding, out ulong domain)
        {
            domain = 0;
            if (binding.Length != SlotCount || binding[SlotCount - 1] <= 0) return false;
            int availableSet = 0;
            for (int slot = 0; slot < SlotCount - 1; slot++)
            {
                if (binding[slot] < 0) return false;
                if (binding[slot] > 0) availableSet |= 1 << slot;
            }
            if (availableSet == 0) return false;
            int allowed = availableSet | (1 << (SlotCount - 1)); // AUTO is not tied to a SET slot.
            for (int state = 0; state < StateCount; state++)
                if ((state & ~allowed) == 0) domain |= 1UL << state;
            return true;
        }

        private static bool TraceMatchesAnchors(StrictSwitchRun run)
        {
            int nextAnchor = 1; // The opening is not a UB.
            for (int i = 0; i < run.UbTrace.Count; i++)
            {
                var ub = run.UbTrace[i];
                if (ub.Order != i || ub.AnchorKey < OpeningKey) return false;
                if (ub.AnchorKey == OpeningKey) continue; // Accepted UB, not an input window.
                if (nextAnchor == run.Anchors.Count || run.Anchors[nextAnchor++] != ub.AnchorKey) return false;
            }
            return nextAnchor == run.Anchors.Count;
        }

        private static byte FewestEnabledSwitches(ulong choices)
        {
            int best = -1, fewestBits = SlotCount + 1;
            for (int state = 0; state < StateCount; state++)
            {
                if ((choices & (1UL << state)) == 0) continue;
                int bits = GuildSwitchStateSolver.CountBits(state);
                if (bits >= fewestBits) continue;
                best = state;
                fewestBits = bits;
            }
            return (byte)best; // Every window has already been checked nonempty.
        }
    }
}
