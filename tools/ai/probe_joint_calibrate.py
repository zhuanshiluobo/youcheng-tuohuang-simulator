#!/usr/bin/env python3
"""跨模式双轨反事实探针（等账面净增 + 双向直接转化 Swap + 基础效果）纯 VP 联合约束拟合与对照分析工具。

核心特性：
1. 支持合并多个分片 JSON（按 mode 聚合），输出单模式、三标准模式联合（core+enterprise+enterprise_infected）、
   四模式联合（+entrepreneur）对照报告；
2. 底层完全在纯物理 VP 空间 w[x, r]（单位：终局 VP / 每 1 账面金券单位）下求解，不预先假设 Score = 15；
3. 自动由实测数据反推真实隐含锚点 K*（1 分等价于多少基准金券），并同时给出 K = K* 与 K = 15.0 两套折算视图；
4. 联合拟合净增探针、双向 Swap 转化探针、R8 终局物理规则边界与平滑/防套利约束，输出无套利、物理自洽的
   RoundConversionCurves 与 DIY 速查表（含四大经典转化算例逐回合检验）。
"""
from __future__ import annotations

import argparse
import glob
import json
import math
from collections import defaultdict
from pathlib import Path
from typing import Any

BOOK_PRICES = {
    "GoldVoucher": 1.0,
    "Originium": 3.0,
    "OriginiumShard": 3.0,
    "Iron": 4.0,
    "PureOriginium": 15.0,
}

ASSETS = ["GoldVoucher", "Originium", "OriginiumShard", "Iron", "PureOriginium"]
ASSET_IDX = {a: i for i, a in enumerate(ASSETS)}

RES_PROBE_TO_ASSET = {
    "res.gold": "GoldVoucher",
    "res.originium": "Originium",
    "res.shard": "OriginiumShard",
    "res.iron": "Iron",
    "res.pure": "PureOriginium",
}

# (from_asset, to_asset): probe UnitDeltaVP 测的是 w[to] - w[from]
SWAP_PROBE_TO_PAIR = {
    "swap.ori_to_gold": ("Originium", "GoldVoucher"),
    "swap.gold_to_ori": ("GoldVoucher", "Originium"),
    "swap.shard_to_gold": ("OriginiumShard", "GoldVoucher"),
    "swap.gold_to_shard": ("GoldVoucher", "OriginiumShard"),
    "swap.iron_to_gold": ("Iron", "GoldVoucher"),
    "swap.gold_to_iron": ("GoldVoucher", "Iron"),
    "swap.pure_to_gold": ("PureOriginium", "GoldVoucher"),
    "swap.gold_to_pure": ("GoldVoucher", "PureOriginium"),
}

# 规则终局（R8 末无再投资机会）每 1 账面单位对应的物理计分 VP
# 1 矿(15)=1VP -> 1/15; 6 铁(24)=1VP -> 1/24; 8 碎(24)=1VP -> 1/24; 9 土(27)=1VP -> 1/27; 金券仅平分判胜
R8_PHYSICAL_W = {
    "GoldVoucher": 0.005,
    "Originium": 1.0 / 27.0,
    "OriginiumShard": 1.0 / 24.0,
    "Iron": 1.0 / 24.0,
    "PureOriginium": 1.0 / 15.0,
}

# 各资产全回合硬边界 [lo, hi]（单位：VP / 账面金券）
W_BOUNDS_LO = {
    "GoldVoucher": 0.002,
    "Originium": 1.0 / 27.0 * 0.72,       # 允许尾数取整折损
    "OriginiumShard": 1.0 / 24.0 * 0.72,
    "Iron": 1.0 / 24.0 * 0.72,
    "PureOriginium": 1.0 / 15.0,          # 1 矿终局严格保底 1 VP
}

W_BOUNDS_HI = {
    "GoldVoucher": 0.25,
    "Originium": 0.25,
    "OriginiumShard": 0.25,
    "Iron": 0.25,
    "PureOriginium": 0.25,
}

# R8 终局硬收口上限（避免 R7-R8 凑整抽样噪声导致翘尾）
R8_W_HI = {
    "GoldVoucher": 0.018,
    "Originium": 1.0 / 27.0 * 1.12,
    "OriginiumShard": 1.0 / 24.0 * 1.12,
    "Iron": 1.0 / 24.0 * 1.12,
    "PureOriginium": 1.0 / 15.0 * 1.05,
}


