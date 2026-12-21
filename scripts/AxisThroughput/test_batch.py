"""Test the packaged compiler against an isolated stand-in for the user's private entry point."""
from pathlib import Path
import csv
import json
import os
import time
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
KIT = ROOT / 'Builds/axis-batch-kit'
APP = ROOT / 'PCRCalculatorServer/bin/Release/net8.0'
ENTRY = """
using Elements.Battle;
using PCRCalculatorServer;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.IO;

internal static class AxisBatch
{
    internal static int Workers => 3;
    internal static bool CaptureFrames => false;
    internal static void RecordFrames(int seed, object frames) { }

    public static async Task Main(string[] args)
    {
        bool bench = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PCRCALC_BENCH_DIR"));
        if (bench && Directory.GetFiles("xlsx", "*.xlsx").Length != 1)
            throw new Exception("Unselected input in benchmark");
        bool adaptive = !bench && args.Length > 0 && args[0] == "quiet";
        if (!bench && !adaptive) BatchHotPaths.Check();
        var job = new ServerOptimizationJob(new ServerOptimizationStartRequest
        {
            Template = new BattleSimulationRequest(), Seeds = new() { 17, 23, 31, 41, 53 },
            StrictSwitches = true, LightweightSwitches = adaptive,
            BaselineDamageSum = 211, BaselineOperationRows = 1,
            AllowedValues = Enumerable.Range(0, 5).Select(_ => new List<int> { 0 }).ToList(),
            PopulationMin = 50, MaxConcurrency = Workers
        }, (req, _) => Task.FromResult(new BattleSimulationResponse
        {
            Success = true, CurrentSeed = req.Settings.RandomSeed, OptimizationFitness = 42,
            OnceResult = new() { currentDamage = 42 },
            SemanUBNum = new() { 1, 1, 1, 1, 1 },
            StrictSwitchRun = new() {
                Version = StrictSwitchRun.ProtocolVersion, Seed = req.Settings.RandomSeed,
                ContextVersion = "test", Binding = new[] { 1, 2, 3, 4, 5, 6 },
                Anchors = new() { 0 }, Windows = new() { [0] = 1 }, UbTrace = new()
            }
        }));
        job.EvaluationLimit = bench ? long.Parse(args[0]) * 50 : 100;
        if (adaptive)
        {
            job.AdaptiveStop = true;
            job.MinimumGenerations = 2;
            job.QuietGenerations = 3;
            job.EvaluationLimit = 300;
        }
        job.Start();
        while (job.IsRunning) await Task.Delay(10);
        var state = job.Snapshot(false);
        if (bench) return;
        if (adaptive)
        {
            if (state.Error != null || state.Generation != 3 || state.EvaluatedCount != 150 ||
                !job.CompletedBudget(state.EvaluatedCount, state.Generation, 6) ||
                job.CompletedBudget(149, 3, 6) || job.CompletedBudget(150, 3, 7))
                throw new Exception("Adaptive worker drain: " + state.Error);
            Console.WriteLine("PASS separate epochs and exact adaptive budget");
            return;
        }
        if (state.Error != null || state.EvaluatedCount != 100 || state.Generation != 2 ||
            state.CacheHits == 0 || state.BestScore != 42 || job.ExportPopulation().Count == 0)
            throw new Exception("Batch evaluation limit: " + state.Error);
        Console.WriteLine("PASS two generations, 100 claims including cache hits, final export");
    }
}
"""


def add_hot_path_tests(src):
    here = Path(__file__).parent
    shutil.copyfile(here / 'BatchHotPaths.cs.in', src / 'BatchHotPaths.cs')
    path = 'Assets/Scrips/Elements/Battle/SemanUbManager.cs'
    revision = 'a8848e6daede20fc01dc1128d243c538fde6033c'
    old = subprocess.check_output(['git', 'show', f'{revision}:{path}'], cwd=ROOT, encoding='utf-8')
    new = (KIT / 'sources' / path).read_text(encoding='utf-8-sig')
    fixture = (here / 'SemanticFixture.cs.in').read_text(encoding='utf-8')
    for name, code in [('BeforeBatch', old), ('AfterBatch', new)]:
        code = code.replace('namespace Elements.Battle', 'namespace ' + name)
        code = code.replace('using static Elements.UnitCtrl;', 'using static ' + name + '.UnitCtrl;')
        (src / (name + '.cs')).write_text(code, encoding='utf-8')
        (src / (name + 'Inputs.cs')).write_text(fixture.replace('SemanticFixture', name), encoding='utf-8')


