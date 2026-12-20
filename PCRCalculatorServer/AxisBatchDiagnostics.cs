#if AXIS_BATCH
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Elements.Battle;

namespace PCRCalculatorServer
{
    // Batch jobs are serial. These counters span the dedicated simulation workers.
    // Read per-job deltas, so setup and validation outside the search are excluded.
    internal static class AxisMetrics
    {
        internal static readonly string BenchDir = Environment.GetEnvironmentVariable("PCRCALC_BENCH_DIR");
        internal static readonly bool Enabled = !string.IsNullOrEmpty(BenchDir) ||
            Environment.GetEnvironmentVariable("PCRCALC_AXIS_METRICS") == "1";
        internal static readonly Phase Setup = new(), Battle = new(), Response = new();

        internal sealed class Phase
        {
            private long ticks, bytes;
            internal long Bytes => Interlocked.Read(ref bytes);
            internal long Ticks => Interlocked.Read(ref ticks);
            internal Measurement Measure() => Enabled ? new Measurement(this) : default;

            // Use only around synchronous work on a single thread.
            internal readonly struct Measurement : IDisposable
            {
                private readonly Phase phase;
                private readonly long start, allocated;
                internal Measurement(Phase phase)
                {
                    this.phase = phase;
                    start = Stopwatch.GetTimestamp();
                    allocated = GC.GetAllocatedBytesForCurrentThread();
                }
                public void Dispose()
                {
                    if (phase == null) return;
                    Interlocked.Add(ref phase.ticks, Stopwatch.GetTimestamp() - start);
                    Interlocked.Add(ref phase.bytes, GC.GetAllocatedBytesForCurrentThread() - allocated);
                }
            }
        }

        internal readonly struct Point
        {
            private readonly long ticks, bytes;
            internal Point(Phase phase) { ticks = phase.Ticks; bytes = phase.Bytes; }
            internal double Milliseconds(Phase phase) => (phase.Ticks - ticks) * 1000d / Stopwatch.Frequency;
            internal long Bytes(Phase phase) => phase.Bytes - bytes;
        }
    }

    internal sealed partial class ServerOptimizationJob
    {
        private long claims;
        internal long EvaluationLimit = long.MaxValue;
        private readonly BenchOptions benchmark = BenchOptions.Read();
        private readonly int interval = int.TryParse(Environment.GetEnvironmentVariable("PCRCALC_AXIS_INTERVAL"),
            out int value) && value > 0 ? value : 100;
        private readonly AxisMetrics.Point setupStart = new(AxisMetrics.Setup);
        private readonly AxisMetrics.Point battleStart = new(AxisMetrics.Battle);
        private readonly AxisMetrics.Point responseStart = new(AxisMetrics.Response);
        private ServerSwitchCandidateDto verified;
        private readonly AxisFrameMetrics.Snapshot frameStart = new();
        private bool csvFailed;
        private int fixedCompleted;

        private sealed class BenchOptions
        {
            public string Mode { get; set; }
            public int SearchSeed { get; set; }
            public long DeadlineMs { get; set; }
            public int Count { get; set; }

            internal static BenchOptions Read()
            {
                if (string.IsNullOrEmpty(AxisMetrics.BenchDir)) return null;
                var b = JsonSerializer.Deserialize<BenchOptions>(File.ReadAllText(BenchFile("options.json")));
                if (b == null || b.Mode is not ("search" or "fixed" or "replay") ||
                    b.Count < 1 || b.Count > 1024 || b.DeadlineMs <= 0)
                    throw new InvalidDataException("Invalid benchmark options");
                return b;
            }
        }

        private static string BenchFile(string file) => Path.Combine(AxisMetrics.BenchDir, file);
        private bool BudgetReached() => benchmark != null &&
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= benchmark.DeadlineMs;

