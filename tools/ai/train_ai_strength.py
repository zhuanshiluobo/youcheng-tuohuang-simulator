#!/usr/bin/env python3
"""Track B：AI 实力进化训练器（冻结第一层基础价值表，优化第二/三层战术与动态路线姿态参数）。

支持两种搜索策略：
1. --strategy multipeak（推荐默认）：全局多峰搜索 + 多山头协同进化，打破“局部高点与更高高点之间隔着低谷”的困境：
   - 阶段 1（全局探索）：默认基线 + 6 组差异化极端打法原型（含极简低偏置、极速节奏、高对抗区控、高经济建房、强特殊行动、统一收敛态）+ Maximin LHS 全空间拉丁超立方撒点，多候选并发粗筛；
   - 阶段 2（多山头精评）：按归一化参数距离去重（Niching），挑选来自不同盆地/山头的 Top-K 精英进行双倍种子精评；
   - 阶段 3（多山头差分演化）：对 Top-3 精英山头并发执行 DE 差分变异、跨山头重组（Crossover）与局部高斯精修；
   - 阶段 4（独立盲测验收）：对最终优胜者跑四模式独立留出集盲测（最高 64 局）+ 32 题 Quiz 门禁。
2. --strategy local：兼容旧版单点局部 (1+1)-ES 爬山。

设计红线：
- 严格设置 InheritCurrentBaseProfile=true（或显式注入经 Track A 标定的 --base-profile-override），绝不在搜索中自由篡改第一层基础价值表；
- 四模式（core / enterprise / enterprise_infected / entrepreneur）四席位轮换对战基线，训练种子与独立盲测留出种子严格隔离。
"""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import math
import os
import random
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

# (key, default_val, lo, hi, step_sigma)
PARAM_SPECS: list[tuple[str, float, float, float, float]] = [
    # 共享第二层参数
    ("opp_harm", 0.27, 0.08, 0.55, 0.08),
    ("region_early", 0.30, 0.10, 0.65, 0.09),
    ("region_abandon", 3.0, 1.5, 6.0, 0.7),
    ("region_safe", 2.5, 1.2, 5.0, 0.6),
    # RedZone 姿态叠加
    ("rz_opp_cost", 1.20, 0.70, 1.80, 0.16),
    ("rz_approach", 11.0, 2.0, 20.0, 2.5),
    ("rz_entry", 14.0, 3.0, 24.0, 3.0),
    ("rz_move_base", 9.0, 0.0, 16.0, 2.5),
    ("rz_unrev_scale", 1.35, 0.75, 2.00, 0.20),
    ("rz_harvest_scale", 0.80, 0.45, 1.35, 0.15),
    ("rz_region_scale", 0.95, 0.50, 1.60, 0.18),
    ("rz_style_gap", 1.25, 0.75, 2.00, 0.20),
    ("rz_build_prog", 5.5, 1.0, 13.0, 2.0),
    ("rz_special_scale", 1.05, 0.75, 1.40, 0.10),
    # Camp 姿态叠加
    ("cp_opp_cost", 1.40, 0.75, 2.00, 0.18),
    ("cp_approach", 3.5, 0.0, 9.0, 1.5),
    ("cp_entry", 2.0, 0.0, 9.0, 1.8),
    ("cp_move_base", 0.0, 0.0, 8.0, 1.5),
    ("cp_unrev_scale", 0.90, 0.50, 1.50, 0.18),
    ("cp_harvest_scale", 0.65, 0.40, 1.25, 0.15),
    ("cp_region_scale", 0.85, 0.45, 1.50, 0.18),
    ("cp_style_gap", 1.42, 0.85, 2.20, 0.22),
    ("cp_build_prog", 8.5, 1.5, 16.0, 2.2),
    ("cp_special_scale", 1.00, 0.75, 1.35, 0.10),
]

SPEC_MAP: dict[str, tuple[float, float, float, float]] = {
    k: (d, lo, hi, s) for k, d, lo, hi, s in PARAM_SPECS
}


def default_vec() -> dict[str, float]:
    return {k: d for k, d, _, _, _ in PARAM_SPECS}


def clamp_and_enforce(vec: dict[str, float]) -> dict[str, float]:
    out: dict[str, float] = {}
    for k, d, lo, hi, _ in PARAM_SPECS:
        v = float(vec.get(k, d))
        out[k] = round(max(lo, min(hi, v)), 4)
    # 物理语义：RedZone 姿态的进红区权应不低于 Camp 姿态
    if out["rz_entry"] < out["cp_entry"] + 1.0:
        out["rz_entry"] = round(min(SPEC_MAP["rz_entry"][2], out["cp_entry"] + 1.0), 4)
    if out["rz_approach"] < out["cp_approach"] + 1.0:
        out["rz_approach"] = round(min(SPEC_MAP["rz_approach"][2], out["cp_approach"] + 1.0), 4)
    return out


def normalized_distance(a: dict[str, float], b: dict[str, float]) -> float:
    s = 0.0
    for k, _, lo, hi, _ in PARAM_SPECS:
        span = max(1e-9, hi - lo)
        diff = (a[k] - b[k]) / span
        s += diff * diff
    return math.sqrt(s / len(PARAM_SPECS))


