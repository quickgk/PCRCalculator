"""Create an offline, source-based updater for an existing axis-batch-1 folder."""
import json
from pathlib import Path
import shutil
import subprocess

ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / 'PCRCalculatorServer'
OUT = ROOT / 'Builds/axis-batch-kit'


def patch(path, old, new):
    source = path.read_text(encoding='utf-8-sig')
    if source.count(old) != 1:
        raise ValueError(f'Unexpected source layout in {path}: {old}')
    path.write_text(source.replace(old, new), encoding='utf-8')


def adapt(server):
    # Keep the entry contract of axis-batch-1's src/rebuild.py. The private .cs
    # entry files are supplied on the destination machine and never enter CI.
    api = server / 'ApiController.cs'
    engine = server / 'OptimizationEngine.cs'
    patch(api, 'readonly ThreadController controller = new();',
          'readonly ThreadController controller = new(AxisBatch.Workers);')
    patch(engine, 'private long evaluatedCount;',
          'private long evaluatedCount, claims;\n        internal long EvaluationLimit = long.MaxValue;')
    for anchor, claim in (
        ('if (trajectory != null && workerId == 0 && evaluatedCount > genStep)',
         'if (Interlocked.Read(ref claims) >= EvaluationLimit) return;'),
        ('if (!pendingSuffixQueue.TryDequeue(out var suffix))',
         'if (Interlocked.Increment(ref claims) > EvaluationLimit) return;')
    ):
        patch(engine, anchor, f'{claim}\n                    {anchor}')
    anchor = 'return res;\n        }\n\n        internal static async Task<BattleSimulationResponse[]> SimulateInternal'
    patch(api, anchor, 'if (AxisBatch.CaptureFrames) AxisBatch.RecordFrames(currentSeed, '
          'GuildCalculator.Instance.CreateUBExecTimeData());\n            ' + anchor)
    patch(server / 'ThreadController.cs', 'while (!MainManager.Instance.LoadFinished)\n            Thread.Sleep(0);',
          '''var waitForData = Stopwatch.StartNew();
        while (!MainManager.Instance.LoadFinished)
        {
            if (waitForData.Elapsed.TotalSeconds > 180) throw new TimeoutException("数据初始化超时，请检查日志和 db 目录。");
            Thread.Sleep(10);
        }''')
    # One compact line per completed job. No extra status request or candidate drain.
    anchor = 'finalPaused = GC.GetTotalPauseDuration();'
    patch(engine, anchor, anchor + '''
                    if (Environment.GetEnvironmentVariable("PCRCALC_AXIS_METRICS") == "1")
                    {
                        try
                        {
                            Console.Error.WriteLine($"AXIS_PERF job={JobId} ms={elapsed.ElapsedMilliseconds} eval={evaluatedCount} " +
                                $"sim={totalSimulations} exact={exactCacheHits} prefix={cacheHits-exactCacheHits} " +
                                $"seed={seedCache?.Hits ?? 0} joined={seedCache?.Joined ?? 0} evicted={exactCacheEvictions} " +
                                $"seed_evicted={seedCache?.Evictions ?? 0} checks={prefixComparisons} " +
                                $"alloc={finalAllocated - allocatedAtStart} gc_ms={(finalPaused.Value - pausedAtStart).TotalMilliseconds:F2}");
                        }
                        catch (System.IO.IOException) { }
                    }''')


def main():
    OUT.mkdir(parents=True, exist_ok=False)
    sdk_line = next(line for line in reversed(subprocess.check_output(
        ['dotnet', '--list-sdks'], text=True).splitlines()) if line.startswith('8.0.'))
    version, folder = sdk_line.split(' [', 1)
    sdk = Path(folder.rstrip(']')) / version
    compiler = OUT / 'compiler'
    compiler.mkdir()
    for name in ('csc.dll', 'csc.deps.json', 'csc.runtimeconfig.json',
                 'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll'):
        shutil.copy2(sdk / 'Roslyn/bincore' / name, compiler)
    for name in ('LICENSE.txt', 'ThirdPartyNotices.txt'):
        shutil.copy2(sdk.parents[1] / name, compiler)

    # Ask MSBuild for its resolved source list instead of distributing project assets.
    data = json.loads(subprocess.check_output([
        'dotnet', 'msbuild', 'PCRCalculatorServer.csproj', '-nologo', '-p:Configuration=Release',
        '-getItem:Compile', '-getProperty:DefineConstants'
    ], cwd=SERVER, encoding='utf-8'))
    for item in data['Items']['Compile']:
        source = Path(item['FullPath']).resolve()
        rel = source.relative_to(ROOT)
        if source.suffix != '.cs' or rel.parts[0] not in ('Assets', 'PCRCalculatorServer'):
            raise ValueError(rel)
        target = OUT / 'sources' / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, target)
    adapt(OUT / 'sources/PCRCalculatorServer')
    rev = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip()
    (OUT / 'build.json').write_text(json.dumps(dict(
        source=f'https://github.com/quickgk/PCRCalculator/tree/{rev}',
        defines=data['Properties']['DefineConstants'], sdk=version)), encoding='utf-8')
    shutil.copy2(ROOT / 'LICENSE', OUT)
    shutil.copy2(ROOT / 'docs/axis-throughput.md', OUT / 'README.md')
    shutil.copy2(Path(__file__).with_name('upgrade.py'), OUT)


if __name__ == '__main__':
    main()
