"""Build a second axis-batch folder from the user's own entry point. No downloads."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

KIT = Path(__file__).resolve().parent
SERVER = 'PCRCalculatorServer.dll'


def runtime_references():
    runtimes = subprocess.check_output(['dotnet', '--list-runtimes'], text=True)
    refs = {}
    for framework in ('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App'):
        choices = re.findall(r'^' + re.escape(framework) + r' (8\.0\.\d+) \[(.+)\]$', runtimes, re.M)
        if not choices:
            raise SystemExit(f'需要 {framework} 8.0')
        version, parent = max(choices, key=lambda pair: int(pair[0].split('.')[-1]))
        for dll in (Path(parent) / version).glob('*.dll'):
            refs[dll.name] = dll
    return refs


def adaptive_entry(entry, work):
    # Only the temporary compiler inputs are changed. Keep the private source and
    # its resume metadata intact. The resulting assembly has a distinct build ID.
    edits = {
        'Search.cs': [
            ('{EvaluationLimit=', '{AdaptiveStop=true, EvaluationLimit='),
            ('evaluated!=job.EvaluationLimit || status.Generation!=generations',
             '!job.CompletedBudget(evaluated, status.Generation, generations)'),
        ],
        'Program.cs': [(',best,generations,result);', ',best,status.Generation,result);')],
    }
    if not set(edits).issubset(p.name for p in entry):
        raise SystemExit('自适应模式需要完整的原版批跑入口。')
    result = []
    for path in entry:
        if path.name in edits:
            code = path.read_text(encoding='utf-8-sig')
            for before, after in edits[path.name]:
                if code.count(before) != 1:
                    raise SystemExit('不支持的批跑入口版本，取消自适应升级。')
                code = code.replace(before, after)
            path = work / path.name
            path.write_text(code, encoding='utf-8')
        result.append(path)
    return result


def compile_server(original, work, adaptive=False):
    config = json.loads((KIT / 'build.json').read_text(encoding='utf-8'))
    print('OpenAI Codex 修改版，源码', config['source'], flush=True)
    refs = runtime_references()
    for dll in (original / 'app').glob('*.dll'):
        if dll.name.lower() not in {SERVER.lower(), 'sqlite3.dll'}:
            refs.setdefault(dll.name, dll)
    entry = sorted((original / 'src').glob('*.cs'))
    if adaptive:
        entry = adaptive_entry(entry, work)
    sources = sorted((KIT / 'sources').rglob('*.cs'))
    if not entry or not sources:
        raise SystemExit('缺少原批跑入口 src/*.cs 或升级包内的服务端源码。')
    args = ['-target:exe', '-main:AxisBatch', '-optimize+', '-unsafe+', '-langversion:12',
            '-deterministic+', '-nostdlib+', '-warn:0', '-define:' + config['defines']]
    for prefix, paths in (('-out:', [work / SERVER]), ('-reference:', refs.values()), ('', sources + entry)):
        for path in paths:
            if any(c in str(path) for c in '"\r\n'):
                raise ValueError('路径含不支持的字符')
            args.append(f'{prefix}"{path}"')
    rsp = work / 'compile.rsp'
    rsp.write_text('\n'.join(args) + '\n', encoding='utf-8')
    subprocess.run(['dotnet', str(KIT / 'compiler/csc.dll'), '-noconfig', '-nologo', '@' + str(rsp)],
                   cwd=work, check=True)


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('original', type=Path, help='原 axis-batch 目录')
    parser.add_argument('destination', type=Path, help='新的独立目录，必须尚不存在')
    parser.add_argument('--adaptive', action='store_true', help='启用 7000/1000 自适应停止，最多 10000 代')
    args = parser.parse_args()
    src, dst = args.original.resolve(), args.destination.resolve()
    if dst.exists() or args.destination.is_symlink() or src in dst.parents or not dst.parent.is_dir():
        raise SystemExit('请使用原目录外的新目录，父目录需要存在。')
    for name in ('run.sh', 'app/' + SERVER, 'app/PCRCalculatorServer.runtimeconfig.json',
                 'app/PCRCalculatorServer.deps.json', 'src/rebuild.py'):
        if not (src / name).is_file():
            raise SystemExit(f'缺少 {src / name}')
    if 'app/PCRCalculatorServer.dll' not in (src / 'run.sh').read_text(encoding='utf-8-sig'):
        raise SystemExit('启动脚本与 axis-batch-1 不匹配。')
    with tempfile.TemporaryDirectory(dir=dst.parent, prefix='.axis-build-') as tmp:
        work = Path(tmp).resolve()
        compile_server(src, work, args.adaptive)
        out = work / 'result'
        out.mkdir()
        for name in ('app', 'src', 'db', 'xlsx'):
            if (src / name).is_dir():
                shutil.copytree(src / name, out / name)
        launcher = (src / 'run.sh').read_text(encoding='utf-8-sig')
        marker = 'exec dotnet app/PCRCalculatorServer.dll'
        if launcher.count(marker) != 1:
            raise SystemExit('未识别的启动命令，原目录未修改。')
        if '# axis-performance-csv' not in launcher:
            launcher = launcher.replace(marker, '''# axis-performance-csv
if [[ ${PCRCALC_AXIS_METRICS:-0} == 1 && ${name:-} =~ ^[A-Za-z0-9_-]+$ ]]; then
    export PCRCALC_AXIS_CSV="$PWD/results/$name/performance.csv"
fi
''' + marker)
        (out / 'run.sh').write_text(launcher, encoding='utf-8')
        shutil.copymode(src / 'run.sh', out / 'run.sh')
        for name in ('benchmark.sh', 'benchmark.py', 'analyze.py', 'BENCHMARK.md'):
            shutil.copy2(KIT / name, out)
        if (src / 'README.md').is_file():
            shutil.copy2(src / 'README.md', out)
        shutil.copy2(KIT / 'LICENSE', out)
        shutil.copy2(KIT / 'README.md', out / 'UPGRADE.md')
        shutil.copy2(KIT / 'build.json', out / 'axis-build.json')
        (work / SERVER).replace(out / 'app' / SERVER)
        # Do not retain the previous build's debug symbols or any prior result directory.
        (out / 'app/PCRCalculatorServer.pdb').unlink(missing_ok=True)
        if dst.exists() or dst.is_symlink():
            raise SystemExit('目标目录已存在，取消写入。')
        out.rename(dst)
    print('已生成', dst, '自适应 7000/1000' if args.adaptive else '固定代数')
    print('原目录未修改。请先进入新目录，用新批次名验证。')


if __name__ == '__main__':
    main()
