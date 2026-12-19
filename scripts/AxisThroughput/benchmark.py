"""Time-box an isolated axis-batch job. Never run the production result directory."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parent
SAFE = re.compile(r'[A-Za-z0-9_-]+')
BENCH = ROOT / 'benchmarks'


def write_json(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding='utf-8')


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def resolve_inputs(selectors):
    """Resolve each short ID once, retaining its stable results key and actual workbook."""
    directory = ROOT / 'xlsx'
    choices = sorted(p for p in directory.iterdir()
                     if p.is_file() and p.suffix.lower() == '.xlsx' and not p.name.startswith('~$'))
    selected = {}
    for selector in selectors:
        raw = selector.strip()
        stem = raw[:-5] if raw.lower().endswith('.xlsx') else raw
        code = re.match(r'^(D[0-9]+)(?:[-_ ]|$)', stem, re.ASCII | re.I)
        label = code.group(1).upper() if code else stem
        if not SAFE.fullmatch(label) or '/' in raw or '\\' in raw or not raw.isprintable():
            raise ValueError(f'文件名无效 {raw!r}，请使用编号或单个文件名')
        if code and stem.upper() == label and not raw.lower().endswith('.xlsx'):
            # A delimiter prevents D32 from accidentally selecting D320 or D321.
            token = re.compile(re.escape(label) + r'(?:[-_ ]|$)', re.ASCII | re.I)
            matches = [p for p in choices if token.match(p.stem)]
        else:
            matches = [p for p in choices if p.stem.casefold() == stem.casefold()]
        if not matches:
            raise ValueError(f'在 {directory} 找不到 {raw}，可用文件为 {[p.name for p in choices]}，尚未启动')
        if len(matches) > 1:
            raise ValueError(f'{raw} 匹配多个文件 {[p.name for p in matches]}，请指定完整文件名')
        if label in selected or matches[0] in selected.values():
            raise ValueError(f'重复选表 {raw}，同一编号每批只能选一次')
        selected[label] = matches[0]
    return selected


def arguments():
    parser = argparse.ArgumentParser(description='每份表单独限时，所有输出位于 benchmarks 内。')
    parser.add_argument('--files', default='D32,D31,D52', help='逗号分隔的编号或完整文件名，例如 D32,D31,D52')
    parser.add_argument('--dry-run', action='store_true', help='只检查选表与基线，不创建批次或启动模拟')
    parser.add_argument('--threads', type=int, default=min(16, len(os.sched_getaffinity(0))))
    parser.add_argument('--seconds', type=int, default=60, help='单份测试的进程预算，含初始化')
    parser.add_argument('--seed', type=int, default=666, help='搜索随机种子，保留工作簿的五个战斗种子')
    parser.add_argument('--generations', type=int, default=10000, help='搜索代数上限，先达到时限就停止')
    parser.add_argument('--name', default=time.strftime('bench_%Y%m%d_%H%M%S'))
    parser.add_argument('--compare', type=Path, help='上一次搜索测试目录')
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument('--fixed', type=int, help='生成固定数量的候选，逐个跑完整五种子')
    modes.add_argument('--replay', type=Path, help='读取之前的固定候选并逐场比较')
    a = parser.parse_args()
    if not SAFE.fullmatch(a.name):
        parser.error('批次名无效')
    a.files = resolve_inputs(a.files.split(','))
    if not 1 <= a.threads <= len(os.sched_getaffinity(0)) or not 5 <= a.seconds <= 3600:
        parser.error('线程数必须在当前进程允许的范围内，每份表的预算为 5 到 3600 秒')
    if not 1 <= a.generations <= 1000000 or not 0 <= a.seed < 2**31:
        parser.error('代数或随机种子超出范围')
    if a.fixed is not None and not 1 <= a.fixed <= 1024:
        parser.error('固定候选数量为 1 到 1024')
    if a.compare and (a.fixed or a.replay):
        parser.error('搜索使用 --compare，对照固定候选直接使用 --replay')
    a.mode = 'fixed' if a.fixed else 'replay' if a.replay else 'search'
    return a


def baseline(a):
    prior = a.compare or a.replay
    if not prior:
        return {}
    with (prior / 'summary.csv').open(encoding='utf-8-sig', newline='') as fp:
        rows = {r['file']: r for r in csv.DictReader(fp)}
    for name in a.files:
        old = rows.get(name)
        if not old or old['sha256'] != digest(a.files[name]):
            raise ValueError(f'{name} 的文件或基线不一致')
        if a.replay:
            if old['mode'] not in ('fixed', 'replay') or int(old['fixed_axes']) < 1:
                raise ValueError('回放要求一次已完成的固定候选测试')
            for filename, key in [('axes.json', 'axes_sha256'), ('replay.jsonl', 'trace_sha256')]:
                if digest(prior / name / filename) != old[key]:
                    raise ValueError(f'{name} 的候选或回放结果已改变')
        elif (old['mode'] != 'search' or int(old['search_seed']) != a.seed or
              int(old['budget_s']) != a.seconds or int(old['limit']) != a.generations):
            raise ValueError('对照搜索必须使用相同的搜索种子、秒数及代数上限')
    return rows


def isolate(root, xlsx):
    # Keep the launcher and the entry assembly at real, isolated paths. Large
    # resource directories remain shared with the installed release.
    (root / 'app').mkdir()
    (root / 'xlsx').mkdir()
    shutil.copy2(ROOT / 'run.sh', root / 'run.sh')
    # Linux globbing is case-sensitive. Only normalize the temporary copy's extension.
    staged = root / 'xlsx' / xlsx.with_suffix('.xlsx').name
    shutil.copy2(xlsx, staged)
    for item in (ROOT / 'app').iterdir():
        target = root / 'app' / item.name
        if item.is_file() and item.name.startswith('PCRCalculatorServer.'):
            shutil.copy2(item, target)
        else:
            target.symlink_to(item, target_is_directory=item.is_dir())
    if (ROOT / 'db').is_dir():
        (root / 'db').symlink_to(ROOT / 'db', target_is_directory=True)
    return staged


def stop_child(process):
    # Only the group started below is ever signalled. Never match running processes by name.
    if process.poll() is not None:
        return
    try:
        os.killpg(process.pid, signal.SIGTERM)
        process.wait(timeout=1)
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)
        process.wait()
    except ProcessLookupError:
        process.wait()


def run_case(a, folder, name, previous):
    source = a.files[name]
    dest = folder / name
    dest.mkdir()
    count = a.fixed or 1
    if a.replay:
        count = int(previous['fixed_axes'])
        shutil.copyfile(a.replay / name / 'axes.json', dest / 'axes.json')
    with tempfile.TemporaryDirectory(dir=folder, prefix='work-') as temp:
        work = Path(temp)
        staged = isolate(work, source)
        input_hash = digest(staged)
        if previous and input_hash != previous['sha256']:
            raise ValueError(f'{name} 在基线检查后发生变化，取消运行')
        env = dict(os.environ, PCRCALC_BENCH_DIR=str(dest), PCRCALC_AXIS_METRICS='1')
        # Allow the workers to finish an already dispatched battle before the hard deadline.
        options = dict(Mode=a.mode, SearchSeed=a.seed, Count=count,
                       DeadlineMs=int(time.time() * 1000) + a.seconds * 1000 - 1000)
        write_json(dest / 'options.json', options)
        start = time.monotonic()
        with (dest / 'run.log').open('wb') as log:
            process = subprocess.Popen(['bash', 'run.sh', str(a.generations), str(a.threads), 'probe'],
                                       cwd=work, env=env, stdout=log, stderr=subprocess.STDOUT,
                                       start_new_session=True)
            try:
                while process.poll() is None and not (dest / 'done').is_file():
                    if time.monotonic() - start >= a.seconds:
                        break
                    time.sleep(0.05)
            finally:
                stop_child(process)
                server_log = work / 'results/probe/server.log'
                if server_log.is_file():
                    shutil.copyfile(server_log, dest / 'server.log')
        wall = time.monotonic() - start
        if not (dest / 'done').is_file():
            raise RuntimeError(f'{name} 超时或运行未完成，已停止本次短测，请检查 {dest}/run.log 和 server.log')
        if list((work / 'xlsx').glob('*.xlsx')) != [staged] or digest(staged) != input_hash:
            raise RuntimeError('测试目录的输入集合已改变')
    with (dest / 'performance.csv').open(encoding='utf-8-sig', newline='') as fp:
        samples = list(csv.DictReader(fp))
    if not samples or samples[-1]['kind'] != 'final' or (dest / 'done').read_text() != samples[-1]['job']:
        raise ValueError('缺少完整的性能记录')
    data = samples[-1]
    sim = int(data['sim'])
    if not sim or not int(data['ms']):
        raise ValueError('模拟样本太少，请增大秒数')
    row = dict(file=name, source=source.name, sha256=input_hash, mode=a.mode, search_seed=a.seed, budget_s=a.seconds,
               limit=a.generations, wall_s=round(wall, 3), **data)
    row['mib_per_sim'] = round(int(data['alloc']) / sim / 2**20, 4)
    row['gc_pct'] = round(float(data['gc_ms']) * 100 / int(data['ms']), 3)
    row['hit_pct'] = round((int(data['exact']) + int(data['prefix'])) * 100 / max(1, int(data['eval'])), 3)
    if a.mode != 'search':
        if sim != count * 5 or int(data['fixed_axes']) != count:
            raise ValueError('回放未覆盖全部候选和种子')
        row['axes_sha256'] = digest(dest / 'axes.json')
        row['trace_sha256'] = digest(dest / 'replay.jsonl')
        if a.replay:
            row['trace_equal'] = row['trace_sha256'] == previous['trace_sha256']
    if previous:
        for column in ('sim_s', 'eval_s', 'mib_per_sim'):
            old = float(previous[column])
            row[column + '_delta_pct'] = round(100 * (float(row[column]) / old - 1), 2) if old else ''
    return row


def main():
    os.umask(0o077)
    a = arguments()
    folder = BENCH / a.name
    prior = baseline(a)
    for name, path in a.files.items():
        print(f'{name} -> {path.name}', flush=True)
    if a.dry_run:
        print('选表检查通过，未启动模拟。')
        return 0
    folder.mkdir(parents=True, exist_ok=False)
    print(f'每表进程预算 {a.seconds} 秒，共 {len(a.files)} 表。输出 {folder}', flush=True)
    shutil.copyfile(ROOT / 'axis-build.json', folder / 'axis-build.json')
    write_json(folder / 'environment.json', {k: os.environ.get(k) for k in (
        'PCRCALC_SEED_CACHE_ENTRIES', 'PCRCALC_EXACT_CACHE_ENTRIES', 'PCRCALC_AXIS_INTERVAL')})
    mismatch = False
    with (folder / 'summary.csv').open('x', newline='', encoding='utf-8-sig') as f:
        writer = None
        for name in a.files:
            print('开始', name, flush=True)
            row = run_case(a, folder, name, prior.get(name))
            if writer is None:
                writer = csv.DictWriter(f, fieldnames=list(row))
                writer.writeheader()
            writer.writerow(row)
            f.flush()
            print(f"{name}  模拟/秒 {row['sim_s']}  评估/秒 {row['eval_s']}  "
                  f"分配 {row['mib_per_sim']} MiB/场  GC {row['gc_pct']}%  "
                  f"整轴命中 {row['hit_pct']}%  已复核均伤 {row['verified_mean'] or '—'}  "
                  f"操作行 {row['verified_rows'] or '—'}", flush=True)
            if prior:
                print(f"相对基线  模拟/秒 {row['sim_s_delta_pct']}%  "
                      f"每场分配 {row['mib_per_sim_delta_pct']}%", flush=True)
            if a.replay:
                mismatch |= not row['trace_equal']
                print('固定回放一致' if row['trace_equal'] else '固定回放不一致', flush=True)
    return 1 if mismatch else 0


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
    try:
        sys.exit(main())
    except (ValueError, OSError, RuntimeError, KeyError) as e:
        sys.exit(f'短测停止：{e}')