def main():
    with tempfile.TemporaryDirectory() as tmp:
        base = Path(tmp)
        src = base / 'original batch'
        dst = base / 'new batch'
        for name in ('src', 'app', 'results', 'xlsx', 'db'):
            (src / name).mkdir(parents=True)
        (src / 'src/Program.cs').write_text(ENTRY)
        add_hot_path_tests(src / 'src')
        (src / 'src/rebuild.py').touch()
        (src / 'run.sh').write_text('name=${3:-prod}\nmkdir -p "results/$name"\n'
                                    'if [[ ${STALL:-} = yes ]]; then sleep 60; fi\n'
                                    'exec dotnet app/PCRCalculatorServer.dll "$@"\n')
        # Synthetic long input names cover the actual batch naming convention.
        long_name = 'D32-D3-测试队伍-12345w.xlsx'
        for filename in (long_name, 'D31_测试.XLSX', 'D52.xlsx', 'other.xlsx',
                         'D320-D3-另一份.xlsx', '~$D32-临时.xlsx'):
            (src / 'xlsx' / filename).write_text(filename)
        for f in APP.iterdir():
            if f.is_file() and f.name.endswith(('.dll', '.deps.json', '.runtimeconfig.json')):
                shutil.copy2(f, src / 'app' / f.name)
        original = src / 'app/PCRCalculatorServer.dll'
        original_bytes = original.read_bytes()
        cmd = [sys.executable, str(KIT / 'upgrade.py'), str(src), str(dst)]
        subprocess.run(cmd, check=True)
        if subprocess.run(cmd).returncode == 0 or original.read_bytes() != original_bytes or (dst / 'results').exists():
            raise RuntimeError("Original or results isolation failed")
        completed = subprocess.run(['bash', 'run.sh'], cwd=dst, env=dict(os.environ, PCRCALC_AXIS_METRICS='1', PCRCALC_AXIS_INTERVAL='1'),
                                   timeout=60, stderr=subprocess.PIPE, text=True)
        print(completed.stderr)
        completed.check_returncode()
        if 'AXIS_PERF' not in completed.stderr or 'eval=100 ' not in completed.stderr:
            raise RuntimeError("Missing batch metrics")
        print('PASS offline upgrade, original unchanged, existing destination rejected')
        prod = dst / 'results/prod/performance.csv'
        rows = list(csv.DictReader(prod.open()))
        if [(r['kind'], r['eval']) for r in rows] != [('interval', '50'), ('interval', '100'), ('final', '100')]:
            raise RuntimeError('Production CSV boundaries')
        before = prod.read_bytes()
        subprocess.run(['bash', 'run.sh', 'quiet', '3', 'adaptive'], cwd=dst, check=True, timeout=60,
                       env=dict(os.environ, PCRCALC_AXIS_METRICS='1', PCRCALC_SEED_JOIN_ONLY='1'))
        with (dst / 'results/adaptive/performance.csv').open() as fp:
            last = list(csv.DictReader(fp))[-1]
        if (last['stop_reason'] != 'plateau' or last['seed_capacity'] != '0'
                or int(last['seed_lookups']) < 1 or int(last['semantic_damage']) < 1
                or last['high_gate'] != 'damage' or last['verified_mean']):
            raise RuntimeError('Adaptive diagnostics or rejection classification: ' + str(last))

        def run(name, *args, success=True, **env):
            result = subprocess.run(['bash', 'benchmark.sh', '--threads', '1', '--name', name, *args],
                                    cwd=dst, timeout=35, env=dict(os.environ, **env))
            if (result.returncode == 0) != success:
                raise RuntimeError('Unexpected status for ' + name)
            if success:
                with (dst / 'benchmarks' / name / 'summary.csv').open(encoding='utf-8-sig') as fp:
                    return list(csv.DictReader(fp))

        def preview(files, expected):
            command = ['bash', 'benchmark.sh', '--files', files, '--dry-run', '--name', 'preview']
            check = subprocess.run(command, cwd=dst, timeout=3, capture_output=True, text=True)
            if (check.returncode == 0) != expected or (dst / 'benchmarks').exists():
                raise RuntimeError('Dry run wrote results or picked the wrong file: ' + check.stdout + check.stderr)
            return check.stdout

        output = preview('D32,D31,D52', True)
        if 'D32 -> ' + long_name not in output or 'D320' in output:
            raise RuntimeError('Incorrect ID mapping')
        preview('D3', False)
        preview('D32,d32', False)
        preview('../D32', False)
        extra = dst / 'xlsx/D32-D3-重复.xlsx'
        extra.touch()
        preview('D32', False)
        preview(long_name, True)
        extra.unlink()
        print('PASS long names, D32 vs D320, duplicate IDs, exact choice and no-launch preview')

        short = ['--files', 'D32,D31,D52', '--generations', '2', '--seconds', '10']
        result = run('baseline', *short)
        if [r['file'] for r in result] != ['D32', 'D31', 'D52'] or any(r['eval'] != '100' for r in result):
            raise RuntimeError('Selection or generation cap')
        if [r['source'] for r in result] != [long_name, 'D31_测试.XLSX', 'D52.xlsx']:
            raise RuntimeError('Unexpected input names')
        run('baseline', *short, success=False)
        run('invalid', '--files', '../D32', success=False)
        compare = run('comparison', *short, '--compare', 'benchmarks/baseline')
        if not all(r['sim_s_delta_pct'] for r in compare):
            raise RuntimeError('Missing automatic comparison')
        fixed = run('fixed', '--files', 'D32', '--fixed', '16')
        replay = run('replay', '--files', 'D32', '--replay', 'benchmarks/fixed')
        if fixed[0]['sim'] != '80' or replay[0]['trace_equal'] != 'True':
            raise RuntimeError('Replay did not validate all samples')
        # Compile a second copy from the same synthetic input. The fixture uses
        # the fast-only Bind/BeginTimer methods, so a silent fallback cannot pass.
        fast = base / 'fast batch'
        shutil.copyfile(Path(__file__).with_name('TimerChecks.cs.in'), src / 'src/TimerChecks.cs')
        (src / 'src/Program.cs').write_text(ENTRY.replace(
            'BatchHotPaths.Check();', '{ BatchHotPaths.Check(); Elements.UnitCtrl.CheckAxisTimers(); }'))
        subprocess.run([*cmd[:-1], str(fast), '--fast-coroutines'], check=True)
        for path, expected in ((dst, False), (fast, True)):
            metadata = json.loads((path / 'axis-build.json').read_text())
            if metadata['fast_coroutines'] is not expected or metadata['adaptive']:
                raise RuntimeError('Incorrect build options')
        checked = subprocess.run(['bash', 'run.sh'], cwd=fast, timeout=60, check=True,
                                 capture_output=True, text=True)
        if 'PASS 11264 timer cases' not in checked.stdout or original.read_bytes() != original_bytes:
            raise RuntimeError('Timer fixture or original isolation failed')
        print('PASS 11264 timer cases, fast build selected, default unchanged')
        subprocess.run(['bash', 'benchmark.sh', '--threads', '1', '--name', 'cross',
                        '--files', 'D32', '--replay', str(dst / 'benchmarks/fixed')],
                       cwd=fast, check=True, timeout=35)
        with (fast / 'benchmarks/cross/summary.csv').open(encoding='utf-8-sig') as fp:
            cross = list(csv.DictReader(fp))
        if len(cross) != 1 or cross[0]['trace_equal'] != 'True' or cross[0]['sim'] != '80':
            raise RuntimeError('Cross-build replay failed')
        (dst / 'benchmarks/fixed/D32/axes.json').write_text('[]')
        run('invalid_trace', '--files', 'D32', '--replay', 'benchmarks/fixed', success=False)
        start = time.monotonic()
        timed = run('timed', '--files', 'D31', '--seconds', '5', '--generations', '1000000')
        if time.monotonic() - start > 8 or not 1 <= int(timed[0]['eval']) < 50000000:
            raise RuntimeError('Search did not finish within budget')
        start = time.monotonic()
        run('stall', '--files', 'D52', '--seconds', '5', success=False, STALL='yes')
        if time.monotonic() - start > 8 or prod.read_bytes() != before or (dst / 'results/probe').exists():
            raise RuntimeError('Watchdog or production isolation failed')
        print('PASS interval CSV, ordered files, generation and time limits, comparison, five-seed replay, watchdog')


if __name__ == '__main__':
    main()
