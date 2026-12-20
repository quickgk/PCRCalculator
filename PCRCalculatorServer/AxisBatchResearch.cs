#if AXIS_BATCH
using System;
using System.Collections.Generic;
using PCRCaculator.Guild;

namespace PCRCalculatorServer
{
    internal sealed partial class ServerOptimizationJob
    {
        // Counters are cumulative per job, protected by stateLock. Cache hits do not
        // re-run the solver and must not count as a second rejection or acceptance.
        private long windowOne, windowTwo, screenOne, screenTwo, semanticUnsolved, probeUnsolved;
        private long semanticAccepted, probeAccepted;
        private readonly long[] rejections = new long[10];
        private static readonly string[] reasons = { "damage", "rows", "tie", "frontier", "replay" };
        private decimal? rejectedMean;
        private int? rejectedRows, rejectedLimit, verifiedAt;
        private string rejectedReason, rejectedSource, verifiedSource;
        private int? lastRestart, bestScoreAt;
        private long restartCount, injected;
        private readonly List<string> verifiedEvents = new();
        private double? semanticHigh;
        private int? highRows, highLimit;
        private string highGate;

        private string RejectionLocked(GuildSwitchCandidate c)
        {
            if (PassesBaseline(c.Damage, c.Metrics.OperationRows)) return "frontier";
            if (c.Damage < baselineDamageSum) return "damage";
            return c.Metrics.OperationRows > baselineOperationRows ? "rows" : "tie";
        }

        private void TraceRejectedLocked(GuildSwitchCandidate c, string reason, bool semantic)
        {
            rejections[(semantic ? 0 : reasons.Length) + Array.IndexOf(reasons, reason)]++;
            decimal mean = c.Damage / Math.Max(1, seeds.Length);
            if (rejectedMean.HasValue && mean <= rejectedMean.Value) return;
            rejectedMean = mean;
            rejectedRows = c.Metrics.OperationRows;
            rejectedLimit = baselineOperationRows;
            rejectedReason = reason;
            rejectedSource = semantic ? "semantic" : "probe";
        }

        private void TraceSemanticLocked(GuildSwitchCandidate candidate, double? fitness, bool attempted, bool passed,
            string initialGate, int? initialLimit)
        {
            if (!config.StrictSwitches || !config.LightweightSwitches) return;
            // The initial Pareto check can precede a concurrent baseline change.
            // Report the gate at decision time, not a later reclassification.
            string gate = candidate == null ? "no_input" : !attempted ? initialGate : passed ? "proof_ok" : "replay";
            if (candidate == null) semanticUnsolved++;
            else if (!passed) TraceRejectedLocked(candidate, gate, true);
            if (!fitness.HasValue || (semanticHigh.HasValue && fitness.Value <= semanticHigh.Value)) return;
            semanticHigh = fitness;
            highRows = candidate?.Metrics.OperationRows;
            highLimit = initialLimit;
            highGate = gate;
        }

        private void AppendResearch(Dictionary<string, object> fields)
        {
            fields["window_1"] = windowOne;
            fields["window_2"] = windowTwo;
            fields["screen_1"] = screenOne;
            fields["screen_2"] = screenTwo;
            fields["semantic_no_input"] = semanticUnsolved;
            fields["probe_no_input"] = probeUnsolved;
            for (int i = 0; i < reasons.Length; i++)
            {
                fields["semantic_" + reasons[i]] = rejections[i];
                fields["probe_" + reasons[i]] = rejections[i + reasons.Length];
            }
            fields["semantic_accepted"] = semanticAccepted;
            fields["probe_accepted"] = probeAccepted;
            fields["high_score"] = semanticHigh;
            fields["high_rows"] = highRows;
            fields["high_limit"] = highLimit;
            fields["high_gate"] = highGate;
            fields["rejected_mean"] = rejectedMean;
            fields["rejected_rows"] = rejectedRows;
            fields["rejected_limit"] = rejectedLimit;
            fields["rejected_reason"] = rejectedReason;
            fields["rejected_source"] = rejectedSource;
            fields["best_score_at"] = bestScoreAt;
            fields["restarts"] = restartCount;
            fields["injected"] = injected;
            fields["last_restart"] = lastRestart;
            fields["verified_events"] = string.Join("|", verifiedEvents);
            verifiedEvents.Clear();
            fields["verified_at"] = verifiedAt;
            fields["verified_source"] = verifiedSource;
        }
    }
}
#endif
