#!/usr/bin/env python3
"""高维（264 ~ 318 维）正交对偶自然进化策略训练器（Block-Orthogonal Antithetic OpenAI-ES + AdamW）：

专为全 8 回合独立无插值曲线（20 条效果曲线 + 5 条资源曲线 = 200 维）+ 全量解耦战术/空间/区控/经济公式参数（118 维）设计：
1. 蛇形同局对偶抗方差评估（Snake-Seated Antithetic Common-Random-Numbers 2v2 Duel）：
   - 同一随机种子对局内，席位 (P1, P4) 与 (P2, P3) 平均先后手严格同为 2.5 vs 2.5（奇偶对局再对称翻转）；
   - 正扰动 θ+ 与负扰动 θ- 在完全相同的地图、事件牌序与设施市场下同台直接竞争（同时捕获绝对发育效率与区控/抢矿/卡路零和博弈能力），消除 >80% 牌序环境方差；
2. 块正交全维扰动（Modified Gram-Schmidt Orthogonalized Perturbations）：
   - 每代 K 局对偶博弈在 R^D（D ≈ 264~318）中采样严格正交的各向同性方向，单代 1 波并行即可无冗余更新全部 ~300 维参数；
3. 零先验无偏平线初始化（--init neutral）：
   - 所有资源与效果的 8 回合曲线统一从 c = [0,0,0,0,0,0,0,0]（1.0x 账面静态平线）出发，绝不注入任何人工手写斜率或高矿价原型；
4. AdamW 动量自适应步长 + 中心点无噪自对弈盲测 + 与现行内置 hard_auto 的同局正面对抗（Head-to-Head Duel）双重验收；
5. 全程捕获并归档任何硬异常 / 死锁 / 超步数故障，礼貌弹性调度（nice -n 12，动态避让服务器负载）。
"""
from __future__ import annotations

import argparse
import json
import math
import os
import random
import shutil
import subprocess
import time
from pathlib import Path
from typing import Any


def _curve8_specs(
    prefix: str,
    neutral: float,
    lo: float,
    hi: float,
    sigma: float,
    scope: str,
) -> list[tuple[str, float, float, float, float, str]]:
    return [(f"{prefix}_r{r}", neutral, lo, hi, sigma, scope) for r in range(1, 9)]


def _extract_curve8(vec: dict[str, float], prefix: str) -> list[float]:
    return [round(float(vec[f"{prefix}_r{r}"]), 4) for r in range(1, 9)]