def build_diverse_prototypes() -> list[tuple[str, dict[str, float]]]:
    """6 组刻意跨越低谷的差异化战略原型，覆盖截然不同的决策盆地。"""
    base = default_vec()

    def make(overrides: dict[str, float]) -> dict[str, float]:
        v = dict(base)
        v.update(overrides)
        return clamp_and_enforce(v)

    return [
        (
            "proto_minimal_clean",
            make({
                # 极简低人为偏置：让标定后的第一层价值表与第三层规划主导决策
                "opp_harm": 0.22,
                "rz_opp_cost": 1.02, "rz_approach": 4.5, "rz_entry": 6.0, "rz_move_base": 2.0,
                "rz_unrev_scale": 1.05, "rz_harvest_scale": 0.90, "rz_region_scale": 0.90,
                "rz_style_gap": 1.05, "rz_build_prog": 2.5, "rz_special_scale": 1.00,
                "cp_opp_cost": 1.12, "cp_approach": 1.5, "cp_entry": 1.0, "cp_move_base": 0.5,
                "cp_unrev_scale": 0.95, "cp_harvest_scale": 0.85, "cp_region_scale": 0.85,
                "cp_style_gap": 1.10, "cp_build_prog": 3.5, "cp_special_scale": 1.00,
            }),
        ),
        (
            "proto_hyper_tempo",
            make({
                # 极速开图红区节奏 + 低行动机会成本
                "opp_harm": 0.18, "region_early": 0.20,
                "rz_opp_cost": 0.82, "rz_approach": 16.5, "rz_entry": 20.0, "rz_move_base": 13.0,
                "rz_unrev_scale": 1.70, "rz_harvest_scale": 0.95, "rz_region_scale": 0.75,
                "rz_style_gap": 1.10, "rz_build_prog": 3.5, "rz_special_scale": 1.22,
                "cp_opp_cost": 0.95, "cp_approach": 5.5, "cp_entry": 4.5, "cp_move_base": 3.0,
                "cp_unrev_scale": 1.20, "cp_build_prog": 5.5, "cp_special_scale": 1.18,
            }),
        ),
        (
            "proto_control_bully",
            make({
                # 高对抗压制 + 深度区控 + 强防守阈值
                "opp_harm": 0.46, "region_early": 0.52, "region_abandon": 4.8, "region_safe": 4.0,
                "rz_opp_cost": 1.10, "rz_region_scale": 1.45, "rz_approach": 9.0, "rz_entry": 11.5,
                "rz_move_base": 6.0, "rz_build_prog": 4.5,
                "cp_opp_cost": 1.25, "cp_region_scale": 1.38, "cp_harvest_scale": 0.80,
                "cp_style_gap": 1.25, "cp_build_prog": 6.0,
            }),
        ),
        (
            "proto_builder_economy",
            make({
                # 重经济转化 + 高样式缺口权重 + 重建房推进
                "opp_harm": 0.16, "region_early": 0.22, "region_abandon": 2.2, "region_safe": 1.8,
                "rz_opp_cost": 1.38, "rz_approach": 6.5, "rz_entry": 8.0, "rz_move_base": 3.0,
                "rz_harvest_scale": 1.20, "rz_style_gap": 1.78, "rz_build_prog": 10.5,
                "cp_opp_cost": 1.55, "cp_approach": 1.5, "cp_entry": 1.0, "cp_move_base": 0.0,
                "cp_harvest_scale": 1.15, "cp_style_gap": 1.92, "cp_build_prog": 13.5,
            }),
        ),
        (
            "proto_special_combo",
            make({
                # 高特殊行动/探索收益 + 中性行动成本（利好企业特效与企业家循环）
                "opp_harm": 0.28, "region_early": 0.35,
                "rz_opp_cost": 0.92, "rz_special_scale": 1.34, "rz_unrev_scale": 1.58,
                "rz_harvest_scale": 1.05, "rz_style_gap": 1.45, "rz_build_prog": 6.0,
                "cp_opp_cost": 1.02, "cp_special_scale": 1.28, "cp_unrev_scale": 1.25,
                "cp_harvest_scale": 0.95, "cp_style_gap": 1.55, "cp_build_prog": 7.5,
            }),
        ),
        (
            "proto_converged_unified",
            make({
                # 温和收敛态：缩小 RedZone 与 Camp 姿态系数落差，降低切换震荡
                "opp_harm": 0.30, "region_early": 0.32, "region_abandon": 3.2, "region_safe": 2.8,
                "rz_opp_cost": 1.18, "rz_approach": 8.0, "rz_entry": 9.5, "rz_move_base": 5.0,
                "rz_unrev_scale": 1.20, "rz_harvest_scale": 0.82, "rz_region_scale": 1.00,
                "rz_style_gap": 1.35, "rz_build_prog": 6.5, "rz_special_scale": 1.08,
                "cp_opp_cost": 1.22, "cp_approach": 5.5, "cp_entry": 6.5, "cp_move_base": 3.5,
                "cp_unrev_scale": 1.08, "cp_harvest_scale": 0.78, "cp_region_scale": 0.95,
                "cp_style_gap": 1.38, "cp_build_prog": 7.2, "cp_special_scale": 1.05,
            }),
        ),
    ]


def generate_maximin_lhs(n_samples: int, rng: random.Random, existing: list[dict[str, float]], trials: int = 40) -> list[dict[str, float]]:
    """生成 Maximin Latin Hypercube 采样点，保证 24 维空间充分覆盖且远离已有原型。"""
    best_set: list[dict[str, float]] = []
    best_min_dist = -1.0
    for _ in range(trials):
        # 对每一维独立做分层随机排列
        perms = []
        for _k, _d, lo, hi, _s in PARAM_SPECS:
            bins = list(range(n_samples))
            rng.shuffle(bins)
            vals = [lo + ((b + rng.random()) / n_samples) * (hi - lo) for b in bins]
            perms.append(vals)
        cand_set: list[dict[str, float]] = []
        for i in range(n_samples):
            raw = {PARAM_SPECS[d][0]: perms[d][i] for d in range(len(PARAM_SPECS))}
            cand_set.append(clamp_and_enforce(raw))
        # 计算采样点两两之间及与已有原型之间的最小距离
        pool = existing + cand_set
        min_d = 999.0
        for i in range(len(existing), len(pool)):
            for j in range(i):
                dist = normalized_distance(pool[i], pool[j])
                if dist < min_d:
                    min_d = dist
        if min_d > best_min_dist:
            best_min_dist = min_d
            best_set = cand_set
    return best_set


