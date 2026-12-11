#!/usr/bin/env python3
"""Track B v3：全局多峰弹性寻优训练器（锁定第一层静态基准表，联合优化 5 条资源回合曲线 + 二/三层策略权重）。

核心特性：
1. 锁定第一层静态锚点：不修改 ReferencePrices（Score=12, PureOriginium=12 等）与 EffectReferenceValues（敲定的全部效果基准）；
   仅联合优化 5 条资源回合转化曲线（3 控制点平滑插值，15 维）+ AR1 留牌缩放（1 维）+ 24 维二/三层空间与动态姿态参数（共 40 维）。
2. 每局全新随机种子（无复用、不跟基线同种子对照）：
   - 采用 4 席全候选独立随机种子自对弈（benchmark），每局使用系统真随机抽取的全局不重复种子，彻底消除固定种子过拟合与基线投机。
3. 全局多峰搜索（--strategy multipeak）：
   - 阶段 1：7 组跨低谷差异化原型（含消融 A 组高分等效山头、物理单调重建房山头、极简/极速/区控/经济/连招山头）+ Maximin LHS 全空间撒点；
   - 阶段 2：按归一化距离去重（Niching）挑选不同盆地的 Top-K 山头，以 2 倍全新随机种子精评；
   - 阶段 3：Top-3 山头并发 DE 差分变异、跨山头重组与局部高斯精修（每轮每局均抽全新随机种子）；
   - 阶段 4：对最终优胜者跑 32 题 Quiz 门禁 + 4 模式全新随机种子大样本独立盲测。
4. 礼貌弹性资源调度：
   - 所有子进程带 nice -n 12，单局粒度的全局调度队列每秒读取 /proc/loadavg，动态避让其他用户负载（自动限制并发上限并保留充裕余核）。
"""
from __future__ import annotations

import argparse
import json
import math
import os
import random
import subprocess
import time
from pathlib import Path
from typing import Any

def _curve8_specs(prefix: str, defaults: list[float], lo: float, hi: float, sigma: float) -> list[tuple[str, float, float, float, float]]:
    assert len(defaults) == 8, f"{prefix} defaults must have 8 rounds"
    return [(f"{prefix}_r{r}", defaults[r - 1], lo, hi, sigma) for r in range(1, 9)]


def _extract_curve8(vec: dict[str, float], prefix: str) -> list[float]:
    return [round(float(vec[f"{prefix}_r{r}"]), 4) for r in range(1, 9)]


def _curve8_override(prefix: str, values: list[float]) -> dict[str, float]:
    assert len(values) == 8, f"{prefix} override must have 8 values"
    return {f"{prefix}_r{r}": values[r - 1] for r in range(1, 9)}


# (key, default_val, lo, hi, step_sigma)
PARAM_SPECS: list[tuple[str, float, float, float, float]] = [
    # --- A. 5 条资源 8 回合独立曲线 (宽范围 [-1.00, +2.50]：无插值、无 R8 人为顶盖约束；Score 恒为 0.00 锁定不动) ---
    *_curve8_specs("gold",  [0.250, 0.367, 0.483, 0.600, 0.388, 0.175, -0.037, -0.250], -1.00, 2.50, 0.22),
    *_curve8_specs("ori",   [0.046, -0.070, -0.185, -0.300, -0.360, -0.420, -0.480, -0.540], -1.00, 2.50, 0.22),
    *_curve8_specs("shard", [0.150, 0.237, 0.324, 0.410, 0.283, 0.155, 0.028, -0.100], -1.00, 2.50, 0.24),
    *_curve8_specs("iron",  [-0.200, -0.167, -0.133, -0.100, -0.062, -0.025, 0.013, 0.050], -1.00, 2.50, 0.22),
    *_curve8_specs("pure",  [0.920, 0.780, 0.640, 0.500, 0.438, 0.375, 0.312, 0.250], -1.00, 2.50, 0.24),
    # --- B. 共享二/三层参数（宽范围） ---
    ("ar1_hold_scale", 0.60, 0.00, 3.00, 0.35),
    ("opp_harm",       0.37, 0.00, 1.00, 0.14),
    ("region_early",   0.25, 0.00, 1.20, 0.16),
    ("region_abandon", 2.4113, 0.50, 10.00, 1.10),
    ("region_safe",    3.70, 0.50, 10.00, 1.10),
    # --- C. RedZone 姿态叠加（宽范围） ---
    ("rz_opp_cost",      1.45,   0.20,  3.00, 0.30),
    ("rz_approach",      9.20,  -5.00, 32.00, 3.50),
    ("rz_entry",        12.13,  -5.00, 36.00, 4.00),
    ("rz_move_base",     1.9996,-8.00, 24.00, 3.00),
    ("rz_unrev_scale",   1.10,   0.00,  3.50, 0.35),
    ("rz_harvest_scale", 0.70,   0.00,  3.00, 0.30),
    ("rz_region_scale",  0.68,   0.00,  3.50, 0.35),
    ("rz_style_gap",     0.9724, 0.00,  4.00, 0.40),
    ("rz_build_prog",   13.67,  -4.00, 30.00, 3.50),
    ("rz_special_scale", 1.08,   0.10,  3.00, 0.30),
    # --- D. Camp 姿态叠加（宽范围） ---
    ("cp_opp_cost",      0.84,   0.20,  3.00, 0.30),
    ("cp_approach",      0.90,  -5.00, 24.00, 3.00),
    ("cp_entry",         3.10,  -5.00, 28.00, 3.20),
    ("cp_move_base",     4.25,  -8.00, 24.00, 3.00),
    ("cp_unrev_scale",   1.3380, 0.00,  3.50, 0.35),
    ("cp_harvest_scale", 0.49,   0.00,  3.00, 0.30),
    ("cp_region_scale",  1.1340, 0.00,  3.50, 0.35),
    ("cp_style_gap",     1.89,   0.00,  4.00, 0.40),
    ("cp_build_prog",    4.75,  -4.00, 30.00, 3.50),
    ("cp_special_scale", 1.2065, 0.10,  3.00, 0.30),
]