def mean_se(vals: list[float], trim: float = 0.0) -> tuple[int, float, float]:
    n = len(vals)
    if n == 0:
        return 0, 0.0, 0.0
    if n == 1:
        return 1, vals[0], 0.0
    if trim > 0.0 and n >= 5:
        s = sorted(vals)
        k = int(math.floor(n * trim))
        if 2 * k < n - 1 and k > 0:
            core = s[k:n - k]
            m = sum(core) / len(core)
            # Winsorized variance -> robust SE for trimmed mean
            wins = [s[k]] * k + core + [s[n - k - 1]] * k
            wm = sum(wins) / n
            wvar = sum((x - wm) ** 2 for x in wins) / (n - 1)
            denom = max(0.2, 1.0 - 2.0 * k / n)
            se = math.sqrt(wvar / n) / denom
            return n, m, se
    m = sum(vals) / n
    var = sum((x - m) ** 2 for x in vals) / (n - 1)
    return n, m, math.sqrt(var / n)


def load_shards_by_mode(shard_glob: str) -> dict[str, dict[str, Any]]:
    by_mode: dict[str, dict[str, Any]] = {}
    p_in = Path(shard_glob)
    files = sorted(str(x) for x in p_in.glob("*.json")) if p_in.is_dir() else sorted(glob.glob(shard_glob))
    if not files:
        raise SystemExit(f"No shard JSON matched: {shard_glob}")
    for fp in files:
        d = json.loads(Path(fp).read_text(encoding="utf-8"))
        mode = d.get("Mode", "unknown")
        bucket = by_mode.setdefault(mode, {
            "Mode": mode,
            "Seeds": set(),
            "TotalSnapshots": 0,
            "FailedBranches": 0,
            "SkippedProbes": 0,
            "Samples": [],
            "FailedReasons": defaultdict(int),
            "SkipReasons": defaultdict(int),
        })
        for s in d.get("Seeds", []):
            bucket["Seeds"].add(int(s))
        bucket["TotalSnapshots"] += int(d.get("TotalSnapshots", 0))
        bucket["FailedBranches"] += int(d.get("FailedBranches", 0))
        bucket["SkippedProbes"] += int(d.get("SkippedProbes", 0))
        bucket["Samples"].extend(d.get("Samples", []))
        for k, v in (d.get("FailedReasons") or {}).items():
            bucket["FailedReasons"][k] += int(v)
        for k, v in (d.get("SkipReasons") or {}).items():
            bucket["SkipReasons"][k] += int(v)
    return by_mode


def pool_buckets(by_mode: dict[str, dict[str, Any]], mode_list: list[str], label: str) -> dict[str, Any]:
    pooled = {
        "Label": label,
        "Modes": [m for m in mode_list if m in by_mode],
        "TotalSnapshots": 0,
        "FailedBranches": 0,
        "SkippedProbes": 0,
        "Samples": [],
    }
    for m in pooled["Modes"]:
        b = by_mode[m]
        pooled["TotalSnapshots"] += b["TotalSnapshots"]
        pooled["FailedBranches"] += b["FailedBranches"]
        pooled["SkippedProbes"] += b["SkippedProbes"]
        for rec in b["Samples"]:
            # 保留来源模式标签以便后续按模式等权或样本聚合
            rec_copy = dict(rec)
            rec_copy["_mode"] = m
            pooled["Samples"].append(rec_copy)
    return pooled


