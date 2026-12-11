#if UNITY_5_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Elements;
using Elements.Battle;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PCRCaculator.Guild
{
    internal sealed class GuildStrictSwitchSession
    {
        private readonly MyGameCtrl game;
        private readonly TempData source;
        private readonly GuildSettingData settings;
        private readonly GuildPlayerGroupData group;
        private readonly string selectionKey, openingHp, openingTp;
        private readonly bool auto, set, semantic;
        private readonly RemoteSimulator remote;
        private readonly Func<long> localFitness;
        internal readonly SemanOptimizationTarget Target;
        internal readonly int TpDemand, Slot;
        internal readonly bool Skipping;
        internal readonly int[] Seeds;
        internal readonly string ContextKey;
        internal string RetentionKey => Fingerprint(new { ContextKey, Seeds }).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        private readonly GuildRandomData random;

        internal GuildStrictSwitchSession(MyGameCtrl game, SemanOptimizationTarget target, int tpDemand,
            bool skipping, RemoteSimulator remote, Func<long> localFitness, int[] seeds = null)
        {
            this.game = game;
            source = game.tempData.FreezeStrictSwitchSource();
            if (!source.isGuildBattle || source.importedAxis != null)
                throw new InvalidOperationException("开关轴需要没有图文轴动作的公会战。");
            settings = GuildManager.StaticsettingData;
            Slot = settings.currentPlayerGroupNum;
            group = settings.GetCurrentPlayerGroup();
            selectionKey = SelectionKey(settings, group);
            openingHp = settings.start_hp;
            openingTp = settings.start_tp;
            auto = game.IsAutoMode;
            set = game.IsSetMode;
            semantic = game.IsSemanMode;
            this.remote = remote;
            Target = target;
            TpDemand = tpDemand;
            Skipping = skipping;
            this.localFitness = localFitness;
            random = JsonConvert.DeserializeObject<GuildRandomData>(JsonConvert.SerializeObject(source.randomData));
            Seeds = seeds ?? (remote != null ? remote.CreateStrictSeedSet(target) : RemoteSimulator.CreateStrictSeedSet(random, target)).ToArray();

            JObject request = remote == null ? null : JObject.Parse(remote.FreezeStrictSwitchSetup(new StrictSwitchBattleSetup
            {
                OpeningHp = openingHp, OpeningTp = openingTp,
                BossCurrentHp = !source.isGuildEnemyViolent && group.usePlayerSettingHP && group.playerSetingHP > 0 ? group.playerSetingHP : 0,
                Violent = source.isGuildEnemyViolent, LogBarrier = source.useLogBarrier,
            }));
            if (request != null)
            {
                foreach (var field in new[] { "UBExecTimeList", "SemanUBExecTimeList", "SemanUBSequenceData", "UseSequenceUB",
                    "IsAutoMode", "IsSetMode", "SetToggles", "IsSemanMode" }) request.Remove(field);
                if (request["Settings"] is JObject rules) RemoveSeed(rules);
            }
            var randomRules = JObject.FromObject(random);
            RemoveSeed(randomRules);
            ContextKey = Fingerprint(new
            {
                target, tpDemand, skipping, offline = remote != null, request, randomRules,
                source.playerList, enemies = source.guildEnemy.Select(e => e.enemy_id).ToArray(),
                source.waveGroupId, source.useLogBarrier, source.isGuildEnemyViolent, source.SettingData.limitTime,
                selectionKey,
            });
        }

        private static void RemoveSeed(JObject rules)
        {
            rules.Remove(nameof(GuildRandomData.RandomSeed));
            rules.Remove(nameof(GuildRandomData.UseFixedRandomSeed));
            rules.Remove(nameof(GuildRandomData.DataName));
        }

        private static string Fingerprint(object value)
        {
            using var hash = SHA256.Create();
            return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value))));
        }

        private static string SelectionKey(GuildSettingData settings, GuildPlayerGroupData group)
        {
            var team = JObject.FromObject(group);
            ((JObject)team[nameof(group.playerData)]).Remove(nameof(AddedPlayerData.playerName));
            foreach (var field in new[] { "UBExecTimeData", "SemanUBExecTimeData", "SemanUBSequenceData", "useSequenceUB",
                "useAutoMode", "useSetMode", "useSemanMode", "timeLineData" }) team.Remove(field);
            var randomRules = JObject.FromObject(settings.GetCurrentRandomData());
            RemoveSeed(randomRules);
            return Fingerprint(new
            {
                team, randomRules, settings.limitTime, settings.start_hp, settings.start_tp,
                settings.FPSforLogic, settings.FPSforAnimation, settings.calcSpineAnimation, settings.calSpeed,
                settings.changedEnemyDataDic, settings.changedEnemyAttackPatternDic, settings.bossAppearDelayDic,
                settings.bossSkillCastTimeDic, settings.bossBodyWidthDic,
            });
        }

        internal bool IsCurrent()
        {
            var current = GuildManager.StaticsettingData;
            return game != null && ReferenceEquals(current, settings) && current.currentPlayerGroupNum == Slot &&
                ReferenceEquals(current.GetCurrentPlayerGroup(), group) && SelectionKey(current, group) == selectionKey;
        }

        private BattleSimulationResponse SnapshotCurrent(bool counts)
        {
            var battle = BattleManager.Instance;
            var damage = GuildCalculator.Instance.GetTotalDamage();
            return new BattleSimulationResponse
            {
                Success = GuildStrictSwitchArtifact.IsCompleted(battle.battleResult),
                CurrentSeed = game.CurrentSeedForSave,
                BattleFrames = BattleHeaderController.CurrentFrameCount,
                Result = battle.battleResult,
                OptimizationFitness = localFitness(),
                OnceResult = new OnceResultData { currentDamage = damage },
                StrictSwitchRun = battle.GetStrictSwitchRun(game.CurrentSeedForSave),
                SemanUBNum = counts ? battle.semanubmanager.UBNums.ToList() : null,
            };
        }

        internal async Task<BattleSimulationResponse[]> Evaluate(List<List<int>> sequence, CancellationToken token)
        {
            if (remote != null)
                return sequence == null
                    ? await remote.EvaluateOriginalStrictSwitches(Seeds, Target, TpDemand, token).ConfigureAwait(false)
                    : await remote.SimulateSemanDetailed(sequence, Target, TpDemand, Seeds, token).ConfigureAwait(false);
            var runs = await RunLocal(sequence, null, token).ConfigureAwait(false);
            if (sequence != null && runs.Any(run => run?.Success != true || run.SemanUBNum?.Count != 5 || !run.OptimizationFitness.HasValue))
                throw new InvalidOperationException("无目押评分未收到完整的战斗结果。");
            return runs;
        }

        internal async Task<GuildSwitchCandidate> EvaluateProbe(StrictSwitchInput input, CancellationToken token)
        {
            var runs = remote != null
                ? await remote.ReplayStrictSwitches(input, Seeds, Target, TpDemand, token).ConfigureAwait(false)
                : await RunLocal(null, input, token).ConfigureAwait(false);
            return GuildSwitchCandidate.SolveProbe(Seeds, runs);
        }

        internal async Task<SemanticUbConversionSnapshot> ConvertFinal(StrictSwitchInput input, CancellationToken token)
        {
            var options = new SemanticUbConversionOptions
            {
                SemanSkillType = settings.SemanSkillOn, SemanUbType = settings.SemanUBOn,
                IncludeSequence = source.useSequenceUB,
            };
            using var recorder = remote == null ? null : new RemoteSimulator(remote);
            var runs = recorder == null ? await RunLocal(null, input, token, options).ConfigureAwait(false)
                : await recorder.ReplayStrictSwitches(input, new[] { Seeds[0] }, Target, TpDemand, token, options).ConfigureAwait(false);
            var run = runs[0];
            if (!run.Success || run.StrictSwitchRun.Error != null)
                throw new InvalidOperationException(run.StrictSwitchRun.Error ?? "开关轴未完成战斗。");
            return run.SemanticUbConversion;
        }

        internal void RestoreLocalSource()
        {
            if (remote != null) return;
            game.tempData = source;
            (game.IsAutoMode, game.IsSetMode, game.IsSemanMode) = (auto, set, semantic);
        }

        private async Task<BattleSimulationResponse[]> RunLocal(List<List<int>> sequence, StrictSwitchInput input,
            CancellationToken token, SemanticUbConversionOptions conversion = null)
        {
            var runs = new BattleSimulationResponse[conversion == null ? Seeds.Length : 1];
            for (int i = 0; i < runs.Length; i++)
            {
                int seed = Seeds[i];
                var completed = new TaskCompletionSource<BattleSimulationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(Skipping ? 90 : 240));
                using var registration = limit.Token.Register(() => completed.TrySetCanceled());
                UnityMainThreadDispatcher.Instance().Enqueue(() =>
                {
                    if (completed.Task.IsCompleted) return;
                    try
                    {
                        var setup = source.WithStrictSwitches(random.WithFixedSeed(seed), openingHp, openingTp, Skipping, sequence, input);
                        game.RestartStrictSwitchRun(setup, auto, set, semantic, () =>
                        {
                            if (completed.Task.IsCompleted) return;
                            try
                            {
                                var run = SnapshotCurrent(input == null && semantic);
                                if (conversion != null)
                                    run.SemanticUbConversion = BattleManager.Instance.semanubmanager.CaptureConversionSnapshot(conversion.IncludeSequence);
                                completed.TrySetResult(run);
                            }
                            catch (Exception ex) { completed.TrySetException(ex); }
                        }, conversion);
                    }
                    catch (Exception ex) { completed.TrySetException(ex); }
                });
                try { runs[i] = await completed.Task.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException($"种子 {seed} 的战斗未在限时内完成。");
                }
            }
            return runs;
        }

        internal Task<VerifiedGuildSwitch> VerifyCandidate(GuildStrictSwitchEvaluation windows,
            BattleSimulationResponse[] reference, CancellationToken token)
        {
            var artifact = new GuildStrictSwitchArtifact
            {
                ContextKey = ContextKey, ContextVersion = windows.ContextVersion, Target = Target, TpDemand = TpDemand,
                Seeds = Seeds, Offline = remote != null, Skipping = Skipping, Input = windows.Input,
                Proofs = reference.Select(run => new GuildStrictSwitchProof(run)).ToArray(),
            };
            return VerifyWorkbook(ExcelHelper.ExcelHelper.WriteStrictSwitchWorkbook(artifact), token);
        }

        internal async Task<VerifiedGuildSwitch> VerifyWorkbook(byte[] bytes, CancellationToken token)
        {
            var artifact = ExcelHelper.ExcelHelper.ReadStrictSwitchWorkbook(bytes);
            await VerifyArtifact(artifact, token).ConfigureAwait(false);
            return new VerifiedGuildSwitch(artifact, bytes);
        }

        internal async Task VerifyArtifact(GuildStrictSwitchArtifact artifact, CancellationToken token)
        {
            if (artifact.ContextKey != ContextKey || !artifact.Seeds.SequenceEqual(Seeds))
                throw new InvalidDataException("该开关轴的战斗上下文或固定种子与当前运行不符。");
            var replay = remote != null
                ? await remote.ReplayStrictSwitches(artifact.Input, Seeds, Target, TpDemand, token).ConfigureAwait(false)
                : await RunLocal(null, artifact.Input, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            artifact.Verify(replay);
        }
    }

    internal sealed class VerifiedGuildSwitch
    {
        internal readonly GuildSwitchMetrics Metrics;
        internal readonly StrictSwitchInput Input;
        internal List<List<int>> SemanticLanes;
        internal readonly decimal DamageSum;
        private readonly int sampleCount;
        private readonly byte[] bytes;
        internal string Description => $"{DamageSum / sampleCount:N0}  {Metrics.OperationRows} 行";
        internal VerifiedGuildSwitch(GuildStrictSwitchArtifact artifact, byte[] bytes)
        {
            Input = artifact.Input;
            sampleCount = artifact.Seeds.Length;
            this.bytes = bytes;
            var anchorsBySeed = artifact.Proofs.Select(proof => (IReadOnlyList<int>)proof.Anchors).ToArray();
            Metrics = GuildSwitchMetrics.Measure(anchorsBySeed, artifact.Input);
            DamageSum = artifact.Proofs.Sum(proof => (decimal)proof.Damage);
        }

        internal bool MatchesOnDisk(string path) => File.Exists(path) && bytes.SequenceEqual(File.ReadAllBytes(path));

        internal void Save(string path, bool replace = false)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                if (replace) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
#endif
