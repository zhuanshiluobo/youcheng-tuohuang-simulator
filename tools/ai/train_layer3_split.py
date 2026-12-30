#!/usr/bin/env python3
"""第三层独立分流多峰弹性训练器：
- 严格锁定第一层静态参考价与效果基准值（ReferencePrices / EffectReferenceValues）；
- 严格锁定第二层全局统一即时战术权重（RedZone/Camp 姿态、OpponentHarm、Region 等全模式一致）；
- 仅独立训练第三层规划参数：
  1. --task mode --mode <core|enterprise|infected|entrepreneur>
     为指定规则环境独立训练：5 条资源回合预期曲线 + 核心效果价值曲线（EffectRoundCurves）+ 第三层 StrategicTuningParams + AR1 留牌；
  2. --task entrepreneurs --base-env-bundle <entrepreneur_winner.json>
     在锁定 entrepreneur 环境第三层基座之上，同时为 5 位官方企业家（A01 / D09 / M13 / P09 / T09）
     按真实席位 EntrepreneurId 独立计分、独立演化各自的第三层专属参数与效果价值曲线增量（5 路同台共演化），
     最后合体通过 32/32 Quiz 门禁并输出逐企业家独立盲测明细。
- 礼貌弹性并发调度（nice -n 12，默认 max_cores=16、headroom=26）+ 每局全局不重复 SystemRandom 真随机种子。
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

# ==============================================================================
# 1. 4 档规则环境的第三层参数空间（所有曲线均为独立 8 回合参数 r1..r8，无任何插值与人为顶盖保底）
# ==============================================================================
def _curve8_specs(
    prefix: str,
    defaults: list[float],
    lo: float,
    hi: float,
    sigma: float,
    scope: str | None = None,
) -> list[tuple]:
    assert len(defaults) == 8, f"{prefix} defaults must have 8 rounds"
    if scope is None:
        return [(f"{prefix}_r{r}", defaults[r - 1], lo, hi, sigma) for r in range(1, 9)]
    return [(f"{prefix}_r{r}", defaults[r - 1], lo, hi, sigma, scope) for r in range(1, 9)]


def _extract_curve8(vec: dict[str, float], prefix: str) -> list[float]:
    return [round(float(vec[f"{prefix}_r{r}"]), 4) for r in range(1, 9)]


def _curve8_override(prefix: str, values: list[float]) -> dict[str, float]:
    assert len(values) == 8, f"{prefix} override must have 8 values"
    return {f"{prefix}_r{r}": values[r - 1] for r in range(1, 9)}


# (key, default, lo, hi, sigma, scopes)
# scopes: "all" | "ent" (enterprise/infected/entrepreneur) | "inf" (infected/entrepreneur)
MODE_L3_SPECS: list[tuple[str, float, float, float, float, str]] = [
    # --- A. 5 条资源 8 回合独立预期曲线 (宽范围 [-1.00, +2.50]：允许终局直达 0 单价，前期最高 3.5x 账面价) ---
    *_curve8_specs("gold",  [0.250, 0.367, 0.483, 0.600, 0.388, 0.175, -0.037, -0.250], -1.00, 2.50, 0.22, "all"),
    *_curve8_specs("ori",   [0.046, -0.070, -0.185, -0.300, -0.360, -0.420, -0.480, -0.540], -1.00, 2.50, 0.22, "all"),
    *_curve8_specs("shard", [0.150, 0.237, 0.324, 0.410, 0.283, 0.155, 0.028, -0.100], -1.00, 2.50, 0.24, "all"),
    *_curve8_specs("iron",  [-0.200, -0.167, -0.133, -0.100, -0.062, -0.025, 0.013, 0.050], -1.00, 2.50, 0.22, "all"),
    *_curve8_specs("pure",  [0.920, 0.780, 0.640, 0.500, 0.438, 0.375, 0.312, 0.250], -1.00, 2.50, 0.24, "all"),
    # --- B. 第三层效果 8 回合独立价值曲线 EffectRoundCurves (宽范围 [-1.00, +2.50]：0x ~ 3.5x 基础效果值) ---
    *_curve8_specs("eff_place",  [0.0]*8, -1.00, 2.50, 0.24, "all"),
    *_curve8_specs("eff_remove", [0.0]*8, -1.00, 2.50, 0.24, "all"),
    *_curve8_specs("eff_build",  [0.0]*8, -1.00, 2.50, 0.24, "all"),
    *_curve8_specs("eff_move",   [0.0]*8, -1.00, 2.50, 0.24, "all"),
    *_curve8_specs("eff_upg",    [0.0]*8, -1.00, 2.50, 0.25, "ent"),
    *_curve8_specs("eff_spec",   [0.0]*8, -1.00, 2.50, 0.24, "ent"),
    *_curve8_specs("eff_disp",   [0.0]*8, -1.00, 2.50, 0.25, "inf"),
    # --- C. 第三层战略规划参数 (宽范围 StrategicTuning + AR1 留牌) ---
    ("ar1_hold_scale",       0.60,   0.00,  3.00, 0.35, "all"),
    ("route_rz_bias",        0.00, -18.00, 18.00, 3.00, "all"),
    ("style_cell_penalty",   6.00,   0.00, 18.00, 2.20, "all"),
    ("reservation_scale",    1.00,   0.00,  4.00, 0.50, "all"),
    ("liquidation_scale",    1.00,   0.00,  4.00, 0.50, "all"),
    ("score_conv_scale",     1.00,   0.00,  4.00, 0.50, "all"),
    ("remove_own_syn_scale", 1.00,   0.00,  3.50, 0.45, "all"),
    ("ent_coop_scale",       1.00,   0.00,  4.00, 0.50, "ent"),
    ("wild_style_penalty",   4.20,   0.00, 15.00, 2.00, "inf"),
    ("wild_high_style_b",    4.00,  -5.00, 24.00, 3.50, "inf"),
    ("wild_build_early",     9.00,  -5.00, 28.00, 4.00, "inf"),
    ("wild_build_late",      5.00,  -5.00, 24.00, 3.50, "inf"),
    ("wild_retire_bonus",    4.00,  -5.00, 24.00, 3.50, "inf"),
    ("dispatch_uses_scale",  1.00,   0.00,  3.50, 0.45, "inf"),
    # --- D. 第三层路线方向盘（宽范围 RedZone / Camp 姿态权重，不再人为切窄盒子） ---
    ("rz_opp_cost",          1.45,   0.20,  3.00, 0.30, "all"),
    ("rz_approach",          9.20,  -5.00, 32.00, 3.50, "all"),
    ("rz_entry",            12.13,  -5.00, 36.00, 4.00, "all"),
    ("rz_move_base",         2.00,  -8.00, 24.00, 3.00, "all"),
    ("rz_unrev_scale",       1.10,   0.00,  3.50, 0.35, "all"),
    ("rz_harvest_scale",     0.70,   0.00,  3.00, 0.30, "all"),
    ("rz_region_scale",      0.68,   0.00,  3.50, 0.35, "all"),
    ("rz_style_gap",         0.97,   0.00,  4.00, 0.40, "all"),
    ("rz_build_prog",       13.67,  -4.00, 30.00, 3.50, "all"),
    ("rz_special_scale",     1.08,   0.10,  3.00, 0.30, "all"),
    ("cp_opp_cost",          0.84,   0.20,  3.00, 0.30, "all"),
    ("cp_approach",          0.90,  -5.00, 24.00, 3.00, "all"),
    ("cp_entry",             3.10,  -5.00, 28.00, 3.20, "all"),
    ("cp_move_base",         4.25,  -8.00, 24.00, 3.00, "all"),
    ("cp_unrev_scale",       1.34,   0.00,  3.50, 0.35, "all"),
    ("cp_harvest_scale",     0.49,   0.00,  3.00, 0.30, "all"),
    ("cp_region_scale",      1.13,   0.00,  3.50, 0.35, "all"),
    ("cp_style_gap",         1.89,   0.00,  4.00, 0.40, "all"),
    ("cp_build_prog",        4.75,  -4.00, 30.00, 3.50, "all"),
    ("cp_special_scale",     1.21,   0.10,  3.00, 0.30, "all"),
]

# ==============================================================================
# 2. 5 位官方企业家的第三层独立参数空间（叠加在 entrepreneur 环境第三层基座之上）
# ==============================================================================
ENTREPRENEUR_IDS: list[str] = [
    "entrepreneur.ability.A01",  # 艾格尼丝·史密斯（指令/战术爆发）
    "entrepreneur.ability.D09",  # 蒂亚戈·H·罗德里格斯（骰子/声望/基金投资）
    "entrepreneur.ability.M13",  # 马丁·费舍尔（图纸叠放/双核塔）
    "entrepreneur.ability.P09",  # 保罗·蒂尔曼（帮派循环）
    "entrepreneur.ability.T09",  # 第五号企业家（标记保管/全员升级）
]

ENT_SHORT: dict[str, str] = {
    "entrepreneur.ability.A01": "A01",
    "entrepreneur.ability.D09": "D09",
    "entrepreneur.ability.M13": "M13",
    "entrepreneur.ability.P09": "P09",
    "entrepreneur.ability.T09": "T09",
}

ENT_L3_SPECS: list[tuple[str, float, float, float, float]] = [
    ("ability_focus",      0.00, -12.00, 18.00, 3.00),
    ("round_face_syn",     1.00,   0.00,  3.50, 0.45),
    ("fuel_gain_scale",    1.00,   0.10,  3.50, 0.40),
    ("fuel_spend_scale",   1.00,   0.10,  3.50, 0.40),
    ("route_rz_delta",     0.00, -14.00, 14.00, 2.50),
    ("rz_entry_delta",     0.00, -16.00, 16.00, 2.80),
    ("build_prog_delta",   0.00, -14.00, 16.00, 2.60),
    ("style_gap_mult",     1.00,   0.20,  3.00, 0.35),
    ("special_scale_mult", 1.00,   0.25,  2.50, 0.28),
    ("ar1_hold_mult",      1.00,   0.00,  3.00, 0.40),
    ("style_cell_delta",   0.00,  -8.00,  8.00, 1.60),
    ("wild_build_delta",   0.00, -14.00, 16.00, 2.60),
    ("disp_uses_mult",     1.00,   0.15,  3.00, 0.35),
    ("resv_mult",          1.00,   0.00,  3.50, 0.45),
    ("liq_mult",           1.00,   0.00,  3.50, 0.45),
    ("score_conv_mult",    1.00,   0.00,  3.50, 0.45),
    ("ent_coop_mult",      1.00,   0.00,  3.50, 0.45),
    ("ent_rz_bias",        0.00, -10.00, 12.00, 2.00),
    ("ent_flank_bias",     0.00, -10.00, 12.00, 2.00),
    ("ent_rv_repel",       0.00,  -6.00,  8.00, 1.20),
    # 企业家专属第三层资源 8 回合独立曲线增量（宽范围）
    *_curve8_specs("dgold",  [0.0]*8, -1.20, 1.50, 0.20),
    *_curve8_specs("dori",   [0.0]*8, -1.20, 1.50, 0.20),
    *_curve8_specs("dshard", [0.0]*8, -1.20, 1.50, 0.20),
    *_curve8_specs("diron",  [0.0]*8, -1.20, 1.50, 0.20),
    *_curve8_specs("dpure",  [0.0]*8, -1.20, 1.50, 0.20),
    # 企业家专属第三层效果 8 回合独立曲线增量（宽范围）
    *_curve8_specs("deff_place", [0.0]*8, -1.20, 1.50, 0.22),
    *_curve8_specs("deff_build", [0.0]*8, -1.20, 1.50, 0.22),
    *_curve8_specs("deff_upg",   [0.0]*8, -1.20, 1.50, 0.22),
    *_curve8_specs("deff_move",  [0.0]*8, -1.20, 1.50, 0.22),
    *_curve8_specs("deff_disp",  [0.0]*8, -1.20, 1.50, 0.22),
]


def active_mode_specs(mode: str) -> list[tuple[str, float, float, float, float]]:
    allowed = {"all"}
    if mode in ("enterprise", "infected", "standard", "entrepreneur"):
        allowed.add("ent")
    if mode in ("infected", "standard", "entrepreneur"):
        allowed.add("inf")
    return [(k, d, lo, hi, s) for k, d, lo, hi, s, sc in MODE_L3_SPECS if sc in allowed]


def clamp_vec(vec: dict[str, float], specs: list[tuple[str, float, float, float, float]]) -> dict[str, float]:
    out = {}
    for k, d, lo, hi, _ in specs:
        out[k] = round(max(lo, min(hi, float(vec.get(k, d)))), 4)
    return out


def default_vec(specs: list[tuple[str, float, float, float, float]]) -> dict[str, float]:
    return {k: d for k, d, _, _, _ in specs}


def norm_dist(a: dict[str, float], b: dict[str, float], specs: list[tuple[str, float, float, float, float]]) -> float:
    s = 0.0
    for k, _, lo, hi, _ in specs:
        span = max(1e-9, hi - lo)
        diff = (a[k] - b[k]) / span
        s += diff * diff
    return math.sqrt(s / max(1, len(specs)))


def mutate_vec(base: dict[str, float], specs: list[tuple[str, float, float, float, float]], rng: random.Random, scale: float, k_dims: int) -> dict[str, float]:
    out = dict(base)
    chosen = rng.sample(specs, k=min(k_dims, len(specs)))
    for k, _, lo, hi, sigma in chosen:
        out[k] = out[k] + rng.gauss(0.0, sigma * scale)
    return clamp_vec(out, specs)


def de_vec(base: dict[str, float], pa: dict[str, float], pb: dict[str, float], specs: list[tuple[str, float, float, float, float]], rng: random.Random, fw: float, cr: float, jitter: float) -> dict[str, float]:
    out = dict(base)
    force_k = rng.choice(specs)[0]
    for k, _, lo, hi, sigma in specs:
        if k == force_k or rng.random() < cr:
            out[k] = base[k] + fw * (pa[k] - pb[k]) + rng.gauss(0.0, sigma * jitter)
    return clamp_vec(out, specs)


def generate_lhs(n: int, specs: list[tuple[str, float, float, float, float]], rng: random.Random, anchors: list[dict[str, float]]) -> list[dict[str, float]]:
    if n <= 0:
        return []
    best_set: list[dict[str, float]] = []
    best_min_d = -1.0
    for _ in range(32):
        cols: dict[str, list[float]] = {}
        for k, _, lo, hi, _ in specs:
            bins = [lo + (hi - lo) * ((i + rng.random()) / n) for i in range(n)]
            rng.shuffle(bins)
            cols[k] = bins
        pts = [clamp_vec({k: cols[k][i] for k, _, _, _, _ in specs}, specs) for i in range(n)]
        min_d = 999.0
        for i in range(n):
            for j in range(i + 1, n):
                min_d = min(min_d, norm_dist(pts[i], pts[j], specs))
            for a in anchors:
                min_d = min(min_d, norm_dist(pts[i], a, specs))
        if min_d > best_min_d:
            best_min_d = min_d
            best_set = pts
    return best_set


def build_mode_prototypes(mode: str, specs: list[tuple[str, float, float, float, float]]) -> list[tuple[str, dict[str, float]]]:
    base = default_vec(specs)

    def mk(ov: dict[str, float]) -> dict[str, float]:
        v = dict(base)
        for k, val in ov.items():
            if k in v:
                v[k] = val
        return clamp_vec(v, specs)

    protos = [
        ("proto_v4_anchor", mk({})),
        ("proto_build_heavy_eff", mk({
            **_curve8_override("eff_build", [0.25, 0.23, 0.22, 0.20, 0.18, 0.15, 0.13, 0.10]),
            **_curve8_override("eff_place", [0.10, 0.07, 0.03, 0.00, -0.05, -0.10, -0.15, -0.20]),
            **_curve8_override("eff_move",  [0.00, 0.05, 0.10, 0.15, 0.05, -0.05, -0.15, -0.25]),
            "style_cell_penalty": 4.8, "score_conv_scale": 1.35, "liquidation_scale": 1.35,
            "gold_r7": -0.35, "gold_r8": -0.75,
            "iron_r7": -0.35, "iron_r8": -0.50,
            "shard_r7": -0.25, "shard_r8": -0.50,
        })),
        ("proto_tempo_upgrade_eff", mk({
            **_curve8_override("eff_upg",  [0.35, 0.30, 0.25, 0.20, 0.06, -0.08, -0.21, -0.35]),
            **_curve8_override("eff_spec", [0.00, 0.08, 0.17, 0.25, 0.24, 0.23, 0.21, 0.20]),
            **_curve8_override("eff_disp", [0.30, 0.25, 0.20, 0.15, 0.01, -0.13, -0.26, -0.40]),
            "ent_coop_scale": 1.45, "ar1_hold_scale": 0.95,
            **_curve8_override("pure", [0.80, 0.74, 0.68, 0.62, 0.45, 0.28, 0.12, 0.00]),
            "gold_r7": -0.30, "gold_r8": -0.70,
        })),
        ("proto_redzone_pure_push", mk({
            "route_rz_bias": 3.0,
            **_curve8_override("eff_move", [0.10, 0.18, 0.26, 0.35, 0.20, 0.05, -0.10, -0.25]),
            **_curve8_override("pure",  [1.05, 0.94, 0.83, 0.72, 0.55, 0.36, 0.18, 0.00]),
            **_curve8_override("shard", [0.28, 0.34, 0.40, 0.45, 0.30, 0.10, -0.20, -0.50]),
            "gold_r4": 0.42, "gold_r7": -0.35, "gold_r8": -0.75,
        })),
        ("proto_camp_style_reshape", mk({
            "route_rz_bias": -3.0, "style_cell_penalty": 4.2,
            "wild_style_penalty": 2.8, "wild_high_style_b": 7.0,
            "wild_build_early": 12.5, "wild_retire_bonus": 7.5,
            **_curve8_override("eff_build", [0.20, 0.22, 0.23, 0.25, 0.20, 0.15, 0.10, 0.05]),
            **_curve8_override("iron", [0.05, 0.07, 0.08, 0.10, 0.12, 0.05, -0.22, -0.50]),
            "gold_r7": -0.30, "gold_r8": -0.70,
        })),
        ("proto_liquid_endgame", mk({
            **_curve8_override("gold",  [0.32, 0.37, 0.43, 0.48, 0.21, -0.06, -0.42, -0.80]),
            **_curve8_override("ori",   [-0.10, -0.18, -0.27, -0.35, -0.41, -0.47, -0.52, -0.56]),
            **_curve8_override("shard", [0.18, 0.20, 0.23, 0.25, 0.12, -0.05, -0.28, -0.50]),
            **_curve8_override("iron",  [-0.15, -0.12, -0.08, -0.05, 0.02, -0.06, -0.28, -0.50]),
            **_curve8_override("pure",  [0.92, 0.78, 0.64, 0.50, 0.35, 0.20, 0.08, 0.00]),
            "liquidation_scale": 1.65, "score_conv_scale": 1.55, "reservation_scale": 1.25,
        })),
        ("proto_midpeak_endgame_exact", mk({
            # 8 回合独立非折线形态：中盘 R4-R6 保留建房/冲红资源高峰，R7-R8 自然回归终局理论边界 (9土/8碎/6铁=1分)
            **_curve8_override("gold",  [0.25, 0.36, 0.48, 0.55, 0.32, 0.08, -0.45, -0.88]),
            **_curve8_override("ori",   [0.05, -0.07, -0.18, -0.28, -0.35, -0.42, -0.50, -0.56]),
            **_curve8_override("shard", [0.15, 0.25, 0.35, 0.42, 0.35, 0.18, -0.22, -0.50]),
            **_curve8_override("iron",  [-0.20, -0.16, -0.10, -0.04, 0.06, 0.04, -0.25, -0.50]),
            **_curve8_override("pure",  [0.90, 0.76, 0.62, 0.48, 0.36, 0.24, 0.10, 0.00]),
            **_curve8_override("eff_place", [0.10, 0.07, 0.03, 0.00, -0.05, -0.10, -0.18, -0.28]),
            **_curve8_override("eff_build", [0.22, 0.22, 0.20, 0.20, 0.18, 0.14, 0.08, 0.00]),
            "liquidation_scale": 1.35, "score_conv_scale": 1.35,
        })),
    ]
    return protos


def build_mode_bundle(mode: str, vec: dict[str, float], version_tag: str) -> dict[str, Any]:
    """锁定第一层静态价与第二层统一即时战术权重，仅覆写本模式的第三层规划包、8 回合独立资源曲线与效果价值曲线。"""
    eff_curves: dict[str, list[float]] = {
        "influence.place":  _extract_curve8(vec, "eff_place"),
        "influence.remove": _extract_curve8(vec, "eff_remove"),
        "facility.build":   _extract_curve8(vec, "eff_build"),
        "city.move":        _extract_curve8(vec, "eff_move"),
    }
    if "eff_upg_r1" in vec:
        eff_curves["enterprise.upgrade"] = _extract_curve8(vec, "eff_upg")
    if "eff_spec_r1" in vec:
        eff_curves["enterprise.special"] = _extract_curve8(vec, "eff_spec")
    if "eff_disp_r1" in vec:
        eff_curves["operator.dispatch"] = _extract_curve8(vec, "eff_disp")

    rz_ov = {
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
    }
    cp_ov = {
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
    }

    env_key = "infected" if mode in ("standard", "enterprise_infected") else mode
    env_profile = {
        "EnvironmentKey": env_key,
        "RoundConversionCurves": {
            "GoldVoucher":    _extract_curve8(vec, "gold"),
            "Originium":      _extract_curve8(vec, "ori"),
            "OriginiumShard": _extract_curve8(vec, "shard"),
            "Iron":           _extract_curve8(vec, "iron"),
            "PureOriginium":  _extract_curve8(vec, "pure"),
            "Score":          [0.0] * 8,
        },
        "EffectRoundCurves": eff_curves,
        "Ar1CharacterHoldThresholdScale": round(vec["ar1_hold_scale"], 4),
        "RedZoneOverlay": rz_ov,
        "CampOverlay": cp_ov,
        "StrategicTuning": {
            "RouteStanceRedZoneBias": round(vec["route_rz_bias"], 4),
            "StyleCellPenalty": round(vec["style_cell_penalty"], 4),
            "WildcardStyleCellPenalty": round(vec.get("wild_style_penalty", 4.2), 4),
            "WildcardHighStyleBonus": round(vec.get("wild_high_style_b", 4.0), 4),
            "WildcardBuildBonusEarly": round(vec.get("wild_build_early", 9.0), 4),
            "WildcardBuildBonusLate": round(vec.get("wild_build_late", 5.0), 4),
            "WildcardRetireSlotBonus": round(vec.get("wild_retire_bonus", 4.0), 4),
            "DispatchExpectedUsesScale": round(vec.get("dispatch_uses_scale", 1.0), 4),
            "ReservationWeightScale": round(vec["reservation_scale"], 4),
            "LiquidationPressureScale": round(vec["liquidation_scale"], 4),
            "ScoreConversionScale": round(vec["score_conv_scale"], 4),
            "EnterpriseCoopBonusScale": round(vec.get("ent_coop_scale", 1.0), 4),
            "RemoveOwnSynergyScale": round(vec["remove_own_syn_scale"], 4),
        },
    }

    # 顶层同样写入同一套曲线/第三层参数，以确保在任何 Quiz 场景（无论 RuleConfiguration 为何）下都能完整受检
    return {
        "BundleVersion": f"yc.bot_bundle.l3.{env_key}.{version_tag}",
        "DifficultyId": f"hard_auto_l3_{env_key}_{version_tag}",
        "StyleId": "balanced",
        "RouteStrategyId": "auto",
        "InheritCurrentBaseProfile": True,
        "ValueProfile": {
            "ProfileVersion": f"yc.value_profile.l3.{env_key}.{version_tag}",
            "RoundConversionCurves": env_profile["RoundConversionCurves"],
            "EffectRoundCurves": env_profile["EffectRoundCurves"],
            "Ar1CharacterHoldThresholdScale": env_profile["Ar1CharacterHoldThresholdScale"],
            "StrategicTuning": env_profile["StrategicTuning"],
            "EnvironmentProfiles": {env_key: env_profile},
        },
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
            "RedZoneOverlay": rz_ov,
            "CampOverlay": cp_ov,
        },
    }


def vec_to_ent_l3_obj(ent_id: str, v: dict[str, float]) -> dict[str, Any]:
    return {
        "EntrepreneurId": ent_id,
        "AbilityActionFocusBonus": round(v["ability_focus"], 4),
        "RoundFaceSynergyScale": round(v["round_face_syn"], 4),
        "FuelTokenGainScale": round(v["fuel_gain_scale"], 4),
        "FuelTokenSpendScale": round(v["fuel_spend_scale"], 4),
        "RouteStanceRedZoneBiasDelta": round(v["route_rz_delta"], 4),
        "RedZoneEntryDelta": round(v["rz_entry_delta"], 4),
        "BuildProgressDelta": round(v["build_prog_delta"], 4),
        "CityStyleGapScaleMult": round(v["style_gap_mult"], 4),
        "SpecialActionScaleMult": round(v["special_scale_mult"], 4),
        "Ar1HoldScaleMult": round(v["ar1_hold_mult"], 4),
        "StyleCellPenaltyDelta": round(v["style_cell_delta"], 4),
        "WildcardBuildBonusDelta": round(v["wild_build_delta"], 4),
        "DispatchUsesScaleMult": round(v["disp_uses_mult"], 4),
        "ReservationScaleMult": round(v["resv_mult"], 4),
        "LiquidationScaleMult": round(v["liq_mult"], 4),
        "ScoreConversionScaleMult": round(v["score_conv_mult"], 4),
        "EnterpriseCoopScaleMult": round(v["ent_coop_mult"], 4),
        "EntranceRedRushBias": round(v.get("ent_rz_bias", 0.0), 4),
        "EntranceFlankAloneBias": round(v.get("ent_flank_bias", 0.0), 4),
        "EntranceRivalRepelBias": round(v.get("ent_rv_repel", 0.0), 4),
        "RoundConversionCurveDeltas": {
            "GoldVoucher":    _extract_curve8(v, "dgold"),
            "Originium":      _extract_curve8(v, "dori"),
            "OriginiumShard": _extract_curve8(v, "dshard"),
            "Iron":           _extract_curve8(v, "diron"),
            "PureOriginium":  _extract_curve8(v, "dpure"),
        },
        "EffectRoundCurveDeltas": {
            "influence.place":    _extract_curve8(v, "deff_place"),
            "facility.build":     _extract_curve8(v, "deff_build"),
            "enterprise.upgrade": _extract_curve8(v, "deff_upg"),
            "city.move":          _extract_curve8(v, "deff_move"),
            "operator.dispatch":  _extract_curve8(v, "deff_disp"),
        },
    }


def build_ent_bundle(base_bundle: dict[str, Any], ent_vecs: dict[str, dict[str, float]], version_tag: str) -> dict[str, Any]:
    b = json.loads(json.dumps(base_bundle))
    b["BundleVersion"] = f"yc.bot_bundle.l3.entrepreneurs.{version_tag}"
    b["DifficultyId"] = f"hard_auto_ent_l3_{version_tag}"
    vp = b.setdefault("ValueProfile", {})
    vp["EntrepreneurProfiles"] = {
        eid: vec_to_ent_l3_obj(eid, ent_vecs[eid]) for eid in ENTREPRENEUR_IDS if eid in ent_vecs
    }
    return b


class FreshSeedGen:
    def __init__(self, used: list[int] | None = None) -> None:
        self.rng = random.SystemRandom()
        self.used = set(used or [])

    def draw(self, n: int) -> list[int]:
        out: list[int] = []
        while len(out) < n:
            s = self.rng.randint(100000, 99999999)
            if s not in self.used:
                self.used.add(s)
                out.append(s)
        return out


def elastic_slots(running_ours: int, max_cores: int, min_cores: int, headroom: int) -> int:
    try:
        load1 = float(open("/proc/loadavg").read().split()[0])
    except Exception:
        load1 = float(running_ours)
    total = os.cpu_count() or 56
    other = max(0.0, load1 - running_ours)
    return max(min_cores, min(max_cores, int(total - headroom - other)))


def resolve_sim_cmd(sim_exe: str, dotnet_exe: str) -> list[str]:
    return [dotnet_exe, sim_exe] if sim_exe.lower().endswith(".dll") else [sim_exe]


def run_quiz_gate(sim_cmd: list[str], cfg_path: Path, env: dict[str, str], cwd: str) -> tuple[bool, int, int]:
    proc = subprocess.run(
        [*sim_cmd, "quiz", "--policy", "hard_auto", "--policy-config", str(cfg_path)],
        cwd=cwd, env=env, capture_output=True, text=True, check=False,
    )
    try:
        d = json.loads(proc.stdout)
        passed = int(d.get("Passed", 0))
        total = int(d.get("Total", 32))
        return (passed == total and total > 0, passed, total)
    except Exception:
        return (False, 0, 32)


def _extract_error_snippet(log_path: Path, out_json: Path, rc: int) -> tuple[str, str]:
    fail_reason = ""
    if out_json.exists():
        try:
            d = json.loads(out_json.read_text(encoding="utf-8"))
            gd = (d.get("GamesDetail") or [{}])[0]
            fail_reason = str(gd.get("FailureReason") or "")
        except Exception as ex:
            fail_reason = f"json_parse_error:{ex}"
    log_tail = ""
    if log_path.exists():
        try:
            txt = log_path.read_text(encoding="utf-8", errors="replace").strip()
            if txt:
                log_tail = txt[-4000:]
        except Exception:
            pass
    if not fail_reason and log_tail:
        for ln in log_tail.splitlines():
            s = ln.strip()
            if "Exception:" in s or s.startswith("Unhandled exception") or "FAIL" in s or "Error" in s:
                fail_reason = s
                break
        if not fail_reason:
            fail_reason = log_tail.splitlines()[-1].strip()
    if not fail_reason:
        fail_reason = f"exit_code_{rc}"
    return fail_reason, log_tail


def run_elastic_games(
    sim_cmd: list[str],
    stage: str,
    mode: str,
    jobs: list[tuple[str, int, Path, Path]],
    env: dict[str, str],
    cwd: str,
    max_cores: int,
    min_cores: int,
    headroom: int,
    err_dir: Path | None = None,
) -> dict[str, list[dict[str, Any]]]:
    t0 = time.time()
    pending = list(jobs)
    running: list[tuple[subprocess.Popen[Any], str, int, Path, float, Any]] = []
    results: dict[str, list[dict[str, Any]]] = {}
    done = 0
    tot = len(jobs)
    cli_mode = "standard" if mode == "infected" else mode
    print(f"[{stage}] {tot} games (mode={mode}, max_cores={max_cores}, headroom={headroom})", flush=True)

    while pending or running:
        still = []
        for item in running:
            proc, name, seed, out_json, st, fh = item
            rc = proc.poll()
            if rc is None:
                still.append(item)
            else:
                fh.close()
                done += 1
                dt = time.time() - st
                log_path = Path(str(out_json).replace(".json", ".log"))
                row: dict[str, Any] = {
                    "stage": stage, "candidate": name, "seed": seed, "rc": rc,
                    "ok": False, "avg": 0.0, "win": 0.0, "fac": 0.0, "sty": 0.0,
                    "pure": 0.0, "gold": 0.0, "players": [], "dt": round(dt, 1),
                }
                if rc == 0 and out_json.exists():
                    try:
                        d = json.loads(out_json.read_text(encoding="utf-8"))
                        if d.get("Succeeded", 0) >= 1:
                            ba = d.get("BoardAvg") or {}
                            gd = (d.get("GamesDetail") or [{}])[0]
                            row.update({
                                "ok": True,
                                "avg": float(d.get("AllSeatAvgScore", 0.0)),
                                "win": float(d.get("WinnerAvgScore", 0.0)),
                                "fac": float(ba.get("FacilitiesBuilt", 0.0)),
                                "sty": float(ba.get("DeclaredStyles", 0.0)),
                                "pure": float(ba.get("PureOriginium", 0.0)),
                                "gold": float(ba.get("GoldVoucher", 0.0)),
                                "players": gd.get("Players") or [],
                                "winners": gd.get("WinnerPlayerIds") or [],
                            })
                    except Exception:
                        pass
                if not row["ok"]:
                    fail_reason, log_tail = _extract_error_snippet(log_path, out_json, rc)
                    row["failure_reason"] = fail_reason
                    row["log_tail"] = log_tail
                    if err_dir is not None:
                        err_dir.mkdir(parents=True, exist_ok=True)
                        saved_log = err_dir / f"{stage}_{name}_{seed}.log"
                        try:
                            saved_log.write_text(
                                f"stage={stage}\ncandidate={name}\nseed={seed}\nrc={rc}\nfailure_reason={fail_reason}\n\n--- LOG ---\n{log_tail}\n",
                                encoding="utf-8",
                            )
                            row["saved_error_log"] = str(saved_log)
                        except Exception:
                            pass
                    print(f"    [HARD-ERROR] stage={stage} cand={name} seed={seed} rc={rc} reason={fail_reason[:240]}", flush=True)
                results.setdefault(name, []).append(row)
                if done % max(1, min(8, tot)) == 0 or done == tot or not row["ok"]:
                    sl = elastic_slots(len(still), max_cores, min_cores, headroom)
                    print(f"  [{stage} {done:3d}/{tot}] {name[:20]:20s} s={seed} {'OK' if row['ok'] else 'FAIL'} avg={row['avg']:.2f} ({dt:.0f}s | {time.time()-t0:.0f}s | slots={sl})", flush=True)
        running = still

        target = elastic_slots(len(running), max_cores, min_cores, headroom)
        while pending and len(running) < target:
            name, seed, cfg_path, out_json = pending.pop(0)
            fh = open(str(out_json).replace(".json", ".log"), "w", encoding="utf-8")
            cmd = [
                "nice", "-n", "12",
                *sim_cmd,
                "benchmark",
                "--mode", cli_mode,
                "--players", "4",
                "--policy", "hard_auto",
                "--policy-config", str(cfg_path),
                "--seeds", str(seed),
                "--parallel", "1",
                "--in-process",
                "--out", str(out_json),
            ]
            proc = subprocess.Popen(cmd, cwd=cwd, env=env, stdout=fh, stderr=subprocess.STDOUT)
            running.append((proc, name, seed, out_json, time.time(), fh))
            time.sleep(0.15)
        if running:
            time.sleep(1.0)
    return results


def eval_mode_rows(rows: list[dict[str, Any]]) -> dict[str, Any]:
    ok = [r for r in rows if r["ok"]]
    tot = len(rows)
    n = len(ok)
    avg = sum(r["avg"] for r in ok) / n if n else 0.0
    win = sum(r["win"] for r in ok) / n if n else 0.0
    fac = sum(r["fac"] for r in ok) / n if n else 0.0
    sty = sum(r["sty"] for r in ok) / n if n else 0.0
    pure = sum(r["pure"] for r in ok) / n if n else 0.0
    gold = sum(r["gold"] for r in ok) / n if n else 0.0
    comp = n / max(1, tot)
    penalty = max(0.0, 0.85 - comp) * 18.0
    fit = avg + 0.15 * (win - avg) - penalty
    return {
        "fitness": round(fit, 4), "avg": round(avg, 2), "win": round(win, 2),
        "fac": round(fac, 2), "sty": round(sty, 2), "pure": round(pure, 2), "gold": round(gold, 2),
        "ok": n, "tot": tot,
    }


def select_diverse(recs: list[dict[str, Any]], k: int, specs: list[tuple[str, float, float, float, float]], min_dist: float = 0.18) -> list[dict[str, Any]]:
    ranked = sorted(
        [r for r in recs if r["eval"]["ok"] >= max(1, int(r["eval"]["tot"] * 0.70))],
        key=lambda r: r["eval"]["fitness"],
        reverse=True,
    )
    sel: list[dict[str, Any]] = []
    for r in ranked:
        if all(norm_dist(r["vec"], s["vec"], specs) >= min_dist for s in sel):
            sel.append(r)
            if len(sel) >= k:
                break
    for r in ranked:
        if len(sel) >= k:
            break
        if all(r["name"] != s["name"] for s in sel):
            sel.append(r)
    return sel


def run_mode_task(args: argparse.Namespace, sim_cmd: list[str], env: dict[str, str]) -> None:
    mode = "infected" if args.mode in ("standard", "enterprise_infected") else args.mode
    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    err_dir = out_dir / "errors"
    specs = active_mode_specs(mode)
    rng = random.Random(args.seed)
    seed_gen = FreshSeedGen()
    hard_errors: list[dict[str, Any]] = []

    protos = [] if args.no_prototypes else build_mode_prototypes(mode, specs)
    if args.warm_start_summary and not args.no_prototypes:
        ws_path = Path(args.warm_start_summary)
        if ws_path.exists():
            try:
                ws_data = json.loads(ws_path.read_text(encoding="utf-8"))
                ws_vec = ws_data.get("best_vec")
                if isinstance(ws_vec, dict):
                    protos.append(("proto_phase1_winner", clamp_vec(ws_vec, specs)))
            except Exception as ex:
                print(f"[WARN] failed to load warm-start summary {ws_path}: {ex}", flush=True)
    lhs = generate_lhs(args.lhs_samples, specs, rng, [v for _, v in protos])
    s1_cands = list(protos) + [(f"lhs_{i+1:02d}", v) for i, v in enumerate(lhs)]

    if args.dry_run:
        print(f"[DRY-RUN mode={mode}] {len(specs)} L3 dims, {len(s1_cands)} S1 cands (no_prototypes={args.no_prototypes})")
        return

    def run_stage(stage: str, cands: list[tuple[str, dict[str, float]]], n_games: int) -> list[dict[str, Any]]:
        sdir = out_dir / stage
        sdir.mkdir(parents=True, exist_ok=True)
        jobs: list[tuple[str, int, Path, Path]] = []
        cfgs: dict[str, Path] = {}
        for name, vec in cands:
            cp = sdir / f"cfg_{name}.json"
            cp.write_text(json.dumps(build_mode_bundle(mode, vec, f"{stage}_{name}"), ensure_ascii=False, indent=2), encoding="utf-8")
            cfgs[name] = cp
            for s in seed_gen.draw(n_games):
                jobs.append((name, s, cp, sdir / f"res_{name}_{s}.json"))
        res_map = run_elastic_games(sim_cmd, stage, mode, jobs, env, args.cwd, args.max_cores, args.min_cores, args.headroom, err_dir=err_dir)
        out = []
        for name, vec in cands:
            rows = res_map.get(name, [])
            for r in rows:
                if not r.get("ok"):
                    hard_errors.append({
                        "stage": stage,
                        "candidate": name,
                        "seed": r.get("seed"),
                        "rc": r.get("rc"),
                        "failure_reason": r.get("failure_reason", ""),
                        "saved_error_log": r.get("saved_error_log", ""),
                        "log_tail": r.get("log_tail", ""),
                    })
            ev = eval_mode_rows(rows)
            print(f"  => [{stage}] {name:24s} | fit={ev['fitness']:.3f} avg={ev['avg']:.2f} win={ev['win']:.2f} fac={ev['fac']:.2f} sty={ev['sty']:.2f} pure={ev['pure']:.2f} gold={ev['gold']:.2f} ok={ev['ok']}/{ev['tot']}", flush=True)
            out.append({"stage": stage, "name": name, "vec": vec, "eval": ev, "cfg": str(cfgs[name])})
        return out

    s1 = run_stage("stage1", s1_cands, args.s1_games)
    elites = select_diverse(s1, args.top_peaks, specs, min_dist=0.16)
    s2 = run_stage("stage2", [(e["name"], e["vec"]) for e in elites], args.s2_games)
    islands = [{"name": e["name"], "vec": dict(e["vec"]), "fitness": e["eval"]["fitness"], "rec": e} for e in select_diverse(s2, min(args.num_islands, len(s2)), specs, min_dist=0.14)]

    s3: list[dict[str, Any]] = []
    for rd in range(1, args.iters + 1):
        scale = 0.85 if rd <= max(2, args.iters // 2) else 0.45
        rcands: list[tuple[str, dict[str, float]]] = []
        for idx, isl in enumerate(islands):
            cname = f"r{rd}_isl{idx+1}_{isl['name'][:10]}"
            if len(islands) >= 2 and (rd + idx) % 2 == 1:
                others = [x["vec"] for j, x in enumerate(islands) if j != idx]
                if len(others) >= 2:
                    pa, pb = rng.sample(others, 2)
                else:
                    pa = others[0]
                    pb = (
                        clamp_vec({k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}, specs)
                        if args.no_prototypes
                        else default_vec(specs)
                    )
                v = de_vec(isl["vec"], pa, pb, specs, rng, 0.60 * scale, 0.45, 0.25 * scale)
                cname += "_de"
            else:
                k_mut = max(12, len(specs) // 4) if rd <= max(2, args.iters // 2) else max(8, len(specs) // 7)
                v = mutate_vec(isl["vec"], specs, rng, scale, k_mut)
                cname += "_mut"
            rcands.append((cname, v))
        recs = run_stage(f"stage3_r{rd}", rcands, args.s3_games)
        s3.extend(recs)
        for idx, isl in enumerate(islands):
            m = [r for r in recs if r["name"].startswith(f"r{rd}_isl{idx+1}_")]
            if m and m[0]["eval"]["ok"] >= max(1, int(m[0]["eval"]["tot"] * 0.75)) and m[0]["eval"]["fitness"] > isl["fitness"] + 0.15:
                print(f"  [ISLAND {idx+1} UP] {isl['fitness']:.3f} -> {m[0]['eval']['fitness']:.3f} ({m[0]['name']})", flush=True)
                isl.update({"vec": dict(m[0]["vec"]), "fitness": m[0]["eval"]["fitness"], "rec": m[0]})

    fine = [r for r in (s2 + s3) if r["eval"]["ok"] >= max(1, int(r["eval"]["tot"] * 0.75))]
    best = max(fine or s1, key=lambda r: r["eval"]["fitness"])
    best_cfg = out_dir / "best_bundle.json"
    best_cfg.write_text(json.dumps(build_mode_bundle(mode, best["vec"], "winner"), ensure_ascii=False, indent=2), encoding="utf-8")
    quiz = run_quiz_gate(sim_cmd, best_cfg, env, args.cwd)
    print(f"[QUIZ {mode}] {best['name']} -> {quiz[1]}/{quiz[2]} ({'PASS' if quiz[0] else 'FAIL'})", flush=True)
    blind = run_stage("stage4_blind", [(f"blind_{best['name']}", best["vec"])], args.blind_games)[0]

    summary = {
        "task": "mode_l3", "mode": mode, "l3_dims": len(specs),
        "no_prototypes": bool(args.no_prototypes),
        "winner_name": best["name"], "winner_stage": best["stage"],
        "train_eval": best["eval"], "blind_eval": blind["eval"],
        "quiz": {"passed": quiz[0], "score": quiz[1], "total": quiz[2]},
        "best_vec": best["vec"], "best_bundle_path": str(best_cfg),
        "total_unique_seeds": len(seed_gen.used),
        "hard_error_count": len(hard_errors),
        "hard_errors": hard_errors,
    }
    (out_dir / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    lines = [
        f"# 第三层独立训练报告（模式：`{mode}`，纯随机起点=`{args.no_prototypes}`）", "",
        f"- 优胜候选：`{best['name']}`（`{best['stage']}`） | 第三层维度：`{len(specs)}` | 独立随机种子总数：`{len(seed_gen.used)}` | 硬报错数：`{len(hard_errors)}`",
        f"- Quiz 门禁：`{quiz[1]}/{quiz[2]}`（{'PASS' if quiz[0] else 'FAIL'}）",
        f"- 训练精评：fit=`{best['eval']['fitness']:.3f}` | avg=`{best['eval']['avg']:.2f}` | win=`{best['eval']['win']:.2f}` | fac=`{best['eval']['fac']:.2f}` | sty=`{best['eval']['sty']:.2f}` | ok=`{best['eval']['ok']}/{best['eval']['tot']}`",
        f"- **独立盲测**：fit=`{blind['eval']['fitness']:.3f}` | **avg=`{blind['eval']['avg']:.2f}`** | win=`{blind['eval']['win']:.2f}` | fac=`{blind['eval']['fac']:.2f}` | sty=`{blind['eval']['sty']:.2f}` | pure=`{blind['eval']['pure']:.2f}` | gold=`{blind['eval']['gold']:.2f}` | ok=`{blind['eval']['ok']}/{blind['eval']['tot']}`",
    ]
    if hard_errors:
        lines.extend(["", "## 捕获的硬报错明细", ""])
        for err in hard_errors[:30]:
            lines.append(f"- `{err['stage']}` / `{err['candidate']}` / seed=`{err['seed']}` / rc=`{err['rc']}`: `{err['failure_reason'][:260]}`")
    (out_dir / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"[DONE mode={mode}] blind avg={blind['eval']['avg']:.2f} (ok={blind['eval']['ok']}/{blind['eval']['tot']}) hard_errors={len(hard_errors)}", flush=True)


def run_entrepreneurs_task(args: argparse.Namespace, sim_cmd: list[str], env: dict[str, str]) -> None:
    """5 位官方企业家第三层独立共演化：
    每局 entrepreneur 对局同时有 4/5 位企业家上场；每次评估直接按 GamesDetail.Players[].EntrepreneurId
    分别统计 A01/D09/M13/P09/T09 各自席位的真实均分与胜率，5 位企业家各自独立演化自己的第三层参数包！
    """
    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    base_bundle = json.loads(Path(args.base_env_bundle).read_text(encoding="utf-8"))
    specs = ENT_L3_SPECS
    rng = random.Random(args.seed)
    seed_gen = FreshSeedGen()
    dvec = default_vec(specs)

    def make_ent_protos() -> list[tuple[str, dict[str, dict[str, float]]]]:
        # 6 组跨方向原型（同时给 5 位企业家探索不同第三层倾角）
        def uniform(ov: dict[str, float]) -> dict[str, dict[str, float]]:
            v = dict(dvec)
            v.update(ov)
            v = clamp_vec(v, specs)
            return {eid: dict(v) for eid in ENTREPRENEUR_IDS}

        # 外加 1 组按 5 位企业家机制特点定制的差异化起点（全 8 回合独立增量，无插值）
        custom = {eid: dict(dvec) for eid in ENTREPRENEUR_IDS}
        custom["entrepreneur.ability.A01"].update({
            "ability_focus": 2.5, "fuel_gain_scale": 1.25, "fuel_spend_scale": 0.75,
            **_curve8_override("deff_place", [0.15, 0.14, 0.12, 0.10, 0.06, 0.03, 0.00, 0.00]),
            "dgold_r8": -0.25,
        })
        custom["entrepreneur.ability.D09"].update({
            "ability_focus": 2.0, "round_face_syn": 1.45, "fuel_gain_scale": 1.30, "fuel_spend_scale": 0.70,
            "liq_mult": 1.45, "score_conv_mult": 1.40, "dgold_r8": -0.35,
        })
        custom["entrepreneur.ability.M13"].update({
            "ability_focus": 2.0, "round_face_syn": 1.45, "style_cell_delta": -1.2,
            **_curve8_override("deff_build", [0.25, 0.24, 0.22, 0.20, 0.19, 0.18, 0.16, 0.15]),
            "dgold_r8": -0.25,
        })
        custom["entrepreneur.ability.P09"].update({
            "ability_focus": 2.5, "round_face_syn": 1.45, "route_rz_delta": 1.5,
            **_curve8_override("deff_place", [0.25, 0.24, 0.22, 0.20, 0.19, 0.18, 0.16, 0.15]),
            "dgold_r8": -0.20,
        })
        custom["entrepreneur.ability.T09"].update({
            "ability_focus": 2.0, "ent_coop_mult": 1.35, "ar1_hold_mult": 1.25,
            **_curve8_override("deff_upg", [0.28, 0.24, 0.20, 0.16, 0.10, 0.04, -0.02, -0.04]),
            "dgold_r8": -0.25,
        })
        custom = {eid: clamp_vec(v, specs) for eid, v in custom.items()}

        return [
            ("p_neutral", uniform({})),
            ("p_archetype_seed", custom),
            ("p_focus_build", uniform({
                "ability_focus": 2.5, "style_cell_delta": -1.5,
                **_curve8_override("deff_build", [0.22, 0.21, 0.19, 0.18, 0.16, 0.15, 0.13, 0.12]),
                "dgold_r8": -0.30,
            })),
            ("p_focus_engine", uniform({"ability_focus": 4.0, "fuel_gain_scale": 1.35, "fuel_spend_scale": 0.65, "round_face_syn": 1.55, "dgold_r8": -0.25})),
            ("p_liquid_pure", uniform({"dpure_r1": 0.18, "dpure_r2": 0.17, "dpure_r3": 0.16, "dpure_r4": 0.15, "liq_mult": 1.50, "score_conv_mult": 1.45, "dgold_r8": -0.40})),
            ("p_tempo_disp", uniform({
                "disp_uses_mult": 1.25, "dgold_r8": -0.25,
                **_curve8_override("deff_upg",  [0.25, 0.21, 0.17, 0.13, 0.08, 0.03, -0.01, -0.04]),
                **_curve8_override("deff_disp", [0.25, 0.21, 0.17, 0.13, 0.07, 0.02, -0.02, -0.05]),
                **_curve8_override("deff_move", [0.00, 0.07, 0.13, 0.20, 0.15, 0.09, 0.03, -0.02]),
            })),
        ]

    if args.dry_run:
        print(f"[DRY-RUN entrepreneurs] 5 entrepreneurs x {len(specs)} L3 dims")
        return

    def eval_ent_batch(stage: str, pack_cands: list[tuple[str, dict[str, dict[str, float]]]], n_games: int) -> dict[str, dict[str, dict[str, Any]]]:
        sdir = out_dir / stage
        sdir.mkdir(parents=True, exist_ok=True)
        jobs: list[tuple[str, int, Path, Path]] = []
        for pname, ent_map in pack_cands:
            cp = sdir / f"cfg_{pname}.json"
            cp.write_text(json.dumps(build_ent_bundle(base_bundle, ent_map, f"{stage}_{pname}"), ensure_ascii=False, indent=2), encoding="utf-8")
            for s in seed_gen.draw(n_games):
                jobs.append((pname, s, cp, sdir / f"res_{pname}_{s}.json"))
        res_map = run_elastic_games(sim_cmd, stage, "entrepreneur", jobs, env, args.cwd, args.max_cores, args.min_cores, args.headroom)
        # 按 pack -> entrepreneur_id 拆分真实席位得分与胜率
        per_pack: dict[str, dict[str, dict[str, Any]]] = {}
        for pname, _ in pack_cands:
            by_e: dict[str, list[tuple[float, bool, float, float, float]]] = {eid: [] for eid in ENTREPRENEUR_IDS}
            rows = res_map.get(pname, [])
            ok_g = [r for r in rows if r["ok"]]
            for r in ok_g:
                winners = set(r.get("winners") or [])
                for pl in (r.get("players") or []):
                    eid = pl.get("EntrepreneurId") or ""
                    if eid in by_e:
                        by_e[eid].append((
                            float(pl.get("TotalScore", 0)),
                            pl.get("PlayerId") in winners,
                            float(pl.get("FacilitiesBuilt", 0)),
                            float(pl.get("DeclaredStyles", 0)),
                            float(pl.get("GoldVoucher", 0)),
                        ))
            stats: dict[str, dict[str, Any]] = {}
            summary_bits = []
            for eid in ENTREPRENEUR_IDS:
                srows = by_e[eid]
                cnt = len(srows)
                avg_s = sum(x[0] for x in srows) / cnt if cnt else 0.0
                win_r = sum(1.0 for x in srows if x[1]) / cnt if cnt else 0.0
                fac_s = sum(x[2] for x in srows) / cnt if cnt else 0.0
                sty_s = sum(x[3] for x in srows) / cnt if cnt else 0.0
                gld_s = sum(x[4] for x in srows) / cnt if cnt else 0.0
                # 席位适应度 = 席位均分 + 6.0 * (胜率 - 0.25)
                fit = avg_s + 6.0 * (win_r - 0.25) if cnt else -99.0
                stats[eid] = {"n": cnt, "avg": round(avg_s, 2), "win_rate": round(win_r, 3), "fac": round(fac_s, 2), "sty": round(sty_s, 2), "gold": round(gld_s, 2), "fit": round(fit, 3)}
                summary_bits.append(f"{ENT_SHORT[eid]}={avg_s:.1f}({cnt})")
            ov = eval_mode_rows(rows)
            stats["_overall"] = ov
            per_pack[pname] = stats
            print(f"  => [{stage}] {pname:18s} | all={ov['avg']:.2f} ({ov['ok']}/{ov['tot']}) | " + " ".join(summary_bits), flush=True)
        return per_pack

    # Stage 1: 6 原型 + 4 组独立随机 LHS 包（每包内 5 位企业家各自独立 LHS 抽样！）
    s1_packs = make_ent_protos()
    lhs_per_ent = {eid: generate_lhs(args.lhs_samples, specs, rng, [dvec]) for eid in ENTREPRENEUR_IDS}
    for i in range(args.lhs_samples):
        s1_packs.append((f"lhs_{i+1:02d}", {eid: lhs_per_ent[eid][i] for eid in ENTREPRENEUR_IDS}))

    s1_stats = eval_ent_batch("ent_stage1", s1_packs, args.s1_games)

    # 每位企业家各自选出自己的 Top-2 精英岛（完全独立选择！）
    ent_islands: dict[str, list[dict[str, Any]]] = {}
    for eid in ENTREPRENEUR_IDS:
        cands_e = []
        for pname, emap in s1_packs:
            st = s1_stats[pname][eid]
            if st["n"] >= 2:
                cands_e.append({"name": pname, "vec": emap[eid], "fit": st["fit"], "stats": st})
        cands_e.sort(key=lambda x: x["fit"], reverse=True)
        top2 = cands_e[:2] if len(cands_e) >= 2 else (cands_e or [{"name": "default", "vec": dict(dvec), "fit": 0.0, "stats": {}}])
        ent_islands[eid] = top2
        print(f"  [ENT INIT {ENT_SHORT[eid]}] top={[ (x['name'], x['fit']) for x in top2 ]}", flush=True)

    # Stage 2/3: 多轮 5 企业家并行独立演化（每轮 3 个组合包 × s3_games 局）
    for rd in range(1, args.iters + 1):
        scale = 0.80 if rd <= max(2, args.iters // 2) else 0.45
        rpacks: list[tuple[str, dict[str, dict[str, float]]]] = []
        for slot in range(3):
            emap: dict[str, dict[str, float]] = {}
            for eid in ENTREPRENEUR_IDS:
                isls = ent_islands[eid]
                base_v = isls[0]["vec"]
                if slot == 0:
                    # 岛 0：当前冠军局部高斯精修
                    emap[eid] = mutate_vec(base_v, specs, rng, scale * 0.75, 6)
                elif slot == 1 and len(isls) >= 2:
                    # 岛 1：冠亚军 DE 差分重组
                    emap[eid] = de_vec(base_v, isls[1]["vec"], dvec, specs, rng, 0.55 * scale, 0.45, 0.25 * scale)
                else:
                    # 岛 2：大步长探索
                    emap[eid] = mutate_vec(isls[-1]["vec"], specs, rng, scale * 1.10, 9)
            rpacks.append((f"r{rd}_pack{slot+1}", emap))

        rstats = eval_ent_batch(f"ent_r{rd}", rpacks, args.s3_games)
        for eid in ENTREPRENEUR_IDS:
            for pname, emap in rpacks:
                st = rstats[pname][eid]
                if st["n"] >= max(2, int(args.s3_games * 0.5)) and st["fit"] > ent_islands[eid][0]["fit"] + 0.25:
                    print(f"  [{ENT_SHORT[eid]} IMPROVED] {ent_islands[eid][0]['fit']:.2f} -> {st['fit']:.2f} ({pname}, avg={st['avg']:.2f}, wr={st['win_rate']:.2f})", flush=True)
                    ent_islands[eid].insert(0, {"name": pname, "vec": dict(emap[eid]), "fit": st["fit"], "stats": st})
                    ent_islands[eid] = ent_islands[eid][:2]

    # 合并 5 位各自最优第三层参数，过 Quiz 并做大样本盲测
    final_ent_vecs = {eid: ent_islands[eid][0]["vec"] for eid in ENTREPRENEUR_IDS}
    final_cfg = out_dir / "best_entrepreneurs_bundle.json"
    final_cfg.write_text(json.dumps(build_ent_bundle(base_bundle, final_ent_vecs, "final_5ent"), ensure_ascii=False, indent=2), encoding="utf-8")
    quiz = run_quiz_gate(sim_cmd, final_cfg, env, args.cwd)
    print(f"[QUIZ 5-ENTREPRENEURS] -> {quiz[1]}/{quiz[2]} ({'PASS' if quiz[0] else 'FAIL'})", flush=True)

    blind_stats = eval_ent_batch("ent_stage4_blind", [("blind_5ent", final_ent_vecs)], args.blind_games)["blind_5ent"]
    ov = blind_stats["_overall"]
    summary = {
        "task": "entrepreneurs_l3",
        "quiz": {"passed": quiz[0], "score": quiz[1], "total": quiz[2]},
        "blind_overall": ov,
        "blind_by_entrepreneur": {eid: blind_stats[eid] for eid in ENTREPRENEUR_IDS},
        "final_ent_vecs": final_ent_vecs,
        "best_bundle_path": str(final_cfg),
        "total_unique_seeds": len(seed_gen.used),
    }
    (out_dir / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")

    lines = [
        "# 5 位企业家第三层独立共演化训练报告（锁定第一层 & 统一第二层）", "",
        f"- 独立随机种子总数：`{len(seed_gen.used)}` | Quiz 门禁：`{quiz[1]}/{quiz[2]}`（{'PASS' if quiz[0] else 'FAIL'}）",
        f"- **合体大样本盲测总均分**：**`{ov['avg']:.2f}`** | 胜者均分：`{ov['win']:.2f}` | 均建房：`{ov['fac']:.2f}` | 均样式：`{ov['sty']:.2f}` | 终局余金：`{ov['gold']:.2f}` | 完成：`{ov['ok']}/{ov['tot']}`", "",
        "| 企业家 | 盲测场次 | 席位均分 | 胜率 | 均建房 | 均样式 | 终局余金 | 来源 |",
        "|---|---:|---:|---:|---:|---:|---:|---|",
    ]
    for eid in ENTREPRENEUR_IDS:
        st = blind_stats[eid]
        src = ent_islands[eid][0]["name"]
        lines.append(f"| `{eid}` ({ENT_SHORT[eid]}) | {st['n']} | **{st['avg']:.2f}** | {st['win_rate']*100:.1f}% | {st['fac']:.2f} | {st['sty']:.2f} | {st['gold']:.2f} | `{src}` |")
    (out_dir / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"[DONE 5-ENTREPRENEURS] blind overall={ov['avg']:.2f} ({ov['ok']}/{ov['tot']})", flush=True)


def main() -> None:
    p = argparse.ArgumentParser(description="第三层独立分流多峰训练器（4 模式 + 5 企业家，锁定一层 & 统一二层）")
    p.add_argument("--task", choices=["mode", "entrepreneurs"], required=True)
    p.add_argument("--mode", default="core", help="mode 任务目标：core | enterprise | infected | entrepreneur")
    p.add_argument("--base-env-bundle", default="", help="entrepreneurs 任务所依赖的 entrepreneur 环境第三层基座 JSON")
    p.add_argument("--warm-start-summary", default="", help="mode 任务热启动：从上一阶段 summary.json 读取 best_vec 追加进阶段 1 原型")
    p.add_argument("--sim-exe", required=True)
    p.add_argument("--dotnet-exe", default="dotnet")
    p.add_argument("--out-dir", required=True)
    p.add_argument("--cwd", default="/ext/wang_zilong/NoMadCity")
    p.add_argument("--max-cores", type=int, default=16)
    p.add_argument("--min-cores", type=int, default=4)
    p.add_argument("--headroom", type=int, default=26)
    p.add_argument("--lhs-samples", type=int, default=6)
    p.add_argument("--top-peaks", type=int, default=4)
    p.add_argument("--num-islands", type=int, default=3)
    p.add_argument("--no-prototypes", action="store_true", help="去掉所有手写 proto 原型，100% 从纯随机 LHS 起点开始演化")
    p.add_argument("--s1-games", type=int, default=4)
    p.add_argument("--s2-games", type=int, default=6)
    p.add_argument("--s3-games", type=int, default=6)
    p.add_argument("--iters", type=int, default=4)
    p.add_argument("--blind-games", type=int, default=16)
    p.add_argument("--seed", type=int, default=20261208)
    p.add_argument("--dry-run", action="store_true")
    args = p.parse_args()

    env = dict(os.environ)
    if "DOTNET_ROOT" not in env:
        hd = Path.home() / ".dotnet"
        if hd.exists():
            env["DOTNET_ROOT"] = str(hd)
            env["PATH"] = f"{hd}:{env.get('PATH', '')}"

    sim_cmd = resolve_sim_cmd(args.sim_exe, args.dotnet_exe)
    if args.task == "mode":
        run_mode_task(args, sim_cmd, env)
    else:
        run_entrepreneurs_task(args, sim_cmd, env)


if __name__ == "__main__":
    main()