def aggregate_samples(samples: list[dict[str, Any]], trim: float = 0.10) -> dict[str, Any]:
    by_probe: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for s in samples:
        by_probe[s["ProbeId"]].append(s)

    summary = {}
    for pid, recs in by_probe.items():
        all_vals = [float(x["UnitDeltaVP"]) for x in recs]
        n, m, se = mean_se(all_vals, trim=trim)
        _, raw_m, raw_se = mean_se(all_vals, trim=0.0)
        by_r = {}
        for r in range(1, 9):
            rv = [float(x["UnitDeltaVP"]) for x in recs if int(x["Round"]) == r]
            rn, rm, rse = mean_se(rv, trim=trim)
            by_r[r] = {"n": rn, "mean": rm, "se": rse}
        by_ar = {}
        for ar in (1, 2):
            av = [float(x["UnitDeltaVP"]) for x in recs if int(x["ActionRound"]) == ar]
            an, am, ase = mean_se(av, trim=trim)
            by_ar[ar] = {"n": an, "mean": am, "se": ase}
        summary[pid] = {
            "n": n,
            "mean": m,
            "se": se,
            "ci95": 1.96 * se,
            "raw_mean": raw_m,
            "raw_se": raw_se,
            "by_round": by_r,
            "by_ar": by_ar,
        }
    return summary


