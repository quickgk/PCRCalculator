using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace Elements.Battle
{
    public sealed class StrictSwitchInput
    {
        public int[] Binding { get; set; }
        public Dictionary<int, byte> SwitchMap { get; set; }

        // Only optimization probes inherit the previous state at a newly visited anchor.
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
#if ENABLE_THREADING
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
#endif
        public bool HoldUnlistedForSearch { get; set; }

        internal bool HasValidStates()
        {
            if (Binding?.Length != 6 || Binding[5] <= 0 || SwitchMap == null || !SwitchMap.ContainsKey(0))
                return false;
            int available = 1 << 5;
            for (int slot = 0; slot < 5; slot++)
                if (Binding[slot] > 0) available |= 1 << slot;
            return (available & 31) != 0 && SwitchMap.All(entry => entry.Key >= 0 &&
                (entry.Value & ~available) == 0 && (entry.Key == 0 || Binding[(entry.Key - 1) % 6] > 0));
        }
    }

    public sealed class StrictSwitchBattleSetup
    {
        public string OpeningHp { get; set; }
        public string OpeningTp { get; set; }
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
#if ENABLE_THREADING
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
#endif
        public long BossCurrentHp { get; set; }
        public bool Violent { get; set; }
        public PCRCaculator.Guild.GuildPlayerGroupData.LogBarrierType LogBarrier { get; set; }
    }

    public struct StrictSwitchUb
    {
        public int Actor { get; set; }
        public int UnitId { get; set; }
        public bool IsEnemy { get; set; }
        public int Occurrence { get; set; }
        public int LogicalFrame { get; set; }
        public int RealFrame { get; set; }
        public int Order { get; set; }
        public int AnchorKey { get; set; }
    }

    public sealed class StrictSwitchRun
    {
        public const int ProtocolVersion = 1;
        public int Version { get; set; }
        public string ContextVersion { get; set; }
        public int? Seed { get; set; }
        public int[] Binding { get; set; }
        public List<int> Anchors { get; set; }
        public Dictionary<int, ulong> Windows { get; set; }
        public List<StrictSwitchUb> UbTrace { get; set; }
        public List<byte> AppliedStates { get; set; }
        public string Error { get; set; }
    }
}