# ==============================================================================
# 1. 全量高维可配置参数目录（core=267 维 | enterprise=306 维 | infected/entrepreneur=329 维）
# 格式: (key, neutral_init, lo, hi, scale_sigma, scope)
# scope: "all" | "ent" (enterprise/infected/entrepreneur) | "inf" (infected/entrepreneur)
# 所有 8 回合曲线的 neutral_init 严格为 0.0（纯 1.0x 第一层账面平线，零人工预设倾向）！
# ==============================================================================
HIGH_DIM_SPECS: list[tuple[str, float, float, float, float, str]] = [
    # --- A. 5 条资源 8 回合独立转化曲线 (40 维，宽范围 [-1.00, +2.50]，全 0 平线起步) ---
    *_curve8_specs("gold",  0.0, -1.00, 2.50, 0.34, "all"),
    *_curve8_specs("ori",   0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("shard", 0.0, -1.00, 2.50, 0.34, "all"),
    *_curve8_specs("iron",  0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("pure",  0.0, -1.00, 2.50, 0.34, "all"),

    # --- B. 全量 20 条原子效果 8 回合独立价值曲线 (160 维，宽范围 [-1.00, +2.50]，全 0 平线起步) ---
    *_curve8_specs("eff_place",      0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_remove",     0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_replace",    0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_move_inf",   0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_rem_own",    0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_rem_marker", 0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_discard",    0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_main_act",   0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_cover",      0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_build",      0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_city_move",  0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_harvest",    0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_ev_green",   0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_ev_yellow",  0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_ev_red",     0.0, -1.00, 2.50, 0.30, "all"),
    *_curve8_specs("eff_upg",        0.0, -1.00, 2.50, 0.32, "ent"),
    *_curve8_specs("eff_spec",       0.0, -1.00, 2.50, 0.32, "ent"),
    *_curve8_specs("eff_contract",   0.0, -1.00, 2.50, 0.30, "ent"),
    *_curve8_specs("eff_disp",       0.0, -1.00, 2.50, 0.32, "inf"),
    *_curve8_specs("eff_honor",      0.0, -1.00, 2.50, 0.30, "inf"),

    # --- C. 第三层战略规划与留牌参数 (7 ~ 14 维) ---
    ("ar1_hold_scale",       0.75,   0.00,  3.00, 0.30, "all"),
    ("route_rz_bias",        0.00, -18.00, 18.00, 2.80, "all"),
    ("style_cell_penalty",   6.00,   0.00, 18.00, 2.00, "all"),
    ("reservation_scale",    1.00,   0.00,  4.00, 0.40, "all"),
    ("liquidation_scale",    1.00,   0.00,  4.00, 0.40, "all"),
    ("score_conv_scale",     1.00,   0.00,  4.00, 0.40, "all"),
    ("remove_own_syn_scale", 1.00,   0.00,  3.50, 0.35, "all"),
    ("ent_coop_scale",       1.00,   0.00,  4.00, 0.40, "ent"),
    ("wild_style_penalty",   4.20,   0.00, 15.00, 1.80, "inf"),
    ("wild_high_style_b",    4.00,  -5.00, 24.00, 3.00, "inf"),
    ("wild_build_early",     9.00,  -5.00, 28.00, 3.50, "inf"),
    ("wild_build_late",      5.00,  -5.00, 24.00, 3.00, "inf"),
    ("wild_retire_bonus",    4.00,  -5.00, 24.00, 3.00, "inf"),
    ("dispatch_uses_scale",  1.00,   0.00,  3.50, 0.38, "inf"),

    # --- D. 红区 / 蹲坑双姿态方向盘 (20 维) ---
    ("rz_opp_cost",          1.45,   0.20,  3.00, 0.28, "all"),
    ("rz_approach",          9.20,  -5.00, 32.00, 3.20, "all"),
    ("rz_entry",            12.13,  -5.00, 36.00, 3.60, "all"),
    ("rz_move_base",         2.00,  -8.00, 24.00, 2.80, "all"),
    ("rz_unrev_scale",       1.10,   0.00,  3.50, 0.32, "all"),
    ("rz_harvest_scale",     0.70,   0.05,  3.00, 0.28, "all"),
    ("rz_region_scale",      0.68,   0.05,  3.50, 0.32, "all"),
    ("rz_style_gap",         0.97,   0.05,  4.00, 0.35, "all"),
    ("rz_build_prog",       13.67,  -4.00, 30.00, 3.20, "all"),
    ("rz_special_scale",     1.08,   0.10,  3.00, 0.28, "all"),
    ("cp_opp_cost",          0.84,   0.20,  3.00, 0.28, "all"),
    ("cp_approach",          0.90,  -5.00, 24.00, 2.80, "all"),
    ("cp_entry",             3.10,  -5.00, 28.00, 3.00, "all"),
    ("cp_move_base",         4.25,  -8.00, 24.00, 2.80, "all"),
    ("cp_unrev_scale",       1.34,   0.00,  3.50, 0.32, "all"),
    ("cp_harvest_scale",     0.49,   0.05,  3.00, 0.28, "all"),
    ("cp_region_scale",      1.13,   0.05,  3.50, 0.32, "all"),
    ("cp_style_gap",         1.89,   0.05,  4.00, 0.35, "all"),
    ("cp_build_prog",        4.75,  -4.00, 30.00, 3.20, "all"),
    ("cp_special_scale",     1.21,   0.10,  3.00, 0.28, "all"),

    # --- E1. 区控概率曲线与对抗核心 (13 维) ---
    ("ft_opp_harm",          0.37,   0.00,  1.20, 0.14, "all"),
    ("ft_reg_early_w",       0.25,   0.02,  1.00, 0.14, "all"),
    ("ft_reg_abandon",       2.41,   0.80,  8.00, 0.80, "all"),
    ("ft_reg_safe_lead",     3.70,   0.80,  8.00, 0.80, "all"),
    ("ft_reg_round_exp",     1.35,   0.30,  3.50, 0.35, "all"),
    ("ft_reg_lead_base",     0.65,   0.20,  1.50, 0.16, "all"),
    ("ft_reg_lead_decay",    0.30,   0.00,  0.60, 0.08, "all"),
    ("ft_reg_wintie_base",   0.28,   0.05,  0.70, 0.09, "all"),
    ("ft_reg_wintie_decay",  0.18,   0.00,  0.40, 0.06, "all"),
    ("ft_reg_tie_base",      0.24,   0.02,  0.60, 0.08, "all"),
    ("ft_reg_tie_decay",     0.16,   0.00,  0.35, 0.05, "all"),
    ("ft_reg_def_base",      0.20,   0.00,  0.55, 0.08, "all"),
    ("ft_reg_def_exp",       1.50,   0.50,  3.50, 0.35, "all"),

    # --- E2. 红区/外圈空间采集解耦、探索与未揭露期望 (10 维) ---
    ("ft_rz_loc_mult",       1.00,   0.20,  3.50, 0.35, "all"),
    ("ft_out_loc_mult",      1.00,   0.10,  2.50, 0.28, "all"),
    ("ft_harv_offset",       0.55,   0.00,  2.00, 0.22, "all"),
    ("ft_harv_slope",        0.38,   0.05,  1.20, 0.14, "all"),
    ("ft_harv_cap",          3.80,   1.00,  7.50, 0.70, "all"),
    ("ft_harv_slot_scale",   0.36,   0.05,  1.20, 0.14, "all"),
    ("ft_exp_yield_scale",   0.35,   0.00,  1.50, 0.18, "all"),
    ("ft_unrev_red_u",       2.20,   0.50,  5.00, 0.50, "all"),
    ("ft_unrev_yel_u",       1.80,   0.30,  4.50, 0.45, "all"),
    ("ft_unrev_grn_u",       1.50,   0.20,  4.00, 0.40, "all"),

    # --- E3. 城市目的地、邻接辐射、离开留子与红区推进斜率 (14 维) ---
    ("ft_cdest_self_w",      0.55,   0.10,  1.50, 0.18, "all"),
    ("ft_cdest_adj_w",       0.22,   0.00,  0.80, 0.10, "all"),
    ("ft_cdest_h_off",       0.70,   0.00,  2.20, 0.24, "all"),
    ("ft_cdest_h_slope",     0.45,   0.05,  1.20, 0.15, "all"),
    ("ft_cdest_h_cap",       4.50,   1.00,  8.50, 0.80, "all"),
    ("ft_cdep_retain",       0.45,   0.00,  1.00, 0.14, "all"),
    ("ft_rz_app_r1",         0.55,   0.00,  2.00, 0.24, "all"),
    ("ft_rz_app_r2",         0.85,   0.00,  2.50, 0.28, "all"),
    ("ft_rz_app_r3",         1.25,   0.00,  3.00, 0.32, "all"),
    ("ft_rz_ent_r4",         1.15,   0.00,  2.50, 0.28, "all"),
    ("ft_rz_ent_r5",         0.90,   0.00,  2.50, 0.28, "all"),
    ("ft_rz_ent_r6",         0.65,   0.00,  2.50, 0.28, "all"),
    ("ft_rz_ent_inner",      0.70,   0.00,  2.00, 0.24, "all"),
    ("ft_twohop_disc",       0.90,   0.20,  1.30, 0.14, "all"),

    # --- E4. 航道过路费与落子/移子/替换/拔子空间奖惩 (18 维) ---
    ("ft_rt_own_w",          2.50,   0.00,  6.50, 0.70, "all"),
    ("ft_rt_opp_w",          2.00,   0.00,  6.50, 0.70, "all"),
    ("ft_rt_h_off",          0.40,   0.00,  1.80, 0.20, "all"),
    ("ft_rt_h_slope",        0.30,   0.05,  1.00, 0.12, "all"),
    ("ft_rt_h_cap",          3.00,   0.80,  6.50, 0.65, "all"),
    ("ft_slot_city_pen",     4.00,   0.00, 12.00, 1.40, "all"),
    ("ft_slot_dup_pen",      2.50,   0.00, 10.00, 1.20, "all"),
    ("ft_mv_own_loss",       0.65,   0.00,  1.30, 0.16, "all"),
    ("ft_mv_opp_swing",      0.35,   0.00,  1.20, 0.16, "all"),
    ("ft_rep_own_pen",      12.00,   2.00, 24.00, 2.50, "all"),
    ("ft_rep_opp_harv",      0.25,   0.00,  1.00, 0.14, "all"),
    ("ft_rep_flat_b",        3.00,  -4.00, 12.00, 1.80, "all"),
    ("ft_rem_own_hloss",     0.65,   0.00,  1.30, 0.16, "all"),
    ("ft_rem_own_base_p",    9.00,   0.00, 20.00, 2.20, "all"),
    ("ft_rem_own_dup_p",     4.00,   0.00, 14.00, 1.60, "all"),
    ("ft_rem_opp_base_b",    2.50,  -2.00, 10.00, 1.40, "all"),
    ("ft_rem_opp_loc_s",     0.12,   0.00,  0.60, 0.08, "all"),
    ("ft_rem_opp_rt_s",      0.75,   0.00,  2.00, 0.24, "all"),

    # --- E5. 城市样式一步匹配与棋盘预留 (10 维) ---
    ("ft_sty_gap_unit",      6.00,   1.00, 16.00, 1.80, "all"),
    ("ft_sty_prim_mult",     1.40,   0.80,  2.60, 0.22, "all"),
    ("ft_sty_tilt_base",     0.75,   0.20,  1.60, 0.18, "all"),
    ("ft_sty_tilt_slope",    0.15,   0.00,  0.50, 0.07, "all"),
    ("ft_sty_imm_mult",      7.50,   2.00, 16.00, 1.60, "all"),
    ("ft_sty_imm_flat",      8.00,  -4.00, 24.00, 2.80, "all"),
    ("ft_sty_multi_mult",    1.35,   0.80,  2.40, 0.20, "all"),
    ("ft_sty_resv_imp",      3.50,  -2.00, 12.00, 1.50, "all"),
    ("ft_sty_resv_prot",     4.00,   0.00, 12.00, 1.40, "all"),
    ("ft_prim_sty_act_b",    6.00,   0.00, 16.00, 1.80, "all"),

    # --- E6. 主行动机会成本、租期配对与交互关系账本 (6 维) ---
    ("ft_main_opp_base",     4.00,   0.00, 12.00, 1.30, "all"),
    ("ft_rent_early",        3.00,   0.00, 10.00, 1.20, "all"),
    ("ft_rent_late",         2.00,   0.00,  8.00, 1.00, "all"),
    ("ft_rel_lambda",        5.00,   0.00, 15.00, 1.60, "all"),
    ("ft_rel_half",         30.00,   5.00, 80.00, 8.00, "all"),
    ("ft_rel_clamp",        12.00,   2.00, 28.00, 2.80, "all"),

    # --- E7. 经济出售变现、资源折扣、企业前瞻、开局选企与特派退牌 (25 维) ---
    ("ft_sale_out_rate",     0.28,   0.00,  0.80, 0.10, "all"),
    ("ft_sale_out_cap",     10.00,   1.00, 24.00, 2.50, "all"),
    ("ft_sale_no_rate",      0.16,   0.00,  0.60, 0.08, "all"),
    ("ft_sale_no_cap",       6.00,   1.00, 18.00, 2.00, "all"),
    ("ft_resv_breach_p",     4.50,   0.00, 14.00, 1.60, "all"),
    ("ft_sale_prev_sp",      0.65,   0.00,  1.60, 0.20, "all"),
    ("ft_sale_prev_rem",     1.20,   0.00,  4.00, 0.45, "all"),
    ("ft_res_disc_val",      3.00,   0.50,  8.00, 0.85, "all"),
    ("ft_shared_inf_r",      0.45,   0.05,  1.20, 0.15, "all"),
    ("ft_ent_fut_slope",     0.34,   0.08,  0.85, 0.10, "ent"),
    ("ft_ent_step2_d",       0.42,   0.10,  0.85, 0.10, "ent"),
    ("ft_ent_step3_d",       0.26,   0.05,  0.65, 0.08, "ent"),
    ("ft_ent_neu_mult",      1.15,   0.50,  2.00, 0.18, "ent"),
    ("ft_ent_prog_scale",    0.55,   0.10,  1.40, 0.16, "ent"),
    ("ft_t1_track_scale",    0.55,   0.10,  1.40, 0.16, "ent"),
    ("ft_t1_lv1_w",          1.25,   0.10,  3.20, 0.35, "ent"),
    ("ft_t1_accel_b",        4.00,  -8.00, 20.00, 2.80, "ent"),
    ("ft_t1_act_spec_b",     4.50,  -8.00, 20.00, 2.80, "ent"),
    ("ft_t1_reseco_b",       3.00,  -8.00, 18.00, 2.50, "ent"),
    ("ft_t1_outlet_b",       3.50,  -8.00, 18.00, 2.50, "ent"),
    ("ft_t1_definf_b",       2.50,  -8.00, 18.00, 2.50, "ent"),
    ("ft_t1_shared_p",       1.50, -12.00, 16.00, 2.50, "ent"),
    ("ft_t1_multikeep_b",    4.00,  -6.00, 18.00, 2.40, "ent"),
    ("ft_disp_ret_basic",    8.00,   0.00, 20.00, 2.20, "inf"),
]


def active_specs_for_mode(mode: str) -> list[tuple[str, float, float, float, float]]:
    allowed = {"all"}
    if mode in ("enterprise", "infected", "standard", "entrepreneur"):
        allowed.add("ent")
    if mode in ("infected", "standard", "entrepreneur"):
        allowed.add("inf")
    return [(k, n, lo, hi, s) for k, n, lo, hi, s, sc in HIGH_DIM_SPECS if sc in allowed]


def u_to_vec(u: list[float], specs: list[tuple[str, float, float, float, float]]) -> dict[str, float]:
    out: dict[str, float] = {}
    for idx, (k, neutral, lo, hi, sigma) in enumerate(specs):
        raw = neutral + u[idx] * sigma
        out[k] = round(max(lo, min(hi, raw)), 4)
    return out


def vec_to_u(vec: dict[str, float], specs: list[tuple[str, float, float, float, float]]) -> list[float]:
    u: list[float] = []
    for k, neutral, lo, hi, sigma in specs:
        val = max(lo, min(hi, float(vec.get(k, neutral))))
        u.append((val - neutral) / max(1e-9, sigma))
    return u


def clamp_u(u: list[float], specs: list[tuple[str, float, float, float, float]]) -> list[float]:
    out: list[float] = []
    for idx, (_, neutral, lo, hi, sigma) in enumerate(specs):
        u_lo = (lo - neutral) / max(1e-9, sigma)
        u_hi = (hi - neutral) / max(1e-9, sigma)
        out.append(max(u_lo, min(u_hi, u[idx])))
    return out


def sample_orthogonal_directions(k_dirs: int, dim: int, rng: random.Random) -> list[list[float]]:
    """在 R^dim 中通过修正 Gram-Schmidt 生成 k_dirs 个相互正交且范数严格为 sqrt(dim) 的各向同性扰动向量。"""
    dirs: list[list[float]] = []
    target_norm = math.sqrt(float(dim))
    while len(dirs) < k_dirs:
        block_size = min(dim, k_dirs - len(dirs))
        basis: list[list[float]] = []
        for _ in range(block_size):
            v = [rng.gauss(0.0, 1.0) for _ in range(dim)]
            for b in basis:
                dot = sum(vi * bi for vi, bi in zip(v, b))
                v = [vi - dot * bi for vi, bi in zip(v, b)]
            nrm = math.sqrt(sum(vi * vi for vi in v))
            if nrm < 1e-8:
                v = [rng.gauss(0.0, 1.0) for _ in range(dim)]
                nrm = math.sqrt(sum(vi * vi for vi in v)) or 1.0
            unit_v = [vi / nrm for vi in v]
            basis.append(unit_v)
            dirs.append([ui * target_norm for ui in unit_v])
    return dirs


def build_highdim_bundle(mode: str, vec: dict[str, float], version_tag: str) -> dict[str, Any]:
    eff_map = [
        ("influence.place",      "eff_place"),
        ("influence.remove",     "eff_remove"),
        ("influence.replace",    "eff_replace"),
        ("influence.move",       "eff_move_inf"),
        ("influence.remove_own", "eff_rem_own"),
        ("card.remove_marker",   "eff_rem_marker"),
        ("card.discard_hand",    "eff_discard"),
        ("action.main",          "eff_main_act"),
        ("character.cover",      "eff_cover"),
        ("facility.build",       "eff_build"),
        ("city.move",            "eff_city_move"),
        ("location.harvest",     "eff_harvest"),
        ("event.green",          "eff_ev_green"),
        ("event.yellow",         "eff_ev_yellow"),
        ("event.red",            "eff_ev_red"),
        ("enterprise.upgrade",   "eff_upg"),
        ("enterprise.special",   "eff_spec"),
        ("reward.contract",      "eff_contract"),
        ("operator.dispatch",    "eff_disp"),
        ("reward.honor",         "eff_honor"),
    ]
    eff_curves: dict[str, list[float]] = {}
    for eff_key, prefix in eff_map:
        if f"{prefix}_r1" in vec:
            eff_curves[eff_key] = _extract_curve8(vec, prefix)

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
    formula_tuning = {
        "OpponentHarmWeight": round(vec["ft_opp_harm"], 4),
        "RegionEarlyWeight": round(vec["ft_reg_early_w"], 4),
        "RegionAbandonDeficit": round(vec["ft_reg_abandon"], 4),
        "RegionSafeLead": round(vec["ft_reg_safe_lead"], 4),
        "RegionRoundExponent": round(vec["ft_reg_round_exp"], 4),
        "RegionLeadScaleBase": round(vec["ft_reg_lead_base"], 4),
        "RegionLeadScaleDecay": round(vec["ft_reg_lead_decay"], 4),
        "RegionWinTieBaseProb": round(vec["ft_reg_wintie_base"], 4),
        "RegionWinTieDecay": round(vec["ft_reg_wintie_decay"], 4),
        "RegionTieProbBase": round(vec["ft_reg_tie_base"], 4),
        "RegionTieProbDecay": round(vec["ft_reg_tie_decay"], 4),
        "RegionDeficitProbBase": round(vec["ft_reg_def_base"], 4),
        "RegionDeficitExponent": round(vec["ft_reg_def_exp"], 4),
        "RedZoneLocationHarvestMult": round(vec["ft_rz_loc_mult"], 4),
        "OuterZoneLocationHarvestMult": round(vec["ft_out_loc_mult"], 4),
        "HarvestBaseOffset": round(vec["ft_harv_offset"], 4),
        "HarvestPerRoundSlope": round(vec["ft_harv_slope"], 4),
        "HarvestHorizonCap": round(vec["ft_harv_cap"], 4),
        "HarvestSlotScale": round(vec["ft_harv_slot_scale"], 4),
        "ExploreFutureYieldScale": round(vec["ft_exp_yield_scale"], 4),
        "UnrevealedRedExpectedUnits": round(vec["ft_unrev_red_u"], 4),
        "UnrevealedYellowExpectedUnits": round(vec["ft_unrev_yel_u"], 4),
        "UnrevealedGreenExpectedUnits": round(vec["ft_unrev_grn_u"], 4),
        "CityDestSelfWeight": round(vec["ft_cdest_self_w"], 4),
        "CityDestAdjWeight": round(vec["ft_cdest_adj_w"], 4),
        "CityDestHorizonOffset": round(vec["ft_cdest_h_off"], 4),
        "CityDestHorizonSlope": round(vec["ft_cdest_h_slope"], 4),
        "CityDestHorizonCap": round(vec["ft_cdest_h_cap"], 4),
        "CityDepartureRetentionRatio": round(vec["ft_cdep_retain"], 4),
        "RedApproachRampR1": round(vec["ft_rz_app_r1"], 4),
        "RedApproachRampR2": round(vec["ft_rz_app_r2"], 4),
        "RedApproachRampR3": round(vec["ft_rz_app_r3"], 4),
        "RedEntryRampR4": round(vec["ft_rz_ent_r4"], 4),
        "RedEntryRampR5": round(vec["ft_rz_ent_r5"], 4),
        "RedEntryRampR6": round(vec["ft_rz_ent_r6"], 4),
        "RedEntryInnerUnrevealedRatio": round(vec["ft_rz_ent_inner"], 4),
        "TwoHopSecondMoveDiscount": round(vec["ft_twohop_disc"], 4),
        "RouteOwnCityTrafficWeight": round(vec["ft_rt_own_w"], 4),
        "RouteOppCityTrafficWeight": round(vec["ft_rt_opp_w"], 4),
        "RouteHorizonOffset": round(vec["ft_rt_h_off"], 4),
        "RouteHorizonSlope": round(vec["ft_rt_h_slope"], 4),
        "RouteHorizonCap": round(vec["ft_rt_h_cap"], 4),
        "SlotOwnCityFootPenalty": round(vec["ft_slot_city_pen"], 4),
        "SlotDuplicateOwnPenalty": round(vec["ft_slot_dup_pen"], 4),
        "MoveOwnFromHarvestLossRatio": round(vec["ft_mv_own_loss"], 4),
        "MoveOppHarvestSwingScale": round(vec["ft_mv_opp_swing"], 4),
        "ReplaceOwnSlotPenalty": round(vec["ft_rep_own_pen"], 4),
        "ReplaceOppHarvestBonusRatio": round(vec["ft_rep_opp_harv"], 4),
        "ReplaceTempoFlatBonus": round(vec["ft_rep_flat_b"], 4),
        "RemoveOwnHarvestLossRatio": round(vec["ft_rem_own_hloss"], 4),
        "RemoveOwnBasePenalty": round(vec["ft_rem_own_base_p"], 4),
        "RemoveOwnDuplicatePenalty": round(vec["ft_rem_own_dup_p"], 4),
        "RemoveOppBaseBonus": round(vec["ft_rem_opp_base_b"], 4),
        "RemoveOppLocResourceScale": round(vec["ft_rem_opp_loc_s"], 4),
        "RemoveOppRouteScale": round(vec["ft_rem_opp_rt_s"], 4),
        "StyleGapBaseUnit": round(vec["ft_sty_gap_unit"], 4),
        "StylePrimaryDirectionMult": round(vec["ft_sty_prim_mult"], 4),
        "StyleScoreTiltBase": round(vec["ft_sty_tilt_base"], 4),
        "StyleScoreTiltSlope": round(vec["ft_sty_tilt_slope"], 4),
        "StyleImmediateScoreMult": round(vec["ft_sty_imm_mult"], 4),
        "StyleImmediateFlatBonus": round(vec["ft_sty_imm_flat"], 4),
        "StyleMultiDeclareMult": round(vec["ft_sty_multi_mult"], 4),
        "StyleReservedSlotImproveBonus": round(vec["ft_sty_resv_imp"], 4),
        "StyleReservedSlotProtectPenalty": round(vec["ft_sty_resv_prot"], 4),
        "PrimaryStyleActionBonus": round(vec["ft_prim_sty_act_b"], 4),
        "MainActionOpportunityBaseCost": round(vec["ft_main_opp_base"], 4),
        "DelayedRemoveRentalBonusEarly": round(vec["ft_rent_early"], 4),
        "DelayedRemoveRentalBonusLate": round(vec["ft_rent_late"], 4),
        "RelationLambda": round(vec["ft_rel_lambda"], 4),
        "RelationHalfScale": round(vec["ft_rel_half"], 4),
        "RelationClampLimit": round(vec["ft_rel_clamp"], 4),
        "SaleLiqWithOutletRate": round(vec["ft_sale_out_rate"], 4),
        "SaleLiqWithOutletCap": round(vec["ft_sale_out_cap"], 4),
        "SaleLiqNoOutletRate": round(vec["ft_sale_no_rate"], 4),
        "SaleLiqNoOutletCap": round(vec["ft_sale_no_cap"], 4),
        "ReservationBreachUnitPenalty": round(vec["ft_resv_breach_p"], 4),
        "SalePreviewSpreadScale": round(vec["ft_sale_prev_sp"], 4),
        "SalePreviewRemainderUnitBonus": round(vec["ft_sale_prev_rem"], 4),
        "ResourceDiscountUnitValue": round(vec["ft_res_disc_val"], 4),
        "SharedCompanyInfluencePlaceRatio": round(vec["ft_shared_inf_r"], 4),
        "EnterpriseFutureTriggerSlope": round(vec.get("ft_ent_fut_slope", 0.34), 4),
        "EnterpriseStep2Discount": round(vec.get("ft_ent_step2_d", 0.42), 4),
        "EnterpriseStep3Discount": round(vec.get("ft_ent_step3_d", 0.26), 4),
        "EnterpriseProgressionNeutralMult": round(vec.get("ft_ent_neu_mult", 1.15), 4),
        "EnterpriseProgressionDeltaScale": round(vec.get("ft_ent_prog_scale", 0.55), 4),
        "T1EnterpriseTrackScoreScale": round(vec.get("ft_t1_track_scale", 0.55), 4),
        "T1InitialLevel1Weight": round(vec.get("ft_t1_lv1_w", 1.25), 4),
        "T1EarlyAcceleratorBonus": round(vec.get("ft_t1_accel_b", 4.00), 4),
        "T1BuildOrActionSpecialBonus": round(vec.get("ft_t1_act_spec_b", 4.50), 4),
        "T1ResourceEconomyBonus": round(vec.get("ft_t1_reseco_b", 3.00), 4),
        "T1ScoreOutletBonus": round(vec.get("ft_t1_outlet_b", 3.50), 4),
        "T1DefenseOrInfluenceBonus": round(vec.get("ft_t1_definf_b", 2.50), 4),
        "T1SharedPoolPreference": round(vec.get("ft_t1_shared_p", 1.50), 4),
        "T1MultiKeepComplementaryBonus": round(vec.get("ft_t1_multikeep_b", 4.00), 4),
        "DispatchReturnBasicCardBonus": round(vec.get("ft_disp_ret_basic", 8.0), 4),
    }
    strat_tuning = {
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
        "StrategicTuning": strat_tuning,
        "FormulaTuning": formula_tuning,
    }

    return {
        "BundleVersion": f"yc.bot_bundle.hdes.{env_key}.{version_tag}",
        "DifficultyId": f"hard_hdes_{env_key}_{version_tag}",
        "StyleId": "balanced",
        "RouteStrategyId": "auto",
        "InheritCurrentBaseProfile": True,
        "ValueProfile": {
            "ProfileVersion": f"yc.value_profile.hdes.{env_key}.{version_tag}",
            "OpponentHarmWeight": formula_tuning["OpponentHarmWeight"],
            "RegionEarlyWeight": formula_tuning["RegionEarlyWeight"],
            "RegionAbandonDeficit": formula_tuning["RegionAbandonDeficit"],
            "RegionSafeLead": formula_tuning["RegionSafeLead"],
            "RoundConversionCurves": env_profile["RoundConversionCurves"],
            "EffectRoundCurves": env_profile["EffectRoundCurves"],
            "Ar1CharacterHoldThresholdScale": env_profile["Ar1CharacterHoldThresholdScale"],
            "StrategicTuning": strat_tuning,
            "FormulaTuning": formula_tuning,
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
            "RelationHalfScale": formula_tuning["RelationHalfScale"],
            "RelationClampLimit": formula_tuning["RelationClampLimit"],
            "Temperature": 0.0,
            "RedZoneOverlay": rz_ov,
            "CampOverlay": cp_ov,
        },
    }


class FreshSeedGen:
    def __init__(self) -> None:
        self.rng = random.SystemRandom()
        self.used: set[int] = set()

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


def run_batch_jobs(
    sim_cmd: list[str],
    stage: str,
    mode: str,
    jobs: list[dict[str, Any]],
    env: dict[str, str],
    cwd: str,
    max_cores: int,
    min_cores: int,
    headroom: int,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
) -> list[dict[str, Any]]:
    """通用单局粒度礼貌弹性调度队列（同时支持 4 席同参 benchmark 与蛇形 2v2 --seat-configs 对偶对抗）。"""
    t0 = time.time()
    pending = list(jobs)
    running: list[tuple[subprocess.Popen[Any], dict[str, Any], float, Any]] = []
    finished: list[dict[str, Any]] = []
    cli_mode = "standard" if mode == "infected" else mode
    tot = len(jobs)

    while pending or running:
        still = []
        for item in running:
            proc, jb, st, fh = item
            rc = proc.poll()
            if rc is None:
                still.append(item)
            else:
                fh.close()
                dt = time.time() - st
                out_json: Path = jb["out_json"]
                log_path = Path(str(out_json).replace(".json", ".log"))
                res: dict[str, Any] = {**jb, "rc": rc, "ok": False, "dt": round(dt, 1)}
                if rc == 0 and out_json.exists():
                    try:
                        d = json.loads(out_json.read_text(encoding="utf-8"))
                        if d.get("Succeeded", 0) >= 1:
                            ba = d.get("BoardAvg") or {}
                            gd = (d.get("GamesDetail") or [{}])[0]
                            res.update({
                                "ok": True,
                                "avg": float(d.get("AllSeatAvgScore", 0.0)),
                                "win": float(d.get("WinnerAvgScore", 0.0)),
                                "fac": float(ba.get("FacilitiesBuilt", 0.0)),
                                "sty": float(ba.get("DeclaredStyles", 0.0)),
                                "pure": float(ba.get("PureOriginium", 0.0)),
                                "gold": float(ba.get("GoldVoucher", 0.0)),
                                "players": gd.get("Players") or [],
                                "winners": set(gd.get("WinnerPlayerIds") or []),
                            })
                    except Exception:
                        pass
                if not res["ok"]:
                    fail_reason, log_tail = _extract_error_snippet(log_path, out_json, rc)
                    err_dir.mkdir(parents=True, exist_ok=True)
                    saved_log = err_dir / f"{stage}_{jb['tag']}_{jb['seed']}.log"
                    try:
                        saved_log.write_text(
                            f"stage={stage}\ntag={jb['tag']}\nseed={jb['seed']}\nrc={rc}\nreason={fail_reason}\n\n{log_tail}\n",
                            encoding="utf-8",
                        )
                    except Exception:
                        pass
                    err_rec = {
                        "stage": stage, "tag": jb["tag"], "seed": jb["seed"],
                        "rc": rc, "failure_reason": fail_reason, "saved_error_log": str(saved_log),
                    }
                    hard_errors.append(err_rec)
                    print(f"    [HARD-ERROR] {stage} {jb['tag']} seed={jb['seed']} rc={rc} reason={fail_reason[:220]}", flush=True)
                finished.append(res)
        running = still

        target = elastic_slots(len(running), max_cores, min_cores, headroom)
        while pending and len(running) < target:
            jb = pending.pop(0)
            out_json = jb["out_json"]
            fh = open(str(out_json).replace(".json", ".log"), "w", encoding="utf-8")
            cmd = [
                "nice", "-n", "12",
                *sim_cmd,
                "benchmark",
                "--mode", cli_mode,
                "--players", "4",
                "--policy", "hard_auto",
                "--seeds", str(jb["seed"]),
                "--parallel", "1",
                "--in-process",
                "--out", str(out_json),
            ]
            if "seat_configs" in jb:
                cmd.extend(["--seat-configs", ",".join(jb["seat_configs"])])
            else:
                cmd.extend(["--policy-config", str(jb["cfg_path"])])
            proc = subprocess.Popen(cmd, cwd=cwd, env=env, stdout=fh, stderr=subprocess.STDOUT)
            running.append((proc, jb, time.time(), fh))
            time.sleep(0.10)
        if running:
            time.sleep(0.8)

    ok_cnt = sum(1 for r in finished if r["ok"])
    print(f"  [{stage}] finished {ok_cnt}/{tot} games in {time.time()-t0:.1f}s", flush=True)
    return finished


def score_snake_duel(res: dict[str, Any], a_seats: tuple[int, int]) -> tuple[float, float, float, float]:
    """返回 (a_avg_score, b_avg_score, a_win_share, b_win_share)。"""
    a_set = set(a_seats)
    players = res.get("players") or []
    winners: set[int] = res.get("winners") or set()
    a_scores = [float(p.get("TotalScore", 0.0)) for p in players if int(p.get("PlayerId", 0)) in a_set]
    b_scores = [float(p.get("TotalScore", 0.0)) for p in players if int(p.get("PlayerId", 0)) not in a_set]
    a_avg = sum(a_scores) / len(a_scores) if a_scores else 0.0
    b_avg = sum(b_scores) / len(b_scores) if b_scores else 0.0
    if winners:
        a_w = sum(1.0 for w in winners if w in a_set) / len(winners)
        b_w = sum(1.0 for w in winners if w not in a_set) / len(winners)
    else:
        a_w = b_w = 0.5
    return a_avg, b_avg, a_w, b_w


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


def evaluate_checkpoint(
    tag: str,
    mode: str,
    vec: dict[str, float],
    n_self_games: int,
    n_duel_games: int,
    work_dir: Path,
    seed_gen: FreshSeedGen,
    sim_cmd: list[str],
    env: dict[str, str],
    args: argparse.Namespace,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
) -> dict[str, Any]:
    cdir = work_dir / f"ckpt_{tag}"
    cdir.mkdir(parents=True, exist_ok=True)
    cfg = cdir / "center.json"
    cfg.write_text(json.dumps(build_highdim_bundle(mode, vec, tag), ensure_ascii=False, indent=2), encoding="utf-8")

    jobs: list[dict[str, Any]] = []
    for i, s in enumerate(seed_gen.draw(n_self_games)):
        jobs.append({
            "kind": "self", "tag": f"{tag}_self_{i}", "seed": s,
            "cfg_path": cfg, "out_json": cdir / f"self_{s}.json",
        })
    for i, s in enumerate(seed_gen.draw(n_duel_games)):
        a_seats = (1, 4) if i % 2 == 0 else (2, 3)
        seat_cfgs = [str(cfg) if p in a_seats else "hard_auto" for p in (1, 2, 3, 4)]
        jobs.append({
            "kind": "duel", "tag": f"{tag}_duel_{i}", "seed": s,
            "a_seats": a_seats, "seat_configs": seat_cfgs,
            "out_json": cdir / f"duel_{s}.json",
        })

    rows = run_batch_jobs(sim_cmd, f"ckpt_{tag}", mode, jobs, env, args.cwd, args.max_cores, args.min_cores, args.headroom, err_dir, hard_errors)
    self_ok = [r for r in rows if r["kind"] == "self" and r["ok"]]
    duel_ok = [r for r in rows if r["kind"] == "duel" and r["ok"]]

    s_avg = sum(r["avg"] for r in self_ok) / len(self_ok) if self_ok else 0.0
    s_win = sum(r["win"] for r in self_ok) / len(self_ok) if self_ok else 0.0
    s_fac = sum(r["fac"] for r in self_ok) / len(self_ok) if self_ok else 0.0
    s_sty = sum(r["sty"] for r in self_ok) / len(self_ok) if self_ok else 0.0
    s_pure = sum(r["pure"] for r in self_ok) / len(self_ok) if self_ok else 0.0
    s_gold = sum(r["gold"] for r in self_ok) / len(self_ok) if self_ok else 0.0

    margins: list[float] = []
    win_shares: list[float] = []
    cand_duel_scores: list[float] = []
    base_duel_scores: list[float] = []
    for r in duel_ok:
        ca, ba, cw, _ = score_snake_duel(r, r["a_seats"])
        margins.append(ca - ba)
        win_shares.append(cw)
        cand_duel_scores.append(ca)
        base_duel_scores.append(ba)

    d_margin = sum(margins) / len(margins) if margins else 0.0
    d_winrate = sum(win_shares) / len(win_shares) if win_shares else 0.5
    d_cand = sum(cand_duel_scores) / len(cand_duel_scores) if cand_duel_scores else 0.0
    d_base = sum(base_duel_scores) / len(base_duel_scores) if base_duel_scores else 0.0

    # 综合评分：正面对抗净胜分权重最高（直接检验是否真比现行基线强），兼顾 4 席自对弈总分水平
    combined = s_avg + 1.5 * d_margin + 4.0 * (d_winrate - 0.5)
    shutil.rmtree(cdir, ignore_errors=True)
    info = {
        "tag": tag,
        "combined": round(combined, 3),
        "self_avg": round(s_avg, 2),
        "self_win": round(s_win, 2),
        "self_fac": round(s_fac, 2),
        "self_sty": round(s_sty, 2),
        "self_pure": round(s_pure, 2),
        "self_gold": round(s_gold, 2),
        "self_ok": f"{len(self_ok)}/{n_self_games}",
        "duel_margin": round(d_margin, 2),
        "duel_win_share": round(d_winrate, 3),
        "duel_cand_avg": round(d_cand, 2),
        "duel_base_avg": round(d_base, 2),
        "duel_ok": f"{len(duel_ok)}/{n_duel_games}",
    }
    print(
        f"  => [CKPT {tag:8s}] combined={info['combined']:.2f} | "
        f"duel vs hard_auto: margin={info['duel_margin']:+.2f} VP ({info['duel_cand_avg']:.2f} vs {info['duel_base_avg']:.2f}, win={info['duel_win_share']*100:.1f}%) | "
        f"self4p: avg={info['self_avg']:.2f} win={info['self_win']:.2f} fac={info['self_fac']:.2f} sty={info['self_sty']:.2f} gold={info['self_gold']:.2f}",
        flush=True,
    )
    return info


def main() -> None:
    p = argparse.ArgumentParser(description="高维（~300 维）块正交蛇形对偶 OpenAI-ES + AdamW 训练器")
    p.add_argument("--mode", required=True, help="core | enterprise | infected | entrepreneur")
    p.add_argument("--init", choices=["neutral", "random"], default="neutral", help="neutral=全0平线无偏起点; random=全空间均匀随机起点")
    p.add_argument("--init-summary", default="", help="可选：从既有 summary.json 热启动加载 best_vec")
    p.add_argument("--gens", type=int, default=12, help="ES 迭代代数")
    p.add_argument("--pairs-per-gen", type=int, default=24, help="每代正交对偶博弈对数 K（单局含 2 席 θ+ vs 2 席 θ-）")
    p.add_argument("--sigma0", type=float, default=0.42, help="初始归一化扰动半径")
    p.add_argument("--sigma-end", type=float, default=0.20, help="末代归一化扰动半径")
    p.add_argument("--lr0", type=float, default=0.22, help="Adam 初始学习率")
    p.add_argument("--lr-end", type=float, default=0.08, help="Adam 末代学习率")
    p.add_argument("--weight-decay", type=float, default=0.012, help="AdamW 对不敏感维度的温和 L2 回归")
    p.add_argument("--curve-smooth", type=float, default=0.035, help="8 回合独立曲线相邻回合温和离散拉普拉斯去噪正则（0 插值、不锁端点）")
    p.add_argument("--eval-every", type=int, default=4, help="每隔多少代跑一次无噪中心自对弈 + 基线对抗验收")
    p.add_argument("--ckpt-games", type=int, default=12, help="检查点自对弈与基线对抗各自的局数")
    p.add_argument("--blind-games", type=int, default=24, help="最终独立盲测 4 席自对弈局数")
    p.add_argument("--final-duel-games", type=int, default=16, help="最终独立同局对抗内置 hard_auto 局数")
    p.add_argument("--sim-exe", required=True)
    p.add_argument("--dotnet-exe", default="dotnet")
    p.add_argument("--out-dir", required=True)
    p.add_argument("--cwd", default="/ext/wang_zilong/NoMadCity")
    p.add_argument("--max-cores", type=int, default=28)
    p.add_argument("--min-cores", type=int, default=6)
    p.add_argument("--headroom", type=int, default=18)
    p.add_argument("--seed", type=int, default=20261211)
    p.add_argument("--dry-run", action="store_true")
    args = p.parse_args()

    mode = "infected" if args.mode in ("standard", "enterprise_infected") else args.mode
    specs = active_specs_for_mode(mode)
    dim = len(specs)
    spec_idx_by_key = {k: idx for idx, (k, *_) in enumerate(specs)}
    curve_groups: list[list[int]] = []
    for idx, (k, *_) in enumerate(specs):
        if not k.startswith("ft_") and k.endswith("_r1"):
            prefix = k[:-3]
            grp = [spec_idx_by_key[f"{prefix}_r{r}"] for r in range(1, 9) if f"{prefix}_r{r}" in spec_idx_by_key]
            if len(grp) == 8:
                curve_groups.append(grp)
    curve_dims = sum(len(g) for g in curve_groups)
    non_curve_dims = dim - curve_dims

    if args.dry_run:
        print(f"[DRY-RUN HighDim-ES mode={mode}] total_dims={dim} (curve_dims={curve_dims}, non_curve_dims={non_curve_dims}), init={args.init}")
        return

    env = dict(os.environ)
    if "DOTNET_ROOT" not in env:
        hd = Path.home() / ".dotnet"
        if hd.exists():
            env["DOTNET_ROOT"] = str(hd)
            env["PATH"] = f"{hd}:{env.get('PATH', '')}"
    sim_cmd = resolve_sim_cmd(args.sim_exe, args.dotnet_exe)

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    err_dir = out_dir / "errors"
    rng = random.Random(args.seed)
    seed_gen = FreshSeedGen()
    hard_errors: list[dict[str, Any]] = []

    if args.init_summary and Path(args.init_summary).exists():
        init_vec = json.loads(Path(args.init_summary).read_text(encoding="utf-8"))["best_vec"]
        u = clamp_u(vec_to_u(init_vec, specs), specs)
        print(f"[INIT] Warm-started from {args.init_summary}", flush=True)
    elif args.init == "random":
        rand_vec = {k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}
        u = clamp_u(vec_to_u(rand_vec, specs), specs)
        print(f"[INIT] Uniform random start across {dim} dims", flush=True)
    else:
        u = [0.0] * dim
        print(f"[INIT] Neutral unbiased start (all {curve_dims} curve dims = 0.0 flat book price, {non_curve_dims} formula dims = neutral)", flush=True)

    m = [0.0] * dim
    v = [0.0] * dim
    beta1, beta2, eps_adam = 0.80, 0.96, 1e-8

    history: list[dict[str, Any]] = []
    ckpts: list[tuple[dict[str, Any], list[float]]] = []

    # Gen 0 初始起点基准快照
    ck0 = evaluate_checkpoint("gen00", mode, u_to_vec(u, specs), args.ckpt_games, args.ckpt_games, out_dir, seed_gen, sim_cmd, env, args, err_dir, hard_errors)
    ckpts.append((ck0, list(u)))

    for gen in range(1, args.gens + 1):
        frac = (gen - 1) / max(1, args.gens - 1) if args.gens > 1 else 1.0
        cos_w = 0.5 * (1.0 + math.cos(math.pi * frac))
        sigma = args.sigma_end + (args.sigma0 - args.sigma_end) * cos_w
        lr = args.lr_end + (args.lr0 - args.lr_end) * cos_w

        gdir = out_dir / f"gen_{gen:02d}"
        gdir.mkdir(parents=True, exist_ok=True)
        eps_list = sample_orthogonal_directions(args.pairs_per_gen, dim, rng)

        jobs: list[dict[str, Any]] = []
        eff_eps_list: list[list[float]] = []

        for k_idx, eps_vec in enumerate(eps_list):
            u_plus = clamp_u([u[i] + sigma * eps_vec[i] for i in range(dim)], specs)
            u_minus = clamp_u([u[i] - sigma * eps_vec[i] for i in range(dim)], specs)
            # 按真实截断后的对称有效步长回算方向，防止边界处虚假梯度堆积
            eff_eps = [(u_plus[i] - u_minus[i]) / max(1e-9, 2.0 * sigma) for i in range(dim)]
            eff_eps_list.append(eff_eps)

            vec_p = u_to_vec(u_plus, specs)
            vec_m = u_to_vec(u_minus, specs)
            cp = gdir / f"p_{k_idx:02d}.json"
            cm = gdir / f"m_{k_idx:02d}.json"
            cp.write_text(json.dumps(build_highdim_bundle(mode, vec_p, f"g{gen}p{k_idx}"), ensure_ascii=False), encoding="utf-8")
            cm.write_text(json.dumps(build_highdim_bundle(mode, vec_m, f"g{gen}m{k_idx}"), ensure_ascii=False), encoding="utf-8")

            s = seed_gen.draw(1)[0]
            plus_seats = (1, 4) if k_idx % 2 == 0 else (2, 3)
            seat_cfgs = [str(cp) if seat in plus_seats else str(cm) for seat in (1, 2, 3, 4)]
            jobs.append({
                "k_idx": k_idx,
                "tag": f"g{gen:02d}_k{k_idx:02d}",
                "seed": s,
                "plus_seats": plus_seats,
                "seat_configs": seat_cfgs,
                "out_json": gdir / f"duel_{k_idx:02d}_{s}.json",
            })

        print(f"[Gen {gen:02d}/{args.gens}] {args.pairs_per_gen} orthogonal antithetic 2v2 games (dims={dim}, sigma={sigma:.3f}, lr={lr:.3f})", flush=True)
        rows = run_batch_jobs(sim_cmd, f"gen{gen:02d}", mode, jobs, env, args.cwd, args.max_cores, args.min_cores, args.headroom, err_dir, hard_errors)
        shutil.rmtree(gdir, ignore_errors=True)

        valid_pairs: list[tuple[int, float, float]] = []
        board_avgs: list[float] = []
        for r in rows:
            if not r["ok"]:
                continue
            pa, ma, pw, mw = score_snake_duel(r, r["plus_seats"])
            diff = (pa - ma) + 2.5 * (pw - mw)
            valid_pairs.append((int(r["k_idx"]), diff, pa - ma))
            board_avgs.append(float(r["avg"]))

        if not valid_pairs:
            print(f"  [WARN Gen {gen:02d}] No valid antithetic pairs completed; skipping update.", flush=True)
            continue

        mean_d = sum(x[1] for x in valid_pairs) / len(valid_pairs)
        var_d = sum((x[1] - mean_d) ** 2 for x in valid_pairs) / max(1, len(valid_pairs) - 1)
        std_d = max(0.5, math.sqrt(var_d))

        grad = [0.0] * dim
        for k_idx, raw_d, _ in valid_pairs:
            # 零中心抗离群标准化（保留正负对偶不对称信号，不减去 mean_d，因 E[d]=0 且同方向正偏本身就是二阶曲率/边界增益）
            norm_d = max(-2.5, min(2.5, raw_d / std_d))
            e_vec = eff_eps_list[k_idx]
            for i in range(dim):
                grad[i] += norm_d * e_vec[i]
        inv_k = 1.0 / len(valid_pairs)
        grad = [g * inv_k for g in grad]

        bc1 = 1.0 - (beta1 ** gen)
        bc2 = 1.0 - (beta2 ** gen)
        u_prev = list(u)
        laplacian_reg = [0.0] * dim
        if args.curve_smooth > 0.0:
            for grp in curve_groups:
                laplacian_reg[grp[0]] = 0.5 * (u_prev[grp[0]] - u_prev[grp[1]])
                for r_i in range(1, 7):
                    laplacian_reg[grp[r_i]] = u_prev[grp[r_i]] - 0.5 * (u_prev[grp[r_i - 1]] + u_prev[grp[r_i + 1]])
                laplacian_reg[grp[7]] = 0.5 * (u_prev[grp[7]] - u_prev[grp[6]])

        step_norm_sq = 0.0
        for i in range(dim):
            m[i] = beta1 * m[i] + (1.0 - beta1) * grad[i]
            v[i] = beta2 * v[i] + (1.0 - beta2) * (grad[i] * grad[i])
            m_hat = m[i] / bc1
            v_hat = v[i] / bc2
            adam_step = m_hat / (math.sqrt(v_hat) + eps_adam)
            delta_u = lr * (adam_step - args.weight_decay * u_prev[i] - args.curve_smooth * laplacian_reg[i])
            u[i] += delta_u
            step_norm_sq += delta_u * delta_u
        u = clamp_u(u, specs)

        u_rms = math.sqrt(sum(ui * ui for ui in u) / dim)
        step_rms = math.sqrt(step_norm_sq / dim)
        b_avg = sum(board_avgs) / len(board_avgs)
        max_abs_diff = max(abs(x[2]) for x in valid_pairs)
        rec = {
            "gen": gen, "sigma": round(sigma, 4), "lr": round(lr, 4),
            "valid_pairs": len(valid_pairs), "pair_board_avg": round(b_avg, 2),
            "diff_std": round(std_d, 2), "max_score_swing": round(max_abs_diff, 2),
            "u_rms": round(u_rms, 4), "step_rms": round(step_rms, 4),
        }
        history.append(rec)
        print(f"  [Gen {gen:02d} Update] pair_board_avg={b_avg:.2f} diff_std={std_d:.2f} step_rms={step_rms:.4f} u_rms={u_rms:.4f}", flush=True)

        if gen % args.eval_every == 0 or gen == args.gens:
            ck = evaluate_checkpoint(f"gen{gen:02d}", mode, u_to_vec(u, specs), args.ckpt_games, args.ckpt_games, out_dir, seed_gen, sim_cmd, env, args, err_dir, hard_errors)
            ckpts.append((ck, list(u)))

    # 选取训练期间综合对抗与自对弈最强检查点（排除 gen00 若后续有正提升）
    trained_ckpts = ckpts[1:] if len(ckpts) > 1 else ckpts
    best_ck, best_u = max(trained_ckpts, key=lambda item: item[0]["combined"])
    if ckpts[0][0]["combined"] > best_ck["combined"] + 1.0:
        print(f"[NOTE] gen00 ({ckpts[0][0]['combined']:.2f}) significantly exceeded best trained ckpt ({best_ck['combined']:.2f}); keeping best trained ckpt for blind verification.", flush=True)

    best_vec = u_to_vec(best_u, specs)
    best_cfg = out_dir / "best_bundle.json"
    best_cfg.write_text(json.dumps(build_highdim_bundle(mode, best_vec, "winner"), ensure_ascii=False, indent=2), encoding="utf-8")

    quiz = run_quiz_gate(sim_cmd, best_cfg, env, args.cwd)
    print(f"[QUIZ {mode}] {best_ck['tag']} -> {quiz[1]}/{quiz[2]} ({'PASS' if quiz[0] else 'FAIL'})", flush=True)

    final_eval = evaluate_checkpoint(
        "final_blind", mode, best_vec,
        args.blind_games, args.final_duel_games,
        out_dir, seed_gen, sim_cmd, env, args, err_dir, hard_errors,
    )

    summary = {
        "task": "highdim_orthogonal_es",
        "mode": mode,
        "init": args.init,
        "total_dims": dim,
        "curve_dims": curve_dims,
        "non_curve_dims": non_curve_dims,
        "best_ckpt_tag": best_ck["tag"],
        "gen0_eval": ckpts[0][0],
        "best_ckpt_eval": best_ck,
        "final_blind_eval": final_eval,
        "quiz": {"passed": quiz[0], "score": quiz[1], "total": quiz[2]},
        "history": history,
        "checkpoints": [c[0] for c in ckpts],
        "best_vec": best_vec,
        "best_bundle_path": str(best_cfg),
        "total_unique_seeds": len(seed_gen.used),
        "hard_error_count": len(hard_errors),
        "hard_errors": hard_errors,
    }
    (out_dir / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")

    lines = [
        f"# 高维（`{dim}` 维）正交蛇形对偶 ES 训练报告（模式：`{mode}`，起点：`{args.init}`）",
        "",
        f"- 参数总维度：**`{dim}` 维**（8 回合曲线 **`{curve_dims}` 维** + 非曲线公式与策略 **`{non_curve_dims}` 维**）",
        f"- 优胜检查点：`{best_ck['tag']}` | 独立真随机种子总数：`{len(seed_gen.used)}` | 硬报错数：**`{len(hard_errors)}`**",
        f"- Quiz 校验：`{quiz[1]}/{quiz[2]}`（{'PASS' if quiz[0] else 'FAIL'}）",
        f"- 起点（`gen00` 全 0 平线）基线：4 席均分 `{ckpts[0][0]['self_avg']:.2f}` | 同局对抗内置 `hard_auto` 净胜分 `{ckpts[0][0]['duel_margin']:+.2f}` VP（胜率 `{ckpts[0][0]['duel_win_share']*100:.1f}%`）",
        f"- **最终独立盲测（{args.blind_games} 局 4 席自对弈）**：均分 **`{final_eval['self_avg']:.2f}`** | 胜者均分 `{final_eval['self_win']:.2f}` | 均建房 `{final_eval['self_fac']:.2f}` | 均样式 `{final_eval['self_sty']:.2f}` | 均纯源石 `{final_eval['self_pure']:.2f}` | 终局余金 `{final_eval['self_gold']:.2f}`（完赛 `{final_eval['self_ok']}`）",
        f"- **最终独立正面对抗（{args.final_duel_games} 局蛇形 2v2 对战现行内置 `hard_auto`）**：净胜分 **`{final_eval['duel_margin']:+.2f}` VP**（新模型 `{final_eval['duel_cand_avg']:.2f}` vs 现行内置 `{final_eval['duel_base_avg']:.2f}`，胜场份额 **`{final_eval['duel_win_share']*100:.1f}%`**，完赛 `{final_eval['duel_ok']}`）",
    ]
    if hard_errors:
        lines.extend(["", "## 捕获的硬报错明细", ""])
        for err in hard_errors[:30]:
            lines.append(f"- `{err['stage']}` / `{err['tag']}` / seed=`{err['seed']}` / rc=`{err['rc']}`: `{err['failure_reason'][:260]}`")
    (out_dir / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"[DONE HighDim-ES mode={mode}] blind_self={final_eval['self_avg']:.2f}, duel_vs_hard_auto={final_eval['duel_margin']:+.2f} VP (win={final_eval['duel_win_share']*100:.1f}%), hard_errors={len(hard_errors)}", flush=True)


if __name__ == "__main__":
    main()
