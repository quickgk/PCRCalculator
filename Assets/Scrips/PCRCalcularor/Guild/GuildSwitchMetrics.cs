using System.Collections.Generic;
using Elements.Battle;

namespace PCRCaculator.Guild
{
    internal sealed class GuildSwitchMetrics
    {
        internal int OperationRows { get; }
        internal int[] ChangesBySeed { get; }
        internal int[] PressesBySeed { get; }
        internal int TotalPresses { get; }

        private GuildSwitchMetrics(int operationRows, int[] changesBySeed, int[] pressesBySeed, int totalPresses)
        {
            OperationRows = operationRows;
            ChangesBySeed = changesBySeed;
            PressesBySeed = pressesBySeed;
            TotalPresses = totalPresses;
        }

        internal static GuildSwitchMetrics Measure(IReadOnlyList<IReadOnlyList<int>> anchorsBySeed, StrictSwitchInput input)
        {
            int count = anchorsBySeed.Count;
            var changeKeys = new HashSet<int>();
            var changesBySeed = new int[count];
            var pressesBySeed = new int[count];
            int totalPresses = 0;
            for (int seedIndex = 0; seedIndex < count; seedIndex++)
            {
                var anchors = anchorsBySeed[seedIndex];
                byte previous = input.SwitchMap[anchors[0]];
                for (int i = 1; i < anchors.Count; i++)
                {
                    int key = anchors[i];
                    byte state = input.SwitchMap[key];
                    if (previous == state) continue;
                    changeKeys.Add(key);
                    changesBySeed[seedIndex]++;
                    pressesBySeed[seedIndex] += GuildSwitchStateSolver.CountBits(previous ^ state);
                    previous = state;
                }
                totalPresses += pressesBySeed[seedIndex];
            }
            return new GuildSwitchMetrics(1 + changeKeys.Count, changesBySeed, pressesBySeed, totalPresses);
        }
    }
}