        // Independent of Snapshot(true), which would consume candidates awaiting export.
        private void WriteSampleLocked(string kind)
        {
            string path = benchmark == null ? Environment.GetEnvironmentVariable("PCRCALC_AXIS_CSV")
                : BenchFile("performance.csv");
            if (string.IsNullOrEmpty(path) || csvFailed) return;
            try
            {
                long ms = elapsed.ElapsedMilliseconds;
                long simulations = Interlocked.Read(ref totalSimulations);
                decimal divisor = Math.Max(1, seeds.Length);
                var fields = new Dictionary<string, object>
                {
                    ["job"] = JobId, ["kind"] = kind, ["generation"] = generation, ["eval"] = evaluatedCount,
                    ["ms"] = ms, ["sim"] = simulations, ["threads"] = maxConcurrency,
                    ["sim_s"] = simulations * 1000d / Math.Max(1, ms),
                    ["eval_s"] = evaluatedCount * 1000d / Math.Max(1, ms),
                    ["best_score"] = double.IsNegativeInfinity(bestScore) ? null : bestScore,
                    ["verified_mean"] = verified?.DamageSum / divisor, ["verified_rows"] = verified?.OperationRows,
                    ["baseline_mean"] = baselineDamageSum / divisor, ["baseline_rows"] = baselineOperationRows,
                    ["exact"] = exactCacheHits, ["prefix"] = cacheHits - exactCacheHits,
                    ["seed"] = seedCache?.Hits ?? 0, ["joined"] = seedCache?.Joined ?? 0,
                    ["evicted"] = exactCacheEvictions, ["seed_evicted"] = seedCache?.Evictions ?? 0,
                    ["checks"] = prefixComparisons, ["fast_reject"] = prefixFastRejects,
                    ["alloc"] = (finalAllocated ?? GC.GetTotalAllocatedBytes()) - allocatedAtStart,
                    ["gc_ms"] = ((finalPaused ?? GC.GetTotalPauseDuration()) - pausedAtStart).TotalMilliseconds,
                    ["rss"] = Environment.WorkingSet, ["managed"] = GC.GetTotalMemory(false),
                    ["setup_ms"] = setupStart.Milliseconds(AxisMetrics.Setup),
                    ["battle_ms"] = battleStart.Milliseconds(AxisMetrics.Battle),
                    ["response_ms"] = responseStart.Milliseconds(AxisMetrics.Response),
                    ["setup_alloc"] = setupStart.Bytes(AxisMetrics.Setup),
                    ["battle_alloc"] = battleStart.Bytes(AxisMetrics.Battle),
                    ["response_alloc"] = responseStart.Bytes(AxisMetrics.Response),
                    ["fixed_axes"] = fixedCompleted
                };
                AppendResearch(fields);
                frameStart.Append(fields);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream);
                if (stream.Length == 0) writer.WriteLine(string.Join(",", fields.Keys));
                writer.WriteLine(string.Join(",", fields.Values.Select(v => v is double d
                    ? d.ToString("0.###", CultureInfo.InvariantCulture) : Convert.ToString(v, CultureInfo.InvariantCulture))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                csvFailed = true;
                Console.Error.WriteLine("AXIS_PERF CSV: " + ex.Message);
            }
        }

        private void FinishMetricsLocked()
        {
            if (!AxisMetrics.Enabled) return;
            try
            {
                bool success = !cts.IsCancellationRequested && error == null;
                WriteSampleLocked(success ? "final" : "stopped");
                Console.Error.WriteLine($"AXIS_PERF job={JobId} ms={elapsed.ElapsedMilliseconds} eval={evaluatedCount} " +
                    $"sim={totalSimulations} exact={exactCacheHits} prefix={cacheHits-exactCacheHits} " +
                    $"seed={seedCache?.Hits ?? 0} joined={seedCache?.Joined ?? 0} evicted={exactCacheEvictions} " +
                    $"seed_evicted={seedCache?.Evictions ?? 0} checks={prefixComparisons} " +
                    $"alloc={finalAllocated - allocatedAtStart} gc_ms={(finalPaused.Value - pausedAtStart).TotalMilliseconds:F2} " +
                    $"fast_reject={prefixFastRejects}");
                if (benchmark == null || !success || csvFailed) return;
                if (benchmark.Mode == "search" ? evaluatedCount == 0 : fixedCompleted != benchmark.Count) return;
                File.WriteAllText(BenchFile("done.tmp"), JobId);
                File.Move(BenchFile("done.tmp"), BenchFile("done"));
            }
            catch (Exception ex)
            {
                // A full disk or closed log must never leave a completed job marked running.
                try { Console.Error.WriteLine("AXIS_PERF: " + ex.Message); } catch (IOException) { }
            }
        }

        private sealed class AxisSet
        {
            public int[] Seeds { get; set; }
            public List<List<List<int>>> Axes { get; set; }
        }

        // Replay raw semantic simulations in a fixed order. Skip GA, caches and early
        // screening, since an adaptive search is not a reproducible comparison workload.
        private async Task RunFixedAsync(CancellationToken token)
        {
            if (!config.StrictSwitches || seeds.Length != 5 || seeds.Distinct().Count() != 5)
                throw new InvalidOperationException("固定回放需要无目押和五个不同种子。");
            AxisSet set;
            if (benchmark.Mode == "replay")
            {
                set = JsonSerializer.Deserialize<AxisSet>(File.ReadAllText(BenchFile("axes.json")));
                if (set?.Seeds == null || !seeds.SequenceEqual(set.Seeds) || set.Axes?.Count != benchmark.Count ||
                    set.Axes.Any(axis => axis?.Count != 5 || axis.Any(l => l == null || l.Count > 2048)))
                    throw new InvalidDataException("回放种子或候选轴不匹配。");
            }
            else
            {
                set = new AxisSet { Seeds = seeds, Axes = new() };
                for (int i = 0; i < benchmark.Count; i++)
                {
                    var suffix = i == 0 && config.InitialSuffix?.Count == 5 ? config.InitialSuffix
                        : i % 2 == 0 ? CreateStructuredExplorationSuffixLocked(null) : CreateRandomSuffixLocked();
                    set.Axes.Add(CombineFull(suffix));
                }
                File.WriteAllText(BenchFile("axes.json"), JsonSerializer.Serialize(set));
            }

            using var trace = new StreamWriter(BenchFile("replay.jsonl"));
            const int batch = 8;
            for (int i = 0; i < set.Axes.Count; i += batch)
            {
                if (BudgetReached()) throw new TimeoutException("固定回放超过测试时限。");
                int count = Math.Min(batch, set.Axes.Count - i);
                var requests = new BattleSimulationRequest[count * seeds.Length];
                for (int j = 0; j < requests.Length; j++)
                    requests[j] = BuildSemanRequest(set.Axes[i + j / seeds.Length], seeds[j % seeds.Length]);
                var runs = await SimulateLimitedAsync(requests, token).ConfigureAwait(false);
                for (int j = 0; j < runs.Length; j++)
                {
                    var run = runs[j];
                    ValidateRunOrFail(run);
                    var sw = run.StrictSwitchRun;
                    if (!run.HasCurrentSeed || run.CurrentSeed != seeds[j % seeds.Length] ||
                        sw?.Seed != run.CurrentSeed || sw.Version != StrictSwitchRun.ProtocolVersion ||
                        !string.IsNullOrEmpty(sw.Error) || run.OnceResult == null || sw.UbTrace == null ||
                        sw.Windows == null || sw.Anchors == null)
                        throw new InvalidDataException("固定回放缺少种子、伤害或窗口数据。");
                    trace.WriteLine(JsonSerializer.Serialize(new {
                        axis = i + j / seeds.Length, seed = run.CurrentSeed, run.BattleFrames, run.Result,
                        damage = run.OnceResult.currentDamage, run.OptimizationFitness, run.SemanUBNum, run.SemanSkillCounts,
                        sw.Binding, sw.Anchors, sw.UbTrace, sw.AppliedStates, windows = sw.Windows.OrderBy(x => x.Key)
                    }));
                }
                fixedCompleted += count;
            }
        }
    }
}
#endif