def solve_joint_w(
    agg: dict[str, Any],
    smooth_lambda: float = 35.0,
    r8_anchor_lambda: float = 80.0,
    monotone_start_idx: int = 0,
    anti_arbitrage_pure_gold_margin: float = 0.008,
) -> dict[str, Any]:
    """在纯 VP/账面 空间 w[5][8] 上求解受约束加权最小二乘问题（无任何锚点 K 假设）。

    目标函数严格凸：
      J(w) = Σ_net  α_{x,r} (w[x,r] - w_obs[x,r])^2
           + Σ_swap β_{a,b,r} ((w[b,r] - w[a,r]) - d_obs[a->b,r])^2
           + Σ_s2g  γ_r ((15*w[Gold,r] - 1.0) - s2g_obs[r])^2
           + λ_smooth * Σ_x Σ_{r=1..6} (w[x,r+1] - 2*w[x,r] + w[x,r-1])^2
           + λ_r8 * Σ_x (w[x,7] - R8_PHYSICAL_W[x])^2
    约束投影：
      - 硬上下界（含 R8 物理上限与 Pure >= 1/15）
      - R2 -> R8 单调不增（通过池化相邻违例算法 PAV 实现精确欧氏投影）
      - 防荒谬卖矿套利：w[Gold,r] - w[Pure,r] <= anti_arbitrage_pure_gold_margin
    """
    # 构造观测项列表
    net_terms: list[tuple[int, int, float, float]] = []     # (asset_i, r_idx, target_w, weight)
    swap_terms: list[tuple[int, int, int, float, float]] = []  # (from_i, to_i, r_idx, target_diff, weight)
    s2g_terms: list[tuple[int, float, float]] = []          # (r_idx, target_delta_vp, weight)

    sigma0_net = 0.015   # 防止极小样本 SE=0 爆炸
    sigma0_swap = 0.012

    for pid, asset in RES_PROBE_TO_ASSET.items():
        if pid not in agg:
            continue
        ai = ASSET_IDX[asset]
        b = BOOK_PRICES[asset]
        for r in range(1, 9):
            e = agg[pid]["by_round"][r]
            if e["n"] <= 0:
                continue
            w_obs = e["mean"] / b
            se_w = (e["se"] / b) if e["n"] > 1 else 0.05
            weight = 1.0 / (se_w * se_w + sigma0_net * sigma0_net)
            net_terms.append((ai, r - 1, w_obs, weight))

    for pid, (a_from, a_to) in SWAP_PROBE_TO_PAIR.items():
        if pid not in agg:
            continue
        fi = ASSET_IDX[a_from]
        ti = ASSET_IDX[a_to]
        for r in range(1, 9):
            e = agg[pid]["by_round"][r]
            if e["n"] < 2:
                continue
            se = e["se"] if e["se"] > 1e-6 else 0.04
            weight = 1.0 / (se * se + sigma0_swap * sigma0_swap)
            swap_terms.append((fi, ti, r - 1, e["mean"], weight))

    if "swap.score_to_gold" in agg:
        for r in range(1, 9):
            e = agg["swap.score_to_gold"]["by_round"][r]
            if e["n"] < 2:
                continue
            # e["mean"] ≈ 15 * w[Gold, r] - 1.0  => w[Gold, r] ≈ (1 + e["mean"]) / 15
            se_w = (e["se"] / 15.0) if e["se"] > 1e-6 else 0.04
            weight = 0.5 / (se_w * se_w + sigma0_swap * sigma0_swap)
            s2g_terms.append((r - 1, (1.0 + e["mean"]) / 15.0, weight))

    # 初始化 w 为物理线插值
    w = [[0.0] * 8 for _ in range(5)]
    for ai, a in enumerate(ASSETS):
        r8 = R8_PHYSICAL_W[a]
        for ri in range(8):
            frac = ri / 7.0
            w[ai][ri] = (1.0 - frac) * max(r8, 0.075) + frac * r8

    def project_monotone_nonincreasing(arr: list[float], start_idx: int) -> list[float]:
        """Pool Adjacent Violators (PAV) 精确非增投影（从 start_idx 到末尾）。"""
        out = list(arr)
        blocks: list[list[float]] = []  # [sum_val, count]
        for v in out[start_idx:]:
            blocks.append([v, 1.0])
            while len(blocks) >= 2 and (blocks[-2][0] / blocks[-2][1]) < (blocks[-1][0] / blocks[-1][1]):
                b2 = blocks.pop()
                blocks[-1][0] += b2[0]
                blocks[-1][1] += b2[1]
        pos = start_idx
        for s_val, cnt in blocks:
            avg = s_val / cnt
            for _ in range(int(cnt)):
                out[pos] = avg
                pos += 1
        return out

    def project(mat: list[list[float]]) -> None:
        # 迭代几次交替投影（集合全是闭凸集，快速收敛）
        gi = ASSET_IDX["GoldVoucher"]
        pi = ASSET_IDX["PureOriginium"]
        for _ in range(8):
            # 1. 逐资产非增投影（默认 R1->R8 全程单调非增，避免 R1 采样噪声凹陷）
            if monotone_start_idx >= 0:
                for ai in range(5):
                    mat[ai] = project_monotone_nonincreasing(mat[ai], start_idx=monotone_start_idx)
            # 2. 盒约束（含 R8 物理上限与 Pure >= 1/15）
            for ai, a in enumerate(ASSETS):
                lo = W_BOUNDS_LO[a]
                hi = W_BOUNDS_HI[a]
                for ri in range(8):
                    cur_hi = R8_W_HI[a] if ri == 7 else hi
                    mat[ai][ri] = max(lo, min(cur_hi, mat[ai][ri]))
            # 3. 防卖矿荒谬套利：w[Gold, r] - w[Pure, r] <= margin
            for ri in range(8):
                excess = (mat[gi][ri] - mat[pi][ri]) - anti_arbitrage_pure_gold_margin
                if excess > 0.0:
                    mat[gi][ri] -= 0.5 * excess
                    mat[pi][ri] += 0.5 * excess
                    mat[gi][ri] = max(W_BOUNDS_LO["GoldVoucher"], mat[gi][ri])
                    mat[pi][ri] = max(W_BOUNDS_LO["PureOriginium"], mat[pi][ri])

    # 投影梯度下降（固定步长，4000 步精确收敛到 1e-10）
    # 先估算 Lipschitz 上界
    max_diag = 1.0
    diag = [[0.0] * 8 for _ in range(5)]
    for ai, ri, _, wt in net_terms:
        diag[ai][ri] += 2.0 * wt
    for fi, ti, ri, _, wt in swap_terms:
        diag[fi][ri] += 2.0 * wt
        diag[ti][ri] += 2.0 * wt
    for ri, _, wt in s2g_terms:
        diag[ASSET_IDX["GoldVoucher"]][ri] += 2.0 * wt
    for ai in range(5):
        diag[ai][7] += 2.0 * r8_anchor_lambda
        for ri in range(8):
            diag[ai][ri] += 12.0 * smooth_lambda
            if diag[ai][ri] > max_diag:
                max_diag = diag[ai][ri]
    lr = 0.45 / max_diag

    project(w)
    for _ in range(4000):
        grad = [[0.0] * 8 for _ in range(5)]
        for ai, ri, target, wt in net_terms:
            grad[ai][ri] += 2.0 * wt * (w[ai][ri] - target)
        for fi, ti, ri, target, wt in swap_terms:
            diff = (w[ti][ri] - w[fi][ri]) - target
            grad[ti][ri] += 2.0 * wt * diff
            grad[fi][ri] -= 2.0 * wt * diff
        gi = ASSET_IDX["GoldVoucher"]
        for ri, target, wt in s2g_terms:
            grad[gi][ri] += 2.0 * wt * (w[gi][ri] - target)
        for ai, a in enumerate(ASSETS):
            grad[ai][7] += 2.0 * r8_anchor_lambda * (w[ai][7] - R8_PHYSICAL_W[a])
            for ri in range(1, 7):
                d2 = w[ai][ri + 1] - 2.0 * w[ai][ri] + w[ai][ri - 1]
                grad[ai][ri + 1] += 2.0 * smooth_lambda * d2
                grad[ai][ri] -= 4.0 * smooth_lambda * d2
                grad[ai][ri - 1] += 2.0 * smooth_lambda * d2
        for ai in range(5):
            for ri in range(8):
                w[ai][ri] -= lr * grad[ai][ri]
        project(w)

    # 反推隐含锚点 K*（1 VP 等价于多少基准金券）
    # 口径 1：主要经营期 R1-R6 的 5 种资源平均 w（每 1 账面金券产出 VP）之倒数
    w_r1_r6_all = [w[ai][ri] for ai in range(5) for ri in range(6)]
    w_r1_r8_all = [w[ai][ri] for ai in range(5) for ri in range(8)]
    w_r1_r6_basic = [w[ai][ri] for ai in range(4) for ri in range(6)]  # 土碎铁钱 R1-R6
    w_r1_r6_gold = [w[ASSET_IDX["GoldVoucher"]][ri] for ri in range(6)]

    k_star_r1_r6_all = 1.0 / (sum(w_r1_r6_all) / len(w_r1_r6_all))
    k_star_r1_r8_all = 1.0 / (sum(w_r1_r8_all) / len(w_r1_r8_all))
    k_star_r1_r6_basic = 1.0 / (sum(w_r1_r6_basic) / len(w_r1_r6_basic))
    k_star_r1_r6_gold = 1.0 / (sum(w_r1_r6_gold) / len(w_r1_r6_gold))

    w_dict = {a: [round(w[ASSET_IDX[a]][ri], 6) for ri in range(8)] for a in ASSETS}
    return {
        "w_vp_per_book": w_dict,
        "implied_K": {
            "R1_R6_all5": round(k_star_r1_r6_all, 3),
            "R1_R8_all5": round(k_star_r1_r8_all, 3),
            "R1_R6_basic4": round(k_star_r1_r6_basic, 3),
            "R1_R6_gold_only": round(k_star_r1_r6_gold, 3),
        },
        "curves_at_K12": {
            a: [round(12.0 * w[ASSET_IDX[a]][ri] - 1.0, 4) for ri in range(8)]
            for a in ASSETS
        },
        "curves_at_K15": {
            a: [round(15.0 * w[ASSET_IDX[a]][ri] - 1.0, 4) for ri in range(8)]
            for a in ASSETS
        },
        "curves_at_Kstar": {
            a: [round(k_star_r1_r6_all * w[ASSET_IDX[a]][ri] - 1.0, 4) for ri in range(8)]
            for a in ASSETS
        },
    }


