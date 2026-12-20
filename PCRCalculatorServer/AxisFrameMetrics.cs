#if AXIS_BATCH
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Elements.Battle;

namespace PCRCalculatorServer
{
    // Separate from CollectUpdateFrameDiagnostics: that flag also selects a
    // different coroutine diagnostics path. Sampling must run the normal battle.
    internal static class AxisFrameMetrics
    {
        [ThreadStatic] internal static bool Sampling;
        private static readonly int every = int.TryParse(Environment.GetEnvironmentVariable(
            "PCRCALC_AXIS_FRAME_EVERY"), out int n) && n >= 0 ? n : 64;
        private static readonly string[] names =
            { "sampled_sim", "sampled_frames", "frame_time_ms", "frame_stats_ms", "frame_unit_ms",
              "frame_cutin_ms", "frame_coroutine_ms", "frame_script_ms", "frame_ready_ms", "frame_tail_ms" };
        private static readonly long[] totals = new long[names.Length];
        private static long sequence;

        internal static Sample Begin()
        {
            if (!AxisMetrics.Enabled || every == 0 || (Interlocked.Increment(ref sequence) - 1) % every != 0)
                return default;
            BattleManager.ResetUpdateFrameDiagnostics();
            Sampling = true;
            return new Sample(true);
        }

        internal readonly struct Sample : IDisposable
        {
            private readonly bool active;
            internal Sample(bool active) => this.active = active;
            public void Dispose()
            {
                if (!active) return;
                Sampling = false;
                Interlocked.Increment(ref totals[0]);
                Interlocked.Add(ref totals[1], BattleManager.UpdateFrameDiagnosticsFrameCount);
                Interlocked.Add(ref totals[2], BattleManager.UpdateFrameTimeTicks);
                Interlocked.Add(ref totals[3], BattleManager.UpdateFrameStatsTicks);
                Interlocked.Add(ref totals[4], BattleManager.UpdateFrameUnitEffectTicks);
                Interlocked.Add(ref totals[5], BattleManager.UpdateFrameCutInCheckTicks);
                Interlocked.Add(ref totals[6], BattleManager.UpdateFrameCoroutineMgrTicks);
                Interlocked.Add(ref totals[7], BattleManager.UpdateFrameSpineScriptUbTicks);
                Interlocked.Add(ref totals[8], BattleManager.UpdateFrameSkillReadyTicks);
                Interlocked.Add(ref totals[9], BattleManager.UpdateFrameTailTicks);
            }
        }

        internal sealed class Snapshot
        {
            private readonly long[] start = new long[names.Length];
            internal Snapshot()
            {
                for (int i = 0; i < names.Length; i++) start[i] = Interlocked.Read(ref totals[i]);
            }
            internal void Append(Dictionary<string, object> fields)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    long value = Interlocked.Read(ref totals[i]) - start[i];
                    fields[names[i]] = i < 2 ? value : value * 1000d / Stopwatch.Frequency;
                }
            }
        }
    }
}
#endif
