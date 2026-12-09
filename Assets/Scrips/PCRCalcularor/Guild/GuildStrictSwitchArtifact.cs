using System;
using System.IO;
using System.Linq;
using Elements;
using Elements.Battle;

namespace PCRCaculator.Guild
{
    internal sealed class GuildStrictSwitchArtifact
    {
        public const int FormatVersion = 1;
        public int Version = FormatVersion;
        public string ContextKey, ContextVersion;
        public bool Offline, Skipping;
        public SemanOptimizationTarget Target;
        public int TpDemand;
        public int[] Seeds;
        public StrictSwitchInput Input;
        public GuildStrictSwitchProof[] Proofs;

        internal void Validate()
        {
            int sampleCount = Target == SemanOptimizationTarget.ExpectedDamage ? 5 : 1;
            if (Version != FormatVersion || string.IsNullOrEmpty(ContextKey) || string.IsNullOrEmpty(ContextVersion) ||
                !Enum.IsDefined(typeof(SemanOptimizationTarget), Target) || Target == SemanOptimizationTarget.None ||
                Seeds?.Length != sampleCount || Seeds.Distinct().Count() != sampleCount || Proofs?.Length != sampleCount ||
                Input?.HasValidStates() != true || Proofs.Any(proof => proof?.Anchors == null || proof.Anchors.Length == 0 ||
                    proof.Anchors[0] != 0 || proof.Anchors.Distinct().Count() != proof.Anchors.Length ||
                    proof.UbTrace == null || !IsCompleted(proof.Result)) ||
                !Proofs.Select(p => p.Seed).SequenceEqual(Seeds) ||
                !Input.SwitchMap.Keys.ToHashSet().SetEquals(Proofs.SelectMany(proof => proof.Anchors)))
                throw new InvalidDataException("开关轴的版本、上下文、种子、轨迹或开关状态不完整。");
        }

        internal static bool IsCompleted(eBattleResult result) => result == eBattleResult.WIN ||
            result == eBattleResult.LOSE || result == eBattleResult.TIME_OVER;

        internal void Verify(BattleSimulationResponse[] replay)
        {
            if (replay.Length != Seeds.Length) throw new InvalidDataException("纯开关复核场次不符。");
            for (int i = 0; i < replay.Length; i++)
            {
                var battle = replay[i];
                var run = battle?.StrictSwitchRun;
                if (run?.Error != null) throw new InvalidDataException(run.Error);
                if (battle?.Success != true || run?.Version != StrictSwitchRun.ProtocolVersion ||
                    run.Seed != Seeds[i] || battle.CurrentSeed != Seeds[i] || run.ContextVersion != ContextVersion ||
                    run.Binding == null || !run.Binding.SequenceEqual(Input.Binding) ||
                    run.Anchors == null || !run.Anchors.SequenceEqual(Proofs[i].Anchors) ||
                    run.AppliedStates == null || !run.AppliedStates.SequenceEqual(run.Anchors.Select(key => Input.SwitchMap[key])) ||
                    run.UbTrace == null || !run.UbTrace.SequenceEqual(Proofs[i].UbTrace) ||
                    battle.Result != Proofs[i].Result || battle.BattleFrames != Proofs[i].BattleFrames ||
                    battle.OnceResult?.currentDamage != Proofs[i].Damage || battle.OptimizationFitness != Proofs[i].Fitness)
                    throw new InvalidDataException($"种子 {Seeds[i]} 的纯开关输入、UB 轨迹或战斗结果与参考战斗不符。");
            }
        }
    }

    internal sealed class GuildStrictSwitchProof
    {
        public int Seed, BattleFrames;
        public eBattleResult Result;
        public long Damage, Fitness;
        public int[] Anchors;
        public StrictSwitchUb[] UbTrace;

        internal GuildStrictSwitchProof() { }

        internal GuildStrictSwitchProof(BattleSimulationResponse battle)
        {
            Seed = battle.CurrentSeed;
            BattleFrames = battle.BattleFrames;
            Result = battle.Result;
            Damage = battle.OnceResult.currentDamage;
            Fitness = battle.OptimizationFitness.Value;
            Anchors = battle.StrictSwitchRun.Anchors.ToArray();
            UbTrace = battle.StrictSwitchRun.UbTrace.ToArray();
        }
    }
}
