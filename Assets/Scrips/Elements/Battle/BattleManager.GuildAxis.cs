using System.Collections.Generic;
using System.Linq;
using PCRCaculator;
using PCRCaculator.Guild;
using UnityEngine;

namespace Elements.Battle
{
    public partial class BattleManager
    {
        internal GuildAxisPlayback ImportedAxis { get; private set; }
        private int AxisSecond => Mathf.CeilToInt(BattleLeftTime);
        private GuildAxisPlan savedPlan;
        private UnitCtrl GuildAxisBoss => BossUnit ?? (EnemyList.Count == 1 ? EnemyList[0] : null);

        // An absent legacy field means not requested; an empty one means no valid solution.
        public Dictionary<int, ulong> StrictSwitchWindows => strictSwitchRun == null ? null :
            StrictSwitchFeasible ? strictSwitchRun.Windows : new Dictionary<int, ulong>();
        public bool StrictSwitchFeasible => CollectingStrictSwitches && strictSwitchViolations == 0 && strictSwitchRun.Error == null;
        public const int StrictSwitchOpeningKey = 0;
        private StrictSwitchRun strictSwitchRun;
        private StrictSwitchInput strictSwitchInput;
        private UnitCtrl[] strictSwitchTeam;
        private UnitCtrl strictSwitchBoss;
        private int strictSwitchKey, strictSwitchViolations, strictSwitchActorCount;
        private ulong strictSwitchDomain;
        private int[] strictSwitchOccurrences;
        private byte strictSwitchState;
        private UnitCtrl strictSwitchAcceptedUnit;
        private UnitCtrl strictSwitchStartingUb;
        private int strictSwitchAcceptedTrace;
        internal bool CollectingStrictSwitches => strictSwitchRun != null && strictSwitchTeam != null;
        internal bool IsPureSwitchReplay => strictSwitchInput != null;

        // Bit n is set when that slot's SET is on in switch setting n.
        private static readonly ulong[] StrictSetMasks = {
            0xAAAA_AAAA_AAAA_AAAAUL, 0xCCCC_CCCC_CCCC_CCCCUL, 0xF0F0_F0F0_F0F0_F0F0UL,
            0xFF00_FF00_FF00_FF00UL, 0xFFFF_0000_FFFF_0000UL
        };

        private void BeginStrictSwitchValidation(bool captureTrace = false, StrictSwitchInput input = null)
        {
            strictSwitchInput = input;
            strictSwitchRun = new StrictSwitchRun
            {
                Version = StrictSwitchRun.ProtocolVersion,
                Anchors = new List<int> { StrictSwitchOpeningKey },
                Windows = new Dictionary<int, ulong>(),
                UbTrace = captureTrace || input != null ? new List<StrictSwitchUb>() : null,
                AppliedStates = input != null ? new List<byte>() : null,
            };
        }

        public StrictSwitchRun GetStrictSwitchRun(int seed)
        {
            if (strictSwitchRun == null) return null;
            strictSwitchRun.Seed = seed;
            return strictSwitchRun;
        }

        private void ResetStrictSwitches()
        {
            strictSwitchRun = null;
            strictSwitchInput = null;
            strictSwitchTeam = null;
            strictSwitchBoss = null;
            strictSwitchAcceptedUnit = strictSwitchStartingUb = null;
            strictSwitchKey = strictSwitchViolations = strictSwitchActorCount = 0;
            strictSwitchState = 0;
        }

        private void BindStrictSwitchAnchors(MyGameCtrl game)
        {
            if (strictSwitchRun == null) return;
            strictSwitchTeam = new UnitCtrl[5];
            strictSwitchOccurrences = new int[6];
            strictSwitchDomain = ulong.MaxValue;
            var binding = new int[6];
            for (int slot = 0; slot < strictSwitchTeam.Length; slot++)
            {
                var unit = slot < game.playerUnitCtrl.Count ? game.playerUnitCtrl[slot] : null;
                if (unit != null && !unit.IsOther && !unit.IsSummonOrPhantom && !unit.IsDivision)
                {
                    strictSwitchTeam[slot] = unit;
                    binding[slot] = unit.UnitId;
                }
                else strictSwitchDomain &= ~StrictSetMasks[slot];
            }
            var mainEnemy = game.tempData.guildEnemy?.FirstOrDefault();
            if (game.tempData.isGuildBattle)
            {
                if (mainEnemy != null)
                {
                    var matches = EnemyList.Where(unit => unit.enemyId == mainEnemy.enemy_id &&
                        !unit.IsSummonOrPhantom && !unit.IsDivision).Take(2).ToArray();
                    if (matches.Length == 1) strictSwitchBoss = matches[0];
                }
            }
            else if (GuildAxisBoss is UnitCtrl boss && !boss.IsSummonOrPhantom && !boss.IsDivision)
                strictSwitchBoss = boss;
            if (game.tempData.isGuildBattle && game.playerUnitCtrl.Count <= 5 && strictSwitchBoss != null)
            {
                binding[5] = mainEnemy.enemy_id;
                strictSwitchRun.Binding = binding;
            }
            strictSwitchRun.Windows.Add(StrictSwitchOpeningKey, strictSwitchDomain);
            if (strictSwitchRun.UbTrace != null)
                strictSwitchRun.ContextVersion = typeof(BattleManager).Module.ModuleVersionId + ":" +
                    ABExTool.mgrCharacter?.DataVer + ":" + ABExTool.mgrDataJP?.DataVer + ":" + ABExTool.mgrDataCN?.DataVer;
            if (!IsPureSwitchReplay) return;
            if (strictSwitchRun.Binding == null || !strictSwitchInput.Binding.SequenceEqual(strictSwitchRun.Binding))
                strictSwitchRun.Error = "开关轴的开场队伍或主 Boss 与战斗不符。";
            else ApplyStrictSwitchState(StrictSwitchOpeningKey);
        }

