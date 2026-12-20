using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Elements;
using Elements.Battle;
using PCRCaculator;
using PCRCaculator.Guild;

namespace PCRCalculatorServer
{
    public sealed class ServerOptimizationStartRequest
    {
        public BattleSimulationRequest Template { get; set; }
        public List<List<int>> AllowedValues { get; set; }
        public List<List<int>> FixedPrefix { get; set; }
        public List<List<int>> InitialSuffix { get; set; }
        public int PopulationMin { get; set; } = 50;
        public int PopulationMax { get; set; } = 1000;
        public SemanOptimizationTarget Target { get; set; }
        public int TpDemand { get; set; }
        public bool StrictSwitches { get; set; }
        public bool LightweightSwitches { get; set; }
        public List<int> Seeds { get; set; }
        public int MaxConcurrency { get; set; }
        public decimal? BaselineDamageSum { get; set; }
        public int? BaselineOperationRows { get; set; }
    }

    public sealed class ServerBaselineUpdateRequest
    {
        public decimal? BaselineDamageSum { get; set; }
        public int? BaselineOperationRows { get; set; }
    }

    public sealed class ServerSwitchCandidateDto
    {
        public long Version { get; set; }
        public StrictSwitchInput Input { get; set; }
        public BattleSimulationResponse[] Runs { get; set; }
        public decimal DamageSum { get; set; }
        public int OperationRows { get; set; }
        public int TotalPresses { get; set; }
        public List<List<int>> SemanticLanes { get; set; }
        public bool FromSemantic { get; set; }
    }

    public sealed class ServerPopulationEntry
    {
        public List<List<int>> Full { get; set; }
        public List<List<int>> Suffix { get; set; }
        public double? Fitness { get; set; }
    }

    public sealed class ServerOptimizationStatus
    {
        public string JobId { get; set; }
        public bool Running { get; set; }
        public string Error { get; set; }
        public int Generation { get; set; }
        public long EvaluatedCount { get; set; }
        public long TotalSimulations { get; set; }
        public long CacheHits { get; set; }
        public long ExactCacheHits { get; set; }
        public long PrefixCacheHits { get; set; }
        public long PrefixComparisons { get; set; }
        public long PrefixFastRejects { get; set; }
        public long ExactCacheEvictions { get; set; }
        public long SeedCacheHits { get; set; }
        public long SeedCacheJoins { get; set; }
        public long SeedCacheEvictions { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public long ProcessAllocatedBytesDelta { get; set; }
        public double ProcessGcPauseMillisecondsDelta { get; set; }
        public int FeasibleCount { get; set; }
        public int SurvivingFamilyCount { get; set; }
        public double? LatestDamage { get; set; }
        public double? BestScore { get; set; }
        public List<List<int>> BestLanes { get; set; }
        public List<ServerSwitchCandidateDto> PendingSwitchCandidates { get; set; }
        public string Summary { get; set; }
    }

    internal static class OptimizationJobManager
    {
        private static readonly ConcurrentDictionary<string, ServerOptimizationJob> Jobs = new();

        internal static ServerOptimizationStatus Start(ServerOptimizationStartRequest request)
        {
            if (request?.Template == null)
                throw new ArgumentException("Missing optimization template.");
            if (request.AllowedValues == null || request.AllowedValues.Count != 5 || request.AllowedValues.Any(v => v == null || v.Count == 0))
                throw new ArgumentException("AllowedValues must contain 5 non-empty lanes.");

            // Stop any running previous jobs to prevent orphan CPU usage, and trim old stopped jobs.
            foreach (var kv in Jobs)
            {
                if (kv.Value.IsRunning)
                    kv.Value.Stop();
            }
            if (Jobs.Count > 4)
            {
                foreach (var kv in Jobs)
                {
                    if (!kv.Value.IsRunning)
                        Jobs.TryRemove(kv.Key, out _);
                }
            }

            var job = new ServerOptimizationJob(request);
            Jobs[job.JobId] = job;
            job.Start();
            return job.Snapshot(drainCandidates: false);
        }

        internal static ServerOptimizationStatus GetStatus(string jobId)
        {
            return !string.IsNullOrEmpty(jobId) && Jobs.TryGetValue(jobId, out var job) ? job.Snapshot(drainCandidates: true) : null;
        }

        internal static List<ServerPopulationEntry> GetPopulation(string jobId)
        {
            return !string.IsNullOrEmpty(jobId) && Jobs.TryGetValue(jobId, out var job) ? job.ExportPopulation() : null;
        }

        internal static bool UpdateBaseline(string jobId, ServerBaselineUpdateRequest request)
        {
            if (string.IsNullOrEmpty(jobId) || request == null || !Jobs.TryGetValue(jobId, out var job))
                return false;
            job.UpdateBaseline(request.BaselineDamageSum, request.BaselineOperationRows);
            return true;
        }

        internal static bool Stop(string jobId)
        {
            if (string.IsNullOrEmpty(jobId) || !Jobs.TryGetValue(jobId, out var job))
                return false;
            job.Stop();
            return true;
        }
    }

    internal sealed partial class ServerOptimizationJob
    {
        private const int PrefixCapacity = 8192;
        private const int MaxPrefixChecks = 64;
        private const int SurrogateMinSamples = 32;
        private const int SkillSlotCount = 15;
        private static readonly long IdleTimeoutTicks = TimeSpan.FromSeconds(60).Ticks;

        private sealed class Individual
        {
            internal List<List<int>> Suffix;
            internal List<List<int>> Full;
            internal double? Fitness;
            internal double SortScore;
            internal List<int> UbCounts;
            internal List<int> SkillCounts;
            internal string Fingerprint;
            internal string FamilyKey;
        }

        private sealed class CachedEval
        {
            internal double? Fitness;
            internal List<int> UbCounts;
            internal List<int> SkillCounts;
            internal int[][] EffectivePrefix;
            internal ulong SecondMask;
            internal ulong SecondValues;
        }

        internal readonly string JobId = Guid.NewGuid().ToString("N");
        private readonly ServerOptimizationStartRequest config;
        private readonly BattleSimulationRequest template;
        private readonly SemanOptimizationTarget effectiveTarget;
        private readonly int[] seeds;
        private readonly bool useSequenceCache;
        private readonly List<List<int>> fixedPrefix;
        private readonly int popCap;
        private readonly int genStep;
        private readonly int maxConcurrency;
        private readonly SemaphoreSlim simGate;
        private readonly CancellationTokenSource cts = new();

        private readonly object stateLock = new();
        private readonly List<Individual> population = new();
        private readonly Dictionary<string, int> populationSlots = new(StringComparer.Ordinal);
        private readonly List<Individual> feasibleParents = new();
        private readonly List<double> stageScores = new();
        private bool populationViewDirty = true;
        private OptimizationFifo<string, CachedEval> exactCache;
        private readonly SeedSimulationCache seedCache;
        private readonly Dictionary<(int, int, int, int, int), LinkedList<CachedEval>> prefixBuckets = new();
        private readonly Queue<(int, int, int, int, int)> prefixOrder = new();
        private readonly ConcurrentQueue<List<List<int>>> pendingSuffixQueue = new();
        private readonly ServerSurrogateModel surrogate = new();
        private readonly GuildSwitchTrajectorySearch trajectory;
        private readonly Random rng = new();
        private readonly int[] maxObservedUb = { 2, 2, 2, 2, 2 };

        // Allowed genes partitioned per lane for strict-switch-friendly exploration while staying within AllowedValues.
        private readonly int[][] allowedFriendly;
        private readonly int[][] allowedPreserve;
        private readonly bool[] hasRushZero;

        // Pareto front keyed by OperationRows for lightweight switch search.
        private readonly Dictionary<int, ServerSwitchCandidateDto> paretoFront = new();
        private long lastDrainedVersion;

        private volatile bool running;
        private string error;
        private long lastPollUtcTicks = DateTime.UtcNow.Ticks;
        private long evaluatedCount;
        private long totalSimulations;
        private long cacheHits;
        private long exactCacheHits;
        private long prefixComparisons;
        private long prefixFastRejects;
        private long exactCacheEvictions;
        private readonly System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();
        private readonly long allocatedAtStart = GC.GetTotalAllocatedBytes();
        private readonly TimeSpan pausedAtStart = GC.GetTotalPauseDuration();
        private long? finalAllocated;
        private TimeSpan? finalPaused;
        private int generation;
        private int lastCatastropheGen;
        private double bestScore = double.NegativeInfinity;
        private List<List<int>> bestLanes;
        private double? latestDamage;
        private long switchCandidateVersion;
        private decimal? baselineDamageSum;
        private int? baselineOperationRows;

        internal bool IsRunning => running;

        private readonly Func<BattleSimulationRequest, CancellationToken, Task<BattleSimulationResponse>> simulateSingle;

