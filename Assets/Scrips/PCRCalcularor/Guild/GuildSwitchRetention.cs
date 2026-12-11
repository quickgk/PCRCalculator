#if UNITY_5_3_OR_NEWER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace PCRCaculator.Guild
{
    internal sealed class GuildSwitchRetention
    {
        private readonly GuildStrictSwitchSession session;
        private readonly string scopeDirectory, legacyPath, alternativePath;
        private string path;
        private VerifiedGuildSwitch alternative;
        internal VerifiedGuildSwitch Baseline { get; private set; }

        internal GuildSwitchRetention(GuildStrictSwitchSession session)
        {
            this.session = session;
            var directory = Path.Combine(Application.persistentDataPath, "SwitchAxes");
            var slot = $"Slot-{session.Slot}";
            scopeDirectory = Path.Combine(directory, $"{slot}-{session.RetentionKey}");
            legacyPath = Path.Combine(directory, slot + ".xlsx");
            alternativePath = Path.Combine(directory, "Alternatives", $"{slot}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.xlsx");
        }

        internal async Task Prepare(CancellationToken token)
        {
            if (Directory.Exists(scopeDirectory))
                path = Directory.EnumerateFiles(scopeDirectory, "*.xlsx").OrderByDescending(file => file, StringComparer.Ordinal).FirstOrDefault();
            if (path == null && File.Exists(legacyPath)) path = legacyPath;
            if (path != null)
            {
                try
                {
                    Baseline = await session.VerifyWorkbook(File.ReadAllBytes(path), token).ConfigureAwait(false);
                    return;
                }
                catch (InvalidDataException)
                {
                    // An incompatible or unreproducible workbook cannot serve as a baseline.
                }
            }

            var reference = await session.Evaluate(null, token).ConfigureAwait(false);
            if (reference.Any(battle => battle?.Success != true || battle.OnceResult == null || !battle.OptimizationFitness.HasValue))
                throw new InvalidDataException("原轴未返回完整战斗结果。");
            var windows = GuildStrictSwitchSolver.Evaluate(session.Seeds, reference.Select(battle => battle.StrictSwitchRun).ToArray());
            if (windows.Input == null)
                throw new InvalidDataException(windows.Error ?? windows.PlanError ?? $"原轴有 {windows.ViolationCount} 个违规窗口。");
            var verified = await session.VerifyCandidate(windows, reference, token).ConfigureAwait(false);
            path = Path.Combine(scopeDirectory, $"{DateTime.UtcNow.Ticks:D19}.xlsx");
            await Commit(verified, path, null, token).ConfigureAwait(false);
            Baseline = verified;
        }

        internal bool CanRecommend(decimal damageSum, GuildSwitchMetrics counts)
        {
            if (Baseline == null) return true;
            if (damageSum > Baseline.DamageSum) return counts.OperationRows <= Baseline.Metrics.OperationRows;
            return damageSum == Baseline.DamageSum && counts.OperationRows < Baseline.Metrics.OperationRows;
        }

        internal async Task<string> Accept(VerifiedGuildSwitch candidate, CancellationToken token)
        {
            if (!CanRecommend(candidate.DamageSum, candidate.Metrics)) return null;
            if (Baseline == null || candidate.DamageSum == Baseline.DamageSum)
            {
                string reason = Baseline == null ? "" : "同伤少行，";
                await Commit(candidate, alternativePath, alternative, token).ConfigureAwait(false);
                alternative = candidate;
                return $"{reason}已自动保存备选轴（{alternativePath}）";
            }
            await Commit(candidate, path, Baseline, token).ConfigureAwait(false);
            Baseline = candidate;
            return "已替换保留轴";
        }

        private async Task Commit(VerifiedGuildSwitch candidate, string destination, VerifiedGuildSwitch existing, CancellationToken token)
        {
            var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => saved.TrySetCanceled());
            UnityMainThreadDispatcher.Instance().Enqueue(() =>
            {
                try
                {
                    if (token.IsCancellationRequested) return;
                    if (!session.IsCurrent() || (existing != null && !existing.MatchesOnDisk(destination)))
                        throw new InvalidOperationException("队伍、战斗配置或目标文件已变更，未写回。");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    candidate.Save(destination, replace: existing != null);
                    saved.TrySetResult(true);
                }
                catch (Exception ex) { saved.TrySetException(ex); }
            });
            await saved.Task.ConfigureAwait(false);
        }
    }
}
#endif
