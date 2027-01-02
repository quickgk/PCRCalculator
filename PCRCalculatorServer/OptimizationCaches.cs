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

        internal bool TryGet(TKey key, out TValue value) => values.TryGetValue(key, out value);

        internal bool TryAdd(TKey key, TValue value)
        {
            if (!values.TryAdd(key, value)) return false;
            order.Enqueue(key);
            if (order.Count > capacity)
                values.Remove(order.Dequeue());
            return true;
        }
    }

    // One job owns the template and cancellation token. Only identical full axes and seeds share work.
    internal sealed class SeedSimulationCache
    {
        private readonly object gate = new();
        private readonly Dictionary<(string Axis, int Seed), Task<BattleSimulationResponse>> pending = new();
        private readonly OptimizationFifo<(string Axis, int Seed), BattleSimulationResponse> completed;
        private readonly bool requireWindows;

        internal SeedSimulationCache(int capacity, bool requireWindows)
        {
            this.requireWindows = requireWindows;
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
                if (completed.TryGet(key, out var result))
                    return Task.FromResult(result);
                if (pending.TryGetValue(key, out var work))
                    return work;
                owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(key, owner.Task);
            }
            // Start the simulation after releasing the dictionary lock.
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
                if (!result.HasCurrentSeed || result.CurrentSeed != key.Seed)
                    throw new InvalidOperationException($"语义战斗种子不匹配，期望种子 {key.Seed}。");

                var run = result.StrictSwitchRun;
                if (requireWindows && (run?.Version != StrictSwitchRun.ProtocolVersion || run.Seed != key.Seed ||
                    !string.IsNullOrEmpty(run.Error) || result.OnceResult == null))
                    throw new InvalidOperationException(run?.Error ?? $"种子 {key.Seed} 的窗口或伤害记录不完整。");

                lock (gate)
                {
                    // Consumers treat responses as read-only and still validate common windows and proof.
                    completed.TryAdd(key, result);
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
    }
}
