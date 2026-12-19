"""Test the packaged compiler against an isolated stand-in for the user's private entry point."""
from pathlib import Path
import os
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

internal static class AxisBatch
{
    internal static int Workers => 3;
    internal static bool CaptureFrames => false;
    internal static void RecordFrames(int seed, object frames) { }

    public static async Task Main()
    {
        var job = new ServerOptimizationJob(new ServerOptimizationStartRequest
        {
            Template = new BattleSimulationRequest(), Seeds = new() { 17 },
            AllowedValues = Enumerable.Range(0, 5).Select(_ => new List<int> { 0 }).ToList(),
            PopulationMin = 50, MaxConcurrency = Workers
        }, (req, _) => Task.FromResult(new BattleSimulationResponse
        {
            Success = true, CurrentSeed = 17, OptimizationFitness = 42,
            SemanUBNum = new() { 1, 1, 1, 1, 1 }
        }));
        job.EvaluationLimit = 100;
        job.Start();
        while (job.IsRunning) await Task.Delay(10);
        var state = job.Snapshot(false);
        if (state.Error != null || state.EvaluatedCount != 100 || state.Generation != 2 ||
            state.CacheHits == 0 || state.BestScore != 42 || job.ExportPopulation().Count == 0)
            throw new Exception("Batch evaluation limit: " + state.Error);
        Console.WriteLine("PASS two generations, 100 claims including cache hits, final export");
    }
}
"""


def main():
    with tempfile.TemporaryDirectory() as tmp:
        base = Path(tmp)
        src = base / 'original batch'
        dst = base / 'new batch'
        for name in ('src', 'app', 'results', 'xlsx', 'db'):
            (src / name).mkdir(parents=True)
        (src / 'src/Program.cs').write_text(ENTRY)
        (src / 'src/rebuild.py').touch()
        (src / 'run.sh').write_text('exec dotnet app/PCRCalculatorServer.dll\n')
        for f in APP.iterdir():
            if f.is_file() and f.name.endswith(('.dll', '.deps.json', '.runtimeconfig.json')):
                shutil.copy2(f, src / 'app' / f.name)
        original = src / 'app/PCRCalculatorServer.dll'
        before = original.read_bytes()
        cmd = [sys.executable, str(KIT / 'upgrade.py'), str(src), str(dst)]
        subprocess.run(cmd, check=True)
        if subprocess.run(cmd).returncode == 0 or original.read_bytes() != before or (dst / 'results').exists():
            raise RuntimeError("Original or results isolation failed")
        completed = subprocess.run(['bash', 'run.sh'], cwd=dst, env=dict(os.environ, PCRCALC_AXIS_METRICS='1'),
                                   timeout=60, stderr=subprocess.PIPE, text=True)
        print(completed.stderr)
        completed.check_returncode()
        if 'AXIS_PERF' not in completed.stderr or 'eval=100 ' not in completed.stderr:
            raise RuntimeError("Missing batch metrics")
        print('PASS offline upgrade, original unchanged, existing destination rejected')


if __name__ == '__main__':
    main()
