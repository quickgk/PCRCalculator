"""Offline replay of stopping decisions at observed checkpoints. No simulation or network."""
import argparse
import csv
from decimal import Decimal
from pathlib import Path


def read(directory, name):
    with (directory / name).open(encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))


def check(ok, message):
    if not ok:
        raise ValueError(message)


def analyze(directory, minimum, patience):
    summary = read(directory, "summary.csv")
    groups = {}
    for row in read(directory, "performance.csv"):
        groups.setdefault(row["job"], []).append(row)
    check(len(groups) == len(summary) > 0, "需要一一对应的完整批次，不能混用重试或短测数据")
    total = elapsed = kept = 0
    original_gain = retained_gain = Decimal(0)
    for item, rows in zip(summary, groups.values()):
        label = item["编号"]
        final = rows[-1]
        check(final["kind"] == "final" and all(r["kind"] == "interval" for r in rows[:-1])
              and all(int(final[k]) == int(item[v]) for k, v in
                      (("sim", "搜索模拟数"), ("eval", "评估数"), ("generation", "完成代数"))),
              label + " 采样与汇总不相符")
        start = Decimal(item["原轴五场均伤"]), -int(item["原操作行"])
        end = Decimal(item["结果五场均伤"]), -int(item["结果操作行"])
        best = start
        changes = []
        last = prev = prev_ms = 0
        stop = None
        for r in rows:
            generation, ms = int(r["generation"]), int(r["ms"])
            check(generation >= prev and ms >= prev_ms, label + " 采样顺序异常")
            if r["verified_mean"]:
                value = Decimal(r["verified_mean"]), -int(r["verified_rows"])
                if value > best:
                    best = value
                    last = int(r.get("verified_at") or generation)
                    check(0 <= last <= generation, label + " 候选代数异常")
                    changes.append((prev, generation, last, r.get("verified_source", "")))
            # An interval and final can have the same generation. Use the drained final.
            if stop is None and generation >= minimum and generation - last >= patience and (
                    generation < int(final["generation"]) or r is final):
                stop = generation, ms, best
            prev, prev_ms = generation, ms
        check(best == end, label + " 服务端记录与最终导出不符，拒绝推算")
        gen, used, chosen = stop or (prev, prev_ms, best)
        total += prev_ms
        elapsed += used
        kept += int(chosen == end)
        original_gain += end[0] - start[0]
        retained_gain += chosen[0] - start[0]
        events = " ".join(f"{at}/{src}" if src else f"({a},{b}]" for a,b,at,src in changes)
        print(f"{label} stop={gen} matched={chosen == end} verified={events or '-'}")
    print(f"matched={kept}/{len(summary)} search_ms={total} estimated_ms={elapsed} "
          f"saved_min={(total - elapsed) / 60000:.2f} saved_pct={(total - elapsed) * 100 / max(total, 1):.2f} "
          f"gain={retained_gain}/{original_gain}")
    return kept, total, elapsed


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--minimum", type=int, default=7000)
    parser.add_argument("--patience", type=int, default=1000)
    args = parser.parse_args()
    if min(args.minimum, args.patience) <= 0:
        parser.error("代数必须大于零")
    analyze(args.directory, args.minimum, args.patience)