        internal ulong StrictSwitchPressedStates(UnitCtrl unit)
        {
            const ulong autoOn = 0xFFFF_FFFF_0000_0000UL;
            int slot = System.Array.IndexOf(strictSwitchTeam, unit);
            bool idle = unit.CurrentState == UnitCtrl.ActionState.IDLE;
            if (slot >= 0) return StrictSetMasks[slot] | (idle ? autoOn : 0UL);
            // Units outside the opening buttons have no SET. Idle summons try even with AUTO off.
            if (!idle) return 0;
            if (!unit.IsSummonOrPhantom) return autoOn;
            return unit.SummonSource != null && unit.SummonSource.Hp < 0 ? 0 : ulong.MaxValue;
        }

        internal bool IsStrictSwitchPressed(UnitCtrl unit) => CollectingStrictSwitches &&
            (StrictSwitchPressedStates(unit) & (1UL << strictSwitchState)) != 0;

        internal void ConstrainStrictSwitches(ulong choices)
        {
            ulong previous = strictSwitchRun.Windows[strictSwitchKey];
            ulong valid = previous & choices;
            if (previous != 0 && valid == 0) strictSwitchViolations++;
            strictSwitchRun.Windows[strictSwitchKey] = valid;
        }

        internal int RegisterStrictSwitchActor() => strictSwitchRun?.UbTrace != null ? ++strictSwitchActorCount : 0;

        internal void RecordStrictSwitchUb(UnitCtrl unit)
        {
            if (!CollectingStrictSwitches) return;
            strictSwitchAcceptedUnit = unit;
            var trace = strictSwitchRun.UbTrace;
            if (trace == null) return;
            strictSwitchAcceptedTrace = trace.Count;
            trace.Add(new StrictSwitchUb
            {
                Actor = unit.StrictSwitchActor,
                UnitId = unit.UnitId,
                IsEnemy = unit.IsOther,
                Occurrence = unit.UbCounter + 1,
                LogicalFrame = FrameCount,
                RealFrame = BattleHeaderController.CurrentFrameCount,
                Order = trace.Count,
            });
        }

        private void ConfirmStrictSwitchWindow(UnitCtrl unit)
        {
            if (!ReferenceEquals(unit, strictSwitchStartingUb)) return;
            strictSwitchStartingUb = null;
            int slot = ReferenceEquals(unit, strictSwitchBoss) ? 5 : System.Array.IndexOf(strictSwitchTeam, unit);
            if (slot < 0) return;
            strictSwitchKey = 1 + 6 * strictSwitchOccurrences[slot]++ + slot;
            strictSwitchRun.Anchors.Add(strictSwitchKey);
            strictSwitchRun.Windows.Add(strictSwitchKey, strictSwitchDomain);
            var trace = strictSwitchRun.UbTrace;
            if (trace != null)
            {
                var ub = trace[strictSwitchAcceptedTrace];
                ub.AnchorKey = strictSwitchKey;
                trace[strictSwitchAcceptedTrace] = ub;
            }
            if (IsPureSwitchReplay && strictSwitchRun.Error == null) ApplyStrictSwitchState(strictSwitchKey);
        }

        private void ApplyStrictSwitchState(int key)
        {
            if (!strictSwitchInput.SwitchMap.TryGetValue(key, out var state))
            {
                if (!strictSwitchInput.HoldUnlistedForSearch)
                {
                    strictSwitchRun.Error = $"开关轴缺少锚点 {key}。";
                    return;
                }
                state = strictSwitchState;
            }
            strictSwitchState = state;
            strictSwitchRun.AppliedStates.Add(state);
            MyGameCtrl.Instance.IsAutoMode = (state & (1 << 5)) != 0;
            for (int slot = 0; slot < strictSwitchTeam.Length; slot++)
                if (strictSwitchTeam[slot] != null) strictSwitchTeam[slot].pressing = (state & (1 << slot)) != 0;
#if UNITY_5_3_OR_NEWER
            if (!CommandLineServer.serverMode)
                PCRCaculator.Battle.BattleUIManager.Instance.ShowStrictSwitchState(state);
#endif
        }
        internal void DiscardImportedAxis() => ImportedAxis = null;

