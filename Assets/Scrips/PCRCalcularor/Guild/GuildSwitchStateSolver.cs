using System;
using System.Collections.Generic;

namespace PCRCaculator.Guild
{
    internal static class GuildSwitchStateSolver
    {
        private const int StateCount = 64;
        private static readonly byte[] BitCounts = BuildBitCounts();

        private static byte[] BuildBitCounts()
        {
            var counts = new byte[StateCount];
            for (int state = 1; state < StateCount; state++)
                counts[state] = (byte)(counts[state >> 1] + (state & 1));
            return counts;
        }

        // The input is a six-bit absolute state, or the XOR of two such states.
        internal static int CountBits(int state) => BitCounts[state];

        private static bool Allows(ulong choices, int state) => (choices & (1UL << state)) != 0;

        // The first window is the opening preset. A mask bit names a full SET/AUTO state.
        internal static bool TrySolve(IReadOnlyList<ulong> orderedChoices, out byte[] states)
        {
            states = Array.Empty<byte>();
            if (orderedChoices == null || orderedChoices.Count == 0) return false;
            int count = orderedChoices.Count;
            for (int i = 0; i < count; i++)
                if (orderedChoices[i] == 0) return false;

            var nextState = new byte[count, StateCount];
            var cost = new (int changes, int clicks)[StateCount];
            var previousCost = new (int changes, int clicks)[StateCount];
            for (int i = count - 1; i > 0; i--)
            {
                ulong fromChoices = orderedChoices[i - 1], toChoices = orderedChoices[i];
                for (int from = 0; from < StateCount; from++)
                {
                    if (!Allows(fromChoices, from)) continue;
                    var best = (int.MaxValue, int.MaxValue);
                    for (int to = 0; to < StateCount; to++)
                    {
                        // Allowed successors always have a valid suffix: any pair of allowed
                        // states can be joined at a window boundary and empty windows are rejected.
                        if (!Allows(toChoices, to)) continue;
                        var candidate = (cost[to].changes + (from == to ? 0 : 1), cost[to].clicks + CountBits(from ^ to));
                        int order = candidate.CompareTo(best);
                        if (order < 0 || order == 0 && to == from)
                        {
                            best = candidate;
                            nextState[i, from] = (byte)to;
                        }
                    }
                    previousCost[from] = best;
                }
                var swap = cost;
                cost = previousCost;
                previousCost = swap;
            }

            // For equal live costs, prefer fewer enabled opening switches, then a lower state.
            int opening = -1;
            for (int state = 0; state < StateCount; state++)
            {
                if (!Allows(orderedChoices[0], state)) continue;
                int order = opening < 0 ? -1 : cost[state].CompareTo(cost[opening]);
                if (order < 0 || order == 0 && CountBits(state) < CountBits(opening))
                    opening = state;
            }

            states = new byte[count];
            states[0] = (byte)opening;
            for (int i = 1; i < count; i++)
                states[i] = nextState[i, states[i - 1]];
            return true;
        }
    }
}