def build_bundle(
    vec: dict[str, float],
    version_tag: str = "track_b",
    base_profile_override: dict[str, Any] | None = None,
) -> dict[str, Any]:
    vp: dict[str, Any] = {
        "ProfileVersion": f"yc.value_profile.hard_auto.{version_tag}",
        "OpponentHarmWeight": round(vec["opp_harm"], 4),
        "RegionEarlyWeight": round(vec["region_early"], 4),
        "RegionAbandonDeficit": round(vec["region_abandon"], 4),
        "RegionSafeLead": round(vec["region_safe"], 4),
    }
    if base_profile_override:
        for k in ("ReferencePrices", "EffectReferenceValues", "RoundConversionCurves", "SpecialMarkerValues", "CategoryFallbackPriors"):
            if k in base_profile_override:
                vp[k] = base_profile_override[k]

    return {
        "BundleVersion": f"yc.bot_bundle.hard_auto.{version_tag}",
        "DifficultyId": f"hard_auto_{version_tag}",
        "StyleId": "balanced",
        "RouteStrategyId": "auto",
        "InheritCurrentBaseProfile": True,
        "ValueProfile": vp,
        "ScoringOptions": {
            "EnableConversionCurve": True,
            "EnableLocalSpatialEval": True,
            "EnableOneStepStyleEval": True,
            "EnableConditionPairEval": True,
            "EnableEndgameRoundingEval": True,
            "EnableStrategicBonus": True,
            "EnableDynamicRouteStance": True,
            "EnableRelationBonus": True,
            "RelationLambda": 5.0,
            "RelationHalfScale": 30.0,
            "RelationClampLimit": 12.0,
            "Temperature": 0.0,
            "RedZoneOverlay": {
                "ActionOpportunityCostScale": round(vec["rz_opp_cost"], 4),
                "RedZoneApproachPotential": round(vec["rz_approach"], 4),
                "RedZoneEntryBonus": round(vec["rz_entry"], 4),
                "CityMoveBaseBonus": round(vec["rz_move_base"], 4),
                "UnrevealedCityMoveEventScale": round(vec["rz_unrev_scale"], 4),
                "HarvestSpatialScale": round(vec["rz_harvest_scale"], 4),
                "RegionControlScale": round(vec["rz_region_scale"], 4),
                "CityStyleGapScale": round(vec["rz_style_gap"], 4),
                "BuildFacilityBoardProgressBonus": round(vec["rz_build_prog"], 4),
                "SpecialActionScale": round(vec["rz_special_scale"], 4),
            },
            "CampOverlay": {
                "ActionOpportunityCostScale": round(vec["cp_opp_cost"], 4),
                "RedZoneApproachPotential": round(vec["cp_approach"], 4),
                "RedZoneEntryBonus": round(vec["cp_entry"], 4),
                "CityMoveBaseBonus": round(vec["cp_move_base"], 4),
                "UnrevealedCityMoveEventScale": round(vec["cp_unrev_scale"], 4),
                "HarvestSpatialScale": round(vec["cp_harvest_scale"], 4),
                "RegionControlScale": round(vec["cp_region_scale"], 4),
                "CityStyleGapScale": round(vec["cp_style_gap"], 4),
                "BuildFacilityBoardProgressBonus": round(vec["cp_build_prog"], 4),
                "SpecialActionScale": round(vec["cp_special_scale"], 4),
            },
        },
    }


def mutate_vec(base: dict[str, float], rng: random.Random, scale: float, k_dims: int) -> dict[str, float]:
    out = dict(base)
    chosen = rng.sample(PARAM_SPECS, k=min(k_dims, len(PARAM_SPECS)))
    for k, _, lo, hi, sigma in chosen:
        v = out[k] + rng.gauss(0.0, sigma * scale)
        out[k] = max(lo, min(hi, v))
    return clamp_and_enforce(out)


def de_crossover_vec(
    target: dict[str, float],
    partner_a: dict[str, float],
    partner_b: dict[str, float],
    rng: random.Random,
    f_weight: float = 0.65,
    cr: float = 0.45,
    jitter: float = 0.25,
) -> dict[str, float]:
    """差分演化变异 + 二项式交叉（用于跨山头重组与大步长跃迁）。"""
    out = dict(target)
    force_idx = rng.randrange(len(PARAM_SPECS))
    for i, (k, _, lo, hi, sigma) in enumerate(PARAM_SPECS):
        if i == force_idx or rng.random() < cr:
            v = target[k] + f_weight * (partner_a[k] - partner_b[k]) + rng.gauss(0.0, sigma * jitter)
            out[k] = max(lo, min(hi, v))
    return clamp_and_enforce(out)


def resolve_sim_cmd(sim_exe: str, dotnet_exe: str) -> list[str]:
    if sim_exe.endswith(".dll"):
        return [dotnet_exe, sim_exe]
    return [sim_exe]