def evaluate_four_examples(w_vp_per_book: dict[str, list[float]], k_anchor: float) -> list[dict[str, Any]]:
    """计算文档第四节四大经典转化算例在 R1-R8 的 B、C 与总净值（按指定锚点 K）。"""
    def v(asset: str, ri: int) -> float:
        return k_anchor * BOOK_PRICES[asset] * w_vp_per_book[asset][ri]

    examples = [
        ("林策略: -130金 +10矿", lambda ri: (10 * 15 - 130, 10 * v("PureOriginium", ri) - 130 * v("GoldVoucher", ri))),
        ("贸易街区: -6铁 +24金", lambda ri: (24 - 6 * 4, 24 * v("GoldVoucher", ri) - 6 * v("Iron", ri))),
        ("约翰老妈: -1分 +20金", lambda ri: (20 - k_anchor, 20 * v("GoldVoucher", ri) - k_anchor)),
        ("买铁例: -25金 +6铁", lambda ri: (6 * 4 - 25, 6 * v("Iron", ri) - 25 * v("GoldVoucher", ri))),
        ("平价卖矿: -1矿 +15金", lambda ri: (0.0, 15 * v("GoldVoucher", ri) - 1 * v("PureOriginium", ri))),
        ("平价卖土: -1土 +3金", lambda ri: (0.0, 3 * v("GoldVoucher", ri) - 1 * v("Originium", ri))),
    ]
    out = []
    for name, fn in examples:
        rows = []
        for ri in range(8):
            b_net, total = fn(ri)
            c_net = total - b_net
            rows.append({"R": ri + 1, "B": round(b_net, 2), "C": round(c_net, 2), "Total": round(total, 2)})
        out.append({"name": name, "by_round": rows})
    return out


