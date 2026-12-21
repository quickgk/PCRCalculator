"""Prepare or compare two independent axis-batch installations on Ubuntu."""
import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
from time import time_ns
import zipfile

DIGEST = '7a13a7ce5f0bb9ca5571aede77f76758edc5b0a9b8cb076d6537bf8f7d5f116a'
ROOT = Path.home() / 'axis-v5-check'


def run(*args):
    subprocess.run(args, check=True)


def prepare(source, archive):
    source = source.resolve(strict=True)
    if source == ROOT.resolve() or source in ROOT.resolve().parents:
        raise SystemExit('测试目录必须位于原目录以外。')
    for name in ('app', 'src/rebuild.py', 'run.sh', 'db', 'xlsx'):
        if not (source / name).exists():
            raise SystemExit(f'原目录缺少 {name}')
    if ROOT.exists() or ROOT.is_symlink():
        raise SystemExit(f'目录已存在，未覆盖 {ROOT}')
    with archive.open('rb') as package:
        sha = hashlib.sha256()
        for block in iter(lambda: package.read(1048576), b''):
            sha.update(block)
        if sha.hexdigest() != DIGEST:
            raise SystemExit('第五轮升级包校验失败，未解压。')
        package.seek(0)
        with zipfile.ZipFile(package) as z, z.open('axis-batch-kit.tar.gz') as member:
            ROOT.mkdir()
            tar = ROOT / 'axis-batch-kit.tar.gz'
            with tar.open('xb') as f:
                shutil.copyfileobj(member, f)
    run('tar', '-C', ROOT, '-xzf', tar)
    upgrade = ROOT / 'axis-batch-kit' / 'upgrade.py'
    run(sys.executable, upgrade, source, ROOT / 'control')
    run(sys.executable, upgrade, source, ROOT / 'candidate', '--fast-coroutines')
    for build in ('control', 'candidate'):
        run('bash', ROOT / build / 'benchmark.sh', '--files', 'D32,D42', '--dry-run')
    print('两个目录已生成，未启动模拟。')


def compare():
    threads = min(16, len(os.sched_getaffinity(0)))
    name = f'paired_{time_ns()}'
    opts = ('--files', 'D32,D42', '--seconds', '60', '--threads', str(threads), '--name', name)
    control, candidate = ROOT / 'control', ROOT / 'candidate'
    run('bash', control / 'benchmark.sh', *opts, '--fixed', '32')
    run('bash', candidate / 'benchmark.sh', *opts, '--replay', control / 'benchmarks' / name)
    print('结果文件', candidate / 'benchmarks' / name / 'summary.csv')


if __name__ == '__main__':
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest='mode', required=True)
    install = modes.add_parser('prepare', help='校验升级包并生成两个独立目录，不模拟')
    install.add_argument('source', type=Path, help='完整的现有批跑目录')
    install.add_argument('--zip', type=Path, default=Path.home() / 'axis-batch-upgrade.zip')
    modes.add_parser('compare', help='在两个目录各跑 320 场固定回放')
    args = parser.parse_args()
    if args.mode == 'prepare':
        prepare(args.source, args.zip)
    else:
        compare()