def run_single_mode_duel(
    sim_cmd: list[str],
    cfg_path: Path,
    baseline: str,
    mode: str,
    seeds: list[int],
    rotations: int,
    per_mode_parallel: int,
    env: dict[str, str],
) -> tuple[str, dict[str, Any]]:
    cmd = [
        *sim_cmd,
        "duel",
        "--candidate-config", str(cfg_path),
        "--baseline", baseline,
        "--mode", mode,
        "--seeds", ",".join(str(s) for s in seeds),
        "--rotations", str(rotations),
        "--parallel", str(max(1, per_mode_parallel)),
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False, env=env)
    try:
        data = json.loads(proc.stdout)
    except Exception:
        data = {
            "SucceededMatches": 0,
            "TotalMatches": len(seeds) * rotations,
            "CandidateWinRate": 0.0,
            "CandidateAvgRankScore": 0.0,
            "CandidateAvgScoreMargin": 0.0,
            "Error": (proc.stderr or proc.stdout)[-300:] if (proc.stderr or proc.stdout) else f"exit={proc.returncode}",
        }
    return mode, data


def run_quiz_gate(sim_cmd: list[str], cfg_path: Path, env: dict[str, str]) -> tuple[bool, int, int]:
    proc = subprocess.run([*sim_cmd, "quiz", "--candidate-config", str(cfg_path)], capture_output=True, text=True, check=False, env=env)
    try:
        d = json.loads(proc.stdout)
        passed = int(d.get("Passed", 0))
        total = int(d.get("Total", 32))
        return passed == total and total > 0, passed, total
    except Exception:
        return False, 0, 32


def evaluate_4modes(
    sim_cmd: list[str],
    cfg_path: Path,
    baseline: str,
    mode_seeds: dict[str, list[int]],
    rotations: int,
    total_cores: int,
    env: dict[str, str],
) -> dict[str, Any]:
    modes = list(mode_seeds.keys())
    per_mode_par = max(1, total_cores // max(1, len(modes)))
    by_mode: dict[str, Any] = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(modes)) as ex:
        futs = [
            ex.submit(run_single_mode_duel, sim_cmd, cfg_path, baseline, m, mode_seeds[m], rotations, per_mode_par, env)
            for m in modes
        ]
        for fut in concurrent.futures.as_completed(futs):
            m, d = fut.result()
            by_mode[m] = d

    win_rates = []
    rank_pts = []
    margins = []
    cand_scores = []
    base_scores = []
    ok_matches = 0
    tot_matches = 0
    mode_ok_count = 0
    for m in modes:
        d = by_mode[m]
        ok = int(d.get("SucceededMatches", 0))
        tot = int(d.get("TotalMatches", 0))
        ok_matches += ok
        tot_matches += tot
        if ok > 0:
            mode_ok_count += 1
            win_rates.append(float(d.get("CandidateWinRate", 0.0)))
            rank_pts.append(float(d.get("CandidateAvgRankScore", 1.5)))
            margins.append(float(d.get("CandidateAvgScoreMargin", 0.0)))
            cand_scores.append(float(d.get("CandidateAvgScore", 0.0)))
            base_scores.append(float(d.get("BaselineAvgScore", 0.0)))
    avg_win = sum(win_rates) / max(1, len(win_rates))
    avg_rank = sum(rank_pts) / max(1, len(rank_pts))
    avg_margin = sum(margins) / max(1, len(margins))
    avg_cand = sum(cand_scores) / max(1, len(cand_scores))
    avg_base = sum(base_scores) / max(1, len(base_scores))
    # 标量适应度：名次分 (基准 1.50) + 0.12 * 分差 + 0.50 * (胜率 - 0.25)
    # 若有缺失局轻微惩罚稳定性，避免靠掉局虚高
    completion = ok_matches / max(1, tot_matches)
    stability_penalty = max(0.0, 0.90 - completion) * 1.5
    fitness = avg_rank + 0.12 * avg_margin + 0.50 * (avg_win - 0.25) - stability_penalty
    return {
        "fitness": round(fitness, 4),
        "avg_win_rate": round(avg_win, 4),
        "avg_rank_points": round(avg_rank, 4),
        "avg_margin": round(avg_margin, 3),
        "avg_cand_score": round(avg_cand, 2),
        "avg_base_score": round(avg_base, 2),
        "ok_matches": ok_matches,
        "total_matches": tot_matches,
        "modes_with_data": mode_ok_count,
        "by_mode": {
            m: {
                "ok": by_mode[m].get("SucceededMatches", 0),
                "tot": by_mode[m].get("TotalMatches", 0),
                "win": round(float(by_mode[m].get("CandidateWinRate", 0.0)), 4),
                "rank": round(float(by_mode[m].get("CandidateAvgRankScore", 0.0)), 4),
                "margin": round(float(by_mode[m].get("CandidateAvgScoreMargin", 0.0)), 3),
                "cand_score": round(float(by_mode[m].get("CandidateAvgScore", 0.0)), 2),
                "base_score": round(float(by_mode[m].get("BaselineAvgScore", 0.0)), 2),
            }
            for m in modes
        },
    }


def select_diverse_elites(
    records: list[dict[str, Any]],
    k: int,
    min_dist: float = 0.22,
) -> list[dict[str, Any]]:
    """按适应度排序后做跨山头距离去重，确保每个入选精英代表不同盆地。"""
    ranked = sorted(
        [r for r in records if r["eval"]["ok_matches"] >= int(r["eval"]["total_matches"] * 0.70)],
        key=lambda r: r["eval"]["fitness"],
        reverse=True,
    )
    selected: list[dict[str, Any]] = []
    for r in ranked:
        if len(selected) >= k:
            break
        if all(normalized_distance(r["vec"], s["vec"]) >= min_dist for s in selected):
            selected.append(r)
    # 若严格距离下不足 k 个，按适应度补齐
    if len(selected) < k:
        seen = {s["name"] for s in selected}
        for r in ranked:
            if len(selected) >= k:
                break
            if r["name"] not in seen:
                selected.append(r)
                seen.add(r["name"])
    return selected