def render_comparison_markdown(
    by_mode: dict[str, dict[str, Any]],
    res3: dict[str, Any],
    res4: dict[str, Any],
    agg_by_mode: dict[str, dict[str, Any]],
    agg3: dict[str, Any],
    agg4: dict[str, Any],
) -> str:
    lines: list[str] = []
    lines.append("# 跨模式双轨反事实标定与三模式 vs 四模式对照报告")
    lines.append("")
    lines.append("## 一、采样概况与健康度")
    lines.append("")
    lines.append("| 模式 | 局数(种子) | 快照数 | 有效样本 | 失败分支 | 跳过探针 |")
    lines.append("|---|---:|---:|---:|---:|---:|")
    for m in ["core", "enterprise", "enterprise_infected", "entrepreneur"]:
        if m not in by_mode:
            continue
        b = by_mode[m]
        lines.append(f"| `{m}` | {len(b['Seeds'])} | {b['TotalSnapshots']} | {len(b['Samples'])} | {b['FailedBranches']} | {b['SkippedProbes']} |")
    lines.append("")

    lines.append("## 二、客观反推的真实锚点 $K^*$（1 终局分等价于多少基准金券）")
    lines.append("")
    lines.append("| 口径 | 三标准模式联合 (`core+ent+inf`) | 四模式联合 (`+entrepreneur`) | 差值 |")
    lines.append("|---|---:|---:|---:|")
    for kname, desc in [
        ("R1_R6_all5", "R1–R6 全 5 资源均价反推 $K^*$（推荐基准）"),
        ("R1_R6_basic4", "R1–R6 基础 4 资源(钱/土/碎/铁)反推 $K^*$"),
        ("R1_R6_gold_only", "R1–R6 仅金券反推 $K^*$"),
        ("R1_R8_all5", "R1–R8 全回合 5 资源反推 $K^*$"),
    ]:
        v3 = res3["implied_K"][kname]
        v4 = res4["implied_K"][kname]
        lines.append(f"| {desc} | **{v3:.2f}** | **{v4:.2f}** | {v4 - v3:+.2f} |")
    lines.append("")

    # Score 自检与基础效果三模式 vs 四模式 vs 各单模式对照（纯 VP）
    lines.append("## 三、各模式核心基础效果纯 $\\Delta VP$ 对照（零锚点假设）")
    lines.append("")
    k3 = res3["implied_K"]["R1_R6_all5"]
    k4 = res4["implied_K"]["R1_R6_all5"]
    lines.append(f"注：括号内按各方案实测 $K^*$ 折算（三模式 $K^*={k3:.2f}$，四模式 $K^*={k4:.2f}$）。")
    lines.append("")
    lines.append("| 探针 | `core` | `enterprise` | `infected` | `entrepreneur` | **三模式联合 ΔVP** | **四模式联合 ΔVP** | 四-三差 |")
    lines.append("|---|---:|---:|---:|---:|---:|---:|---:|")
    key_probes = [
        "res.score", "res.gold", "res.originium", "res.shard", "res.iron", "res.pure",
        "effect.extra_main_action", "effect.place_influence", "effect.dispatch_influence",
        "effect.remove_opp_influence", "effect.replace_influence", "effect.enterprise_upgrade",
        "cost.remove_own_influence_min", "cost.remove_own_influence_rand",
        "cost.discard_hand_card_min", "cost.discard_hand_card_rand",
        "swap.score_to_gold", "swap.ori_to_gold", "swap.gold_to_ori",
        "swap.shard_to_gold", "swap.gold_to_shard", "swap.iron_to_gold", "swap.gold_to_iron",
        "swap.pure_to_gold", "swap.gold_to_pure",
    ]
    for pid in key_probes:
        cells = []
        for m in ["core", "enterprise", "enterprise_infected", "entrepreneur"]:
            e = agg_by_mode.get(m, {}).get(pid)
            cells.append(f"{e['mean']:+.4f} (n={e['n']})" if e and e["n"] > 0 else "-")
        e3 = agg3.get(pid)
        e4 = agg4.get(pid)
        s3 = f"**{e3['mean']:+.4f}** ±{e3['ci95']:.4f}" if e3 and e3["n"] > 0 else "-"
        s4 = f"**{e4['mean']:+.4f}** ±{e4['ci95']:.4f}" if e4 and e4["n"] > 0 else "-"
        diff = f"{(e4['mean'] - e3['mean']):+.4f}" if (e3 and e4 and e3["n"] > 0 and e4["n"] > 0) else "-"
        lines.append(f"| `{pid}` | " + " | ".join(cells) + f" | {s3} | {s4} | {diff} |")
    lines.append("")

    # 逐回合核心效果曲线（三模式联合）
    lines.append("## 四、三模式联合 vs 四模式联合：核心非资源效果 R1–R8 逐回合纯 $\\Delta VP$")
    lines.append("")
    for title, agg_cur in [("三标准模式联合", agg3), ("四模式联合", agg4)]:
        lines.append(f"### {title}")
        lines.append("")
        lines.append("| 探针 | R1 | R2 | R3 | R4 | R5 | R6 | R7 | R8 |")
        lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|")
        for pid in [
            "effect.extra_main_action", "effect.place_influence", "effect.dispatch_influence",
            "effect.remove_opp_influence", "effect.replace_influence", "effect.enterprise_upgrade",
            "cost.remove_own_influence_min", "cost.discard_hand_card_min",
        ]:
            if pid not in agg_cur:
                continue
            vals = [f"{agg_cur[pid]['by_round'][r]['mean']:+.3f}" if agg_cur[pid]["by_round"][r]["n"] > 0 else "-" for r in range(1, 9)]
            lines.append(f"| `{pid}` | " + " | ".join(vals) + " |")
        lines.append("")

    # 联合约束拟合后的纯 VP/账面 曲线与四大转化算例
    for title, res_cur in [("三标准模式联合（推荐基线）", res3), ("四模式联合（含企业家）", res4)]:
        kstar = res_cur["implied_K"]["R1_R6_all5"]
        lines.append(f"## 五、联合约束拟合结果：{title}")
        lines.append("")
        lines.append(f"### 5.1 纯物理单位 $w[x, r]$（每 1 账面金券对应的终局 VP）")
        lines.append("")
        lines.append("| 资产 (账面价 b) | R1 | R2 | R3 | R4 | R5 | R6 | R7 | R8 |")
        lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|")
        for a in ASSETS:
            row = [f"{v:.4f}" for v in res_cur["w_vp_per_book"][a]]
            lines.append(f"| `{a}` ({BOOK_PRICES[a]:.0f}) | " + " | ".join(row) + " |")
        lines.append("")

        for k_label, k_val, c_key in [
            ("按已定锚点 $K=12.0$（正式标定基准）", 12.0, "curves_at_K12"),
            (f"按实测反推锚点 $K^*={kstar:.2f}$", kstar, "curves_at_Kstar"),
        ]:
            lines.append(f"### 5.2 回合转化曲线 `c[x, r]`（{k_label}）")
            lines.append("")
            lines.append("| 资产 | R1 | R2 | R3 | R4 | R5 | R6 | R7 | R8 |")
            lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|")
            for a in ASSETS:
                row = [f"{v:+.3f}" for v in res_cur[c_key][a]]
                lines.append(f"| `{a}` | " + " | ".join(row) + " |")
            lines.append("")

            lines.append(f"### 5.3 经典转化算例验证（{k_label}，展示 `总净值 (转化C)`）")
            lines.append("")
            lines.append("| 算例 | 账面 B | R1 | R2 | R3 | R4 | R5 | R6 | R7 | R8 |")
            lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
            for ex in evaluate_four_examples(res_cur["w_vp_per_book"], k_val):
                b0 = ex["by_round"][0]["B"]
                cells = [f"{r['Total']:+.1f} ({r['C']:+.1f})" for r in ex["by_round"]]
                lines.append(f"| {ex['name']} | {b0:+.1f} | " + " | ".join(cells) + " |")
            lines.append("")

    return "\n".join(lines)