SPEC_MAP: dict[str, tuple[float, float, float, float]] = {
    k: (d, lo, hi, s) for k, d, lo, hi, s in PARAM_SPECS
}

# 按耗时从慢到快排列，最大化弹性并发利用率
MODES_SLOW_FIRST: list[str] = ["entrepreneur", "standard", "enterprise", "core"]
MODES_REPORT_ORDER: list[str] = ["core", "enterprise", "standard", "entrepreneur"]


def default_vec() -> dict[str, float]:
    return {k: d for k, d, _, _, _ in PARAM_SPECS}


def clamp_and_enforce(vec: dict[str, float]) -> dict[str, float]:
    out: dict[str, float] = {}
    for k, d, lo, hi, _ in PARAM_SPECS:
        v = float(vec.get(k, d))
        out[k] = round(max(lo, min(hi, v)), 4)
    return out


def normalized_distance(a: dict[str, float], b: dict[str, float]) -> float:
    s = 0.0
    for k, _, lo, hi, _ in PARAM_SPECS:
        span = max(1e-9, hi - lo)
        diff = (a[k] - b[k]) / span
        s += diff * diff
    return math.sqrt(s / len(PARAM_SPECS))


def build_diverse_prototypes() -> list[tuple[str, dict[str, float]]]:
    """7 组刻意跨越低谷的差异化战略原型，覆盖截然不同的决策与曲线盆地。"""
    base = default_vec()

    def make(overrides: dict[str, float]) -> dict[str, float]:
        v = dict(base)
        v.update(overrides)
        return clamp_and_enforce(v)

    return [
        (
            "proto_v4_winner",
            make({}),
        ),
        (
            "proto_v3_anchor",
            make({
                **_curve8_override("gold",  [0.306, 0.376, 0.447, 0.517, 0.325, 0.134, -0.058, -0.250]),
                **_curve8_override("ori",   [-0.180, -0.298, -0.415, -0.533, -0.450, -0.368, -0.285, -0.202]),
                **_curve8_override("shard", [0.155, 0.234, 0.313, 0.392, 0.158, -0.077, -0.311, -0.545]),
                **_curve8_override("iron",  [-0.337, -0.246, -0.156, -0.065, -0.207, -0.349, -0.490, -0.632]),
                **_curve8_override("pure",  [0.675, 0.673, 0.672, 0.670, 0.518, 0.365, 0.213, 0.060]),
                "ar1_hold_scale": 1.15, "region_abandon": 2.95,
                "rz_move_base": 1.82, "rz_style_gap": 1.12,
                "cp_unrev_scale": 1.41, "cp_region_scale": 1.15, "cp_special_scale": 1.27,
            }),
        ),
        (
            "proto_monotone_rebalanced",
            make({
                # 物理单调衰减 8 回合曲线 + 匹配抬高建房/样式权重与至纯采矿激励
                **_curve8_override("gold",  [0.30, 0.25, 0.20, 0.15, -0.04, -0.23, -0.45, -0.80]),
                **_curve8_override("ori",   [0.00, -0.09, -0.19, -0.28, -0.36, -0.44, -0.52, -0.56]),
                **_curve8_override("shard", [0.25, 0.22, 0.18, 0.15, 0.01, -0.14, -0.32, -0.50]),
                **_curve8_override("iron",  [-0.05, -0.07, -0.10, -0.12, -0.18, -0.26, -0.38, -0.50]),
                **_curve8_override("pure",  [0.78, 0.67, 0.56, 0.45, 0.34, 0.22, 0.11, 0.00]),
                "ar1_hold_scale": 0.45,
                "rz_build_prog": 9.0, "rz_style_gap": 1.55,
                "cp_build_prog": 12.0, "cp_style_gap": 1.75,
            }),
        ),
        (
            "proto_minimal_clean",
            make({
                # 极简低人为偏置：靠 8 回合曲线与第一/三层主导
                **_curve8_override("gold",  [0.18, 0.14, 0.09, 0.05, -0.10, -0.25, -0.45, -0.75]),
                **_curve8_override("ori",   [-0.05, -0.12, -0.18, -0.25, -0.33, -0.42, -0.50, -0.56]),
                **_curve8_override("shard", [0.20, 0.17, 0.13, 0.10, -0.04, -0.18, -0.34, -0.50]),
                **_curve8_override("iron",  [-0.08, -0.10, -0.13, -0.15, -0.22, -0.30, -0.40, -0.50]),
                **_curve8_override("pure",  [0.55, 0.47, 0.38, 0.30, 0.22, 0.15, 0.08, 0.00]),
                "ar1_hold_scale": 0.30,
                "opp_harm": 0.22,
                "rz_opp_cost": 1.02, "rz_approach": 5.0, "rz_entry": 6.5, "rz_move_base": 2.5,
                "rz_unrev_scale": 1.05, "rz_harvest_scale": 0.90, "rz_region_scale": 0.90,
                "rz_style_gap": 1.10, "rz_build_prog": 4.0, "rz_special_scale": 1.00,
                "cp_opp_cost": 1.12, "cp_approach": 1.5, "cp_entry": 1.0, "cp_move_base": 0.5,
                "cp_unrev_scale": 0.95, "cp_harvest_scale": 0.85, "cp_region_scale": 0.85,
                "cp_style_gap": 1.15, "cp_build_prog": 5.0, "cp_special_scale": 1.00,
            }),
        ),
        (
            "proto_hyper_tempo",
            make({
                # 极速开图红区 + 强采矿激励 + 低行动机会成本
                **_curve8_override("gold",  [0.35, 0.33, 0.32, 0.30, 0.12, -0.08, -0.32, -0.65]),
                **_curve8_override("shard", [0.10, 0.15, 0.20, 0.25, 0.15, 0.00, -0.25, -0.50]),
                **_curve8_override("pure",  [1.05, 0.92, 0.78, 0.65, 0.50, 0.34, 0.17, 0.00]),
                "ar1_hold_scale": 0.20,
                "opp_harm": 0.18, "region_early": 0.20,
                "rz_opp_cost": 0.85, "rz_approach": 16.5, "rz_entry": 20.0, "rz_move_base": 13.0,
                "rz_unrev_scale": 1.70, "rz_harvest_scale": 0.95, "rz_region_scale": 0.78,
                "rz_style_gap": 1.15, "rz_build_prog": 5.0, "rz_special_scale": 1.22,
                "cp_opp_cost": 0.98, "cp_approach": 5.5, "cp_entry": 4.5, "cp_move_base": 3.0,
                "cp_unrev_scale": 1.20, "cp_build_prog": 6.5, "cp_special_scale": 1.18,
            }),
        ),
        (
            "proto_control_bully",
            make({
                # 高对抗压制 + 深度区控 + 中高留牌等待反制
                **_curve8_override("gold", [0.20, 0.25, 0.30, 0.35, 0.18, -0.02, -0.28, -0.65]),
                **_curve8_override("pure", [0.75, 0.65, 0.55, 0.45, 0.34, 0.23, 0.12, 0.00]),
                "ar1_hold_scale": 1.05,
                "opp_harm": 0.46, "region_early": 0.52, "region_abandon": 4.8, "region_safe": 4.0,
                "rz_opp_cost": 1.10, "rz_region_scale": 1.45, "rz_approach": 9.5, "rz_entry": 12.0,
                "rz_move_base": 6.0, "rz_build_prog": 6.0,
                "cp_opp_cost": 1.25, "cp_region_scale": 1.38, "cp_harvest_scale": 0.80,
                "cp_style_gap": 1.30, "cp_build_prog": 8.0,
            }),
        ),
        (
            "proto_builder_economy",
            make({
                # 重经济转化 + 猛建房凑样式 + 终局回归理论边界
                **_curve8_override("gold",  [0.35, 0.38, 0.42, 0.45, 0.26, 0.05, -0.28, -0.70]),
                **_curve8_override("ori",   [-0.15, -0.22, -0.28, -0.35, -0.41, -0.47, -0.52, -0.56]),
                **_curve8_override("shard", [0.05, 0.07, 0.10, 0.12, 0.05, -0.08, -0.28, -0.50]),
                **_curve8_override("iron",  [-0.15, -0.12, -0.08, -0.05, 0.02, -0.05, -0.28, -0.50]),
                **_curve8_override("pure",  [0.85, 0.73, 0.62, 0.50, 0.38, 0.25, 0.12, 0.00]),
                "ar1_hold_scale": 0.40,
                "opp_harm": 0.16, "region_early": 0.22, "region_abandon": 2.2, "region_safe": 1.8,
                "rz_opp_cost": 1.32, "rz_approach": 7.5, "rz_entry": 9.5, "rz_move_base": 4.0,
                "rz_harvest_scale": 1.18, "rz_style_gap": 1.75, "rz_build_prog": 10.5,
                "cp_opp_cost": 1.48, "cp_approach": 2.0, "cp_entry": 1.5, "cp_move_base": 0.0,
                "cp_harvest_scale": 1.15, "cp_style_gap": 1.90, "cp_build_prog": 13.5,
            }),
        ),
        (
            "proto_special_combo",
            make({
                # 高特殊行动/企业特效/企业家循环 + 中性行动成本
                **_curve8_override("gold", [0.28, 0.33, 0.37, 0.42, 0.24, 0.04, -0.28, -0.70]),
                **_curve8_override("pure", [0.88, 0.75, 0.61, 0.48, 0.36, 0.24, 0.12, 0.00]),
                "ar1_hold_scale": 0.85,
                "opp_harm": 0.28, "region_early": 0.35,
                "rz_opp_cost": 0.92, "rz_special_scale": 1.34, "rz_unrev_scale": 1.55,
                "rz_harvest_scale": 1.05, "rz_style_gap": 1.48, "rz_build_prog": 7.5,
                "cp_opp_cost": 1.05, "cp_special_scale": 1.28, "cp_unrev_scale": 1.25,
                "cp_harvest_scale": 0.95, "cp_style_gap": 1.58, "cp_build_prog": 9.0,
            }),
        ),
    ]


