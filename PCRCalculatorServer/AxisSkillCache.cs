#if AXIS_BATCH
using System;
using System.Collections.Generic;
using System.Threading;
using Elements;
using PCRCaculator;

namespace PCRCalculatorServer
{
    // The offline entry runs one job at a time against an immutable loaded DB.
    // No cache is consulted during input validation or final workbook export.
    internal static class AxisSkillCache
    {
        private static readonly bool enabled = Environment.GetEnvironmentVariable("PCRCALC_AXIS_SKILL_CACHE") != "0";
        private static object scope;
        [ThreadStatic] private static Entry<TalentSkillNode> talent;
        [ThreadStatic] private static Entry<TeamSkillNode> team;
        private static long hits, misses;
        internal static long Hits => Interlocked.Read(ref hits);
        internal static long Misses => Interlocked.Read(ref misses);
        internal static void BeginJob() => Volatile.Write(ref scope, enabled ? new object() : null);
        internal static void EndJob() => Volatile.Write(ref scope, null);

        internal static Dictionary<int, int> Talent(Dictionary<int, int> input, Dictionary<int, TalentSkillNode> nodes)
            => (talent ??= new()).Expand(input, nodes, TeamEnhanceParameter.ExpandTalentSkillLevels);

        internal static Dictionary<int, int> Team(Dictionary<int, int> input, Dictionary<int, TeamSkillNode> nodes)
            => (team ??= new()).Expand(input, nodes, TeamEnhanceParameter.ExpandTeamSkillLevels);

        // Bound memory to one expansion of each kind on each simulation thread.
        // The original expanders sort by page/key or key, independently of insertion order.
        internal sealed class Entry<T>
        {
            private object job;
            private Dictionary<int, T> database;
            private Dictionary<int, int> saved, expanded;

            internal Dictionary<int, int> Expand(Dictionary<int, int> input, Dictionary<int, T> nodes,
                Func<Dictionary<int, int>, Dictionary<int, T>, Dictionary<int, int>> expand)
            {
                var current = Volatile.Read(ref scope);
                if (current == null || nodes == null || input == null || input.Count == 0)
                    return expand(input, nodes);
                if (job == current && database == nodes && SameLevels(input))
                {
                    if (AxisMetrics.Enabled) Interlocked.Increment(ref hits);
                    return new Dictionary<int, int>(expanded);
                }

                var result = expand(input, nodes);
                // The game may mutate both the request and its result after this call.
                saved = new Dictionary<int, int>(input);
                expanded = new Dictionary<int, int>(result);
                database = nodes;
                job = current;
                if (AxisMetrics.Enabled) Interlocked.Increment(ref misses);
                return result;
            }

            private bool SameLevels(Dictionary<int, int> input)
            {
                if (input.Count != saved.Count) return false;
                foreach (var pair in input)
                    if (!saved.TryGetValue(pair.Key, out int value) || value != pair.Value) return false;
                return true;
            }
        }
    }
}
#endif
