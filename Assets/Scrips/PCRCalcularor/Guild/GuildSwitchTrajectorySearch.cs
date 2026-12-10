using System;
using System.Collections.Generic;
using System.Linq;
using Elements.Battle;

namespace PCRCaculator.Guild
{
    internal sealed class GuildSwitchCandidate
    {
        internal readonly GuildStrictSwitchEvaluation Windows;
        internal readonly BattleSimulationResponse[] Runs;
        internal readonly double Fitness;
        internal readonly decimal Damage;
        internal List<List<int>> SemanticLanes;
        internal bool ReplayAttempted;
        private GuildSwitchMetrics metrics;

        internal GuildSwitchCandidate(GuildStrictSwitchEvaluation windows, BattleSimulationResponse[] runs)
        {
            Windows = windows;
            Runs = runs;
            Fitness = runs.Average(run => (double)run.OptimizationFitness.Value);
            Damage = runs.Sum(run => (decimal)run.OnceResult.currentDamage);
        }

        internal static GuildSwitchCandidate SolveProbe(IReadOnlyList<int> seeds, BattleSimulationResponse[] runs)
        {
            if (runs.Any(run => run?.Success != true || run.OnceResult == null || !run.OptimizationFitness.HasValue ||
                !GuildStrictSwitchArtifact.IsCompleted(run.Result)))
                throw new InvalidOperationException("开关轴试算未收到完整的战斗结果。");
            var windows = GuildStrictSwitchSolver.Evaluate(seeds, runs.Select(run => run.StrictSwitchRun).ToArray());
            if (windows.Status == GuildStrictSwitchStatus.Error) throw new InvalidOperationException(windows.Error);
            return windows.Input == null ? null : new GuildSwitchCandidate(windows, runs);
        }

        // The recommendation is for the solved map, not for the switches applied by a probe.
        internal GuildSwitchMetrics Metrics => metrics ??= GuildSwitchMetrics.Measure(
            Runs.Select(run => (IReadOnlyList<int>)run.StrictSwitchRun.Anchors).ToArray(), Windows.Input);
    }

    internal sealed class GuildSwitchTrajectorySearch
    {
        private sealed class Parent
        {
            internal readonly GuildSwitchCandidate Candidate;
            internal readonly List<StrictSwitchUb> Trace;
            internal readonly int[] Counts = new int[5];
            internal readonly int[] Last = Enumerable.Repeat(int.MaxValue, 5).ToArray();
            internal readonly int Total;
            internal readonly string Family;

            internal Parent(GuildSwitchCandidate candidate)
            {
                Candidate = candidate;
                Trace = candidate.Runs[0].StrictSwitchRun.UbTrace;
                foreach (var ub in Trace)
                {
                    if (ub.IsEnemy || ub.AnchorKey <= 0) continue;
                    int slot = (ub.AnchorKey - 1) % 6;
                    Counts[slot]++;
                    Last[slot] = ub.RealFrame;
                    Total++;
                }
                Family = string.Join(",", Counts);
            }
        }

        private readonly Random random;
        private readonly Queue<string> recent = new Queue<string>();
        private readonly HashSet<string> proposed = new HashSet<string>();
        private Parent[] parents = Array.Empty<Parent>();

        internal GuildSwitchTrajectorySearch(int seed) { random = new Random(seed); }