def main() -> None:
    parser = argparse.ArgumentParser(description="跨模式双轨反事实探针纯 VP 联合约束拟合与对照分析")
    parser.add_argument("--shards", required=True, help="分片 JSON 通配路径，如 /tmp/nomad_probe_dual_v1/shards/*.json")
    parser.add_argument("--out-json", required=True, help="输出完整拟合结果 JSON")
    parser.add_argument("--out-md", required=True, help="输出人类可读对照报告 Markdown")
    parser.add_argument("--smooth", type=float, default=35.0, help="二阶差分曲率平滑权重")
    parser.add_argument("--r8-anchor", type=float, default=80.0, help="R8 终局物理计分锚点权重")
    parser.add_argument("--trim", type=float, default=0.10, help="双侧截尾比例（默认 0.10 即 10% 截尾均值，抗极端蝴蝶效应离群点）")
    parser.add_argument("--monotone-start", type=int, default=0, help="单调非增起始回合索引（0=R1起全程单调，1=R2起单调）")
    args = parser.parse_args()

    by_mode = load_shards_by_mode(args.shards)
    agg_by_mode = {m: aggregate_samples(b["Samples"], trim=args.trim) for m, b in by_mode.items()}

    pool3 = pool_buckets(by_mode, ["core", "enterprise", "enterprise_infected"], "standard_3modes")
    pool4 = pool_buckets(by_mode, ["core", "enterprise", "enterprise_infected", "entrepreneur"], "all_4modes")

    agg3 = aggregate_samples(pool3["Samples"], trim=args.trim)
    agg4 = aggregate_samples(pool4["Samples"], trim=args.trim)

    res3 = solve_joint_w(agg3, smooth_lambda=args.smooth, r8_anchor_lambda=args.r8_anchor, monotone_start_idx=args.monotone_start)
    res4 = solve_joint_w(agg4, smooth_lambda=args.smooth, r8_anchor_lambda=args.r8_anchor, monotone_start_idx=args.monotone_start)

    out_data = {
        "trim": args.trim,
        "monotone_start": args.monotone_start,
        "modes_summary": {
            m: {
                "seeds": sorted(b["Seeds"]),
                "snapshots": b["TotalSnapshots"],
                "samples": len(b["Samples"]),
                "failed": b["FailedBranches"],
                "skipped": b["SkippedProbes"],
                "failed_reasons": dict(b["FailedReasons"]),
            }
            for m, b in by_mode.items()
        },
        "standard_3modes": {
            "fit": res3,
            "examples_K12": evaluate_four_examples(res3["w_vp_per_book"], 12.0),
            "examples_Kstar": evaluate_four_examples(res3["w_vp_per_book"], res3["implied_K"]["R1_R6_all5"]),
            "agg": agg3,
        },
        "all_4modes": {
            "fit": res4,
            "examples_K12": evaluate_four_examples(res4["w_vp_per_book"], 12.0),
            "examples_Kstar": evaluate_four_examples(res4["w_vp_per_book"], res4["implied_K"]["R1_R6_all5"]),
            "agg": agg4,
        },
        "per_mode_agg": agg_by_mode,
    }

    out_json = Path(args.out_json)
    out_json.parent.mkdir(parents=True, exist_ok=True)
    out_json.write_text(json.dumps(out_data, ensure_ascii=False, indent=2), encoding="utf-8")

    md = render_comparison_markdown(by_mode, res3, res4, agg_by_mode, agg3, agg4)
    out_md = Path(args.out_md)
    out_md.parent.mkdir(parents=True, exist_ok=True)
    out_md.write_text(md, encoding="utf-8")

    print(f"[OK] Saved JSON -> {out_json}")
    print(f"[OK] Saved MD   -> {out_md}")
    print(f"3-mode implied K*: {res3['implied_K']}")
    print(f"4-mode implied K*: {res4['implied_K']}")


if __name__ == "__main__":
    main()