        internal void SaveCompletedGuildAxis(MyGameCtrl game)
        {
            var temp = game.tempData;
            if (ImportedAxis == null || ImportedAxis.Error != null || ImportedAxis.CompletedCues != temp.importedAxis.cues.Count) return;
            var settings = GuildManager.StaticsettingData;
            GuildPlayerGroupData group;
            try
            {
                group = settings.SaveRecordedTeam(temp.importedAxisSlot, savedPlan, ubmanager.GetRecordedUbTime(), game.CurrentSeedForSave);
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning(ex);
                MainManager.Instance.WindowMessage("转换失败，图文轴保留");
                return;
            }
            if (group == null)
            {
                MainManager.Instance.WindowMessage("队伍已变，未转换");
                return;
            }
            // Retry can reuse TempData or rebuild from the launch data. Neither should reapply AUTO/SET.
            var app = MainManager.Instance;
            var launch = app.GuildBattleData;
            temp.SettingData = launch.SettingData = settings;
            temp.recordedAxisTeam = group;
            temp.randomData = group.timeLineData;
            temp.UBExecTimeList = launch.UBExecTimeList = group.UBExecTimeData;
            temp.SemanUBExecTimeList = launch.SemanUBExecTimeList = group.SemanUBExecTimeData;
            temp.SemanUBSequenceData = launch.SemanUBSequenceData = null;
            temp.useSequenceUB = launch.useSequenceUB = false;
            game.IsAutoMode = app.isAutoMode = launch.isAutoMode = false;
            game.IsSetMode = app.isSetMode = launch.isSetMode = false;
            game.IsSemanMode = app.isSemanMode = launch.isSemanMode = false;
            temp.importedAxis = null;
            DiscardImportedAxis();
            app.WindowMessage($"队伍{temp.importedAxisSlot + 1}已转为正常轴");
        }

        private bool BindImportedAxis(MyGameCtrl game)
        {
            var plan = game.tempData.importedAxis;
            if (plan == null) return true;
            var team = game.playerUnitCtrl.ToArray(); // Excludes summons; stable for this attempt.
            string error = GuildAxisPlayback.Validate(plan, team.Length);
            if (error == null && (plan.unitIds == null || !plan.unitIds.SequenceEqual(team.Select(u => u.UnitId)))) error = "阵容不符，请重导图文轴";
            var boss = GuildAxisBoss;
            if (error == null && boss == null && plan.cues.Any(c => c.kind == GuildAxisCueKind.Boss || c.triggerSlot == -1 && GuildAxisPlayback.IsEvent(c))) error = "图文轴未找到BOSS";
            void Report(string reason)
            {
                Debug.LogWarning(reason);
                int lineEnd = reason.IndexOf(" 行：", System.StringComparison.Ordinal);
                MainManager.Instance?.WindowMessage(lineEnd < 0 ? reason : reason.Substring(0, lineEnd) + " 行失败");
            }
            if (error != null) { Report(error); return false; }
            var axis = new GuildAxisPlayback(plan, team.Length, (auto, mask) => {
                game.IsAutoMode = auto;
#if UNITY_5_3_OR_NEWER
                PCRCaculator.Battle.BattleUIManager.Instance?.AutoToggle?.SetIsOnWithoutNotify(auto);
#endif
                for (int slot = 0; slot < team.Length; slot++) team[slot].pressing = (mask & (1 << slot)) != 0;
            }, Report);
            ImportedAxis = axis;
            // The guild panel can reload the save on scene entry. Bind its copy before the run.
            int teamSlot = game.tempData.importedAxisSlot;
            var groups = GuildManager.StaticsettingData.guildPlayerGroupDatas;
            savedPlan = (uint)teamSlot < (uint)groups.Count ? groups[teamSlot]?.importedAxis : null;
            if (savedPlan != null && !ReferenceEquals(savedPlan, plan) &&
                Newtonsoft.Json.JsonConvert.SerializeObject(savedPlan) != Newtonsoft.Json.JsonConvert.SerializeObject(plan))
                savedPlan = null;
            void Watch(UnitCtrl unit, int slot)
            {
                unit.SemanOnChangeState += (_, state) => {
                    if (state == UnitCtrl.ActionState.SKILL_1 && ReferenceEquals(axis, ImportedAxis)) axis.Ub(slot, AxisSecond);
                };
                unit.SemanOnStartAction += (_, skill) => { if (ReferenceEquals(axis, ImportedAxis)) axis.Skill(slot, skill, true, AxisSecond); };
                unit.AxisOnExecAction += (_, skill) => { if (ReferenceEquals(axis, ImportedAxis)) axis.Skill(slot, skill, false, AxisSecond); };
            }
            for (int slot = 0; slot < team.Length; slot++) Watch(team[slot], slot);
            if (boss != null) Watch(boss, -1);
            return true;
        }
    }
}