        internal ServerOptimizationJob(ServerOptimizationStartRequest request,
            Func<BattleSimulationRequest, CancellationToken, Task<BattleSimulationResponse>> simulate = null)
        {
            simulateSingle = simulate ?? ApiController.SimulateSingleAsync;
#if AXIS_BATCH
            if (benchmark != null)
                rng = new Random(benchmark.SearchSeed);
#endif
            config = request;
            template = request.Template;
            effectiveTarget = request.Target == SemanOptimizationTarget.ExpectedDamage
                ? SemanOptimizationTarget.RealDamage : request.Target;
            seeds = request.Seeds != null && request.Seeds.Count > 0 ? request.Seeds.ToArray() : Array.Empty<int>();
            int exactCapacity = OptimizationFifo<string, CachedEval>.ReadCapacity("PCRCALC_EXACT_CACHE_ENTRIES", 32768, 262144);
            int seedCapacity = OptimizationFifo<string, CachedEval>.ReadCapacity("PCRCALC_SEED_CACHE_ENTRIES", 2048, 32768);
#if AXIS_BATCH
            bool joinOnly = Environment.GetEnvironmentVariable("PCRCALC_SEED_JOIN_ONLY") == "1";
            if (joinOnly) seedCapacity = 0;
#endif
            useSequenceCache = exactCapacity > 0 && (seeds.Length > 0 || template.Settings?.UseFixedRandomSeed == true);
            exactCache = new(exactCapacity);
#if AXIS_BATCH
            if (seeds.Length > 0 && (seedCapacity > 0 || joinOnly))
#else
            if (seeds.Length > 0 && seedCapacity > 0)
#endif
                seedCache = new(seedCapacity, config.StrictSwitches);
            fixedPrefix = Enumerable.Range(0, 5)
                .Select(i => request.FixedPrefix != null && i < request.FixedPrefix.Count && request.FixedPrefix[i] != null
                    ? new List<int>(request.FixedPrefix[i]) : new List<int>())
                .ToList();
            genStep = Math.Max(16, request.PopulationMin);
            popCap = Math.Max(genStep, request.PopulationMax);
            int totalCores = Math.Max(1, ProcessorHelper.GetTotalLogicalProcessorCount());
            maxConcurrency = request.MaxConcurrency > 0 ? Math.Min(request.MaxConcurrency, totalCores) : totalCores;
            simGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            baselineDamageSum = request.BaselineDamageSum;
            baselineOperationRows = request.BaselineOperationRows;

            allowedFriendly = new int[5][];
            allowedPreserve = new int[5][];
            hasRushZero = new bool[5];
            for (int lane = 0; lane < 5; lane++)
            {
                var allowed = request.AllowedValues[lane];
                int autoCode = 10000 + lane * 1000 + 900;
                hasRushZero[lane] = allowed.Contains(0);
                var friendly = new List<int>();
                var preserve = new List<int>();
                for (int i = 0; i < allowed.Count; i++)
                {
                    int v = allowed[i];
                    bool isAuto = v == autoCode;
                    bool isUbAnchor = v >= 10000 && v < 20000 && (v / 100 % 10) == 1 && (v % 10) == 0;
                    if (v == 0 || isAuto || isUbAnchor)
                        friendly.Add(v);
                    if (isAuto || isUbAnchor)
                        preserve.Add(v);
                }
                allowedFriendly[lane] = friendly.Count > 0 ? friendly.Distinct().ToArray() : allowed.Distinct().ToArray();
                allowedPreserve[lane] = preserve.Count > 0 ? preserve.Distinct().ToArray() : allowedFriendly[lane];
            }

            if (request.LightweightSwitches && fixedPrefix.All(l => l.Count == 0) && seeds.Length > 0)
                trajectory = new GuildSwitchTrajectorySearch(seeds[0]);
        }

        internal void Start()
        {
            running = true;
            Interlocked.Exchange(ref lastPollUtcTicks, DateTime.UtcNow.Ticks);
            Task.Run(RunLoop);
        }

        internal void Stop()
        {
            running = false;
            try { cts.Cancel(); } catch { }
        }

        internal void UpdateBaseline(decimal? damageSum, int? operationRows)
        {
            lock (stateLock)
            {
                baselineDamageSum = damageSum;
                baselineOperationRows = operationRows;
                if (baselineDamageSum.HasValue && baselineOperationRows.HasValue && paretoFront.Count > 0)
                {
                    var stale = paretoFront.Values
                        .Where(e => !PassesBaseline(e.DamageSum, e.OperationRows))
                        .Select(e => e.OperationRows)
                        .ToList();
                    foreach (var r in stale)
                        paretoFront.Remove(r);
                }
            }
        }

        private void FailJob(string message)
        {
            lock (stateLock)
            {
                if (string.IsNullOrEmpty(error))
                    error = message;
            }
            Stop();
        }

        internal List<ServerPopulationEntry> ExportPopulation()
        {
            lock (stateLock)
            {
                return population
                    .OrderByDescending(p => p.SortScore)
                    .Select(p => new ServerPopulationEntry
                    {
                        Full = p.Full.Select(l => new List<int>(l)).ToList(),
                        Suffix = p.Suffix.Select(l => new List<int>(l)).ToList(),
                        Fitness = p.Fitness,
                    }).ToList();
            }
        }

        internal ServerOptimizationStatus Snapshot(bool drainCandidates)
        {
            Interlocked.Exchange(ref lastPollUtcTicks, DateTime.UtcNow.Ticks);
            lock (stateLock)
            {
                var feasibleList = population.Where(p => p.Fitness.HasValue).ToList();
                int feasible = feasibleList.Count;
                int familyCount = feasibleList.Select(p => p.FamilyKey).Distinct().Count();
                string summary;
                if (config.LightweightSwitches)
                {
                    var top = paretoFront.Values
                        .OrderByDescending(c => c.DamageSum)
                        .ThenBy(c => c.OperationRows)
                        .ThenBy(c => c.TotalPresses)
                        .FirstOrDefault();
                    summary = top == null
                        ? baselineDamageSum.HasValue && baselineOperationRows.HasValue
                            ? $"已评估 {evaluatedCount}（缓存 {cacheHits}），暂无更优开关轴"
                            : $"已评估 {evaluatedCount}（缓存 {cacheHits}），暂无可用开关轴"
                        : $"已评估 {evaluatedCount}（缓存 {cacheHits}），候选最优 {top.DamageSum / Math.Max(1, seeds.Length):N0}（{top.OperationRows}行/{top.TotalPresses}键）";
                }
                else
                {
                    var scores = feasibleList.Select(p => p.Fitness.Value).ToList();
                    summary = scores.Count == 0
                        ? $"已评估 {evaluatedCount}，暂无无目押"
                        : $"可用 {feasible}/{population.Count}  [{scores.Min():N0}, {scores.Max():N0}] {scores.Average():N0}（缓存 {cacheHits}）";
                }

                List<ServerSwitchCandidateDto> drained = null;
                if (drainCandidates && paretoFront.Count > 0)
                {
                    var fresh = paretoFront.Values
                        .Where(c => c.Version > lastDrainedVersion)
                        .OrderBy(c => c.Version)
                        .ToList();
                    if (fresh.Count > 0)
                    {
                        drained = fresh;
                        lastDrainedVersion = fresh[fresh.Count - 1].Version;
                    }
                }

                return new ServerOptimizationStatus
                {
                    JobId = JobId,
                    Running = running,
                    Error = error,
                    Generation = generation,
                    EvaluatedCount = evaluatedCount,
                    TotalSimulations = Interlocked.Read(ref totalSimulations),
                    CacheHits = cacheHits,
                    ExactCacheHits = exactCacheHits,
                    PrefixCacheHits = cacheHits - exactCacheHits,
                    PrefixComparisons = prefixComparisons,
                    PrefixFastRejects = prefixFastRejects,
                    ExactCacheEvictions = exactCacheEvictions,
                    SeedCacheHits = seedCache?.Hits ?? 0,
                    SeedCacheJoins = seedCache?.Joined ?? 0,
                    SeedCacheEvictions = seedCache?.Evictions ?? 0,
                    ElapsedMilliseconds = elapsed.ElapsedMilliseconds,
                    ProcessAllocatedBytesDelta = (finalAllocated ?? GC.GetTotalAllocatedBytes()) - allocatedAtStart,
                    ProcessGcPauseMillisecondsDelta = ((finalPaused ?? GC.GetTotalPauseDuration()) - pausedAtStart).TotalMilliseconds,
                    FeasibleCount = feasible,
                    SurvivingFamilyCount = familyCount,
                    LatestDamage = latestDamage,
                    BestScore = double.IsNegativeInfinity(bestScore) ? (double?)null : bestScore,
                    BestLanes = bestLanes?.Select(l => new List<int>(l)).ToList(),
                    PendingSwitchCandidates = drained,
                    Summary = summary,
                };
            }
        }

        private async Task RunLoop()
        {
            try
            {
                int concurrency = Math.Max(1, maxConcurrency);
                var token = cts.Token;

#if AXIS_BATCH
                AxisSkillCache.BeginJob();
                if (benchmark?.Mode == "fixed" || benchmark?.Mode == "replay")
                {
                    await RunFixedAsync(token).ConfigureAwait(false);
                    return;
                }
#endif
                pendingSuffixQueue.Enqueue(Enumerable.Range(0, 5).Select(_ => new List<int> { 0 }).ToList());
                if (config.InitialSuffix != null && config.InitialSuffix.Count == 5)
                    pendingSuffixQueue.Enqueue(config.InitialSuffix.Select(l => l != null ? new List<int>(l) : new List<int>()).ToList());
                while (pendingSuffixQueue.Count < genStep)
                {
                    List<List<int>> seedSuffix;
                    lock (stateLock)
                    {
                        seedSuffix = config.StrictSwitches && rng.NextDouble() < 0.65
                            ? CreateStructuredExplorationSuffixLocked(null)
                            : CreateRandomSuffixLocked();
                    }
                    pendingSuffixQueue.Enqueue(seedSuffix);
                }

#if AXIS_BATCH
                BeginEpochs();
                do
                {
#endif
                var workers = new Task[concurrency];
                for (int w = 0; w < concurrency; w++)
                {
                    int workerId = w;
                    workers[w] = Task.Run(() => WorkerLoop(workerId, token), token);
                }
                await Task.WhenAll(workers).ConfigureAwait(false);
#if AXIS_BATCH
                } while (ExtendSearch());
#endif
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                FailJob(ex.GetBaseException().Message);
            }
            finally
            {
#if AXIS_BATCH
                AxisSkillCache.EndJob();
#endif
                lock (stateLock)
                {
                    // Completed jobs remain exportable, but no longer need simulation data.
                    exactCache = new(0);
                    prefixBuckets.Clear();
                    prefixOrder.Clear();
                    populationSlots.Clear();
                    feasibleParents.Clear();
                    stageScores.Clear();
                    populationViewDirty = true;
                    seedCache?.Release();
                    elapsed.Stop();
                    finalAllocated = GC.GetTotalAllocatedBytes();
                    finalPaused = GC.GetTotalPauseDuration();
#if AXIS_BATCH
                    FinishMetricsLocked();
#endif
                    running = false;
                }
            }
        }

