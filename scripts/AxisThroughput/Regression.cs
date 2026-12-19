using System.Diagnostics;
using Elements;
using Elements.Battle;
using PCRCaculator;
using PCRCaculator.Guild;
using PCRCalculatorServer;

internal static class Regression
{
    private static readonly int[] Seeds = { 17, 23, 31, 41, 53 };
    private static void Check(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException(what);
    }

    private static async Task Expect<T>(Task task) where T : Exception
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static List<List<int>> Axis(int first, int second = 0, int tail = 0) =>
        Enumerable.Range(0, 5).Select(i => new List<int> { first + i, second, tail }).ToList();

    private static BattleSimulationResponse Sample(int seed, int score = 100) => new()
    {
        Success = true, CurrentSeed = seed, OptimizationFitness = score,
        SemanUBNum = new() { 1, 1, 1, 1, 1 }, OnceResult = new() { currentDamage = score },
        StrictSwitchRun = new()
        {
            Seed = seed, Version = StrictSwitchRun.ProtocolVersion, ContextVersion = "fixture",
            Binding = new[] { 1, 2, 3, 4, 5, 6 }, Anchors = new() { 0, 1 },
            Windows = new() { [0] = 1, [1] = 1 }, AppliedStates = new() { 0, 0 },
            UbTrace = new() { new StrictSwitchUb { Order = 0, AnchorKey = 1 } }
        }
    };

    private static ServerOptimizationStartRequest Request() => new()
    {
        Template = new BattleSimulationRequest(), AllowedValues = Axis(1), MaxConcurrency = 3,
        Seeds = Seeds.ToList(), Target = SemanOptimizationTarget.ExpectedDamage,
        StrictSwitches = true, LightweightSwitches = true
    };

    private static async Task CacheChecks()
    {
        var fifo = new OptimizationFifo<string, int>(2);
        Check(fifo.TryAdd("a", 1) && fifo.TryAdd("b", 2) && !fifo.TryAdd("a", 3), "duplicate FIFO");
        fifo.TryAdd("c", 4);
        Check(fifo.Count == 2 && fifo.Evictions == 1 && !fifo.TryGet("a", out _) &&
            fifo.TryGet("b", out int value) && value == 2, "FIFO boundary");

        var cache = new SeedSimulationCache(2, true);
        int count = 0;
        var barrier = new TaskCompletionSource<BattleSimulationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<BattleSimulationResponse> Block() { Interlocked.Increment(ref count); return barrier.Task; }
        var waiters = Enumerable.Range(0, 32).Select(_ => cache.GetAsync("A", 17, Block, default)).ToArray();
        Check(count == 1 && cache.Joined == 31, "one owner");
        barrier.SetResult(Sample(17));
        var runs = await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(5));
        Check(runs.All(r => ReferenceEquals(runs[0], r)), "shared response");
        await cache.GetAsync("A", 17, Block, default);
        Check(count == 1 && cache.Hits == 1, "completed hit");
        await cache.GetAsync("A", 23, () => Task.FromResult(Sample(23)), default);
        await cache.GetAsync("B", 17, () => Task.FromResult(Sample(17)), default);
        Check(cache.Evictions == 1 && cache.Hits == 1, "axis/seed isolation");

        barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = cache.GetAsync("error", 17, Block, default);
        var q = cache.GetAsync("error", 17, Block, default);
        barrier.SetException(new InvalidOperationException("sample failure"));
        await Expect<InvalidOperationException>(p);
        await Expect<InvalidOperationException>(q);
        await cache.GetAsync("error", 17, () => Task.FromResult(Sample(17)), default);
        await Expect<InvalidOperationException>(cache.GetAsync("wrong", 17,
            () => Task.FromResult(Sample(23)), default));
        await cache.GetAsync("wrong", 17, () => Task.FromResult(Sample(17)), default);
        using var cts = new CancellationTokenSource();
        barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        p = cache.GetAsync("cancel", 17, Block, cts.Token);
        q = cache.GetAsync("cancel", 17, Block, cts.Token);
        cts.Cancel();
        barrier.SetCanceled(cts.Token);
        await Expect<OperationCanceledException>(p);
        await Expect<OperationCanceledException>(q);
        await cache.GetAsync("cancel", 17, () => Task.FromResult(Sample(17)), default);
        Console.WriteLine("PASS FIFO, exact key, 32 overlapping requests, fault/cancellation and retry");
    }

    private static async Task EngineChecks()
    {
        int semantic = 0, replay = 0;
        Task<BattleSimulationResponse> Simulate(BattleSimulationRequest req, CancellationToken token)
        {
            if (req.IsSemanMode) Interlocked.Increment(ref semantic);
            else
            {
                Check(req.StrictSwitchInput != null, "independent switch replay");
                Interlocked.Increment(ref replay);
            }
            int seed = req.Settings.RandomSeed;
            return Task.FromResult(Sample(seed, 1000 + seed));
        }

        var job = new ServerOptimizationJob(Request(), Simulate);
        await job.EvaluateSuffixAsync(Axis(1), default);
        var first = job.Snapshot(true);
        Check(semantic == 5 && replay == 5 && first.TotalSimulations == 10, "all samples and replay");
        var winner = first.PendingSwitchCandidates.Single();
        Check(winner.Runs.Select(x => x.CurrentSeed).SequenceEqual(Seeds) &&
            winner.DamageSum == 5000 + Seeds.Sum() && winner.OperationRows == 1, "seed order / damage / input");
        await job.EvaluateSuffixAsync(Axis(1), default);
        await job.EvaluateSuffixAsync(Axis(1, tail: 99), default);
        await job.EvaluateSuffixAsync(Axis(1, second: 99), default);
        var hits = job.Snapshot(true);
        Check(hits.EvaluatedCount == 4 && hits.ExactCacheHits == 1 && hits.PrefixCacheHits == 1 &&
            hits.CacheHits == 2 && semantic == 10 && replay == 5 && hits.PendingSwitchCandidates == null,
            "blocking gene and ignored tail");
        var another = new ServerOptimizationJob(Request(), Simulate);
        await another.EvaluateSuffixAsync(Axis(1), default);
        Check(semantic == 15 && replay == 10, "job isolation");

        var random = Request();
        random.Seeds.Clear();
        random.StrictSwitches = random.LightweightSwitches = false;
        random.Template.Settings.UseFixedRandomSeed = false;
        var randomJob = new ServerOptimizationJob(random, Simulate);
        await randomJob.EvaluateSuffixAsync(Axis(1), default);
        await randomJob.EvaluateSuffixAsync(Axis(1), default);
        Check(randomJob.Snapshot(false).TotalSimulations == 2, "unseeded bypass");

        var threshold = Request();
        threshold.LightweightSwitches = false;
        var screening = new ServerOptimizationJob(threshold, (req, _) =>
        {
            var key = req.SemanUBExecTimeList[0][0];
            int seed = req.Settings.RandomSeed;
            int score = key == 100 ? 10 : key == 101 && seed != Seeds[0] ? 10 : 1000;
            return Task.FromResult(Sample(seed, score));
        });
        for (int i = 1; i <= 10; i++) await screening.EvaluateSuffixAsync(Axis(i), default);
        for (int i = 0; i < 2; i++)
        {
            await screening.EvaluateSuffixAsync(Axis(100), default);
            await screening.EvaluateSuffixAsync(Axis(101), default);
        }
        var partial = screening.Snapshot(false);
        Check(partial.EvaluatedCount == 14 && partial.TotalSimulations == 53 &&
            partial.SeedCacheHits == 3 && partial.CacheHits == 0 && partial.FeasibleCount == 10,
            "one/two-seed screening must not grant feasibility");
        Console.WriteLine("PASS five ordered samples + five independent replays, exact/prefix, job and RNG isolation, screening");
    }

    private static async Task PrefixChecks()
    {
        var cfg = Request();
        cfg.StrictSwitches = cfg.LightweightSwitches = false;
        cfg.Seeds = new() { 17 };
        cfg.PopulationMin = cfg.PopulationMax = 16;
        var job = new ServerOptimizationJob(cfg, (req, _) =>
        {
            var sample = Sample(17);
            sample.SemanUBNum[1] = 0; // The second gene in this lane must be ignored.
            return Task.FromResult(sample);
        });
        Task Eval(List<List<int>> x) => job.EvaluateSuffixAsync(x, default);
        await Eval(Axis(0, -1));
        var wildcard = Axis(0, -1, 123);
        wildcard[1][1] = 1234;
        await Eval(wildcard);
        await Eval(Axis(0, 4095)); // same low 12 bits as -1, different blocking gene
        await Eval(Axis(0, 13));
        var empty = Axis(1);
        foreach (var row in empty) row.RemoveRange(1, 2);
        await Eval(empty);
        await Eval(Axis(1, 0, 99)); // exhausted lanes read as zero
        var state = job.Snapshot(false);
        Check(state.PrefixCacheHits == 2 && state.TotalSimulations == 4 &&
            state.PrefixFastRejects == 2, "prefix mask, collision or zero padding");

        // Keep the original scan limit even when almost every node is rejected cheaply.
        for (int i = 0; i < 65; i++) await Eval(Axis(7, i));
        long before = job.Snapshot(false).TotalSimulations;
        await Eval(Axis(7, 0, 9));
        Check(job.Snapshot(false).TotalSimulations == before + 1, "64-node prefix lookup bound");
        for (int i = 0; i < 260; i++) await Eval(Axis(9, i));
        var survivors = job.ExportPopulation();
        Check(survivors.Count == 16, "survivor count after replacements and catastrophe");
        foreach (var entry in survivors) await Eval(entry.Full);
        var keys = job.ExportPopulation().Select(x => string.Join(",", x.Full.SelectMany(r => r))).ToList();
        Check(keys.Distinct().Count() == 16, "stale fingerprint index");
        var after = job.Snapshot(false);
        Console.WriteLine($"PASS bounded prefix checks, wildcard, collision, replacement, catastrophe. Scanned={after.PrefixComparisons} rejected={after.PrefixFastRejects}");
    }

    private static async Task WorkerChecks()
    {
        var request = Request();
        request.LightweightSwitches = false;
        request.PopulationMax = 64;
        int active = 0;
        var job = new ServerOptimizationJob(request, async (req, token) =>
        {
            int inside = Interlocked.Increment(ref active);
            try
            {
                Check(inside <= request.MaxConcurrency, "gate exceeded");
                await Task.Yield();
                return Sample(req.Settings.RandomSeed);
            }
            finally { Interlocked.Decrement(ref active); }
        });
        job.Start();
        var timer = Stopwatch.StartNew();
        while (job.IsRunning && job.Snapshot(false).EvaluatedCount < 160 && timer.Elapsed.TotalSeconds < 20)
            await Task.Delay(10);
        job.Stop();
        var state = job.Snapshot(false);
        Check(state.Error == null && state.EvaluatedCount >= 160 && job.ExportPopulation().Count > 0,
            $"worker stress / export: {state.Error}, evaluated {state.EvaluatedCount}");
        Console.WriteLine($"PASS worker stress, {state.EvaluatedCount} evaluations, {state.TotalSimulations} synthetic simulations");
    }

    private static void ModelChecks()
    {
        var model = new ServerSurrogateModel();
#if COMPARE_BASELINE
        var baseline = new LegacySurrogate();
#endif
        var rng = new Random(666);
        int[] pool = { -1, 0, 1, 10000, 10900, 11900, 15100, 10100, 11101 };
        List<List<int>> RandomAxis() => Enumerable.Range(0, 5).Select(_ =>
            Enumerable.Range(0, rng.Next(0, 34)).Select(_ => pool[rng.Next(pool.Length)]).ToList()).ToList();
        var probe = RandomAxis();
        ServerSurrogateModel.Predictor frozen = default;
        ServerSurrogateModel.Prediction expected = default;
        for (int i = 0; i < 128; i++)
        {
            var axis = RandomAxis();
            var counts = Enumerable.Range(0, 5).Select(_ => rng.Next(0, 35)).ToList();
            double? score = i % 3 == 0 ? null : 50000 + i;
            model.Observe(axis, score, counts, true);
            model.TryRefit(true);
            var snapshot = model.CapturePredictor();
            var p = snapshot.Predict(probe, true);
            if (i == 31) { frozen = snapshot; expected = p; }
#if COMPARE_BASELINE
            baseline.Observe(axis, score, counts, true);
            baseline.TryRefit(true);
            foreach (var test in new[] { axis, probe })
            {
                var old = baseline.Predict(test, true);
                var next = snapshot.Predict(test, true);
                Check(old.FeasProb == next.FeasProb && old.PredDmg == next.PredDmg &&
                    old.UncertaintyAll == next.UncertaintyAll && old.UncertaintyDmg == next.UncertaintyDmg &&
                    old.HasDmgModel == next.HasDmgModel, $"model regression at sample {i}");
            }
#endif
        }
        Parallel.For(0, 128, _ => Check(frozen.Predict(probe, true).Equals(expected), "mutated snapshot"));
        Console.WriteLine("PASS concurrent frozen predictor across refits");
#if COMPARE_BASELINE
        Console.WriteLine("PASS 256 prediction comparisons against b827be5c");
        var current = model.CapturePredictor();
        const int iterations = 2000;
        static (double sum, long bytes) Measure(string name, Func<double> predict)
        {
            for (int i = 0; i < 100; i++) predict();
            var timer = Stopwatch.StartNew();
            long start = GC.GetAllocatedBytesForCurrentThread();
            double sum = 0;
            for (int i = 0; i < iterations; i++) sum += predict();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            timer.Stop();
            Console.WriteLine($"BENCH {name} predictions={iterations} allocated_bytes={bytes} ms={timer.Elapsed.TotalMilliseconds:F2}");
            return (sum, bytes);
        }
        var oldRun = Measure("baseline", () => baseline.Predict(probe, true).UncertaintyDmg);
        var newRun = Measure("snapshot", () => current.Predict(probe, true).UncertaintyDmg);
        Check(oldRun.sum == newRun.sum && newRun.bytes < oldRun.bytes, "prediction allocation regression");
#endif
    }

    public static async Task Main()
    {
        Environment.SetEnvironmentVariable("PCRCALC_EXACT_CACHE_ENTRIES", "32768");
        Environment.SetEnvironmentVariable("PCRCALC_SEED_CACHE_ENTRIES", "2048");
        await CacheChecks();
        await EngineChecks();
        await PrefixChecks();
        await WorkerChecks();
        ModelChecks();
    }
}