        internal void Observe(GuildSwitchCandidate candidate)
        {
            var parent = new Parent(candidate);
            var match = parents.FirstOrDefault(other => other.Trace.SequenceEqual(parent.Trace));
            if (match != null && (match.Candidate.Fitness > candidate.Fitness ||
                match.Candidate.Fitness == candidate.Fitness && match.Candidate.Metrics.OperationRows <= candidate.Metrics.OperationRows))
                return;

            var ranked = parents.Where(other => other != match).Append(parent)
                .OrderByDescending(other => other.Candidate.Fitness).ToArray();
            double best = ranked[0].Candidate.Fitness;
            var nearby = ranked.Where(other => other.Candidate.Fitness >= best * 0.90).ToArray();
            parents = ranked.Take(4)
                .Concat(nearby.GroupBy(other => other.Family).Select(family => family.First()).OrderByDescending(other => other.Total).Take(4))
                .Concat(Enumerable.Range(0, 5).SelectMany(slot => nearby.OrderByDescending(other => other.Counts[slot])
                    .ThenBy(other => other.Last[slot]).Take(1)))
                .Concat(nearby.Where(other => other.Candidate.Fitness >= best * 0.95)
                    .OrderBy(other => other.Candidate.Metrics.OperationRows).ThenBy(other => other.Candidate.Metrics.TotalPresses).Take(4))
                .Distinct().ToArray();
        }

        internal StrictSwitchInput Next()
        {
            if (parents.Length == 0) return null;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var parent = parents[random.Next(parents.Length)];
                int slot = -1;
                if (random.Next(4) == 0)
                {
                    var slots = Enumerable.Range(0, 5).Where(i => parent.Candidate.Windows.Input.Binding[i] > 0).ToArray();
                    slot = slots[random.Next(slots.Length)];
                    parent = parents.OrderByDescending(other => other.Counts[slot]).ThenBy(other => other.Last[slot]).First();
                }
                var candidate = parent.Candidate;
                var source = candidate.Windows.Input;
                var anchors = candidate.Runs[random.Next(candidate.Runs.Length)].StrictSwitchRun.Anchors;
                var bits = Enumerable.Range(0, 5).Where(i => source.Binding[i] > 0).Select(i => 1 << i).Append(1 << 5).ToArray();
                int bit = slot < 0 ? bits[random.Next(bits.Length)] : 1 << slot;
                int from = random.Next(5) == 0 ? 0 : random.Next(anchors.Count);
                int until = random.Next(4) switch
                {
                    0 => from + 1,
                    1 => Math.Min(anchors.Count, from + 1 + random.Next(Math.Max(1, anchors.Count / 8))),
                    2 => random.Next(from + 1, anchors.Count + 1),
                    _ => anchors.Count,
                };
                int mask = bit, value = bit & ~source.SwitchMap[anchors[random.Next(from, until)]];
                if (random.Next(8) == 0)
                {
                    var otherBits = bits.Where(other => other != bit).ToArray();
                    int other = otherBits[random.Next(otherBits.Length)];
                    mask |= other;
                    if (value == 0) value = other;
                }

                // Drop assignments redundant on every seed. Newly reached keys can then keep the live state.
                var operations = new Dictionary<int, byte> { [0] = source.SwitchMap[0] };
                foreach (var run in candidate.Runs)
                {
                    byte previous = source.SwitchMap[0];
                    foreach (int key in run.StrictSwitchRun.Anchors.Skip(1))
                    {
                        byte state = source.SwitchMap[key];
                        if (state != previous) operations[key] = state;
                        previous = state;
                    }
                }
                // Restore the original state at the first observed anchor after the interval, if reached.
                byte prior = source.SwitchMap[anchors[Math.Max(0, from - 1)]];
                for (int i = from; i <= until && i < anchors.Count; i++)
                {
                    int key = anchors[i];
                    byte state = source.SwitchMap[key];
                    if (i < until) state = (byte)((state & ~mask) | value);
                    if (state != prior || operations.ContainsKey(key)) operations[key] = state;
                    prior = state;
                }
                string signature = string.Join(";", operations.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value}"));
                if (!proposed.Add(signature)) continue;
                recent.Enqueue(signature);
                if (recent.Count > 512) proposed.Remove(recent.Dequeue());
                return new StrictSwitchInput { Binding = source.Binding, SwitchMap = operations, HoldUnlistedForSearch = true };
            }
            return null;
        }
    }
}