        private async Task WorkerLoop(int workerId, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastPollUtcTicks) > IdleTimeoutTicks)
                    {
                        Stop();
                        break;
                    }

#if AXIS_BATCH
                    if (Interlocked.Read(ref claims) >= epochLimit || BudgetReached()) return;
#endif
                    if (trajectory != null && workerId == 0 && evaluatedCount > genStep)
                    {
                        StrictSwitchInput probe = null;
                        lock (stateLock)
                        {
                            if (rng.NextDouble() < 0.25)
                                probe = trajectory.Next();
                        }
                        if (probe != null)
                        {
                            await EvaluateProbeAsync(probe, token).ConfigureAwait(false);
                            continue;
                        }
                    }

#if AXIS_BATCH
                    if (Interlocked.Increment(ref claims) > epochLimit) return;
#endif
                    if (!pendingSuffixQueue.TryDequeue(out var suffix))
                        suffix = ProposeNextSuffix();

                    await EvaluateSuffixAsync(suffix, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                FailJob(ex.GetBaseException().Message);
            }
        }

        private List<List<int>> ProposeNextSuffix()
        {
            bool hasFeasible;
            ServerSurrogateModel.Predictor predictor;
            List<(List<List<int>> Suffix, ServerSurrogateModel.Prediction Pred)> candidates;
            lock (stateLock)
            {
                if (population.Count < 4)
                    return config.StrictSwitches ? CreateStructuredExplorationSuffixLocked(null) : CreateRandomSuffixLocked();

                if (config.StrictSwitches) RefreshPopulationViewLocked();
                var feasiblePool = config.StrictSwitches ? feasibleParents : population;
                hasFeasible = feasiblePool.Count > 0;
                bool useSurrogate = surrogate.IsReady(SurrogateMinSamples, config.StrictSwitches);
                int trials = useSurrogate ? 12 : 1;

                candidates = new(trials);
                for (int t = 0; t < trials; t++)
                {
                    List<List<int>> child;
                    if (config.StrictSwitches && !hasFeasible)
                    {
                        child = rng.NextDouble() < 0.65
                            ? CreateStructuredExplorationSuffixLocked(null)
                            : CrossoverAndMutateLocked(TournamentSelectLocked(population), TournamentSelectLocked(population));
                    }
                    else if (config.StrictSwitches && feasiblePool.Count == 1)
                    {
                        var anchor = feasiblePool[0];
                        child = rng.NextDouble() < 0.5
                            ? CreateStructuredExplorationSuffixLocked(anchor)
                            : CrossoverAndMutateLocked(anchor, anchor);
                    }
                    else
                    {
                        var p1 = TournamentSelectLocked(feasiblePool);
                        var p2 = TournamentSelectLocked(feasiblePool);
                        child = CrossoverAndMutateLocked(p1, p2);
                    }

                    if (!useSurrogate)
                        return child;

                    candidates.Add((child, default));
                }
                predictor = surrogate.CapturePredictor();
            }

            // Children are private copies. One prediction batch sees a single fitted model,
            // even when another worker observes a sample or publishes a refit meanwhile.
            for (int i = 0; i < candidates.Count; i++)
            {
                var child = candidates[i].Suffix;
                candidates[i] = (child, predictor.Predict(CombineFull(child), config.StrictSwitches));
            }

            // Tie breaking uses the shared RNG, still serialized with parent selection.
            lock (stateLock)
            {
                if (config.StrictSwitches)
                {
                    if (!hasFeasible)
                    {
                        // Prioritize highest predicted strict-switch feasibility with curiosity bonus to break zero.
                        return candidates
                            .OrderByDescending(c => c.Pred.FeasProb + 0.20 * c.Pred.UncertaintyAll + rng.NextDouble() * 0.02)
                            .First().Suffix;
                    }

                    // Feasibility head acts as hard gate; rank damage + UCB only among high-feasibility candidates.
                    double maxFeas = candidates.Max(c => c.Pred.FeasProb);
                    double feasGate = Math.Min(0.50, Math.Max(0.25, maxFeas - 0.15));
                    var gated = candidates.Where(c => c.Pred.FeasProb >= feasGate).ToList();
                    if (gated.Count == 0)
                        gated = candidates.OrderByDescending(c => c.Pred.FeasProb).Take(2).ToList();

                    if (gated[0].Pred.HasDmgModel)
                    {
                        return gated
                            .OrderByDescending(c => c.Pred.PredDmg + 0.12 * c.Pred.UncertaintyDmg + 0.05 * c.Pred.FeasProb + rng.NextDouble() * 0.02)
                            .First().Suffix;
                    }
                    return gated
                        .OrderByDescending(c => c.Pred.FeasProb + 0.15 * c.Pred.UncertaintyAll + rng.NextDouble() * 0.02)
                        .First().Suffix;
                }

                return candidates
                    .OrderByDescending(c => c.Pred.PredDmg + 0.12 * c.Pred.UncertaintyDmg + rng.NextDouble() * 0.02)
                    .First().Suffix;
            }
        }