def generate_maximin_lhs(
    n_samples: int,
    rng: random.Random,
    existing: list[dict[str, float]],
    trials: int = 40,
) -> list[dict[str, float]]:
    best_set: list[dict[str, float]] = []
    best_min_dist = -1.0
    for _ in range(trials):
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
    version_tag: str = "track_b_v3",
    base_profile_override: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """锁定第一层静态 ReferencePrices 与 EffectReferenceValues，仅覆写 5 条资源回合曲线 + 二/三层参数。"""
    vp: dict[str, Any] = {
        "ProfileVersion": f"yc.value_profile.hard_auto.{version_tag}",
        "OpponentHarmWeight": round(vec["opp_harm"], 4),
        "RegionEarlyWeight": round(vec["region_early"], 4),
        "RegionAbandonDeficit": round(vec["region_abandon"], 4),
        "RegionSafeLead": round(vec["region_safe"], 4),
        "Ar1CharacterHoldThresholdScale": round(vec["ar1_hold_scale"], 4),
        "RoundConversionCurves": {
            "GoldVoucher":    _extract_curve8(vec, "gold"),
            "Originium":      _extract_curve8(vec, "ori"),
            "OriginiumShard": _extract_curve8(vec, "shard"),
            "Iron":           _extract_curve8(vec, "iron"),
            "PureOriginium":  _extract_curve8(vec, "pure"),
            "Score":          [0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0],
        },
    }
    if base_profile_override:
        for k in ("ReferencePrices", "EffectReferenceValues", "SpecialMarkerValues"):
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
            "EnableEndgameRoundingEval": False,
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


