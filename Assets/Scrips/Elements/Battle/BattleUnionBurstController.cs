// Decompiled with JetBrains decompiler
// Type: Elements.Battle.KGNDCAGJKDC
// Assembly: Assembly-CSharp, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null
// MVID: 81CDCA9F-D99D-4BB7-B092-3FE4B4616CF6
// Assembly location: D:\PCRCalculator\解包数据\逆向dll\Assembly-CSharp.dll

using PCRCaculator.Guild;
using static UnityEngine.UI.GridLayoutGroup;

namespace Elements.Battle
{
    public class BattleUnionBurstController
    {
        private BattleManager battleManager;

        public BattleUnionBurstController(BattleManager BattleManager) => battleManager = BattleManager;

        public void TryExecUnionBurst()
        {
            if (battleManager.GetIsPlayCutin() || battleManager.GameState == eBattleGameState.NEXT_WAVE_PROCESS)
                return;
            bool strict = battleManager.CollectingStrictSwitches;
            ulong choices = ulong.MaxValue;
#if !NO_CRIT_EVENT
            int readyMask = 0, idleMask = 0, firedMask = 0;
            foreach (var unitCtrl in battleManager.UnitList)
                unitCtrl.skillReleased = false;
#endif
            // Only the units tested up to and including the winner constrain this input.
            UnitCtrl winner = null;
            for (int slot = 0; slot < battleManager.UnitList.Count; slot++)
            {
                var unitCtrl = battleManager.UnitList[slot];
                if (unitCtrl.UnionBurstSkillId == 0) continue;
                unitCtrl.UpdateSkillTarget();
                var ready = unitCtrl.JudgeSkillReadyAndIsMyTurn();
#if !NO_CRIT_EVENT
                int bit = 0;
                if (ready && slot < 5 && !unitCtrl.IsOther && !unitCtrl.IsSummonOrPhantom)
                {
                    bit = 1 << slot;
                    readyMask |= bit;
                    if (unitCtrl.CurrentState == UnitCtrl.ActionState.IDLE) idleMask |= bit;
                }
#endif
                bool hasCurrentFrameAutoPoint = unitCtrl.critPoint?.frame == BattleHeaderController.CurrentFrameCount &&
                                                unitCtrl.critPoint.description2 == "AUTO";
                if (ready && !unitCtrl.lastCanReleaseSkill)
                {
                    if (hasCurrentFrameAutoPoint)
                        unitCtrl.critPoint.hasRepeatedPressCandidate = true;
#if !NO_CRIT_EVENT
                    else
                        unitCtrl.critPoint = new UnitCtrl.CritPoint
                        {
                            description = "连点",
                            description2 = "连点",
                            priority = UnitCtrl.eCritPointPriority.FullEnergy
                        };
#endif
                }
                unitCtrl.lastCanReleaseSkill = ready;
#if NO_CRIT_EVENT
                bool trying = ready && unitCtrl.IsAutoOrUbExecTrying();
#else
                bool trying = unitCtrl.IsAutoOrUbExecTrying() && ready;
#endif
                if (strict && ready)
                {
                    ulong pressed = battleManager.StrictSwitchPressedStates(unitCtrl);
                    choices &= trying ? pressed : ~pressed;
                }
                if (trying)
                {
                    unitCtrl.SetDirectionAuto();
                    unitCtrl.UpdateSkillTarget();
#if NO_CRIT_EVENT
                    bool stillReady = unitCtrl.JudgeSkillReadyAndIsMyTurn();
                    bool accepted = stillReady && unitCtrl.IsAutoOrUbExecTrying();
#else
                    bool stillTrying = unitCtrl.IsAutoOrUbExecTrying();
                    bool accepted = stillTrying && unitCtrl.JudgeSkillReadyAndIsMyTurn();
#endif
                    // A press can turn the unit even when the second readiness check vetoes the cast.
#if NO_CRIT_EVENT
                    if (strict && stillReady)
                        choices &= accepted ? battleManager.StrictSwitchPressedStates(unitCtrl) : ~battleManager.StrictSwitchPressedStates(unitCtrl);
#else
                    if (strict)
                        choices &= stillTrying ? battleManager.StrictSwitchPressedStates(unitCtrl) : ~battleManager.StrictSwitchPressedStates(unitCtrl);
#endif
                    if (accepted)
                    {
                        unitCtrl.skillReleased = true;
                        battleManager.ChargeSkillTurn = eChargeSkillTurn.PLAYER;
                        battleManager.HBDACBKGHIK = winner = unitCtrl;
#if !NO_CRIT_EVENT
                        firedMask = bit;
#endif
                        break;
                    }
                }
            }

            // The deciding sample belongs to the preceding interval, even if StartCutIn enters SKILL_1 synchronously.
            if (strict && choices != ulong.MaxValue) battleManager.ConstrainStrictSwitches(choices);
            winner?.StartCutIn();
#if !NO_CRIT_EVENT
            if (readyMask != 0)
                battleManager.switchSamples.Add((BattleHeaderController.CurrentFrameCount, battleManager.FrameCount, readyMask, idleMask, firedMask));
            var setStatus = new BattleManager.eSetStatus[5];
            for (int i = 0; i < 5; ++i) setStatus[i] = BattleManager.eSetStatus.MAY;
#endif
            foreach (var unitCtrl in battleManager.UnitList)
            {
                unitCtrl.IsUbExecTrying = false;
#if !NO_CRIT_EVENT
                if (unitCtrl.Index < 5 && unitCtrl.Index >= 0)
                    setStatus[unitCtrl.Index] = !unitCtrl.lastCanReleaseSkill ? BattleManager.eSetStatus.MAY :
                        unitCtrl.skillReleased ? BattleManager.eSetStatus.MUST : BattleManager.eSetStatus.MUST_NOT;
#endif
            }
#if !NO_CRIT_EVENT
            battleManager.setStatus.Add((BattleHeaderController.CurrentFrameCount, setStatus));
#endif
            if (winner is null) TryExecEnemyUnionBurst();
        }
        public void TryExecEnemyUnionBurst()
        {
            foreach (var enemyCtrl in battleManager.EnemyList)
            {
                if (enemyCtrl.UnionBurstSkillId != 0)
                {
                    enemyCtrl.UpdateSkillTarget();
                }
                if ((enemyCtrl.IsSummonOrPhantom && (enemyCtrl.SummonSource == null || (long)enemyCtrl.SummonSource.Hp <= 0)) || !enemyCtrl.JudgeSkillReadyAndIsMyTurn() || enemyCtrl.CurrentState != 0)
                {
                    if (!enemyCtrl.energyjudged && enemyCtrl.JudgeSkillReadyAndIsMyTurnExceptEnergy() && enemyCtrl.CurrentState == UnitCtrl.ActionState.IDLE)
                    {
                        enemyCtrl.energyjudged = true;
                        var e = enemyCtrl.Energy;

#if !NO_PROB_EVENT
                        GuildCalculator.Instance.dmglist.Add(new ProbEvent
                        {
                            unit = enemyCtrl.UnitNameEx,
                            predict = hash => e.Emulate(hash) >= 1000f,
                            exp = hash => $"{e.ToExpression(hash)} >= 1000",
                            description = $"({BattleHeaderController.CurrentFrameCount}){enemyCtrl.UnitNameEx}的UB提前开出"
                        });
#endif
                    }
                    continue;
                }
                enemyCtrl.SetDirectionAuto();
                enemyCtrl.UpdateSkillTarget();
                if (enemyCtrl.JudgeSkillReadyAndIsMyTurn() && enemyCtrl.CurrentState == UnitCtrl.ActionState.IDLE)
                {
                    battleManager.ChargeSkillTurn = eChargeSkillTurn.ENEMY;
                    battleManager.HBDACBKGHIK = enemyCtrl;
                    //battleManager.OFMPGBKBOPM.UpdateUi();
                    //if (battleManager.BJKKBMOLHDH)
                    //{
                    //    battleManager.OFMPGBKBOPM.PlaySkillOn(enemyCtrl);
                    //}
                    enemyCtrl.StartCutIn();
                    break;
                }
            }
        }


        public void Release() => battleManager = null;
    }
}