        internal async Task EvaluateSuffixAsync(List<List<int>> suffix, CancellationToken token)
        {
            var full = CombineFull(suffix);
            var key = useSequenceCache || seedCache != null ? SequenceKey(full) : null;

            CachedEval cached;
            lock (stateLock)
            {
                if (TryGetCachedLocked(key, full, out cached))
                {
                    cacheHits++;
                    RecordEvaluationLocked(suffix, full, cached.Fitness, cached.UbCounts, cached.SkillCounts, null);
                    return;
                }
            }

            bool multiSeed = seeds.Length > 1;
            BattleSimulationResponse[] fullRuns;
            if (!multiSeed)
            {
                var single = await SimulateSemanticAsync(key, full, seeds.Length == 1 ? seeds[0] : null, token).ConfigureAwait(false);
                fullRuns = new[] { single };
                token.ThrowIfCancellationRequested();
            }
            else
            {
                // Stage 1: single-seed fast screening.
                var run0 = await SimulateSemanticAsync(key, full, seeds[0], token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                ValidateRunOrFail(run0);
                var counts0 = run0.SemanUBNum.ToList();
                var skills0 = ExtractSkillCounts(run0);

                if (config.StrictSwitches)
                {
                    var w0 = GuildStrictSwitchSolver.Evaluate(seeds, new[] { run0.StrictSwitchRun });
                    if (w0.Status == GuildStrictSwitchStatus.Error)
                    {
                        FailJob(w0.Error ?? "无目押求解失败。");
                        return;
                    }
                    if (w0.Status == GuildStrictSwitchStatus.Infeasible)
                    {
                        lock (stateLock)
                        {
#if AXIS_BATCH
                            windowOne++;
#endif
                            AddToCacheLocked(key, new CachedEval
                            {
                                Fitness = null,
                                UbCounts = counts0,
                                SkillCounts = skills0,
                                EffectivePrefix = BuildEffectivePrefix(full, counts0),
                            });
                            surrogate.Observe(full, null, counts0, hasFeasibility: true);
                            surrogate.TryRefit(hasFeasibility: true);
                            RecordEvaluationLocked(suffix, full, null, counts0, skills0, null);
                        }
                        return;
                    }
                }

                double score0 = run0.OptimizationFitness.Value;
                bool passStage1;
                lock (stateLock)
                {
                    passStage1 = ShouldPassStageLocked(score0, percentile: 0.35);
                }
                if (!passStage1)
                {
                    lock (stateLock)
                    {
#if AXIS_BATCH
                        screenOne++;
#endif
                        double? screenedSortScore = config.StrictSwitches ? (double?)null : score0 * 0.5;
                        RecordEvaluationLocked(suffix, full, screenedSortScore, counts0, skills0, null, screenedOut: true);
                    }
                    return;
                }

                if (seeds.Length > 2)
                {
                    // Stage 2: run second seed and intersect common switch windows across the first two seeds.
                    var run1 = await SimulateSemanticAsync(key, full, seeds[1], token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    ValidateRunOrFail(run1);
                    var twoRuns = new[] { run0, run1 };
                    var counts2 = MaxUbCounts(twoRuns);
                    var skills2 = MaxSkillCounts(twoRuns);

                    if (config.StrictSwitches)
                    {
                        var w2 = GuildStrictSwitchSolver.Evaluate(seeds, new[] { run0.StrictSwitchRun, run1.StrictSwitchRun });
                        if (w2.Status == GuildStrictSwitchStatus.Error)
                        {
                            FailJob(w2.Error ?? "无目押求解失败。");
                            return;
                        }
                        if (w2.Status == GuildStrictSwitchStatus.Infeasible)
                        {
                            lock (stateLock)
                            {
#if AXIS_BATCH
                                windowTwo++;
#endif
                                AddToCacheLocked(key, new CachedEval
                                {
                                    Fitness = null,
                                    UbCounts = counts2,
                                    SkillCounts = skills2,
                                    EffectivePrefix = BuildEffectivePrefix(full, counts2),
                                });
                                surrogate.Observe(full, null, counts2, hasFeasibility: true);
                                surrogate.TryRefit(hasFeasibility: true);
                                RecordEvaluationLocked(suffix, full, null, counts2, skills2, null);
                            }
                            return;
                        }
                    }

                    double avg2 = (score0 + run1.OptimizationFitness.Value) * 0.5;
                    bool passStage2;
                    lock (stateLock)
                    {
                        passStage2 = ShouldPassStageLocked(avg2, percentile: 0.35);
                    }
                    if (!passStage2)
                    {
                        lock (stateLock)
                        {
#if AXIS_BATCH
                            screenTwo++;
#endif
                            double? screenedSortScore = config.StrictSwitches ? (double?)null : avg2 * 0.5;
                            RecordEvaluationLocked(suffix, full, screenedSortScore, counts2, skills2, null, screenedOut: true);
                        }
                        return;
                    }

                    // Stage 3: run remaining seeds concurrently under simGate.
                    var remaining = new Task<BattleSimulationResponse>[seeds.Length - 2];
                    for (int s = 2; s < seeds.Length; s++)
                        remaining[s - 2] = SimulateSemanticAsync(key, full, seeds[s], token);
                    var restRuns = await Task.WhenAll(remaining).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    fullRuns = new BattleSimulationResponse[seeds.Length];
                    fullRuns[0] = run0;
                    fullRuns[1] = run1;
                    Array.Copy(restRuns, 0, fullRuns, 2, restRuns.Length);
                }
                else
                {
                    var run1 = await SimulateSemanticAsync(key, full, seeds[1], token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    fullRuns = new[] { run0, run1 };
                }
            }

            foreach (var r in fullRuns)
                ValidateRunOrFail(r);

            var counts = MaxUbCounts(fullRuns);
            var skillCounts = MaxSkillCounts(fullRuns);
            double? fitness;
            GuildSwitchCandidate switchCandidate = null;
            if (config.StrictSwitches)
            {
                var windows = GuildStrictSwitchSolver.Evaluate(seeds, fullRuns.Select(r => r.StrictSwitchRun).ToArray());
                if (windows.Status == GuildStrictSwitchStatus.Error)
                {
                    FailJob(windows.Error ?? "无目押求解失败。");
                    return;
                }
                if (config.LightweightSwitches && windows.Input != null)
                    switchCandidate = new GuildSwitchCandidate(windows, fullRuns) { SemanticLanes = full };
                fitness = windows.Status == GuildStrictSwitchStatus.WindowFeasible
                    ? fullRuns.Average(r => (double)r.OptimizationFitness.Value) : (double?)null;
            }
            else
            {
                fitness = fullRuns.Average(r => (double)r.OptimizationFitness.Value);
            }

            GuildSwitchCandidate verifiedSwitchCandidate = null;
            bool shouldVerify = false;
#if AXIS_BATCH
            string initialGate = null;
            int? initialLimit = null;
#endif
            if (switchCandidate != null)
            {
                lock (stateLock)
                {
                    shouldVerify = CanImproveParetoLocked(switchCandidate);
#if AXIS_BATCH
                    initialLimit = baselineOperationRows;
                    if (!shouldVerify) initialGate = RejectionLocked(switchCandidate);
#endif
                }
                if (shouldVerify && await VerifySwitchCandidateAsync(switchCandidate, token).ConfigureAwait(false))
                    verifiedSwitchCandidate = switchCandidate;
                token.ThrowIfCancellationRequested();
            }

            lock (stateLock)
            {
#if AXIS_BATCH
                TraceSemanticLocked(switchCandidate, fitness, shouldVerify, verifiedSwitchCandidate != null, initialGate, initialLimit);
#endif
                AddToCacheLocked(key, new CachedEval
                {
                    Fitness = fitness,
                    UbCounts = counts,
                    SkillCounts = skillCounts,
                    EffectivePrefix = BuildEffectivePrefix(full, counts),
                });
                surrogate.Observe(full, fitness, counts, config.StrictSwitches);
                surrogate.TryRefit(config.StrictSwitches);
                if (switchCandidate != null)
                    trajectory?.Observe(switchCandidate);
                RecordEvaluationLocked(suffix, full, fitness, counts, skillCounts, verifiedSwitchCandidate);
            }
        }

        private void ValidateRunOrFail(BattleSimulationResponse run)
        {
            if (run == null || !run.Success)
                throw new InvalidOperationException(run?.Message ?? "脱机模拟未返回结果。");
            if (!run.OptimizationFitness.HasValue || run.SemanUBNum?.Count != 5)
                throw new InvalidOperationException("脱机模拟返回的数据缺少自动优化字段。");
        }

        private async Task EvaluateProbeAsync(StrictSwitchInput input, CancellationToken token)
        {
            var runs = await ReplayStrictSwitchInputAsync(input, token).ConfigureAwait(false);
            var candidate = GuildSwitchCandidate.SolveProbe(seeds, runs);
            if (candidate == null)
            {
#if AXIS_BATCH
                lock (stateLock) probeUnsolved++;
#endif
                return;
            }

            if (!await VerifySwitchCandidateAsync(candidate, token).ConfigureAwait(false))
            {
#if AXIS_BATCH
                lock (stateLock) TraceRejectedLocked(candidate, "replay", false);
#endif
                return;
            }

            lock (stateLock)
            {
                trajectory?.Observe(candidate);
                TryRecordParetoSwitchLocked(candidate, fromSemantic: false);
            }
        }

        private async Task<bool> VerifySwitchCandidateAsync(GuildSwitchCandidate candidate, CancellationToken token)
        {
            var replayRuns = await ReplayStrictSwitchInputAsync(candidate.Windows.Input, token).ConfigureAwait(false);
            var proofCheck = new GuildStrictSwitchArtifact
            {
                ContextVersion = candidate.Windows.ContextVersion,
                Seeds = seeds,
                Input = candidate.Windows.Input,
                Proofs = candidate.Runs.Select(r => new GuildStrictSwitchProof(r)).ToArray(),
            };
            try
            {
                proofCheck.Verify(replayRuns);
                return true;
            }
            catch (System.IO.InvalidDataException)
            {
                return false;
            }
        }

        private async Task<BattleSimulationResponse[]> ReplayStrictSwitchInputAsync(StrictSwitchInput input, CancellationToken token)
        {
            var reqs = new BattleSimulationRequest[seeds.Length];
            for (int s = 0; s < seeds.Length; s++)
            {
                var req = template.DeepClone();
                req.OptimizationTarget = effectiveTarget;
                req.OptimizationTpDemand = config.TpDemand;
                req.RepeatCount = 1;
                req.IsSemanMode = false;
                req.UseSequenceUB = false;
                req.SemanUBSequenceData = null;
                req.SemanUBExecTimeList = null;
                req.UBExecTimeList = null;
                req.IsAutoMode = false;
                req.IsSetMode = false;
                req.SetToggles = null;
                req.RequireStrictSwitches = false;
                req.CaptureStrictSwitchRun = true;
                req.StrictSwitchInput = input;
                req.NeedOnceResult = true;
                req.Settings ??= new GuildRandomData();
                req.Settings.UseFixedRandomSeed = true;
                req.Settings.RandomSeed = seeds[s];
                reqs[s] = req;
            }
            var runs = await SimulateLimitedAsync(reqs, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            foreach (var r in runs)
                if (r == null || !r.Success) throw new InvalidOperationException(r?.Message ?? "脱机模拟未返回结果。");
            return runs;
        }

        private async Task<BattleSimulationResponse> SimulateSemanticAsync(string key,
            List<List<int>> full, int? seed, CancellationToken token)
        {
            // Build the deep copy only for the owner of a missing sample.
            Task<BattleSimulationResponse> Simulate() =>
                SimulateOneAsync(BuildSemanRequest(full, seed), token);

            return await (seedCache != null && seed.HasValue
                ? seedCache.GetAsync(key, seed.Value, Simulate, token)
                : Simulate()).ConfigureAwait(false);
        }

        private async Task<BattleSimulationResponse> SimulateOneAsync(BattleSimulationRequest request, CancellationToken token)
        {
            await simGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref totalSimulations);
                return await simulateSingle(request, token).ConfigureAwait(false);
            }
            finally
            {
                simGate.Release();
            }
        }

        private Task<BattleSimulationResponse[]> SimulateLimitedAsync(BattleSimulationRequest[] reqs, CancellationToken token)
        {
            var tasks = new Task<BattleSimulationResponse>[reqs.Length];
            for (int i = 0; i < reqs.Length; i++)
                tasks[i] = SimulateOneAsync(reqs[i], token);
            return Task.WhenAll(tasks);
        }

        private void RecordEvaluationLocked(List<List<int>> suffix, List<List<int>> full, double? fitness,
            List<int> counts, List<int> skillCounts, GuildSwitchCandidate switchCandidate, bool screenedOut = false)
        {
            evaluatedCount++;
            double? realFitness = screenedOut ? (double?)null : fitness;
            latestDamage = realFitness;
            int newGen = (int)(evaluatedCount / genStep);
            if (newGen > generation)
                generation = newGen;

            // Keep suffix length covering the blocking gene (needed + 1) and track observed UB depth.
            for (int i = 0; i < 5; i++)
            {
                if (counts[i] > maxObservedUb[i])
                    maxObservedUb[i] = Math.Min(30, counts[i]);
                int needed = Math.Max(0, counts[i] - fixedPrefix[i].Count);
                while (suffix[i].Count <= needed)
                    suffix[i].Add(0);
            }

            // Under strict switches, any candidate without full-seed WindowFeasible never gets a positive SortScore.
            double sortScore = (screenedOut && config.StrictSwitches) ? -1d : (fitness ?? -1d);
            var ind = new Individual
            {
                Suffix = suffix,
                Full = full,
                Fitness = realFitness,
                SortScore = sortScore,
                UbCounts = counts,
                SkillCounts = skillCounts,
                Fingerprint = BuildFingerprint(full, counts),
                FamilyKey = BuildFamilyKey(counts, skillCounts),
            };

            if (populationSlots.TryGetValue(ind.Fingerprint, out int dupIndex))
            {
                if (ind.SortScore > population[dupIndex].SortScore)
                {
                    population[dupIndex] = ind;
                    populationViewDirty = true;
                }
            }
            else if (population.Count < popCap)
            {
                populationSlots.Add(ind.Fingerprint, population.Count);
                population.Add(ind);
                populationViewDirty = true;
            }
            else
            {
                int worstIdx = 0;
                double worstScore = population[0].SortScore;
                for (int i = 1; i < population.Count; i++)
                {
                    if (population[i].SortScore < worstScore)
                    {
                        worstScore = population[i].SortScore;
                        worstIdx = i;
                    }
                }
                if (ind.SortScore >= worstScore)
                {
                    populationSlots.Remove(population[worstIdx].Fingerprint);
                    populationSlots.Add(ind.Fingerprint, worstIdx);
                    population[worstIdx] = ind;
                    populationViewDirty = true;
                }
            }

            if (realFitness.HasValue && realFitness.Value > bestScore)
            {
#if AXIS_BATCH
                bestScoreAt = (int)((evaluatedCount + genStep - 1) / genStep);
#endif
                bestScore = realFitness.Value;
                bestLanes = full.Select(l => new List<int>(l)).ToList();
                lastCatastropheGen = generation;
            }

            if (switchCandidate != null)
                TryRecordParetoSwitchLocked(switchCandidate, fromSemantic: true);

            if (generation - lastCatastropheGen >= 15 && population.Count >= 16)
            {
                lastCatastropheGen = generation;
                PerformCatastropheLocked();
            }
#if AXIS_BATCH
            if (AxisMetrics.Enabled && evaluatedCount % ((long)genStep * interval) == 0)
                WriteSampleLocked("interval");
#endif
        }

        private void PerformCatastropheLocked()
        {
            int keep = Math.Max(4, population.Count / 2);

            // Under strict switches, only individuals that passed full-seed WindowFeasible are eligible for family retention.
            var eligible = config.StrictSwitches
                ? population.Where(p => p.Fitness.HasValue).ToList()
                : population.ToList();

            var kept = new List<Individual>(Math.Min(keep, eligible.Count));
            if (eligible.Count > 0)
            {
                var familyReps = new Dictionary<string, Individual>(eligible.Count);
                for (int i = 0; i < eligible.Count; i++)
                {
                    var ind = eligible[i];
                    if (!familyReps.TryGetValue(ind.FamilyKey, out var cur) || ind.SortScore > cur.SortScore)
                        familyReps[ind.FamilyKey] = ind;
                }

                var orderedReps = familyReps.Values.OrderByDescending(p => p.SortScore).ToList();
                int familyQuota = Math.Min(orderedReps.Count, Math.Max(4, (keep * 3) / 4));
                var selectedSet = new HashSet<Individual>();
                for (int i = 0; i < familyQuota; i++)
                {
                    kept.Add(orderedReps[i]);
                    selectedSet.Add(orderedReps[i]);
                }

                if (kept.Count < keep)
                {
                    foreach (var ind in eligible.OrderByDescending(p => p.SortScore))
                    {
                        if (kept.Count >= keep) break;
                        if (selectedSet.Add(ind))
                            kept.Add(ind);
                    }
                }
            }

            population.Clear();
            population.AddRange(kept);
            populationSlots.Clear();
            for (int i = 0; i < population.Count; i++)
                populationSlots.Add(population[i].Fingerprint, i);
            populationViewDirty = true;

            // Inject fresh strict-switch-friendly candidates strictly within user AllowedValues.
            int injectBudget = Math.Min(genStep, Math.Max(8, popCap / 5));
            int queueAllowance = Math.Max(0, genStep * 2 - pendingSuffixQueue.Count);
            int injectCount = Math.Min(injectBudget, queueAllowance);
#if AXIS_BATCH
            restartCount++;
            lastRestart = generation;
            injected += injectCount;
#endif
            for (int i = 0; i < injectCount; i++)
            {
                Individual anchor = kept.Count > 0 && rng.NextDouble() < 0.45
                    ? kept[rng.Next(kept.Count)] : null;
                pendingSuffixQueue.Enqueue(CreateStructuredExplorationSuffixLocked(anchor));
            }
        }

        private bool PassesBaseline(decimal damageSum, int operationRows)
        {
            if (!baselineDamageSum.HasValue || !baselineOperationRows.HasValue)
                return true;
            decimal baseDmg = baselineDamageSum.Value;
            int baseRows = baselineOperationRows.Value;
            return damageSum > baseDmg
                ? operationRows <= baseRows
                : damageSum == baseDmg && operationRows < baseRows;
        }

        private bool CanImproveParetoLocked(GuildSwitchCandidate candidate)
        {
            var m = candidate.Metrics;
            if (!PassesBaseline(candidate.Damage, m.OperationRows))
                return false;

            // Skip if dominated by an existing candidate with fewer rows and >= damage.
            foreach (var existing in paretoFront.Values)
            {
                if (existing.OperationRows < m.OperationRows && existing.DamageSum >= candidate.Damage)
                    return false;
            }

            if (paretoFront.TryGetValue(m.OperationRows, out var sameRow))
            {
                return candidate.Damage > sameRow.DamageSum
                    || (candidate.Damage == sameRow.DamageSum && m.TotalPresses < sameRow.TotalPresses);
            }
            return true;
        }

        private void TryRecordParetoSwitchLocked(GuildSwitchCandidate candidate, bool fromSemantic)
        {
            if (!CanImproveParetoLocked(candidate))
            {
#if AXIS_BATCH
                TraceRejectedLocked(candidate, RejectionLocked(candidate), fromSemantic);
#endif
                return;
            }
            var m = candidate.Metrics;

            var dto = new ServerSwitchCandidateDto
            {
                Version = ++switchCandidateVersion,
                Input = candidate.Windows.Input,
                Runs = candidate.Runs,
                DamageSum = candidate.Damage,
                OperationRows = m.OperationRows,
                TotalPresses = m.TotalPresses,
                SemanticLanes = fromSemantic ? candidate.SemanticLanes?.Select(l => new List<int>(l)).ToList() : null,
                FromSemantic = fromSemantic,
            };
            paretoFront[m.OperationRows] = dto;
#if AXIS_BATCH
            if (fromSemantic) semanticAccepted++;
            else probeAccepted++;
            if (verified == null || dto.DamageSum > verified.DamageSum ||
                (dto.DamageSum == verified.DamageSum && dto.OperationRows < verified.OperationRows))
            {
                verified = dto;
                verifiedAt = (int)((evaluatedCount + genStep - 1) / genStep);
                verifiedSource = fromSemantic ? "semantic" : "probe";
                if (AxisMetrics.Enabled)
                    verifiedEvents.Add($"{evaluatedCount}/{verifiedSource}/{lastRestart}");
            }
#endif

            // Remove dominated higher-row entries.
            var dominated = paretoFront.Values
                .Where(e => e.OperationRows > m.OperationRows && e.DamageSum <= candidate.Damage)
                .Select(e => e.OperationRows)
                .ToList();
            foreach (var r in dominated) paretoFront.Remove(r);
        }

        // Both views are consumed only inside stateLock. Preserve parent order and
        // invalidate on every population edit, including catastrophe replacement.
        private void RefreshPopulationViewLocked()
        {
            if (!populationViewDirty) return;
            feasibleParents.Clear();
            stageScores.Clear();
            foreach (var individual in population)
            {
                if (!individual.Fitness.HasValue) continue;
                feasibleParents.Add(individual);
                if (seeds.Length > 1) stageScores.Add(individual.Fitness.Value);
            }
            stageScores.Sort();
            populationViewDirty = false;
        }

        private bool ShouldPassStageLocked(double score, double percentile)
        {
            if (population.Count < 10) return true;
            RefreshPopulationViewLocked();
            int count = stageScores.Count;
            if (count < 6) return true;
            int idx = Math.Min(count - 1, Math.Max(5, (int)Math.Ceiling(count * percentile)));
            return score >= stageScores[count - 1 - idx];
        }

        private Individual TournamentSelectLocked(List<Individual> pool)
        {
            Individual best = pool[rng.Next(pool.Count)];
            for (int k = 0; k < 2; k++)
            {
                var other = pool[rng.Next(pool.Count)];
                if (other.SortScore > best.SortScore)
                    best = other;
            }
            return best;
        }

        private List<List<int>> CrossoverAndMutateLocked(Individual p1, Individual p2)
        {
            var child = new List<List<int>>(5);
            double d1 = Math.Max(0.0, p1.Fitness.GetValueOrDefault());
            double d2 = Math.Max(0.0, p2.Fitness.GetValueOrDefault());
            double sum = d1 + d2;
            double firstChance = sum > 0.0 ? d1 / sum : 0.5;
            bool lowSwitch = rng.NextDouble() < 0.15;

            for (int lane = 0; lane < 5; lane++)
            {
                var g1 = p1.Suffix[lane];
                var g2 = p2.Suffix[lane];
                var allowed = config.AllowedValues[lane];
                int len1 = Math.Max(1, Math.Min(g1.Count, Math.Max(0, p1.UbCounts[lane] - fixedPrefix[lane].Count) + 1));
                int len2 = Math.Max(1, Math.Min(g2.Count, Math.Max(0, p2.UbCounts[lane] - fixedPrefix[lane].Count) + 1));
                int minLen = Math.Max(1, Math.Min(len1, len2));

                var gene = new List<int>(minLen);
                int split = rng.Next(0, minLen);
                for (int j = 0; j < split; j++)
                    gene.Add(d1 >= d2 ? (j < g1.Count ? g1[j] : 0) : (j < g2.Count ? g2[j] : 0));
                for (int j = split; j < minLen; j++)
                    gene.Add(rng.NextDouble() < firstChance ? (j < g1.Count ? g1[j] : 0) : (j < g2.Count ? g2[j] : 0));

                if (lowSwitch)
                {
                    int pivot = rng.Next(0, minLen);
                    IReadOnlyList<int> source = config.StrictSwitches && rng.NextDouble() < 0.75 ? allowedFriendly[lane] : allowed;
                    int val = source[rng.Next(source.Count)];
                    for (int k = pivot; k < minLen; k++)
                        gene[k] = val;
                }
                else if (rng.NextDouble() < 0.5)
                {
                    int pos = rng.Next(0, minLen);
                    gene[pos] = allowed[rng.Next(allowed.Count)];
                }
                child.Add(gene);
            }
            return child;
        }

        private List<List<int>> CreateRandomSuffixLocked()
        {
            var lanes = new List<List<int>>(5);
            for (int i = 0; i < 5; i++)
            {
                var allowed = config.AllowedValues[i];
                lanes.Add(new List<int> { allowed[rng.Next(allowed.Count)], allowed[rng.Next(allowed.Count)] });
            }
            return lanes;
        }

        // Constructs segmented, low-switch exploration candidates strictly within user AllowedValues.
        private List<List<int>> CreateStructuredExplorationSuffixLocked(Individual anchor)
        {
            if (anchor != null)
            {
                // Perturb 1-2 lanes of a surviving feasible individual with segmented allowed values.
                var mutated = anchor.Suffix.Select(l => new List<int>(l)).ToList();
                int lanesToEdit = rng.NextDouble() < 0.55 ? 1 : 2;
                for (int e = 0; e < lanesToEdit; e++)
                {
                    int lane = rng.Next(5);
                    int len = Math.Max(2, Math.Min(12, Math.Max(mutated[lane].Count, maxObservedUb[lane] - fixedPrefix[lane].Count + 1)));
                    mutated[lane] = BuildSegmentedLaneLocked(lane, len, rng.Next(3));
                }
                return mutated;
            }

            int mode = rng.Next(3);
            var lanes = new List<List<int>>(5);
            for (int lane = 0; lane < 5; lane++)
            {
                int len = Math.Max(2, Math.Min(12, maxObservedUb[lane] - fixedPrefix[lane].Count + 1));
                lanes.Add(BuildSegmentedLaneLocked(lane, len, mode));
            }
            return lanes;
        }

        private List<int> BuildSegmentedLaneLocked(int lane, int len, int mode)
        {
            var friendly = allowedFriendly[lane];
            var preserve = allowedPreserve[lane];
            var allowed = config.AllowedValues[lane];
            var row = new List<int>(len);

            if (mode == 0)
            {
                // Piecewise constant segments using strict-switch-friendly allowed codes.
                int split = len > 2 ? rng.Next(1, len) : len;
                int v1 = friendly[rng.Next(friendly.Length)];
                int v2 = friendly[rng.Next(friendly.Length)];
                for (int j = 0; j < len; j++)
                    row.Add(j < split ? v1 : v2);
            }
            else if (mode == 1)
            {
                // Early skill-preservation (1x900 / 1y100) transitioning to rush (0) or vice versa.
                int split = Math.Max(1, Math.Min(len, rng.Next(1, Math.Min(5, len + 1))));
                int earlyVal = preserve[rng.Next(preserve.Length)];
                int lateVal = hasRushZero[lane] ? 0 : friendly[rng.Next(friendly.Length)];
                bool flip = rng.NextDouble() < 0.35;
                for (int j = 0; j < len; j++)
                    row.Add((j < split) ^ flip ? earlyVal : lateVal);
            }
            else
            {
                // Mostly low-switch friendly baseline with one targeted mutation from full AllowedValues.
                int baseVal = hasRushZero[lane] && rng.NextDouble() < 0.5 ? 0 : friendly[rng.Next(friendly.Length)];
                for (int j = 0; j < len; j++)
                    row.Add(baseVal);
                int pos = rng.Next(len);
                row[pos] = allowed[rng.Next(allowed.Count)];
            }
            return row;
        }

        private List<List<int>> CombineFull(List<List<int>> suffix)
        {
            var full = new List<List<int>>(5);
            for (int i = 0; i < 5; i++)
            {
                var lane = new List<int>(fixedPrefix[i].Count + suffix[i].Count);
                lane.AddRange(fixedPrefix[i]);
                lane.AddRange(suffix[i]);
                full.Add(lane);
            }
            return full;
        }

        private BattleSimulationRequest BuildSemanRequest(List<List<int>> full, int? seed)
        {
            var req = template.DeepClone();
            req.OptimizationTarget = effectiveTarget;
            req.OptimizationTpDemand = config.TpDemand;
            req.RepeatCount = 1;
            req.SemanUBExecTimeList = full;
            req.IsSemanMode = true;
            req.CaptureStrictSwitchRun = config.StrictSwitches;
            req.NeedOnceResult = config.StrictSwitches;
            if (seed.HasValue)
            {
                req.Settings ??= new GuildRandomData();
                req.Settings.UseFixedRandomSeed = true;
                req.Settings.RandomSeed = seed.Value;
            }
            return req;
        }

        private static List<int> ExtractSkillCounts(BattleSimulationResponse run)
        {
            var raw = run.SemanSkillCounts;
            if (raw != null && raw.Count == SkillSlotCount)
                return new List<int>(raw);
            return new List<int>(new int[SkillSlotCount]);
        }

        private static List<int> MaxUbCounts(BattleSimulationResponse[] runs)
        {
            var counts = new List<int>(5);
            for (int slot = 0; slot < 5; slot++)
            {
                int max = 0;
                for (int r = 0; r < runs.Length; r++)
                {
                    int v = runs[r].SemanUBNum[slot];
                    if (v > max) max = v;
                }
                counts.Add(max);
            }
            return counts;
        }

        private static List<int> MaxSkillCounts(BattleSimulationResponse[] runs)
        {
            var counts = new List<int>(SkillSlotCount);
            for (int slot = 0; slot < SkillSlotCount; slot++)
            {
                int max = 0;
                for (int r = 0; r < runs.Length; r++)
                {
                    var sc = runs[r].SemanSkillCounts;
                    if (sc != null && slot < sc.Count && sc[slot] > max)
                        max = sc[slot];
                }
                counts.Add(max);
            }
            return counts;
        }

        private bool TryGetCachedLocked(string key, List<List<int>> seq, out CachedEval result)
        {
            if (!useSequenceCache)
            {
                result = null;
                return false;
            }
            if (exactCache.TryGet(key, out result))
            {
                exactCacheHits++;
                return true;
            }
            var bucketKey = BucketKey(seq);
            if (prefixBuckets.TryGetValue(bucketKey, out var bucket))
            {
                // A crowded bucket can only turn a hit into a miss. Never relax prefix equality.
                // A lane without a second effective gene imposes no constraint.
                // Collisions only cost a full comparison. Keep the old 64-node budget and order.
                ulong second = 0;
                for (int lane = 0; lane < 5; lane++)
                    if (seq[lane].Count > 1)
                        second |= SecondBits(seq[lane][1], lane);
                int budget = MaxPrefixChecks;
                for (var node = bucket.Last; node != null && budget-- > 0; node = node.Previous)
                {
                    prefixComparisons++;
                    var candidate = node.Value;
                    if ((second & candidate.SecondMask) != candidate.SecondValues)
                    {
                        prefixFastRejects++;
                        continue;
                    }
                    if (MatchesPrefix(seq, candidate.EffectivePrefix))
                    {
                        result = node.Value;
                        return true;
                    }
                }
            }
            result = null;
            return false;
        }

        private void AddToCacheLocked(string key, CachedEval entry)
        {
            if (!useSequenceCache || !exactCache.TryAdd(key, entry)) return;
            exactCacheEvictions = exactCache.Evictions;
            // Each FIFO element corresponds to the oldest surviving node of its bucket.
            if (prefixOrder.Count >= PrefixCapacity)
            {
                var oldest = prefixOrder.Dequeue();
                var previous = prefixBuckets[oldest];
                previous.RemoveFirst();
                if (previous.Count == 0) prefixBuckets.Remove(oldest);
            }
            var bk = BucketKey(entry.EffectivePrefix);
            if (!prefixBuckets.TryGetValue(bk, out var bucket))
                prefixBuckets.Add(bk, bucket = new());
            for (int lane = 0; lane < 5; lane++)
            {
                var row = entry.EffectivePrefix[lane];
                if (row.Length < 2) continue;
                entry.SecondMask |= SecondBits(-1, lane);
                entry.SecondValues |= SecondBits(row[1], lane);
            }
            bucket.AddLast(entry);
            prefixOrder.Enqueue(bk);
        }

        // Effective causal prefix length is counts[i] + 1 (includes the blocking gene at index counts[i]);
        // exhausted lanes default to 0 (immediate cast) in SemanUbManager.IsUbExec.
        private static int[][] BuildEffectivePrefix(List<List<int>> seq, List<int> counts)
        {
            var prefix = new int[5][];
            for (int i = 0; i < 5; i++)
            {
                int len = Math.Max(0, counts[i]) + 1;
                var arr = new int[len];
                var lane = seq[i];
                for (int j = 0; j < len; j++)
                    arr[j] = j < lane.Count ? lane[j] : 0;
                prefix[i] = arr;
            }
            return prefix;
        }

        // Five 12-bit rejection filters fit into one word. They are not equality keys.
        private static ulong SecondBits(int gene, int lane) => (ulong)(gene & 0xfff) << (12 * lane);

        private static bool MatchesPrefix(List<List<int>> seq, int[][] prefix)
        {
            for (int i = 0; i < 5; i++)
            {
                var p = prefix[i];
                var lane = seq[i];
                for (int j = 0; j < p.Length; j++)
                {
                    int val = j < lane.Count ? lane[j] : 0;
                    if (val != p[j]) return false;
                }
            }
            return true;
        }

        private static string SequenceKey(List<List<int>> seq)
        {
            var sb = new StringBuilder(64);
            for (int i = 0; i < 5; i++)
            {
                if (i > 0) sb.Append('|');
                var lane = seq[i];
                for (int j = 0; j < lane.Count; j++)
                {
                    if (j > 0) sb.Append(',');
                    sb.Append(lane[j]);
                }
            }
            return sb.ToString();
        }

        private static (int, int, int, int, int) BucketKey(List<List<int>> seq)
        {
            return (seq[0].Count > 0 ? seq[0][0] : 0, seq[1].Count > 0 ? seq[1][0] : 0,
                seq[2].Count > 0 ? seq[2][0] : 0, seq[3].Count > 0 ? seq[3][0] : 0,
                seq[4].Count > 0 ? seq[4][0] : 0);
        }

        private static (int, int, int, int, int) BucketKey(int[][] prefix) =>
            (prefix[0][0], prefix[1][0], prefix[2][0], prefix[3][0], prefix[4][0]);

        private static string BuildFingerprint(List<List<int>> seq, List<int> counts)
        {
            var sb = new StringBuilder(48);
            for (int i = 0; i < 5; i++)
            {
                if (i > 0) sb.Append('|');
                int c = Math.Max(0, counts[i]);
                sb.Append(c).Append(':');
                int len = c + 1;
                var lane = seq[i];
                for (int j = 0; j < len; j++)
                {
                    if (j > 0) sb.Append(',');
                    sb.Append(j < lane.Count ? lane[j] : 0);
                }
            }
            return sb.ToString();
        }

        private static string BuildFamilyKey(List<int> ubCounts, List<int> skillCounts)
        {
            var sb = new StringBuilder(48);
            for (int i = 0; i < 5; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(ubCounts[i]);
            }
            sb.Append('|');
            for (int i = 0; i < SkillSlotCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(skillCounts != null && i < skillCounts.Count ? skillCounts[i] : 0);
            }
            return sb.ToString();
        }
    }

    internal sealed class ServerSurrogateModel
    {
        internal readonly struct Prediction
        {
            internal readonly double FeasProb;
            internal readonly double PredDmg;
            internal readonly double UncertaintyAll;
            internal readonly double UncertaintyDmg;
            internal readonly bool HasDmgModel;

            internal Prediction(double feasProb, double predDmg, double uncertaintyAll, double uncertaintyDmg, bool hasDmgModel)
            {
                FeasProb = feasProb;
                PredDmg = predDmg;
                UncertaintyAll = uncertaintyAll;
                UncertaintyDmg = uncertaintyDmg;
                HasDmgModel = hasDmgModel;
            }
        }

        private const int Dim = 256;
        private const int HashOffset = 46;
        private const int HashDim = Dim - HashOffset;
        private const int MaxCausalLen = 30;

        private const int MechRush = 0;
        private const int MechAuto = 1;
        private const int MechUbBoss = 2;
        private const int MechUbAlly = 3;
        private const int MechSelfSkill = 4;
        private const int MechOtherSkill = 5;
        private const int MechNoUb = 6;
        private const int MechRiskyDelay = 7;

        private readonly double[,] xtxAll = new double[Dim, Dim];
        private readonly double[] sumFeatAll = new double[Dim];
        private readonly double[] xtyFeas = new double[Dim];
        private readonly double[,] xtxDmg = new double[Dim, Dim];
        private readonly double[] sumFeatDmg = new double[Dim];
        private readonly double[] xtyDmg = new double[Dim];
        private readonly long[] sumObservedUb = new long[5];

        private double[,] cholAll;
        private double[,] cholDmg;
        private double[] wFeas;
        private double[] wDmg;
        private double sumFeas;
        private double sumLogDmg;
        private double meanFeas;
        private double meanLogDmg;
        private int sampleCount;
        private int feasibleSampleCount;
        private int pendingUpdates;

        internal bool IsReady(int minSamples, bool hasFeasibility)
        {
            if (sampleCount < minSamples) return false;
            return hasFeasibility ? wFeas != null : wDmg != null;
        }

        internal void Observe(List<List<int>> seq, double? fitness, List<int> ubCounts, bool hasFeasibility)
        {
            Span<int> effLens = stackalloc int[5];
            for (int lane = 0; lane < 5; lane++)
            {
                int ub = ubCounts != null && lane < ubCounts.Count ? Math.Min(MaxCausalLen, Math.Max(0, ubCounts[lane])) : 0;
                sumObservedUb[lane] += ub;
                effLens[lane] = Math.Min(MaxCausalLen, ub + 1);
            }

            Span<double> feat = stackalloc double[Dim];
            Extract(seq, effLens, feat);
            Span<int> nz = stackalloc int[Dim];
            int nzCount = 0;
            for (int i = 0; i < Dim; i++)
                if (feat[i] != 0.0) nz[nzCount++] = i;

            bool isFeasible = fitness.HasValue && fitness.Value > 0.0;
            double feas = isFeasible ? 1.0 : 0.0;
            // Fixed monotonic log scale avoids dynamic-scale drift across normal damage and boss-kill scores.
            double scaledDmg = isFeasible ? Math.Log(1.0 + fitness.Value) : 0.0;

            for (int a = 0; a < nzCount; a++)
            {
                int i = nz[a];
                double fi = feat[i];
                sumFeatAll[i] += fi;
                if (hasFeasibility)
                    xtyFeas[i] += fi * feas;
                for (int b = a; b < nzCount; b++)
                {
                    int j = nz[b];
                    xtxAll[i, j] += fi * feat[j];
                }
            }
            if (hasFeasibility)
                sumFeas += feas;

            if (isFeasible)
            {
                for (int a = 0; a < nzCount; a++)
                {
                    int i = nz[a];
                    double fi = feat[i];
                    sumFeatDmg[i] += fi;
                    xtyDmg[i] += fi * scaledDmg;
                    for (int b = a; b < nzCount; b++)
                    {
                        int j = nz[b];
                        xtxDmg[i, j] += fi * feat[j];
                    }
                }
                sumLogDmg += scaledDmg;
                feasibleSampleCount++;
            }

            sampleCount++;
            pendingUpdates++;
        }

        internal void TryRefit(bool hasFeasibility)
        {
            int interval = sampleCount < 64 ? 16 : 32;
            if (sampleCount < 16 || pendingUpdates < interval) return;
            pendingUpdates = 0;

            if (hasFeasibility)
            {
                meanFeas = sumFeas / sampleCount;
                double lambdaDense = Math.Max(0.5, 5.0 / Math.Sqrt(sampleCount));
                double lambdaHash = Math.Max(2.0, 18.0 / Math.Sqrt(sampleCount));
                var rhsFeas = new double[Dim];
                for (int i = 0; i < Dim; i++)
                    rhsFeas[i] = xtyFeas[i] - meanFeas * sumFeatAll[i];
                cholAll = CholeskyFactor(xtxAll, lambdaDense, lambdaHash);
                wFeas = SolveCholesky(cholAll, rhsFeas);
            }
            if (feasibleSampleCount >= 8)
            {
                meanLogDmg = sumLogDmg / feasibleSampleCount;
                double lambdaDense = Math.Max(3.0, 30.0 / Math.Sqrt(feasibleSampleCount));
                double lambdaHash = Math.Max(24.0, 180.0 / Math.Sqrt(feasibleSampleCount));
                var rhsDmg = new double[Dim];
                for (int i = 0; i < Dim; i++)
                    rhsDmg[i] = xtyDmg[i] - meanLogDmg * sumFeatDmg[i];
                cholDmg = CholeskyFactor(xtxDmg, lambdaDense, lambdaHash);
                wDmg = SolveCholesky(cholDmg, rhsDmg);
            }
        }

        internal Predictor CapturePredictor() => new(this);

        // Refit replaces both factors and coefficient vectors instead of mutating them.
        // Capture only those immutable references and the five current effective lengths.
        internal readonly struct Predictor
        {
            private readonly double[,] cholAll, cholDmg;
            private readonly double[] wFeas, wDmg;
            private readonly double meanFeas, meanLogDmg;
            private readonly int[] effLens;

            internal Predictor(ServerSurrogateModel model)
            {
                cholAll = model.cholAll;
                cholDmg = model.cholDmg;
                wFeas = model.wFeas;
                wDmg = model.wDmg;
                meanFeas = model.meanFeas;
                meanLogDmg = model.meanLogDmg;
                effLens = new int[5];
                for (int lane = 0; lane < 5; lane++)
                {
                    int avgUb = model.sampleCount > 0
                        ? (int)Math.Round((double)model.sumObservedUb[lane] / model.sampleCount) : 2;
                    effLens[lane] = Math.Min(MaxCausalLen, Math.Max(1, avgUb + 1));
                }
            }

            internal Prediction Predict(List<List<int>> seq, bool hasFeasibility)
            {
                Span<double> feat = stackalloc double[Dim];
                Extract(seq, effLens, feat);
                double feas = 1.0;
                if (hasFeasibility && wFeas != null)
                    feas = Math.Max(0.0, Math.Min(1.0, meanFeas + Dot(feat, wFeas)));

                bool hasDmg = wDmg != null && cholDmg != null;
                double dmg = hasDmg ? meanLogDmg + Dot(feat, wDmg) : 0.0;
                double uncAll = cholAll != null ? ComputeUncertainty(cholAll, feat) : 1.0;
                double uncDmg = hasDmg ? ComputeUncertainty(cholDmg, feat) : uncAll;
                return new Prediction(feas, dmg, uncAll, uncDmg, hasDmg);
            }
        }

        private static void Extract(List<List<int>> seq, ReadOnlySpan<int> effLens, Span<double> feat)
        {
            feat.Clear();
            feat[0] = 1.0;

            Span<int> mechs = stackalloc int[5 * MaxCausalLen];
            int maxLen = 0;
            int totalEffLen = 0;
            int totalAuto = 0;
            int totalUbBoss = 0;
            int totalUbAlly = 0;
            int totalSkillWait = 0;
            int totalRisky = 0;
            int totalSwitches = 0;
            int totalEarlyPreserve = 0;
            int totalEarlyCount = 0;
            int totalLateRush = 0;
            int totalLateCount = 0;
            Span<int> stageMech = stackalloc int[5 * 4];
            stageMech.Clear();

            for (int lane = 0; lane < 5; lane++)
            {
                var row = seq[lane];
                int len = Math.Max(1, effLens[lane]);
                if (len > maxLen) maxLen = len;
                totalEffLen += len;
                var laneMechs = mechs.Slice(lane * MaxCausalLen, len);

                int laneRush = 0, laneAuto = 0, laneUb = 0, laneSkill = 0, laneRisky = 0, laneSwitches = 0, laneEarlyPres = 0;
                int prevGene = 0;
                int prevMech = MechRush;

                for (int pos = 0; pos < len; pos++)
                {
                    // Exhausted lanes default to 0 (immediate cast) during battle simulation.
                    int gene = pos < row.Count ? row[pos] : 0;
                    int mech = ClassifyGene(lane, gene, out int waitUnit);
                    laneMechs[pos] = mech;

                    switch (mech)
                    {
                        case MechRush: laneRush++; break;
                        case MechAuto: laneAuto++; totalAuto++; break;
                        case MechUbBoss: laneUb++; totalUbBoss++; break;
                        case MechUbAlly: laneUb++; totalUbAlly++; break;
                        case MechSelfSkill:
                        case MechOtherSkill: laneSkill++; totalSkillWait++; break;
                        case MechRiskyDelay: laneRisky++; totalRisky++; break;
                    }

                    if (pos > 0 && gene != prevGene)
                    {
                        laneSwitches++;
                        totalSwitches++;
                    }
                    if (pos < 3)
                    {
                        totalEarlyCount++;
                        if (mech == MechAuto || mech == MechUbBoss || mech == MechUbAlly || mech == MechSelfSkill)
                        {
                            laneEarlyPres++;
                            totalEarlyPreserve++;
                        }
                    }
                    else
                    {
                        totalLateCount++;
                        if (mech == MechRush) totalLateRush++;
                    }

                    int stage = Math.Min(3, pos / 3);
                    if (mech != MechRush)
                        stageMech[lane * 4 + stage] = mech;

                    // Single-gene exact & mechanism features.
                    AddSignedHash(feat, Hash3(1, lane, pos, gene), 0.70);
                    AddSignedHash(feat, Hash3(2, lane, pos, mech), 0.50);
                    if (pos > 0)
                        AddSignedHash(feat, Hash4(3, lane, pos, prevMech, mech), 0.45);

                    // Borrowed UB animation link (1y100): connects actor lane to anchor waitUnit.
                    if (mech == MechUbAlly || mech == MechUbBoss)
                        AddSignedHash(feat, Hash4(4, lane, waitUnit, pos / 2, mech), 0.50);

                    prevGene = gene;
                    prevMech = mech;
                }

                // Long-range coupling: early skill preservation/interruption paired with later-stage rotation.
                int earlyCap = Math.Min(3, len);
                for (int e = 0; e < earlyCap; e++)
                {
                    int me = laneMechs[e];
                    for (int pos = 3; pos < len; pos++)
                    {
                        int ml = laneMechs[pos];
                        if (me != MechRush || ml != MechRush)
                            AddSignedHash(feat, Hash5(5, lane, e, me, pos / 3, ml), 0.25);
                    }
                }

                double invLen = 1.0 / len;
                int b = 1 + lane * 7;
                feat[b + 0] = laneRush * invLen;
                feat[b + 1] = laneAuto * invLen;
                feat[b + 2] = laneUb * invLen;
                feat[b + 3] = laneSkill * invLen;
                feat[b + 4] = laneRisky * invLen;
                feat[b + 5] = len > 1 ? (double)laneSwitches / (len - 1) : 0.0;
                feat[b + 6] = (double)laneEarlyPres / earlyCap;
            }

            // Same-round global AUTO contention & front-slot preemption conflict features.
            int autoConflictPairs = 0;
            int frontAutoPreemptRisk = 0;
            for (int pos = 0; pos < maxLen; pos++)
            {
                for (int a = 0; a < 5; a++)
                {
                    if (pos >= effLens[a]) continue;
                    int ma = mechs[a * MaxCausalLen + pos];
                    if (ma != MechAuto) continue;
                    for (int b = a + 1; b < 5; b++)
                    {
                        if (pos >= effLens[b]) continue;
                        int mb = mechs[b * MaxCausalLen + pos];
                        if (mb == MechAuto)
                        {
                            autoConflictPairs++;
                            frontAutoPreemptRisk++;
                            AddSignedHash(feat, Hash3(6, pos, a, b), 0.55);
                        }
                        else if (mb == MechSelfSkill || mb == MechOtherSkill || mb == MechUbAlly)
                        {
                            frontAutoPreemptRisk++;
                        }
                    }
                }
            }

            // Cross-unit stage synergy (support/shredder & carry mechanism pairing).
            for (int stage = 0; stage < 4; stage++)
            {
                for (int a = 0; a < 5; a++)
                {
                    int ma = stageMech[a * 4 + stage];
                    for (int b = a + 1; b < 5; b++)
                    {
                        int mb = stageMech[b * 4 + stage];
                        if (ma != MechRush || mb != MechRush)
                            AddSignedHash(feat, Hash5(7, stage, a, ma, b, mb), 0.30);
                    }
                }
            }

            double invTotal = 1.0 / Math.Max(1, totalEffLen);
            feat[36] = totalAuto * invTotal;
            feat[37] = totalUbBoss * invTotal;
            feat[38] = totalUbAlly * invTotal;
            feat[39] = totalSkillWait * invTotal;
            feat[40] = totalRisky * invTotal;
            feat[41] = Math.Min(1.0, autoConflictPairs / Math.Max(1.0, maxLen * 2.0));
            feat[42] = Math.Min(1.0, frontAutoPreemptRisk / Math.Max(1.0, maxLen * 3.0));
            feat[43] = totalSwitches * invTotal;
            double earlyPresFrac = totalEarlyCount > 0 ? (double)totalEarlyPreserve / totalEarlyCount : 0.0;
            double lateRushFrac = totalLateCount > 0 ? (double)totalLateRush / totalLateCount : 0.0;
            feat[44] = earlyPresFrac * lateRushFrac;
            feat[45] = Math.Min(1.5, totalEffLen / 40.0);

            // Normalize hash block to unit scale so sparse interaction features do not overwhelm explicit mechanism features.
            double hashNormSq = 0.0;
            for (int i = HashOffset; i < Dim; i++)
                hashNormSq += feat[i] * feat[i];
            if (hashNormSq > 1.0)
            {
                double invNorm = 1.0 / Math.Sqrt(hashNormSq);
                for (int i = HashOffset; i < Dim; i++)
                    feat[i] *= invNorm;
            }

        }

        private static int ClassifyGene(int lane, int gene, out int waitUnit)
        {
            waitUnit = -1;
            if (gene == 0) return MechRush;
            if (gene < 0) return MechNoUb;
            int op = gene / 10000;
            if (op == 0) return MechRiskyDelay;
            if (op == 1)
            {
                waitUnit = gene / 1000 % 10;
                int skillId = gene / 100 % 10;
                int trigger = gene / 10 % 10;
                int delay = gene % 10;
                if (delay != 0) return MechRiskyDelay;
                if (skillId == 9 && waitUnit == lane && trigger == 0) return MechAuto;
                if (skillId == 1) return waitUnit == 5 ? MechUbBoss : MechUbAlly;
                return waitUnit == lane ? MechSelfSkill : MechOtherSkill;
            }
            return MechRiskyDelay;
        }

        private static void AddSignedHash(Span<double> feat, int hash, double weight)
        {
            int idx = HashOffset + ((hash & 0x7fffffff) % HashDim);
            double sign = (hash & 1) == 0 ? 1.0 : -1.0;
            feat[idx] += sign * weight;
        }

        private static int Hash3(int tag, int a, int b, int c)
        {
            unchecked
            {
                int h = tag * 374761393;
                h = (h ^ a) * 668265263;
                h = (h ^ b) * 224682251;
                h = (h ^ c) * 326648991;
                return h ^ (h >> 15);
            }
        }

        private static int Hash4(int tag, int a, int b, int c, int d)
        {
            unchecked
            {
                int h = Hash3(tag, a, b, c);
                h = (h ^ d) * 668265263;
                return h ^ (h >> 15);
            }
        }

        private static int Hash5(int tag, int a, int b, int c, int d, int e)
        {
            unchecked
            {
                int h = Hash4(tag, a, b, c, d);
                h = (h ^ e) * 224682251;
                return h ^ (h >> 15);
            }
        }

        private static double Dot(ReadOnlySpan<double> a, double[] b)
        {
            double sum = 0.0;
            for (int i = 0; i < Dim; i++)
                sum += a[i] * b[i];
            return sum;
        }

        // Factors symmetric positive definite matrix (upper-stored xtx + tiered ridge diagonal) into lower-triangular L.
        private static double[,] CholeskyFactor(double[,] upperXtx, double lambdaDense, double lambdaHash)
        {
            var l = new double[Dim, Dim];
            for (int i = 0; i < Dim; i++)
            {
                double reg = i == 0 ? 1e-4 : (i < HashOffset ? lambdaDense : lambdaHash);
                for (int j = 0; j <= i; j++)
                {
                    double sum = upperXtx[j, i];
                    if (i == j) sum += reg;
                    for (int k = 0; k < j; k++)
                        sum -= l[i, k] * l[j, k];
                    l[i, j] = i == j
                        ? Math.Sqrt(Math.Max(1e-12, sum))
                        : sum / l[j, j];
                }
            }
            return l;
        }

        private static double[] SolveCholesky(double[,] l, double[] rhs)
        {
            var y = new double[Dim];
            for (int i = 0; i < Dim; i++)
            {
                double sum = rhs[i];
                for (int k = 0; k < i; k++)
                    sum -= l[i, k] * y[k];
                y[i] = sum / l[i, i];
            }
            var x = new double[Dim];
            for (int i = Dim - 1; i >= 0; i--)
            {
                double sum = y[i];
                for (int k = i + 1; k < Dim; k++)
                    sum -= l[k, i] * x[k];
                x[i] = sum / l[i, i];
            }
            return x;
        }

        // Computes LinUCB uncertainty sqrt(x^T A^-1 x) = ||L^-1 x||_2 via forward substitution.
        private static double ComputeUncertainty(double[,] l, ReadOnlySpan<double> feat)
        {
            Span<double> v = stackalloc double[Dim];
            double normSq = 0.0;
            for (int i = 0; i < Dim; i++)
            {
                double sum = feat[i];
                for (int k = 0; k < i; k++)
                    sum -= l[i, k] * v[k];
                double vi = sum / l[i, i];
                v[i] = vi;
                normSq += vi * vi;
            }
            return Math.Sqrt(normSq);
        }
    }
}