def run_quiz_gate(sim_cmd: list[str], cfg_path: Path, env: dict[str, str], cwd: str) -> tuple[bool, int, int]:
    proc = subprocess.run(
        [*sim_cmd, "quiz", "--policy", "hard_auto", "--policy-config", str(cfg_path)],
        capture_output=True, text=True, check=False, env=env, cwd=cwd,
    )
    try:
        d = json.loads(proc.stdout)
        passed = int(d.get("Passed", 0))
        total = int(d.get("Total", 32))
        return passed == total and total > 0, passed, total
    except Exception:
        return False, 0, 32


class FreshSeedGenerator:
    """保证全训练过程每一局都抽取独立且永不重复的随机种子（不复用、不跟基线绑死同种子）。"""
    def __init__(self, used: list[int] | None = None):
        self.sys_rng = random.SystemRandom()
        self.used: set[int] = set(used or [])
        self.used.add(840101)  # 避开历史已知故障种子

    def draw(self, count: int) -> list[int]:
        out: list[int] = []
        while len(out) < count:
            s = self.sys_rng.randint(100000, 9999999)
            if s not in self.used:
                self.used.add(s)
                out.append(s)
        return out


def get_elastic_target_slots(running_ours: int, max_cores: int, min_cores: int, headroom: int) -> int:
    """礼貌弹性调度：实时读取 1 分钟负载，自动给其他用户让核，绝不打满服务器。"""
    try:
        load1 = float(open("/proc/loadavg").read().split()[0])
    except Exception:
        load1 = float(running_ours)
    total_cpus = os.cpu_count() or 56
    other_load = max(0.0, load1 - running_ours)
    budget = int(total_cpus - headroom - other_load)
    return max(min_cores, min(max_cores, budget))


