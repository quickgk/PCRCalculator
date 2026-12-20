using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elements.Battle;

namespace PCRCalculatorServer
{
    // Each instance belongs to one job. The caller supplies the lock.
    internal sealed class OptimizationFifo<TKey, TValue>
    {
        private readonly int capacity;
        private readonly Queue<TKey> order = new();
        private readonly Dictionary<TKey, TValue> values = new();

        internal OptimizationFifo(int capacity) => this.capacity = capacity;
        internal int Count => values.Count;
        internal long Evictions { get; private set; }

        internal bool TryGet(TKey key, out TValue value) => values.TryGetValue(key, out value);

        internal bool TryAdd(TKey key, TValue value)
        {
            if (capacity <= 0 || !values.TryAdd(key, value)) return false;
            order.Enqueue(key);
            if (order.Count > capacity)
            {
                values.Remove(order.Dequeue());
                Evictions++;
            }
            return true;
        }

        internal static int ReadCapacity(string name, int fallback, int maximum)
        {
            return int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value >= 0
                ? Math.Min(value, maximum) : fallback;
        }
    }

    // Always use the complete semantic sequence, never a prefix or a mutable screening threshold.
    // The job owns the template and cancellation token. Replays never use this cache.
    internal sealed class SeedSimulationCache
    {
        private readonly object gate = new();
        private readonly Dictionary<(string Axis, int Seed), Task<BattleSimulationResponse>> pending = new();
        private OptimizationFifo<(string, int), BattleSimulationResponse> completed;
        private long hits;
        private long joined;
        private long evictions;

        internal long Hits => Interlocked.Read(ref hits);
        internal long Joined => Interlocked.Read(ref joined);
        internal long Evictions => Interlocked.Read(ref evictions);

        private readonly bool requireWindows;
        internal readonly int Capacity;
#if AXIS_BATCH
        private long lookups;
        internal long Lookups => Interlocked.Read(ref lookups);
#endif

        internal SeedSimulationCache(int capacity, bool requireWindows)
        {
            this.requireWindows = requireWindows;
            Capacity = capacity;
            completed = new(capacity);
        }

        internal Task<BattleSimulationResponse> GetAsync(string axis, int seed,
            Func<Task<BattleSimulationResponse>> simulate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var key = (axis, seed);
            TaskCompletionSource<BattleSimulationResponse> owner;
            lock (gate)
            {
#if AXIS_BATCH
                lookups++;
#endif
                if (Capacity > 0 && completed.TryGet(key, out var result))
                {
                    Interlocked.Increment(ref hits);
                    return Task.FromResult(result);
                }
                if (pending.TryGetValue(key, out var work))
                {
                    Interlocked.Increment(ref joined);
                    return work;
                }
                owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(key, owner.Task);
            }
            // No simulation, gate wait or continuation runs under the dictionary lock.
            _ = PublishAsync(key, simulate, token, owner);
            return owner.Task;
        }

        private async Task PublishAsync((string Axis, int Seed) key,
            Func<Task<BattleSimulationResponse>> simulate, CancellationToken token,
            TaskCompletionSource<BattleSimulationResponse> owner)
        {
            try
            {
                var result = await simulate().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (result == null || !result.Success || !result.OptimizationFitness.HasValue ||
                    result.SemanUBNum?.Count != 5 || !result.HasCurrentSeed || result.CurrentSeed != key.Seed)
                    throw new InvalidOperationException(result?.Success == false && !string.IsNullOrEmpty(result.Message)
                        ? result.Message : $"语义战斗结果不完整或种子不匹配，期望种子 {key.Seed}。");

                var run = result.StrictSwitchRun;
                if (requireWindows && (run?.Version != StrictSwitchRun.ProtocolVersion || run.Seed != key.Seed ||
                    !string.IsNullOrEmpty(run.Error) || result.OnceResult == null))
                    throw new InvalidOperationException(run?.Error ?? $"种子 {key.Seed} 的窗口或伤害记录不完整。");

                lock (gate)
                {
                    // Consumers treat responses as read-only and still validate common windows and proof.
                    if (Capacity > 0)
                    {
                        completed.TryAdd(key, result);
                        Interlocked.Exchange(ref evictions, completed.Evictions);
                    }
                    pending.Remove(key);
                }
                owner.TrySetResult(result);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                lock (gate) pending.Remove(key);
                owner.TrySetCanceled(token);
            }
            catch (Exception ex)
            {
                lock (gate) pending.Remove(key);
                owner.TrySetException(ex);
            }
        }

        // Called only after all workers (including their simulation tasks) have settled.
        internal void Release()
        {
            lock (gate) completed = new(0);
        }
    }
}