def write_multipeak_report(
    out_dir: Path,
    stage1_records: list[dict[str, Any]],
    stage2_records: list[dict[str, Any]],
    stage3_records: list[dict[str, Any]],
    best_record: dict[str, Any],
    blind_eval: dict[str, Any] | None,
    quiz_res: tuple[bool, int, int] | None,
) -> None:
    lines: list[str] = [
        "# Track B v2 全局多峰第二/三层优化报告",
        "",
        "## 一、最终优胜配置与盲测验收",
    ]
    if best_record:
        ev = best_record["eval"]
        lines.append(f"- **优胜候选**：`{best_record['name']}`（来源阶段：`{best_record.get('stage', '?')}`）")
        lines.append(f"- **训练精评**：fitness=`{ev['fitness']:.4f}` | win=`{ev['avg_win_rate']:.3f}` | rank=`{ev['avg_rank_points']:.3f}` | margin=`{ev['avg_margin']:+.2f}` | ok=`{ev['ok_matches']}/{ev['total_matches']}`")
    if quiz_res is not None:
        lines.append(f"- **32 题 Quiz 门禁**：`{quiz_res[1]}/{quiz_res[2]}`（{'PASS' if quiz_res[0] else 'FAIL'}）")
    if blind_eval is not None:
        lines.append(f"- **独立留出集盲测**：fitness=`{blind_eval['fitness']:.4f}` | win=`{blind_eval['avg_win_rate']:.3f}` | rank=`{blind_eval['avg_rank_points']:.3f}` | margin=`{blind_eval['avg_margin']:+.2f}` | score=`{blind_eval['avg_cand_score']:.2f} vs {blind_eval['avg_base_score']:.2f}` | ok=`{blind_eval['ok_matches']}/{blind_eval['total_matches']}`")
        lines.append("")
        lines.append("| 模式 | 完成局数 | 胜率 | 名次分 | 净分差 | 候选均分 | 基线均分 |")
        lines.append("|---|---:|---:|---:|---:|---:|---:|")
        for m, md in blind_eval["by_mode"].items():
            lines.append(f"| `{m}` | {md['ok']}/{md['tot']} | {md['win']:.3f} | {md['rank']:.3f} | {md['margin']:+.2f} | {md['cand_score']:.2f} | {md['base_score']:.2f} |")

    def append_table(title: str, recs: list[dict[str, Any]]) -> None:
        if not recs:
            return
        lines.extend(["", f"## {title}", "", "| 候选名 | Fitness | 胜率 | 名次分 | 净分差 | 完成 | 距默认点距离 |", "|---|---:|---:|---:|---:|---:|---:|"])
        dvec = default_vec()
        for r in sorted(recs, key=lambda x: x["eval"]["fitness"], reverse=True):
            e = r["eval"]
            dist = normalized_distance(r["vec"], dvec)
            lines.append(f"| `{r['name']}` | {e['fitness']:.4f} | {e['avg_win_rate']:.3f} | {e['avg_rank_points']:.3f} | {e['avg_margin']:+.2f} | {e['ok_matches']}/{e['total_matches']} | {dist:.3f} |")

    append_table("二、阶段 1：全局宽网探索（差异化原型 + Maximin LHS）", stage1_records)
    append_table("三、阶段 2：多山头精英双倍种子精评", stage2_records)
    append_table("四、阶段 3：多山头差分演化与局部精修", stage3_records)

    if best_record:
        dvec = default_vec()
        lines.extend(["", "## 五、优胜配置相对默认参数变化", "", "| 参数 | 默认值 | 优胜值 | 变化 |", "|---|---:|---:|---:|"])
        for k, d, _, _, _ in PARAM_SPECS:
            nv = best_record["vec"][k]
            if abs(nv - d) >= 0.01:
                lines.append(f"| `{k}` | {d:.4f} | {nv:.4f} | {nv - d:+.4f} |")

    (out_dir / "multipeak_report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def run_multipeak(
    args: argparse.Namespace,
    sim_cmd: list[str],
    out_dir: Path,
    rng: random.Random,
    base_profile_override: dict[str, Any] | None,
    env: dict[str, str],
) -> None:
    # 训练集种子池（避开历史故障种子 840101）与盲测集严格隔离
    train_pool = {
        "core": [810203, 810307, 810411],
        "enterprise": [820203, 820307, 820411],
        "enterprise_infected": [830203, 830307, 830411],
        "entrepreneur": [840203, 840307, 840411],
    }
    blind_pool = {
        "core": [910109, 910217, 910329, 910433],
        "enterprise": [920109, 920217, 920329, 920433],
        "enterprise_infected": [930109, 930217, 930329, 930433],
        "entrepreneur": [940109, 940217, 940329, 940433],
    }

    s1_seeds = {m: s[:1] for m, s in train_pool.items()}
    s2_seeds = {m: s[:2] for m, s in train_pool.items()}
    s3_seeds = {m: s[:max(1, args.seeds_per_mode)] for m, s in train_pool.items()}
    blind_seeds = {m: s[:max(1, args.blind_seeds_per_mode)] for m, s in blind_pool.items()}

    # 1. 构建阶段 1 候选：6 个差异化原型 + N 个 Maximin LHS 全空间点
    protos = build_diverse_prototypes()
    lhs_vecs = generate_maximin_lhs(args.lhs_samples, rng, [default_vec()] + [v for _, v in protos])
    stage1_cands: list[tuple[str, dict[str, float]]] = list(protos) + [
        (f"lhs_{i + 1:02d}", v) for i, v in enumerate(lhs_vecs)
    ]

    if args.dry_run:
        print(f"[DRY-RUN] Generated {len(stage1_cands)} Stage-1 global candidates (6 prototypes + {args.lhs_samples} Maximin LHS):")
        dvec = default_vec()
        for name, vec in stage1_cands:
            cfg = build_bundle(vec, name, base_profile_override)
            (out_dir / f"{name}.json").write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
            print(f"  {name:24s} dist_from_default={normalized_distance(vec, dvec):.3f} | rz_entry={vec['rz_entry']:.1f} cp_build={vec['cp_build_prog']:.1f} opp_harm={vec['opp_harm']:.2f}")
        return

    cache_path = out_dir / "multipeak_state.json"
    state: dict[str, Any] = {"stage1": [], "stage2": [], "stage3": []}
    if args.resume and cache_path.exists():
        state = json.loads(cache_path.read_text(encoding="utf-8"))
        print(f"[RESUME] Loaded state: s1={len(state['stage1'])}, s2={len(state['stage2'])}, s3={len(state['stage3'])}", flush=True)

    def save_state() -> None:
        cache_path.write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding="utf-8")

    def eval_batch(
        stage_name: str,
        cands: list[tuple[str, dict[str, float]]],
        mode_seeds: dict[str, list[int]],
        existing_list: list[dict[str, Any]],
    ) -> list[dict[str, Any]]:
        done_names = {r["name"] for r in existing_list}
        todo = [(n, v) for n, v in cands if n not in done_names]
        if not todo:
            return existing_list
        conc = max(1, min(args.cand_concurrency, len(todo)))
        cores_per_cand = max(4, args.cores // conc)
        print(f"[{stage_name}] Evaluating {len(todo)} candidates (concurrency={conc}, cores/cand={cores_per_cand}, matches/cand={sum(len(v) for v in mode_seeds.values()) * args.rotations})...", flush=True)

        def worker(name: str, vec: dict[str, float]) -> dict[str, Any]:
            cfg_path = out_dir / f"cfg_{stage_name}_{name}.json"
            cfg_path.write_text(json.dumps(build_bundle(vec, f"{stage_name}_{name}", base_profile_override), ensure_ascii=False, indent=2), encoding="utf-8")
            t0 = time.time()
            ev = evaluate_4modes(sim_cmd, cfg_path, args.baseline, mode_seeds, args.rotations, cores_per_cand, env)
            dt = round(time.time() - t0, 1)
            print(f"  [{stage_name}] {name:24s} | fit={ev['fitness']:.4f} win={ev['avg_win_rate']:.3f} rank={ev['avg_rank_points']:.3f} margin={ev['avg_margin']:+.2f} ok={ev['ok_matches']}/{ev['total_matches']} ({dt}s)", flush=True)
            return {"stage": stage_name, "name": name, "elapsed_s": dt, "eval": ev, "vec": vec, "cfg_path": str(cfg_path)}

        with concurrent.futures.ThreadPoolExecutor(max_workers=conc) as ex:
            futs = [ex.submit(worker, n, v) for n, v in todo]
            for fut in concurrent.futures.as_completed(futs):
                existing_list.append(fut.result())
                save_state()
        return existing_list

    # ---- Stage 1: Global Exploration ----
    eval_batch("stage1", stage1_cands, s1_seeds, state["stage1"])
    write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], {}, None, None)

    # ---- Stage 2: Diverse Multi-Peak Verification (Top-K basins) ----
    elites_s1 = select_diverse_elites(state["stage1"], k=args.top_peaks, min_dist=0.22)
    print("\n[STAGE 2] Selected diverse basins for 2x-seed verification:", [e["name"] for e in elites_s1], flush=True)
    s2_cands = [(e["name"], e["vec"]) for e in elites_s1]
    eval_batch("stage2", s2_cands, s2_seeds, state["stage2"])

    # 选出 Top-3 独立山头进入阶段 3 协同演化
    islands = select_diverse_elites(state["stage2"], k=min(3, len(state["stage2"])), min_dist=0.18)
    # 同时加入理论基线作为参考下界
    island_pool = [{"name": e["name"], "vec": dict(e["vec"]), "fitness": e["eval"]["fitness"], "rec": e} for e in islands]
    print("\n[STAGE 3] Active islands for multi-peak refinement:", [(x["name"], x["fitness"]) for x in island_pool], flush=True)
    write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], islands[0] if islands else {}, None, None)

    # ---- Stage 3: Multi-Island DE + Crossover + Local Gaussian Refinement ----
    for rd in range(1, args.iters + 1):
        round_cands: list[tuple[str, dict[str, float]]] = []
        scale = 0.85 if rd <= max(2, args.iters // 2) else 0.45
        for idx, isl in enumerate(island_pool):
            cname = f"r{rd}_isl{idx + 1}_{isl['name'][:10]}"
            if len(island_pool) >= 2 and (rd + idx) % 2 == 1:
                # 跨山头差分变异 + 重组（结合不同山头优势维度）
                others = [x["vec"] for j, x in enumerate(island_pool) if j != idx]
                pa = rng.choice(others)
                pb = default_vec() if len(others) < 2 else others[-1]
                vec = de_crossover_vec(isl["vec"], pa, pb, rng, f_weight=0.60 * scale, cr=0.45, jitter=0.25 * scale)
                cname += "_de"
            else:
                vec = mutate_vec(isl["vec"], rng, scale=scale, k_dims=6 if rd <= 2 else 4)
                cname += "_mut"
            round_cands.append((cname, vec))

        prev_len = len(state["stage3"])
        eval_batch("stage3", round_cands, s3_seeds, state["stage3"])
        new_recs = state["stage3"][prev_len:]
        # 按岛屿更新各自山头最优解
        for idx, isl in enumerate(island_pool):
            prefix = f"r{rd}_isl{idx + 1}_"
            matched = [r for r in new_recs if r["name"].startswith(prefix)]
            if matched:
                r = matched[0]
                if r["eval"]["ok_matches"] >= int(r["eval"]["total_matches"] * 0.80) and r["eval"]["fitness"] > isl["fitness"] + 0.01:
                    print(f"  [ISLAND {idx + 1} IMPROVED] {isl['fitness']:.4f} -> {r['eval']['fitness']:.4f} ({r['name']})", flush=True)
                    isl["vec"] = dict(r["vec"])
                    isl["fitness"] = r["eval"]["fitness"]
                    isl["rec"] = r
        best_so_far = max(island_pool, key=lambda x: x["fitness"])["rec"]
        best_cfg_path = out_dir / "best_bundle.json"
        best_cfg_path.write_text(json.dumps(build_bundle(best_so_far["vec"], f"multipeak_best_r{rd}", base_profile_override), ensure_ascii=False, indent=2), encoding="utf-8")
        write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], best_so_far, None, None)

    # ---- Stage 4: Strict Blind Holdout & 32-Quiz Gate ----
    # 对比阶段 2 与阶段 3 的全场最高适应度（确保选出全局最佳）
    all_fine = state["stage2"] + state["stage3"]
    valid_fine = [r for r in all_fine if r["eval"]["ok_matches"] >= int(r["eval"]["total_matches"] * 0.80)]
    best_rec = max(valid_fine or state["stage1"], key=lambda r: r["eval"]["fitness"])
    best_cfg_path = out_dir / "best_bundle.json"
    best_cfg_path.write_text(json.dumps(build_bundle(best_rec["vec"], "multipeak_winner", base_profile_override), ensure_ascii=False, indent=2), encoding="utf-8")

    quiz_res = run_quiz_gate(sim_cmd, best_cfg_path, env)
    print(f"\n[STAGE 4 QUIZ] {best_rec['name']} -> {quiz_res[1]}/{quiz_res[2]} ({'PASS' if quiz_res[0] else 'FAIL'})", flush=True)

    print(f"[STAGE 4 BLIND] Running strict blind holdout ({sum(len(v) for v in blind_seeds.values()) * args.rotations} matches)...", flush=True)
    tb = time.time()
    blind_eval = evaluate_4modes(sim_cmd, best_cfg_path, args.baseline, blind_seeds, args.rotations, args.cores, env)
    print(f"[STAGE 4 BLIND DONE] fit={blind_eval['fitness']:.4f} win={blind_eval['avg_win_rate']:.3f} rank={blind_eval['avg_rank_points']:.3f} margin={blind_eval['avg_margin']:+.2f} score={blind_eval['avg_cand_score']:.2f} vs {blind_eval['avg_base_score']:.2f} ok={blind_eval['ok_matches']}/{blind_eval['total_matches']} ({round(time.time() - tb, 1)}s)", flush=True)

    write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], best_rec, blind_eval, quiz_res)
    summary = {
        "strategy": "multipeak",
        "baseline": args.baseline,
        "winner_name": best_rec["name"],
        "winner_stage": best_rec["stage"],
        "winner_train_eval": best_rec["eval"],
        "quiz_gate": {"passed": quiz_res[0], "score": quiz_res[1], "total": quiz_res[2]},
        "blind_holdout": blind_eval,
        "best_vec": best_rec["vec"],
        "default_vec": default_vec(),
        "best_bundle_path": str(best_cfg_path),
    }
    (out_dir / "track_b_summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")


