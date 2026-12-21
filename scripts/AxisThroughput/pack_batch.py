"""Create an offline, source-based updater for an existing axis-batch-1 folder."""
import json
from pathlib import Path
import shutil
import subprocess

from upgrade import COROUTINE_PATHS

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
    # Preserve the per-frame snapshot: a coroutine can add/remove buckets while
    # it runs. List.AddRange copies the value collection in dictionary order.
    coroutines = server.parent / 'Assets/Scrips/Elements/CoroutineData.cs'
    patch(coroutines,
          'foreach (var value in CoroutineDataDictionary.Values)\n'
          '                    toUpdate.Add(value);\n'
          '                foreach (var value in toUpdate)\n'
          '                    value.Update();',
          'toUpdate.AddRange(CoroutineDataDictionary.Values);\n'
          '                foreach (var value in toUpdate)\n'
          '                    value.Update();')
    game = server.parent / 'Assets/Scrips/Elements/Battle/MyGameCtrl.cs'
    for kind in ('Talent', 'Team'):
        patch(game, 'TeamEnhanceParameter.Expand' + kind + 'SkillLevels(',
              'PCRCalculatorServer.AxisSkillCache.' + kind + '(')
    api = server / 'ApiController.cs'
    patch(api, 'readonly ThreadController controller = new();',
          'readonly ThreadController controller = new(AxisBatch.Workers);')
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


def prepare_coroutines(kit):
    # Apply the reviewed diff to offline copies only. Linux targets need no Git.
    dest = kit / 'fast-coroutines'
    for rel in COROUTINE_PATHS:
        original = kit / 'sources' / rel
        copy = dest / rel
        copy.parent.mkdir(parents=True, exist_ok=True)
        copy.write_bytes(original.read_text(encoding='utf-8-sig').encode('utf-8'))
    patch_file = Path(__file__).with_name('fast-coroutines.patch').resolve()
    subprocess.run(['git', 'apply', '--no-index', '--whitespace=error', str(patch_file)],
                   cwd=dest, check=True)
    for rel in COROUTINE_PATHS:
        if (kit / 'sources' / rel).read_text(encoding='utf-8-sig') == (dest / rel).read_text(encoding='utf-8'):
            raise ValueError(f'Missing coroutine change in {rel}')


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
    prepare_coroutines(OUT)
    rev = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip()
    (OUT / 'build.json').write_text(json.dumps(dict(
        source=f'https://github.com/quickgk/PCRCalculator/tree/{rev}',
        defines=data['Properties']['DefineConstants'] + ';AXIS_BATCH', sdk=version)), encoding='utf-8')
    shutil.copy2(ROOT / 'LICENSE', OUT)
    shutil.copy2(ROOT / 'docs/axis-throughput.md', OUT / 'README.md')
    shutil.copy2(ROOT / 'docs/axis-benchmark.md', OUT / 'BENCHMARK.md')
    for name in ('upgrade.py', 'analyze.py', 'benchmark.py', 'benchmark.sh'):
        shutil.copy2(Path(__file__).with_name(name), OUT)


if __name__ == '__main__':
    main()
