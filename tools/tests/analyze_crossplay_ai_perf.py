"""分析三端跨端联机（3 夹具 + 1 同参人机）的人机判断时长、结算时长与端间差异。"""
import argparse
import json
import math
import pathlib
import re
import statistics
import sys


def read_json(path: pathlib.Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def read_jsonl(path: pathlib.Path):
    if not path.exists():
        return []
    rows = []
    for line in path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            rows.append(json.loads(line))
        except json.JSONDecodeError:
            continue
    return rows


def percentile(sorted_vals, p: float) -> float:
    if not sorted_vals:
        return 0.0
    idx = min(len(sorted_vals) - 1, max(0, math.ceil(len(sorted_vals) * p) - 1))
    return float(sorted_vals[idx])


def stats_summary(values):
    if not values:
        return {"n": 0, "p50": 0.0, "p90": 0.0, "p95": 0.0, "mean": 0.0, "max": 0.0}
    s = sorted(values)
    return {
        "n": len(s),
        "p50": round(percentile(s, 0.50), 2),
        "p90": round(percentile(s, 0.90), 2),
        "p95": round(percentile(s, 0.95), 2),
        "mean": round(statistics.fmean(s), 2),
        "max": round(s[-1], 2),
    }


def load_ai_decisions(run_dir: pathlib.Path):
    datasets = {}
    for role, label in (("host", "PC-Host(夹具)"), ("client2", "PC-Laptop(夹具)"), ("client3", "Tablet(夹具)")):
        rows = [r for r in read_jsonl(run_dir / role / "训练人机决策.jsonl") if "DecideTotalMs" in r]
        datasets[role] = (label, rows)
    bot_rows = [r for r in read_jsonl(run_dir / "host" / "正式人机决策.jsonl") if "TotalMs" in r]
    datasets["host_bot"] = ("PC-Host(正式人机)", bot_rows)
    return datasets


def parse_trace(path: pathlib.Path):
    rows = read_jsonl(path)
    owner_apply = {}
    window_rule = {}
    wait_begins = {}
    wait_intervals = []
    stage_events = []
    for r in rows:
        stage = r.get("Stage", "")
        edge = r.get("Edge", "")
        ctx = r.get("Context") or {}
        seq = ctx.get("Sequence", -1)
        freq = r.get("ClockFrequency") or 1
        elapsed_ms = (r.get("ElapsedTicks", 0) * 1000.0 / freq) if freq else 0.0
        if stage == "simulation.owner_apply" and edge == "end" and seq > 0:
            owner_apply[seq] = {"ms": elapsed_ms, "record": r}
        elif stage == "simulation.window_rule" and edge == "end" and seq > 0:
            window_rule[seq] = {"ms": elapsed_ms, "record": r}
        elif stage.startswith("wait.loop."):
            m_sample = re.search(r"sample_tick=(\d+)", r.get("Detail") or "")
            tick_val = int(m_sample.group(1)) if m_sample else r.get("MonotonicTicks", 0)
            tid = r.get("ThreadId", 0)
            if stage.endswith(".begin") or edge == "begin":
                base = stage[:-6] if stage.endswith(".begin") else stage
                wait_begins[(base, tid, seq)] = tick_val
            elif stage.endswith(".end") or edge == "end":
                base = stage[:-4] if stage.endswith(".end") else stage
                key = (base, tid, seq)
                if key in wait_begins:
                    dt_ticks = tick_val - wait_begins.pop(key)
                    if dt_ticks >= 0:
                        wait_intervals.append((base, seq, dt_ticks * 1000.0 / freq))
        elif edge == "end" and elapsed_ms > 0:
            stage_events.append((stage, seq, elapsed_ms, r))
    return {
        "owner_apply": owner_apply,
        "window_rule": window_rule,
        "wait_intervals": wait_intervals,
        "stage_events": stage_events,
        "raw_count": len(rows),
    }


def detect_routes(run_dir: pathlib.Path):
    routes = {}
    for role in ("host", "client2", "client3"):
        log_path = run_dir / role / "route.log"
        player_log = run_dir / role / "Player.log"
        lines = []
        for p in (log_path, player_log):
            if p.exists():
                for line in p.read_text(encoding="utf-8-sig", errors="replace").splitlines():
                    if "[EOS P2P]" in line or "[EOS KCP]" in line or "[跨端房间]" in line or "线路=" in line:
                        lines.append(line.strip())
        routes[role] = {
            "direct": sum("DirectConnection" in l for l in lines),
            "relayed": sum("RelayedConnection" in l for l in lines),
            "samples": lines[:12],
        }
    return routes


def check_consistency(run_dir: pathlib.Path):
    roles = ("host", "client2", "client3")
    info = {}
    for role in roles:
        res_path = run_dir / role / "验证结果.json"
        tail_path = run_dir / role / "联机终局原回执清单.json"
        boundary_path = run_dir / role / "联机终局确认边界.json"
        res = read_json(res_path) if res_path.exists() else {}
        tail = read_json(tail_path) if tail_path.exists() else {}
        boundary = read_json(boundary_path) if boundary_path.exists() else {}
        info[role] = {
            "passed": res.get("Passed"),
            "fullGameCompleted": res.get("FullGameCompleted"),
            "error": res.get("Error"),
            "runtimeErrors": len(res.get("RuntimeErrors") or []),
            "gameId": tail.get("GameId"),
            "contentHash": tail.get("ContentHash"),
            "finalSequence": tail.get("FinalSequence"),
            "digest": boundary.get("RuleStateDigest"),
            "complete": tail.get("Complete"),
        }
    game_ids = {v["gameId"] for v in info.values() if v["gameId"]}
    digests = {v["digest"] for v in info.values() if v["digest"]}
    seqs = {v["finalSequence"] for v in info.values() if v["finalSequence"] is not None}
    consistent = len(game_ids) == 1 and len(digests) == 1 and len(seqs) == 1 and all(v["passed"] for v in info.values())
    return {"consistent": consistent, "roles": info}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run_dir", type=pathlib.Path)
    parser.add_argument("--output-md", type=pathlib.Path)
    args = parser.parse_args()

    run_dir = args.run_dir.resolve(strict=True)
    consistency = check_consistency(run_dir)
    routes = detect_routes(run_dir)
    ai_datasets = load_ai_decisions(run_dir)

    traces = {role: parse_trace(run_dir / role / "trace.jsonl") for role in ("host", "client2", "client3")}

    lines = []
    lines.append(f"# 跨端 3 夹具 + 1 同参人机性能分析报告（{run_dir.name}）\n")
    lines.append("## 1. 一致性与网络线路核验\n")
    lines.append(f"- 三端终局严格一致：**{consistency['consistent']}**")
    for role, rinfo in consistency["roles"].items():
        rt = routes[role]
        lines.append(
            f"- `{role}`: Passed={rinfo['passed']} Completed={rinfo['fullGameCompleted']} "
            f"FinalSeq={rinfo['finalSequence']} Digest=`{str(rinfo['digest'])[:12]}` "
            f"RuntimeErr={rinfo['runtimeErrors']} | Direct={rt['direct']} Relayed={rt['relayed']}"
        )
    lines.append("")

    # 维度 A：人机判断时长
    lines.append("## 2. 维度 A：人机判断时长对比（单位：ms）\n")
    lines.append("| 端 / 角色 | 样本数 | Total P50 | Total P90 | Total P95 | Total Mean | Total Max | View | Obs | Profile | Ledger | Strategic | Enumerate | Filter | Score | Mint |")
    lines.append("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")

    role_p50_p95 = {}
    for key in ("host", "client2", "client3", "host_bot"):
        label, rows = ai_datasets[key]
        if key == "host_bot":
            totals = [r["TotalMs"] for r in rows]
            views = []
        else:
            totals = [r["DecideTotalMs"] for r in rows]
            views = [r.get("ViewMs", 0.0) for r in rows]
        st = stats_summary(totals)
        role_p50_p95[key] = st
        def mean_sub(field):
            vals = [(r.get("Timing") or {}).get(field, 0.0) for r in rows if r.get("Timing")]
            return round(statistics.fmean(vals), 2) if vals else 0.0

        view_mean = round(statistics.fmean(views), 2) if views else 0.0
        lines.append(
            f"| {label} | {st['n']} | {st['p50']} | {st['p90']} | {st['p95']} | {st['mean']} | {st['max']} | "
            f"{view_mean} | {mean_sub('ObservationMs')} | {mean_sub('ProfileMs')} | {mean_sub('LedgerMs')} | "
            f"{mean_sub('StrategicMs')} | {mean_sub('EnumerateMs')} | {mean_sub('FilterMs')} | {mean_sub('ScoreMs')} | {mean_sub('MintMs')} |"
        )
    lines.append("")
    if role_p50_p95["client2"]["p50"] > 0 and role_p50_p95["client3"]["p50"] > 0:
        lines.append(
            f"- **平板 / 笔记本 PC 判断倍率**：P50 = `{role_p50_p95['client3']['p50'] / role_p50_p95['client2']['p50']:.2f}x`，"
            f"P95 = `{role_p50_p95['client3']['p95'] / max(0.01, role_p50_p95['client2']['p95']):.2f}x`，"
            f"Mean = `{role_p50_p95['client3']['mean'] / max(0.01, role_p50_p95['client2']['mean']):.2f}x`"
        )
    if role_p50_p95["host"]["p50"] > 0 and role_p50_p95["client3"]["p50"] > 0:
        lines.append(
            f"- **平板 / 台式机 Host 判断倍率**：P50 = `{role_p50_p95['client3']['p50'] / role_p50_p95['host']['p50']:.2f}x`，"
            f"P95 = `{role_p50_p95['client3']['p95'] / max(0.01, role_p50_p95['host']['p95']):.2f}x`"
        )
    lines.append("")

    # Tablet top 10 slowest AI decisions
    _, tab_rows = ai_datasets["client3"]
    if tab_rows:
        lines.append("### 平板 Top 10 最慢人机判断\n")
        lines.append("| Round | Phase | Context | CmdKind | TotalMs | EnumerateMs | ScoreMs | ObservationMs | AllCand | SelCand |")
        lines.append("| ---: | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |")
        for r in sorted(tab_rows, key=lambda x: x["DecideTotalMs"], reverse=True)[:10]:
            t = r.get("Timing") or {}
            lines.append(
                f"| {r.get('Round')} | {r.get('Phase')} | {r.get('Context')} | {r.get('CommandKind')} | "
                f"{r['DecideTotalMs']:.2f} | {t.get('EnumerateMs', 0.0):.2f} | {t.get('ScoreMs', 0.0):.2f} | "
                f"{t.get('ObservationMs', 0.0):.2f} | {t.get('AllCandidateCount', 0)} | {t.get('SelectableCandidateCount', 0)} |"
            )
        lines.append("")

    # 维度 B：结算时长（按 GlobalCommandSequence 配对）
    lines.append("## 3. 维度 B：规则结算时长对比（owner_apply + window_rule，按 GlobalCommandSequence 严格配对，单位：ms）\n")
    all_seqs = sorted(
        set(traces["host"]["owner_apply"]) | set(traces["host"]["window_rule"])
    )
    common_seqs = [
        s for s in all_seqs
        if (s in traces["host"]["owner_apply"] or s in traces["host"]["window_rule"])
        and (s in traces["client2"]["owner_apply"] or s in traces["client2"]["window_rule"])
        and (s in traces["client3"]["owner_apply"] or s in traces["client3"]["window_rule"])
    ]

    def seq_total_ms(tr, s):
        return (tr["owner_apply"].get(s, {}).get("ms", 0.0) + tr["window_rule"].get(s, {}).get("ms", 0.0))

    lines.append(f"- 严格三端配对命令序列数：**{len(common_seqs)}**（trace 记录数：host={traces['host']['raw_count']}, client2={traces['client2']['raw_count']}, client3={traces['client3']['raw_count']}）\n")
    lines.append("| 设备 | 配对数 | P50 (ms) | P90 (ms) | P95 (ms) | Mean (ms) | Max (ms) |")
    lines.append("| --- | ---: | ---: | ---: | ---: | ---: | ---: |")
    settle_stats = {}
    for role, label in (("host", "PC-Host"), ("client2", "PC-Laptop"), ("client3", "Tablet")):
        vals = [seq_total_ms(traces[role], s) for s in common_seqs]
        st = stats_summary(vals)
        settle_stats[role] = st
        lines.append(f"| {label} | {st['n']} | {st['p50']} | {st['p90']} | {st['p95']} | {st['mean']} | {st['max']} |")
    lines.append("")
    if settle_stats["client2"]["p50"] > 0 and settle_stats["client3"]["p50"] > 0:
        lines.append(
            f"- **平板 / 笔记本 PC 结算倍率**：P50 = `{settle_stats['client3']['p50'] / settle_stats['client2']['p50']:.2f}x`，"
            f"P95 = `{settle_stats['client3']['p95'] / max(0.01, settle_stats['client2']['p95']):.2f}x`，"
            f"Mean = `{settle_stats['client3']['mean'] / max(0.01, settle_stats['client2']['mean']):.2f}x`"
        )
    if settle_stats["host"]["p50"] > 0 and settle_stats["client3"]["p50"] > 0:
        lines.append(
            f"- **平板 / 台式机 Host 结算倍率**：P50 = `{settle_stats['client3']['p50'] / settle_stats['host']['p50']:.2f}x`，"
            f"P95 = `{settle_stats['client3']['p95'] / max(0.01, settle_stats['host']['p95']):.2f}x`"
        )
    lines.append("")

    # Wait loop stages breakdown
    lines.append("### 主线程与后台 Loop 分段耗时（trace.jsonl wait.loop.*，单位：ms）\n")
    lines.append("| Loop Stage | Host P50 / P95 / Mean (n) | Laptop P50 / P95 / Mean (n) | Tablet P50 / P95 / Mean (n) |")
    lines.append("| --- | --- | --- | --- |")
    wait_stages = sorted({w[0] for role in ("host", "client2", "client3") for w in traces[role]["wait_intervals"]})
    for ws in wait_stages:
        cols = []
        for role in ("host", "client2", "client3"):
            vals = [w[2] for w in traces[role]["wait_intervals"] if w[0] == ws]
            st = stats_summary(vals)
            cols.append(f"{st['p50']} / {st['p95']} / {st['mean']} ({st['n']})")
        lines.append(f"| `{ws}` | {cols[0]} | {cols[1]} | {cols[2]} |")
    lines.append("")

    # Top 10 slowest sequences on Tablet with counter deltas
    if common_seqs:
        lines.append("### 平板 Top 10 最慢结算序列（附 PC 对照与 CounterDelta 归因）\n")
        lines.append("| Seq | Tablet (ms) | Laptop (ms) | Host (ms) | Top CounterDeltas (Tablet) |")
        lines.append("| ---: | ---: | ---: | ---: | --- |")
        top_seqs = sorted(common_seqs, key=lambda s: seq_total_ms(traces["client3"], s), reverse=True)[:10]
        for s in top_seqs:
            rec = (traces["client3"]["owner_apply"].get(s) or traces["client3"]["window_rule"].get(s) or {}).get("record") or {}
            freq = rec.get("ClockFrequency") or 1
            cd = rec.get("CounterDelta") or {}
            tick_items = [(k[:-6], v * 1000.0 / freq) for k, v in cd.items() if k.endswith(".ticks")]
            tick_items.sort(key=lambda x: x[1], reverse=True)
            top_cd = ", ".join(f"{k}={v:.1f}ms" for k, v in tick_items[:5])
            lines.append(
                f"| {s} | {seq_total_ms(traces['client3'], s):.2f} | {seq_total_ms(traces['client2'], s):.2f} | "
                f"{seq_total_ms(traces['host'], s):.2f} | {top_cd} |"
            )
        lines.append("")

    report = "\n".join(lines)
    out_md = args.output_md or (run_dir / "性能分析报告.md")
    out_md.write_text(report, encoding="utf-8")
    print(report)
    print(f"\n[Saved] {out_md}", flush=True)


if __name__ == "__main__":
    main()