def run_local(
    args: argparse.Namespace,
    sim_cmd: list[str],
    out_dir: Path,
    rng: random.Random,
    base_profile_override: dict[str, Any] | None,
    env: dict[str, str],
) -> None:
    all_train_seeds = {
        "core": [810203, 810307, 810411],
        "enterprise": [820203, 820307, 820411],
        "enterprise_infected": [830203, 830307, 830411],
        "entrepreneur": [840203, 840307, 840411],
    }
    all_blind_seeds = {
        "core": [910109, 910217, 910329, 910433],
        "enterprise": [920109, 920217, 920329, 920433],
        "enterprise_infected": [930109, 930217, 930329, 930433],
        "entrepreneur": [940109, 940217, 940329, 940433],
    }
    train_seeds = {m: s[:max(1, args.seeds_per_mode)] for m, s in all_train_seeds.items()}
    blind_seeds = {m: s[:max(1, args.blind_seeds_per_mode)] for m, s in all_blind_seeds.items()}

    best_vec = default_vec()
    best_cfg_path = out_dir / "best_bundle.json"
    best_cfg_path.write_text(json.dumps(build_bundle(best_vec, "iter0", base_profile_override), ensure_ascii=False, indent=2), encoding="utf-8")

    if args.skip_iter0:
        best_eval = {"fitness": 1.5000, "avg_win_rate": 0.2500, "avg_rank_points": 1.5000, "avg_margin": 0.0, "ok_matches": 0, "total_matches": 0, "by_mode": {}}
        history = [{"iter": 0, "accepted": True, "elapsed_s": 0.0, "eval": best_eval, "vec": best_vec}]
    else:
        t0 = time.time()
        best_eval = evaluate_4modes(sim_cmd, best_cfg_path, args.baseline, train_seeds, args.rotations, args.cores, env)
        history = [{"iter": 0, "accepted": True, "elapsed_s": round(time.time() - t0, 1), "eval": best_eval, "vec": best_vec}]

    for it in range(1, args.iters + 1):
        scale = 1.0 if it <= max(2, args.iters // 2) else 0.55
        k_dims = 6 if it <= max(2, args.iters // 2) else 4
        cand_vec = mutate_vec(best_vec, rng, scale=scale, k_dims=k_dims)
        cand_path = out_dir / f"cand_iter{it}.json"
        cand_path.write_text(json.dumps(build_bundle(cand_vec, f"iter{it}", base_profile_override), ensure_ascii=False, indent=2), encoding="utf-8")
        ti = time.time()
        ev = evaluate_4modes(sim_cmd, cand_path, args.baseline, train_seeds, args.rotations, args.cores, env)
        accepted = ev["ok_matches"] >= int(ev["total_matches"] * 0.85) and ev["fitness"] > best_eval["fitness"] + 0.015
        if accepted:
            best_vec = cand_vec
            best_eval = ev
            best_cfg_path.write_text(json.dumps(build_bundle(best_vec, f"best_iter{it}", base_profile_override), ensure_ascii=False, indent=2), encoding="utf-8")
        history.append({"iter": it, "accepted": accepted, "elapsed_s": round(time.time() - ti, 1), "eval": ev, "vec": cand_vec})
        print(f"[TrackB iter {it:2d} {'ACCEPT' if accepted else 'reject'}] fitness={ev['fitness']:.4f} (best={best_eval['fitness']:.4f}) win={ev['avg_win_rate']:.3f} rank={ev['avg_rank_points']:.3f} margin={ev['avg_margin']:+.2f} ok={ev['ok_matches']}/{ev['total_matches']} ({round(time.time() - ti, 1)}s)", flush=True)
        (out_dir / "train_history.json").write_text(json.dumps(history, ensure_ascii=False, indent=2), encoding="utf-8")

    blind_eval = evaluate_4modes(sim_cmd, best_cfg_path, args.baseline, blind_seeds, args.rotations, args.cores, env)
    summary = {
        "strategy": "local",
        "baseline": args.baseline,
        "best_train": best_eval,
        "blind_holdout": blind_eval,
        "best_vec": best_vec,
        "default_vec": default_vec(),
        "best_bundle_path": str(best_cfg_path),
    }
    (out_dir / "track_b_summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser(description="Track B：冻结第一层基础表，全局多峰/局部进化优化第二/三层 AI 实力")
    parser.add_argument("--sim-exe", required=True, help="NoMadCity.AiSim 可执行文件或 .dll 路径")
    parser.add_argument("--dotnet-exe", default="dotnet", help="当 --sim-exe 为 .dll 时的 dotnet 路径")
    parser.add_argument("--strategy", choices=["multipeak", "local"], default="multipeak")
    parser.add_argument("--baseline", default="hard_auto")
    parser.add_argument("--base-profile-override", default="", help="可选：叠加第一层 ValueProfile 覆盖 JSON 文件路径")
    parser.add_argument("--cores", type=int, default=48)
    parser.add_argument("--cand-concurrency", type=int, default=3, help="多峰模式下同时并行评估的候选数量")
    parser.add_argument("--lhs-samples", type=int, default=10, help="多峰阶段 1 Maximin LHS 全局撒点数（另加 6 个差异化原型）")
    parser.add_argument("--top-peaks", type=int, default=5, help="多峰阶段 2 保留的不同山头精英数")
    parser.add_argument("--iters", type=int, default=5, help="阶段 3 多山头精修轮数（或 local 模式总轮数）")
    parser.add_argument("--rotations", type=int, default=4)
    parser.add_argument("--seeds-per-mode", type=int, default=2, help="阶段 3 精修每模式种子数")
    parser.add_argument("--blind-seeds-per-mode", type=int, default=4, help="最终独立盲测每模式种子数（4=64 局）")
    parser.add_argument("--skip-iter0", action="store_true")
    parser.add_argument("--resume", action="store_true", help="从输出目录已有 multipeak_state.json 断点续跑")
    parser.add_argument("--dry-run", action="store_true", help="仅生成阶段 1 候选并打印多样性距离，不跑仿真")
    parser.add_argument("--out-dir", required=True)
    parser.add_argument("--seed", type=int, default=20261207)
    args = parser.parse_args()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    rng = random.Random(args.seed)
    sim_cmd = resolve_sim_cmd(args.sim_exe, args.dotnet_exe)

    base_profile_override: dict[str, Any] | None = None
    if args.base_profile_override:
        raw = json.loads(Path(args.base_profile_override).read_text(encoding="utf-8"))
        base_profile_override = raw.get("ValueProfile", raw)

    env = dict(os.environ)
    if "DOTNET_ROOT" not in env:
        home_dotnet = Path.home() / ".dotnet"
        if home_dotnet.exists():
            env["DOTNET_ROOT"] = str(home_dotnet)
            env["PATH"] = f"{home_dotnet}:{env.get('PATH', '')}"

    if args.strategy == "multipeak":
        run_multipeak(args, sim_cmd, out_dir, rng, base_profile_override, env)
    else:
        run_local(args, sim_cmd, out_dir, rng, base_profile_override, env)


if __name__ == "__main__":
    main()