def run_elastic_selfplay_batch(
    sim_cmd: list[str],
    stage_name: str,
    cands: list[tuple[str, dict[str, float]]],
    games_per_mode: int,
    seed_gen: FreshSeedGenerator,
    out_dir: Path,
    base_profile_override: dict[str, Any] | None,
    env: dict[str, str],
    cwd: str,
    max_cores: int,
    min_cores: int,
    headroom: int,
) -> list[dict[str, Any]]:
    """把本阶段全部候选×4模式×独立随机种子拆成单局任务，由唯一弹性调度器统一派发执行。"""
    stage_dir = out_dir / stage_name
    stage_dir.mkdir(parents=True, exist_ok=True)

    # 1. 为每个候选写配置，并为每候选×每模式×每局分配独立不重复的随机种子
    cand_meta: dict[str, dict[str, Any]] = {}
    job_queue: list[tuple[str, str, int, Path, Path]] = []
    for name, vec in cands:
        cfg_path = stage_dir / f"cfg_{name}.json"
        cfg_path.write_text(
            json.dumps(build_bundle(vec, f"{stage_name}_{name}", base_profile_override), ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        mode_seeds: dict[str, list[int]] = {}
        for m in MODES_SLOW_FIRST:
            mode_seeds[m] = seed_gen.draw(games_per_mode)
        cand_meta[name] = {"vec": vec, "cfg_path": cfg_path, "mode_seeds": mode_seeds, "results": {m: [] for m in MODES_REPORT_ORDER}}

    # 按模式从慢到快（entrepreneur -> standard -> enterprise -> core）交错排入队列，缩短长尾
    for m in MODES_SLOW_FIRST:
        for gi in range(games_per_mode):
            for name, _ in cands:
                seed = cand_meta[name]["mode_seeds"][m][gi]
                out_json = stage_dir / f"res_{name}_{m}_{seed}.json"
                job_queue.append((name, m, seed, cand_meta[name]["cfg_path"], out_json))

    t0 = time.time()
    total_jobs = len(job_queue)
    pending = list(job_queue)
    running: list[tuple[subprocess.Popen[Any], str, str, int, Path, float, Any]] = []
    done_jobs = 0
    print(f"[{stage_name}] Elastic self-play batch: {len(cands)} cands x 4 modes x {games_per_mode} fresh seeds = {total_jobs} games (max_cores={max_cores}, headroom={headroom})", flush=True)

    while pending or running:
        still = []
        for item in running:
            proc, name, mode, seed, out_json, st, log_fh = item
            rc = proc.poll()
            if rc is None:
                still.append(item)
            else:
                log_fh.close()
                done_jobs += 1
                dt = time.time() - st
                ok = False
                avg_sc = 0.0
                win_sc = 0.0
                fac = 0.0
                pure = 0.0
                if rc == 0 and out_json.exists():
                    try:
                        d = json.loads(out_json.read_text(encoding="utf-8"))
                        if d.get("Succeeded", 0) >= 1:
                            ok = True
                            avg_sc = float(d.get("AllSeatAvgScore", 0.0))
                            win_sc = float(d.get("WinnerAvgScore", 0.0))
                            fac = float(d.get("BoardAvg", {}).get("FacilitiesBuilt", 0.0))
                            pure = float(d.get("BoardAvg", {}).get("PureOriginium", 0.0))
                    except Exception:
                        ok = False
                cand_meta[name]["results"][mode].append({
                    "seed": seed, "ok": ok, "avg_score": avg_sc, "win_score": win_sc, "fac": fac, "pure": pure, "dt": round(dt, 1)
                })
                if done_jobs % max(1, min(8, total_jobs)) == 0 or done_jobs == total_jobs or not ok:
                    slots = get_elastic_target_slots(len(still), max_cores, min_cores, headroom)
                    print(f"  [{stage_name} {done_jobs:3d}/{total_jobs}] {name[:18]:18s} {mode:12s} s={seed} {'OK' if ok else 'FAIL'} avg={avg_sc:.2f} ({dt:.0f}s | elapsed {time.time()-t0:.0f}s | slots={slots})", flush=True)
        running = still

        target_slots = get_elastic_target_slots(len(running), max_cores, min_cores, headroom)
        while pending and len(running) < target_slots:
            name, mode, seed, cfg_path, out_json = pending.pop(0)
            log_fh = open(str(out_json).replace(".json", ".log"), "w", encoding="utf-8")
            cmd = [
                "nice", "-n", "12",
                *sim_cmd,
                "benchmark",
                "--mode", mode,
                "--players", "4",
                "--policy", "hard_auto",
                "--policy-config", str(cfg_path),
                "--seeds", str(seed),
                "--parallel", "1",
                "--in-process",
                "--out", str(out_json),
            ]
            proc = subprocess.Popen(cmd, cwd=cwd, env=env, stdout=log_fh, stderr=subprocess.STDOUT)
            running.append((proc, name, mode, seed, out_json, time.time(), log_fh))
            time.sleep(0.15)
        if running:
            time.sleep(1.0)

    # 2. 聚合每个候选的 4 模式指标
    records: list[dict[str, Any]] = []
    batch_dt = round(time.time() - t0, 1)
    for name, _ in cands:
        meta = cand_meta[name]
        by_mode: dict[str, Any] = {}
        mode_avgs: list[float] = []
        mode_wins: list[float] = []
        ok_total = 0
        tot_total = 0
        for m in MODES_REPORT_ORDER:
            rows = meta["results"][m]
            ok_rows = [r for r in rows if r["ok"]]
            ok_total += len(ok_rows)
            tot_total += len(rows)
            m_avg = sum(r["avg_score"] for r in ok_rows) / len(ok_rows) if ok_rows else 0.0
            m_win = sum(r["win_score"] for r in ok_rows) / len(ok_rows) if ok_rows else 0.0
            m_fac = sum(r["fac"] for r in ok_rows) / len(ok_rows) if ok_rows else 0.0
            m_pure = sum(r["pure"] for r in ok_rows) / len(ok_rows) if ok_rows else 0.0
            if ok_rows:
                mode_avgs.append(m_avg)
                mode_wins.append(m_win)
            by_mode[m] = {
                "ok": len(ok_rows),
                "tot": len(rows),
                "avg_score": round(m_avg, 2),
                "win_score": round(m_win, 2),
                "fac": round(m_fac, 2),
                "pure": round(m_pure, 2),
                "seeds": [r["seed"] for r in rows],
            }
        avg_4m = sum(mode_avgs) / max(1, len(mode_avgs))
        win_4m = sum(mode_wins) / max(1, len(mode_wins))
        comp = ok_total / max(1, tot_total)
        # 适应度 = 4模式均分 + 0.15*胜者均分（奖励打高上限）- 掉局惩罚（严禁靠掉局虚高）
        penalty = max(0.0, 0.90 - comp) * 18.0
        fitness = avg_4m + 0.15 * (win_4m - avg_4m) - penalty
        ev = {
            "fitness": round(fitness, 4),
            "avg_score_4m": round(avg_4m, 2),
            "win_score_4m": round(win_4m, 2),
            "ok_matches": ok_total,
            "total_matches": tot_total,
            "by_mode": by_mode,
        }
        print(f"  => [{stage_name}] {name:26s} | fit={ev['fitness']:.3f} avg4m={ev['avg_score_4m']:.2f} win4m={ev['win_score_4m']:.2f} ok={ok_total}/{tot_total} | core={by_mode.get('core', {}).get('avg_score', 0.0):.1f} ent={by_mode.get('enterprise', {}).get('avg_score', 0.0):.1f} std={by_mode.get('standard', {}).get('avg_score', 0.0):.1f} epr={by_mode.get('entrepreneur', {}).get('avg_score', 0.0):.1f}", flush=True)
        records.append({
            "stage": stage_name,
            "name": name,
            "elapsed_s": batch_dt,
            "eval": ev,
            "vec": meta["vec"],
            "cfg_path": str(meta["cfg_path"]),
        })
    return records


def select_diverse_elites(records: list[dict[str, Any]], k: int, min_dist: float = 0.20) -> list[dict[str, Any]]:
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
    best_record: dict[str, Any] | None,
    blind_record: dict[str, Any] | None,
    quiz_res: tuple[bool, int, int] | None,
) -> None:
    lines: list[str] = [
        "# Track B v3 弹性多峰全局寻优报告（独立随机种子自对弈）",
        "",
        "- **第一层冻结约束**：`Score = 12.0`、`PureOriginium = 12.0`、`Gold=1/Ori=3/Shard=3/Iron=4` 及全部敲定效果参考值锁定不变。",
        "- **种子策略**：全流程每一局独立抽取全局不重复真随机种子，无固定种子复测、无基线同种子对照。",
        "",
        "## 一、最终优胜配置与独立随机盲测",
    ]
    if best_record:
        ev = best_record["eval"]
        lines.append(f"- **优胜候选**：`{best_record['name']}`（来源：`{best_record.get('stage', '?')}`）")
        lines.append(f"- **训练精评**：fit=`{ev['fitness']:.3f}` | 4模式均分=`{ev['avg_score_4m']:.2f}` | 胜者均分=`{ev['win_score_4m']:.2f}` | 完成=`{ev['ok_matches']}/{ev['total_matches']}`")
    if quiz_res is not None:
        lines.append(f"- **32 题 Quiz 门禁**：`{quiz_res[1]}/{quiz_res[2]}`（{'PASS' if quiz_res[0] else 'FAIL'}）")
    if blind_record is not None:
        be = blind_record["eval"]
        lines.append(f"- **独立随机盲测**：fit=`{be['fitness']:.3f}` | 4模式均分=`{be['avg_score_4m']:.2f}` | 胜者均分=`{be['win_score_4m']:.2f}` | 完成=`{be['ok_matches']}/{be['total_matches']}`")
        lines.extend(["", "| 模式 | 完成 | 席位均分 | 胜者均分 | 均建房 | 均至纯 |", "|---|---:|---:|---:|---:|---:|"])
        for m in MODES_REPORT_ORDER:
            md = be["by_mode"][m]
            lines.append(f"| `{m}` | {md['ok']}/{md['tot']} | {md['avg_score']:.2f} | {md['win_score']:.2f} | {md['fac']:.2f} | {md['pure']:.2f} |")

    def append_table(title: str, recs: list[dict[str, Any]]) -> None:
        if not recs:
            return
        lines.extend(["", f"## {title}", "", "| 候选名 | Fit | 4模式均分 | 胜者均分 | core | ent | std | epr | 完成 | 距默认距离 |", "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|"])
        dvec = default_vec()
        for r in sorted(recs, key=lambda x: x["eval"]["fitness"], reverse=True):
            e = r["eval"]
            bm = e["by_mode"]
            dist = normalized_distance(r["vec"], dvec)
            lines.append(
                f"| `{r['name']}` | {e['fitness']:.3f} | **{e['avg_score_4m']:.2f}** | {e['win_score_4m']:.2f} | "
                f"{bm.get('core', {}).get('avg_score', 0.0):.1f} | {bm.get('enterprise', {}).get('avg_score', 0.0):.1f} | {bm.get('standard', {}).get('avg_score', 0.0):.1f} | {bm.get('entrepreneur', {}).get('avg_score', 0.0):.1f} | "
                f"{e['ok_matches']}/{e['total_matches']} | {dist:.3f} |"
            )

    append_table("二、阶段 1：全局宽网探索（7 差异化原型 + Maximin LHS）", stage1_records)
    append_table("三、阶段 2：多山头精英双倍随机种子精评", stage2_records)
    append_table("四、阶段 3：多山头 DE 差分演化与局部精修", stage3_records)

    if best_record:
        bundle = build_bundle(best_record["vec"], "winner")
        curves = bundle["ValueProfile"]["RoundConversionCurves"]
        lines.extend(["", "## 五、优胜配置 5 条资源转化曲线（锁定 Score=12, Pure=12）", "", "| 资产 | R1 | R2 | R3 | R4 | R5 | R6 | R7 | R8 |", "|---|---:|---:|---:|---:|---:|---:|---:|---:|"])
        for k in ("GoldVoucher", "Originium", "OriginiumShard", "Iron", "PureOriginium", "Score"):
            vals = " | ".join(f"{x:+.3f}" for x in curves[k])
            lines.append(f"| `{k}` | {vals} |")

        dvec = default_vec()
        lines.extend(["", "## 六、优胜配置二/三层关键参数", "", "| 参数 | 默认值 | 优胜值 | 变化 |", "|---|---:|---:|---:|"])
        for k, d, _, _, _ in PARAM_SPECS:
            if any(k == f"{p}_r{r}" for p in ("gold", "ori", "shard", "iron", "pure") for r in range(1, 9)):
                continue
            nv = best_record["vec"][k]
            lines.append(f"| `{k}` | {d:.4f} | {nv:.4f} | {nv - d:+.4f} |")

    (out_dir / "multipeak_report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser(description="Track B v3：弹性多峰全局寻优（每局全新随机种子，锁定第一层静态基准）")
    parser.add_argument("--sim-exe", required=True)
    parser.add_argument("--dotnet-exe", default="dotnet")
    parser.add_argument("--base-profile-override", default="")
    parser.add_argument("--max-cores", type=int, default=28, help="弹性调度最大占用核数上限（默认 28，对 56 核服务器留足余量）")
    parser.add_argument("--min-cores", type=int, default=4, help="服务器极忙时的最低保底并发")
    parser.add_argument("--headroom", type=int, default=16, help="始终给其他同事预留的空闲核数")
    parser.add_argument("--lhs-samples", type=int, default=9, help="阶段 1 LHS 撒点数（另加 7 个差异化原型）")
    parser.add_argument("--top-peaks", type=int, default=5, help="阶段 2 保留的不同山头数")
    parser.add_argument("--s1-games", type=int, default=2, help="阶段 1 每模式独立随机局数（2=8 局/候选）")
    parser.add_argument("--s2-games", type=int, default=4, help="阶段 2 每模式独立随机局数（4=16 局/候选）")
    parser.add_argument("--s3-games", type=int, default=4, help="阶段 3 每模式独立随机局数（4=16 局/候选）")
    parser.add_argument("--blind-games", type=int, default=8, help="阶段 4 最终盲测每模式独立随机局数（8=32 局）")
    parser.add_argument("--iters", type=int, default=4, help="阶段 3 多岛演化轮数")
    parser.add_argument("--modes", default="core,enterprise,standard,entrepreneur", help="逗号分隔的训练模式子集（默认全 4 模式；可指定 standard 或 entrepreneur 做单环境专项探测）")
    parser.add_argument("--resume", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--out-dir", required=True)
    parser.add_argument("--cwd", default="/ext/wang_zilong/NoMadCity")
    parser.add_argument("--seed", type=int, default=20261207)
    args = parser.parse_args()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    global MODES_SLOW_FIRST, MODES_REPORT_ORDER
    req_modes = [m.strip() for m in args.modes.split(",") if m.strip()]
    slow_order = ["entrepreneur", "standard", "enterprise", "core"]
    rep_order = ["core", "enterprise", "standard", "entrepreneur"]
    MODES_SLOW_FIRST = [m for m in slow_order if m in req_modes] or list(slow_order)
    MODES_REPORT_ORDER = [m for m in rep_order if m in req_modes] or list(rep_order)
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

    protos = build_diverse_prototypes()
    lhs_vecs = generate_maximin_lhs(args.lhs_samples, rng, [default_vec()] + [v for _, v in protos])
    stage1_cands: list[tuple[str, dict[str, float]]] = list(protos) + [
        (f"lhs_{i + 1:02d}", v) for i, v in enumerate(lhs_vecs)
    ]

    if args.dry_run:
        dvec = default_vec()
        print(f"[DRY-RUN] {len(stage1_cands)} Stage-1 candidates (7 prototypes + {args.lhs_samples} Maximin LHS, {len(PARAM_SPECS)} dims):")
        for name, vec in stage1_cands:
            print(f"  {name:26s} dist={normalized_distance(vec, dvec):.3f} | pure_r1={vec['pure_r1']:.2f} gold_r4={vec['gold_r4']:+.2f} shard_r1={vec['shard_r1']:+.2f} ar1_hold={vec['ar1_hold_scale']:.2f}")
        return

    cache_path = out_dir / "multipeak_state.json"
    state: dict[str, Any] = {"stage1": [], "stage2": [], "stage3": [], "used_seeds": []}
    if args.resume and cache_path.exists():
        state = json.loads(cache_path.read_text(encoding="utf-8"))
        print(f"[RESUME] Loaded state: s1={len(state['stage1'])}, s2={len(state['stage2'])}, s3={len(state['stage3'])}, used_seeds={len(state.get('used_seeds', []))}", flush=True)

    seed_gen = FreshSeedGenerator(state.get("used_seeds"))

    def save_state() -> None:
        state["used_seeds"] = sorted(seed_gen.used)
        cache_path.write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding="utf-8")

    # ---- Stage 1: Global Exploration ----
    done_s1 = {r["name"] for r in state["stage1"]}
    todo_s1 = [(n, v) for n, v in stage1_cands if n not in done_s1]
    if todo_s1:
        recs = run_elastic_selfplay_batch(
            sim_cmd, "stage1", todo_s1, args.s1_games, seed_gen, out_dir,
            base_profile_override, env, args.cwd, args.max_cores, args.min_cores, args.headroom,
        )
        state["stage1"].extend(recs)
        save_state()
    write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], None, None, None)

    # ---- Stage 2: Diverse Multi-Peak Verification ----
    elites_s1 = select_diverse_elites(state["stage1"], k=args.top_peaks, min_dist=0.18)
    print("\n[STAGE 2] Diverse basins selected for 2x fresh-seed verification:", [e["name"] for e in elites_s1], flush=True)
    done_s2 = {r["name"] for r in state["stage2"]}
    todo_s2 = [(e["name"], e["vec"]) for e in elites_s1 if e["name"] not in done_s2]
    if todo_s2:
        recs = run_elastic_selfplay_batch(
            sim_cmd, "stage2", todo_s2, args.s2_games, seed_gen, out_dir,
            base_profile_override, env, args.cwd, args.max_cores, args.min_cores, args.headroom,
        )
        state["stage2"].extend(recs)
        save_state()

    islands = select_diverse_elites(state["stage2"], k=min(3, len(state["stage2"])), min_dist=0.16)
    island_pool = [{"name": e["name"], "vec": dict(e["vec"]), "fitness": e["eval"]["fitness"], "rec": e} for e in islands]
    print("\n[STAGE 3] Active islands:", [(x["name"], x["fitness"]) for x in island_pool], flush=True)
    if island_pool:
        (out_dir / "best_bundle.json").write_text(
            json.dumps(build_bundle(island_pool[0]["vec"], "stage2_best", base_profile_override), ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], island_pool[0]["rec"], None, None)

    # ---- Stage 3: Multi-Island DE + Crossover + Local Gaussian Refinement ----
    for rd in range(1, args.iters + 1):
        round_cands: list[tuple[str, dict[str, float]]] = []
        scale = 0.85 if rd <= max(2, args.iters // 2) else 0.45
        for idx, isl in enumerate(island_pool):
            cname = f"r{rd}_isl{idx + 1}_{isl['name'][:10]}"
            if len(island_pool) >= 2 and (rd + idx) % 2 == 1:
                others = [x["vec"] for j, x in enumerate(island_pool) if j != idx]
                pa = rng.choice(others)
                pb = default_vec() if len(others) < 2 else others[-1]
                vec = de_crossover_vec(isl["vec"], pa, pb, rng, f_weight=0.60 * scale, cr=0.45, jitter=0.25 * scale)
                cname += "_de"
            else:
                vec = mutate_vec(isl["vec"], rng, scale=scale, k_dims=8 if rd <= 2 else 5)
                cname += "_mut"
            round_cands.append((cname, vec))

        done_s3 = {r["name"] for r in state["stage3"]}
        todo_s3 = [(n, v) for n, v in round_cands if n not in done_s3]
        if todo_s3:
            new_recs = run_elastic_selfplay_batch(
                sim_cmd, f"stage3_r{rd}", todo_s3, args.s3_games, seed_gen, out_dir,
                base_profile_override, env, args.cwd, args.max_cores, args.min_cores, args.headroom,
            )
            state["stage3"].extend(new_recs)
            save_state()
            for idx, isl in enumerate(island_pool):
                prefix = f"r{rd}_isl{idx + 1}_"
                matched = [r for r in new_recs if r["name"].startswith(prefix)]
                if matched:
                    r = matched[0]
                    if r["eval"]["ok_matches"] >= int(r["eval"]["total_matches"] * 0.80) and r["eval"]["fitness"] > isl["fitness"] + 0.15:
                        print(f"  [ISLAND {idx + 1} IMPROVED] {isl['fitness']:.3f} -> {r['eval']['fitness']:.3f} ({r['name']})", flush=True)
                        isl["vec"] = dict(r["vec"])
                        isl["fitness"] = r["eval"]["fitness"]
                        isl["rec"] = r
            best_so_far = max(island_pool, key=lambda x: x["fitness"])["rec"]
            (out_dir / "best_bundle.json").write_text(
                json.dumps(build_bundle(best_so_far["vec"], f"multipeak_best_r{rd}", base_profile_override), ensure_ascii=False, indent=2),
                encoding="utf-8",
            )
            write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], best_so_far, None, None)

    # ---- Stage 4: Quiz Gate + Independent Fresh-Seed Blind Holdout ----
    all_fine = state["stage2"] + state["stage3"]
    valid_fine = [r for r in all_fine if r["eval"]["ok_matches"] >= int(r["eval"]["total_matches"] * 0.80)]
    best_rec = max(valid_fine or state["stage1"], key=lambda r: r["eval"]["fitness"])
    best_cfg_path = out_dir / "best_bundle.json"
    best_cfg_path.write_text(
        json.dumps(build_bundle(best_rec["vec"], "multipeak_winner", base_profile_override), ensure_ascii=False, indent=2),
        encoding="utf-8",
    )

    quiz_res = run_quiz_gate(sim_cmd, best_cfg_path, env, args.cwd)
    print(f"\n[STAGE 4 QUIZ] {best_rec['name']} -> {quiz_res[1]}/{quiz_res[2]} ({'PASS' if quiz_res[0] else 'FAIL'})", flush=True)

    blind_recs = run_elastic_selfplay_batch(
        sim_cmd, "stage4_blind", [(f"blind_{best_rec['name']}", best_rec["vec"])],
        args.blind_games, seed_gen, out_dir,
        base_profile_override, env, args.cwd, args.max_cores, args.min_cores, args.headroom,
    )
    save_state()
    blind_rec = blind_recs[0] if blind_recs else None

    write_multipeak_report(out_dir, state["stage1"], state["stage2"], state["stage3"], best_rec, blind_rec, quiz_res)
    summary = {
        "strategy": "multipeak_elastic_fresh_seeds",
        "winner_name": best_rec["name"],
        "winner_stage": best_rec["stage"],
        "winner_train_eval": best_rec["eval"],
        "quiz_gate": {"passed": quiz_res[0], "score": quiz_res[1], "total": quiz_res[2]},
        "blind_holdout": blind_rec["eval"] if blind_rec else None,
        "best_vec": best_rec["vec"],
        "best_bundle_path": str(best_cfg_path),
        "total_unique_seeds_used": len(seed_gen.used),
    }
    (out_dir / "track_b_summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print("[ALL DONE] Report saved to", out_dir / "multipeak_report.md", flush=True)


if __name__ == "__main__":
    main()
