#!/usr/bin/env python3
"""高维（267 ~ 329 维）分数导向 + 胜率导向双种群同局共演化训练器（Dual-Population Co-Evolutionary Orthogonal Antithetic ES + AdamW）：

核心设计（彻底摆脱“4 席零和互撕螃蟹桶陷阱”与“同静态旧版死磕过拟合”）：
1. 每局固定 2 位纯分数导向人机（θ_S）+ 2 位胜率导向人机（θ_W）同台博弈：
   - 纯分数导向种群（Population S, θ_S）：100% 优化自身绝对总分 F_S(p) = TotalScore(p)，零对手扣分、零胜率项；
     拒绝卷入低收益外圈互撕，专注拉高设施直分、高分城市样式、企业合作轨与终局资源转化上限（充当每局高分领跑标杆）；
   - 胜率导向种群（Population W, θ_W）：在同一张牌桌上直面 2 位实时进化的高分标杆 θ_S，
     优化桌内第一名胜场份额 + 对桌内最高分对手的净胜差：
     F_W(p) = 12.0 * WinShare(p) + 0.35 * (TotalScore(p) - max_{q != p} TotalScore(q))；
     既不与静态旧版 hard_auto 死磕，也不能靠低分互殴躺赢——必须兼具高发育效率与针对领跑者的精准卡位反超能力。
2. 同种子镜像对偶零先后手偏差（Mirrored Common-Random-Numbers Snake Antithetic Pairing）：
   - 每个正交方向 k 抽一个真随机种子 s_k，蛇形分配席位（奇偶交替 (P1,P4) vs (P2,P3)，平均顺位严格 2.5 vs 2.5）：
     * 对局 (k, A)：S 席位坐 (S+, S-)，W 席位坐 (W+, W-)；
     * 对局 (k, B)（同种子 s_k 镜像交换）：S 席位坐 (S-, S+)，W 席位坐 (W-, W+)；
   - S+ 与 S-、W+ 与 W- 在完全相同的地图、事件牌堆、设施市场和完全相同的先后手席位上对称实测，先后手偏差严格 = 0.000！
3. 块正交全维扰动（Modified Gram-Schmidt）+ AdamW + 8 回合独立曲线温和离散拉普拉斯去噪（0 插值、0 保底）。
4. 全程不与旧版静态 hard_auto 对抗选模：检查点与盲测全部采用无噪 θ_W vs θ_S 同局对抗验收，同步落盘 best_win_bundle.json（同 best_bundle.json）与 best_score_bundle.json。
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
# 所有 8 回合曲线的 neutral_init 严格为 0.0（纯 1.0x 第一层账面平线，零插值、零保底）！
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
    ("ar1_hold_scale",       0.75,   0.20,  3.00, 0.30, "all"),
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

    # --- D. 红区 / 蹲坑双姿态方向盘 (20 维；向红区靠近势能下界 >= 0，杜绝外圈死蹲瘫痪) ---
    ("rz_opp_cost",          1.45,   0.20,  3.00, 0.28, "all"),
    ("rz_approach",          9.20,   0.00, 32.00, 3.20, "all"),
    ("rz_entry",            12.13,   0.00, 36.00, 3.60, "all"),
    ("rz_move_base",         2.00,  -6.00, 24.00, 2.80, "all"),
    ("rz_unrev_scale",       1.10,   0.00,  3.50, 0.32, "all"),
    ("rz_harvest_scale",     0.70,   0.05,  3.00, 0.28, "all"),
    ("rz_region_scale",      0.68,   0.05,  3.50, 0.32, "all"),
    ("rz_style_gap",         0.97,   0.05,  4.00, 0.35, "all"),
    ("rz_build_prog",       13.67,  -2.00, 30.00, 3.20, "all"),
    ("rz_special_scale",     1.08,   0.10,  3.00, 0.28, "all"),
    ("cp_opp_cost",          0.84,   0.20,  3.00, 0.28, "all"),
    ("cp_approach",          2.50,   0.00, 24.00, 2.80, "all"),
    ("cp_entry",             4.00,   0.00, 28.00, 3.00, "all"),
    ("cp_move_base",         4.25,  -6.00, 24.00, 2.80, "all"),
    ("cp_unrev_scale",       1.34,   0.00,  3.50, 0.32, "all"),
    ("cp_harvest_scale",     0.49,   0.05,  3.00, 0.28, "all"),
    ("cp_region_scale",      1.13,   0.05,  3.50, 0.32, "all"),
    ("cp_style_gap",         1.89,   0.05,  4.00, 0.35, "all"),
    ("cp_build_prog",        8.00,  -2.00, 30.00, 3.20, "all"),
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
    ("ft_sty_imm_flat",      8.00,  -4.00, 20.00, 2.50, "all"),
    ("ft_sty_multi_mult",    1.35,   0.80,  2.20, 0.18, "all"),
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
    ("ft_fac_vp_slot_b",     4.50,   0.00, 14.00, 1.50, "all"),
    ("ft_zero_vp_scar_p",    5.50,   0.00, 16.00, 1.80, "all"),
    ("ft_gold_liq_bld_s",    1.00,   0.10,  2.40, 0.25, "all"),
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
        "FacilityDirectVpSlotBonus": round(vec.get("ft_fac_vp_slot_b", 4.50), 4),
        "ZeroVpSlotScarcityPenalty": round(vec.get("ft_zero_vp_scar_p", 5.50), 4),
        "ExcessGoldBuildLiquidationScale": round(vec.get("ft_gold_liq_bld_s", 1.00), 4),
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
        "BundleVersion": f"yc.bot_bundle.coevo.{env_key}.{version_tag}",
        "DifficultyId": f"hard_coevo_{env_key}_{version_tag}",
        "StyleId": "balanced",
        "RouteStrategyId": "auto",
        "InheritCurrentBaseProfile": True,
        "ValueProfile": {
            "ProfileVersion": f"yc.value_profile.coevo.{env_key}.{version_tag}",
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
            "RelationLambda": formula_tuning["RelationLambda"],
            "RelationHalfScale": formula_tuning["RelationHalfScale"],
            "RelationClampLimit": formula_tuning["RelationClampLimit"],
            "Temperature": 0.0,
            "RedZoneOverlay": rz_ov,
            "CampOverlay": cp_ov,
        },
    }


def parse_env_profile_to_vec(env_prof: dict[str, Any], specs: list[tuple[str, float, float, float, float]]) -> dict[str, float]:
    """支持直接从 export-profiles 导出的当前代码内置 EnvironmentProfile 热启动解析全量参数字典。"""
    vec: dict[str, float] = {k: neutral for k, neutral, *_ in specs}
    rc = env_prof.get("RoundConversionCurves") or {}
    for res_key, prefix in [
        ("GoldVoucher", "gold"), ("Originium", "ori"), ("OriginiumShard", "shard"),
        ("Iron", "iron"), ("PureOriginium", "pure"),
    ]:
        arr = rc.get(res_key) or []
        if len(arr) >= 8:
            for r in range(1, 9):
                vec[f"{prefix}_r{r}"] = float(arr[r - 1])

    ec = env_prof.get("EffectRoundCurves") or {}
    for eff_key, prefix in [
        ("influence.place", "eff_place"), ("influence.remove", "eff_remove"),
        ("influence.replace", "eff_replace"), ("influence.move", "eff_move_inf"),
        ("influence.remove_own", "eff_rem_own"), ("card.remove_marker", "eff_rem_marker"),
        ("card.discard_hand", "eff_discard"), ("action.main", "eff_main_act"),
        ("character.cover", "eff_cover"), ("facility.build", "eff_build"),
        ("city.move", "eff_city_move"), ("location.harvest", "eff_harvest"),
        ("event.green", "eff_ev_green"), ("event.yellow", "eff_ev_yellow"),
        ("event.red", "eff_ev_red"), ("enterprise.upgrade", "eff_upg"),
        ("enterprise.special", "eff_spec"), ("reward.contract", "eff_contract"),
        ("operator.dispatch", "eff_disp"), ("reward.honor", "eff_honor"),
    ]:
        arr = ec.get(eff_key) or []
        if len(arr) >= 8:
            for r in range(1, 9):
                if f"{prefix}_r{r}" in vec:
                    vec[f"{prefix}_r{r}"] = float(arr[r - 1])

    if "Ar1CharacterHoldThresholdScale" in env_prof:
        vec["ar1_hold_scale"] = float(env_prof["Ar1CharacterHoldThresholdScale"])

    st = env_prof.get("StrategicTuning") or {}
    for json_k, vec_k in [
        ("RouteStanceRedZoneBias", "route_rz_bias"),
        ("StyleCellPenalty", "style_cell_penalty"),
        ("WildcardStyleCellPenalty", "wild_style_penalty"),
        ("WildcardHighStyleBonus", "wild_high_style_b"),
        ("WildcardBuildBonusEarly", "wild_build_early"),
        ("WildcardBuildBonusLate", "wild_build_late"),
        ("WildcardRetireSlotBonus", "wild_retire_bonus"),
        ("DispatchExpectedUsesScale", "dispatch_uses_scale"),
        ("ReservationWeightScale", "reservation_scale"),
        ("LiquidationPressureScale", "liquidation_scale"),
        ("ScoreConversionScale", "score_conv_scale"),
        ("EnterpriseCoopBonusScale", "ent_coop_scale"),
        ("RemoveOwnSynergyScale", "remove_own_syn_scale"),
    ]:
        if json_k in st and vec_k in vec:
            vec[vec_k] = float(st[json_k])

    for ov_field, pfx in [("RedZoneOverlay", "rz"), ("CampOverlay", "cp")]:
        ov = env_prof.get(ov_field) or {}
        for json_k, sfx in [
            ("ActionOpportunityCostScale", "opp_cost"),
            ("RedZoneApproachPotential", "approach"),
            ("RedZoneEntryBonus", "entry"),
            ("CityMoveBaseBonus", "move_base"),
            ("UnrevealedCityMoveEventScale", "unrev_scale"),
            ("HarvestSpatialScale", "harvest_scale"),
            ("RegionControlScale", "region_scale"),
            ("CityStyleGapScale", "style_gap"),
            ("BuildFacilityBoardProgressBonus", "build_prog"),
            ("SpecialActionScale", "special_scale"),
        ]:
            vk = f"{pfx}_{sfx}"
            if json_k in ov and vk in vec:
                vec[vk] = float(ov[json_k])

    ft = env_prof.get("FormulaTuning") or {}
    ft_pairs = [
        ("OpponentHarmWeight", "ft_opp_harm"), ("RegionEarlyWeight", "ft_reg_early_w"),
        ("RegionAbandonDeficit", "ft_reg_abandon"), ("RegionSafeLead", "ft_reg_safe_lead"),
        ("RegionRoundExponent", "ft_reg_round_exp"), ("RegionLeadScaleBase", "ft_reg_lead_base"),
        ("RegionLeadScaleDecay", "ft_reg_lead_decay"), ("RegionWinTieBaseProb", "ft_reg_wintie_base"),
        ("RegionWinTieDecay", "ft_reg_wintie_decay"), ("RegionTieProbBase", "ft_reg_tie_base"),
        ("RegionTieProbDecay", "ft_reg_tie_decay"), ("RegionDeficitProbBase", "ft_reg_def_base"),
        ("RegionDeficitExponent", "ft_reg_def_exp"), ("RedZoneLocationHarvestMult", "ft_rz_loc_mult"),
        ("OuterZoneLocationHarvestMult", "ft_out_loc_mult"), ("HarvestBaseOffset", "ft_harv_offset"),
        ("HarvestPerRoundSlope", "ft_harv_slope"), ("HarvestHorizonCap", "ft_harv_cap"),
        ("HarvestSlotScale", "ft_harv_slot_scale"), ("ExploreFutureYieldScale", "ft_exp_yield_scale"),
        ("UnrevealedRedExpectedUnits", "ft_unrev_red_u"), ("UnrevealedYellowExpectedUnits", "ft_unrev_yel_u"),
        ("UnrevealedGreenExpectedUnits", "ft_unrev_grn_u"), ("CityDestSelfWeight", "ft_cdest_self_w"),
        ("CityDestAdjWeight", "ft_cdest_adj_w"), ("CityDestHorizonOffset", "ft_cdest_h_off"),
        ("CityDestHorizonSlope", "ft_cdest_h_slope"), ("CityDestHorizonCap", "ft_cdest_h_cap"),
        ("CityDepartureRetentionRatio", "ft_cdep_retain"), ("RedApproachRampR1", "ft_rz_app_r1"),
        ("RedApproachRampR2", "ft_rz_app_r2"), ("RedApproachRampR3", "ft_rz_app_r3"),
        ("RedEntryRampR4", "ft_rz_ent_r4"), ("RedEntryRampR5", "ft_rz_ent_r5"),
        ("RedEntryRampR6", "ft_rz_ent_r6"), ("RedEntryInnerUnrevealedRatio", "ft_rz_ent_inner"),
        ("TwoHopSecondMoveDiscount", "ft_twohop_disc"), ("RouteOwnCityTrafficWeight", "ft_rt_own_w"),
        ("RouteOppCityTrafficWeight", "ft_rt_opp_w"), ("RouteHorizonOffset", "ft_rt_h_off"),
        ("RouteHorizonSlope", "ft_rt_h_slope"), ("RouteHorizonCap", "ft_rt_h_cap"),
        ("SlotOwnCityFootPenalty", "ft_slot_city_pen"), ("SlotDuplicateOwnPenalty", "ft_slot_dup_pen"),
        ("MoveOwnFromHarvestLossRatio", "ft_mv_own_loss"), ("MoveOppHarvestSwingScale", "ft_mv_opp_swing"),
        ("ReplaceOwnSlotPenalty", "ft_rep_own_pen"), ("ReplaceOppHarvestBonusRatio", "ft_rep_opp_harv"),
        ("ReplaceTempoFlatBonus", "ft_rep_flat_b"), ("RemoveOwnHarvestLossRatio", "ft_rem_own_hloss"),
        ("RemoveOwnBasePenalty", "ft_rem_own_base_p"), ("RemoveOwnDuplicatePenalty", "ft_rem_own_dup_p"),
        ("RemoveOppBaseBonus", "ft_rem_opp_base_b"), ("RemoveOppLocResourceScale", "ft_rem_opp_loc_s"),
        ("RemoveOppRouteScale", "ft_rem_opp_rt_s"), ("StyleGapBaseUnit", "ft_sty_gap_unit"),
        ("StylePrimaryDirectionMult", "ft_sty_prim_mult"), ("StyleScoreTiltBase", "ft_sty_tilt_base"),
        ("StyleScoreTiltSlope", "ft_sty_tilt_slope"), ("StyleImmediateScoreMult", "ft_sty_imm_mult"),
        ("StyleImmediateFlatBonus", "ft_sty_imm_flat"), ("StyleMultiDeclareMult", "ft_sty_multi_mult"),
        ("StyleReservedSlotImproveBonus", "ft_sty_resv_imp"), ("StyleReservedSlotProtectPenalty", "ft_sty_resv_prot"),
        ("PrimaryStyleActionBonus", "ft_prim_sty_act_b"), ("MainActionOpportunityBaseCost", "ft_main_opp_base"),
        ("DelayedRemoveRentalBonusEarly", "ft_rent_early"), ("DelayedRemoveRentalBonusLate", "ft_rent_late"),
        ("RelationLambda", "ft_rel_lambda"), ("RelationHalfScale", "ft_rel_half"),
        ("RelationClampLimit", "ft_rel_clamp"), ("SaleLiqWithOutletRate", "ft_sale_out_rate"),
        ("SaleLiqWithOutletCap", "ft_sale_out_cap"), ("SaleLiqNoOutletRate", "ft_sale_no_rate"),
        ("SaleLiqNoOutletCap", "ft_sale_no_cap"), ("ReservationBreachUnitPenalty", "ft_resv_breach_p"),
        ("SalePreviewSpreadScale", "ft_sale_prev_sp"), ("SalePreviewRemainderUnitBonus", "ft_sale_prev_rem"),
        ("ResourceDiscountUnitValue", "ft_res_disc_val"), ("SharedCompanyInfluencePlaceRatio", "ft_shared_inf_r"),
        ("EnterpriseFutureTriggerSlope", "ft_ent_fut_slope"), ("EnterpriseStep2Discount", "ft_ent_step2_d"),
        ("EnterpriseStep3Discount", "ft_ent_step3_d"), ("EnterpriseProgressionNeutralMult", "ft_ent_neu_mult"),
        ("EnterpriseProgressionDeltaScale", "ft_ent_prog_scale"), ("T1EnterpriseTrackScoreScale", "ft_t1_track_scale"),
        ("T1InitialLevel1Weight", "ft_t1_lv1_w"), ("T1EarlyAcceleratorBonus", "ft_t1_accel_b"),
        ("T1BuildOrActionSpecialBonus", "ft_t1_act_spec_b"), ("T1ResourceEconomyBonus", "ft_t1_reseco_b"),
        ("T1ScoreOutletBonus", "ft_t1_outlet_b"), ("T1DefenseOrInfluenceBonus", "ft_t1_definf_b"),
        ("T1SharedPoolPreference", "ft_t1_shared_p"), ("T1MultiKeepComplementaryBonus", "ft_t1_multikeep_b"),
        ("DispatchReturnBasicCardBonus", "ft_disp_ret_basic"),
        ("FacilityDirectVpSlotBonus", "ft_fac_vp_slot_b"),
        ("ZeroVpSlotScarcityPenalty", "ft_zero_vp_scar_p"),
        ("ExcessGoldBuildLiquidationScale", "ft_gold_liq_bld_s"),
    ]
    for json_k, vec_k in ft_pairs:
        if json_k in ft and vec_k in vec:
            vec[vec_k] = float(ft[json_k])
    return vec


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
    """通用单局粒度礼貌弹性调度队列（支持 4 席同参 benchmark 与任意 4 席 --seat-configs 混合同局对抗）。"""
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


def compute_seat_objectives(
    res: dict[str, Any],
    win_share_weight: float = 12.0,
    leader_margin_weight: float = 0.35,
) -> tuple[dict[int, float], dict[int, float], dict[int, dict[str, float]]]:
    """对单局 4 个席位分别计算：
    - F_S(seat) = TotalScore(seat)  （100% 纯自身绝对分数，不扣任何对手分、不加胜率项）
    - F_W(seat) = win_share_weight * WinShare(seat) + leader_margin_weight * (TotalScore(seat) - max_{other != seat} TotalScore(other))
      （以桌内夺冠为核心，平滑项只追赶/压制桌内最高分领跑者，绝不靠欺负低分席位刷分）
    同时返回逐席位得分结构明细。
    """
    players = res.get("players") or []
    winners: set[int] = res.get("winners") or set()
    scores: dict[int, float] = {}
    details: dict[int, dict[str, float]] = {}
    for p in players:
        pid = int(p.get("PlayerId", 0))
        tot = float(p.get("TotalScore", 0.0))
        base_s = float(p.get("BaseScore", 0.0))
        fac_s = float(p.get("FacilityScore", 0.0))
        sty_s = float(p.get("CityStyleScore", 0.0))
        reg_s = float(p.get("RegionScore", 0.0))
        res_s = float(p.get("ResourceScore", 0.0))
        scores[pid] = tot
        details[pid] = {
            "total": tot,
            "realtime": base_s + fac_s + sty_s,
            "base": base_s,
            "fac_vp": fac_s,
            "sty_vp": sty_s,
            "reg_vp": reg_s,
            "res_vp": res_s,
            "win_share": (1.0 / len(winners)) if (winners and pid in winners) else 0.0,
        }

    f_score: dict[int, float] = {}
    f_win: dict[int, float] = {}
    for pid, tot in scores.items():
        others = [sc for opid, sc in scores.items() if opid != pid]
        max_other = max(others) if others else tot
        ws = details[pid]["win_share"]
        f_score[pid] = tot
        f_win[pid] = win_share_weight * ws + leader_margin_weight * (tot - max_other)
    return f_score, f_win, details


def adamw_step_population(
    u: list[float],
    m: list[float],
    v: list[float],
    valid_diffs: list[tuple[int, float]],
    eff_eps_list: list[list[float]],
    specs: list[tuple[str, float, float, float, float]],
    curve_groups: list[list[int]],
    gen: int,
    lr: float,
    weight_decay: float,
    curve_smooth: float,
    beta1: float = 0.80,
    beta2: float = 0.96,
    eps_adam: float = 1e-8,
) -> tuple[list[float], float, float, float]:
    """对单个种群（θ_S 或 θ_W）执行一次零中心标准化正交梯度估计 + AdamW + 8 回合拉普拉斯去噪更新。"""
    dim = len(u)
    if not valid_diffs:
        u_rms = math.sqrt(sum(ui * ui for ui in u) / dim)
        return u, 0.0, 0.0, u_rms

    mean_d = sum(d for _, d in valid_diffs) / len(valid_diffs)
    var_d = sum((d - mean_d) ** 2 for _, d in valid_diffs) / max(1, len(valid_diffs) - 1)
    std_d = max(0.35, math.sqrt(var_d))

    grad = [0.0] * dim
    for k_idx, raw_d in valid_diffs:
        norm_d = max(-2.5, min(2.5, raw_d / std_d))
        e_vec = eff_eps_list[k_idx]
        for i in range(dim):
            grad[i] += norm_d * e_vec[i]
    inv_k = 1.0 / len(valid_diffs)
    grad = [g * inv_k for g in grad]

    bc1 = 1.0 - (beta1 ** gen)
    bc2 = 1.0 - (beta2 ** gen)
    u_prev = list(u)
    laplacian_reg = [0.0] * dim
    if curve_smooth > 0.0:
        for grp in curve_groups:
            laplacian_reg[grp[0]] = 0.5 * (u_prev[grp[0]] - u_prev[grp[1]])
            for r_i in range(1, 7):
                laplacian_reg[grp[r_i]] = u_prev[grp[r_i]] - 0.5 * (u_prev[grp[r_i - 1]] + u_prev[grp[r_i + 1]])
            laplacian_reg[grp[7]] = 0.5 * (u_prev[grp[7]] - u_prev[grp[6]])

    u_next = list(u)
    step_norm_sq = 0.0
    for i in range(dim):
        m[i] = beta1 * m[i] + (1.0 - beta1) * grad[i]
        v[i] = beta2 * v[i] + (1.0 - beta2) * (grad[i] * grad[i])
        m_hat = m[i] / bc1
        v_hat = v[i] / bc2
        adam_step = m_hat / (math.sqrt(v_hat) + eps_adam)
        delta_u = lr * (adam_step - weight_decay * u_prev[i] - curve_smooth * laplacian_reg[i])
        u_next[i] += delta_u
        step_norm_sq += delta_u * delta_u

    u_next = clamp_u(u_next, specs)
    u_rms = math.sqrt(sum(ui * ui for ui in u_next) / dim)
    step_rms = math.sqrt(step_norm_sq / dim)
    return u_next, std_d, step_rms, u_rms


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


def evaluate_coevo_checkpoint(
    tag: str,
    mode: str,
    vec_s: dict[str, float],
    vec_w: dict[str, float],
    n_table_games: int,
    work_dir: Path,
    seed_gen: FreshSeedGen,
    sim_cmd: list[str],
    env: dict[str, str],
    args: argparse.Namespace,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
) -> dict[str, Any]:
    """无噪双种群同局验收（2 位纯分数导向 θ_S + 2 位胜率导向 θ_W，绝不与静态旧版 hard_auto 死磕）。"""
    cdir = work_dir / f"ckpt_{tag}"
    cdir.mkdir(parents=True, exist_ok=True)
    cfg_s = cdir / "center_score.json"
    cfg_w = cdir / "center_win.json"
    cfg_s.write_text(json.dumps(build_highdim_bundle(mode, vec_s, f"{tag}_score"), ensure_ascii=False, indent=2), encoding="utf-8")
    cfg_w.write_text(json.dumps(build_highdim_bundle(mode, vec_w, f"{tag}_win"), ensure_ascii=False, indent=2), encoding="utf-8")

    jobs: list[dict[str, Any]] = []
    for i, s in enumerate(seed_gen.draw(n_table_games)):
        w_seats = (1, 4) if i % 2 == 0 else (2, 3)
        s_seats = (2, 3) if i % 2 == 0 else (1, 4)
        seat_cfgs = [str(cfg_w) if p in w_seats else str(cfg_s) for p in (1, 2, 3, 4)]
        jobs.append({
            "kind": "coevo",
            "tag": f"{tag}_coevo_{i}",
            "seed": s,
            "w_seats": w_seats,
            "s_seats": s_seats,
            "seat_configs": seat_cfgs,
            "out_json": cdir / f"coevo_{s}.json",
        })

    rows = run_batch_jobs(sim_cmd, f"ckpt_{tag}", mode, jobs, env, args.cwd, args.max_cores, args.min_cores, args.headroom, err_dir, hard_errors)
    ok_rows = [r for r in rows if r["ok"]]

    s_tots, w_tots = [], []
    s_rts, w_rts = [], []
    s_facs, w_facs = [], []
    s_stys, w_stys = [], []
    s_wins, w_wins = [], []
    table_maxs, table_mins = [], []
    golds, built_cnts, decl_stys = [], [], []

    for r in ok_rows:
        _, _, det = compute_seat_objectives(r)
        if len(det) < 4:
            continue
        table_maxs.append(max(v["total"] for v in det.values()))
        table_mins.append(min(v["total"] for v in det.values()))
        golds.append(r["gold"])
        built_cnts.append(r["fac"])
        decl_stys.append(r["sty"])
        w_game_ws = 0.0
        s_game_ws = 0.0
        for pid in r["s_seats"]:
            if pid in det:
                s_tots.append(det[pid]["total"])
                s_rts.append(det[pid]["realtime"])
                s_facs.append(det[pid]["fac_vp"])
                s_stys.append(det[pid]["sty_vp"])
                s_game_ws += det[pid]["win_share"]
        for pid in r["w_seats"]:
            if pid in det:
                w_tots.append(det[pid]["total"])
                w_rts.append(det[pid]["realtime"])
                w_facs.append(det[pid]["fac_vp"])
                w_stys.append(det[pid]["sty_vp"])
                w_game_ws += det[pid]["win_share"]
        s_wins.append(s_game_ws)
        w_wins.append(w_game_ws)

    def _avg(xs: list[float], default: float = 0.0) -> float:
        return sum(xs) / len(xs) if xs else default

    s_avg = _avg(s_tots)
    w_avg = _avg(w_tots)
    w_win_share = _avg(w_wins, 0.5)
    s_win_share = _avg(s_wins, 0.5)
    t_avg = 0.5 * (s_avg + w_avg)
    t_max = _avg(table_maxs)
    t_min = _avg(table_mins)

    # 纯分数种群选模指标：100% 只看 S 席位绝对均分！
    score_bot_fitness = s_avg
    # 胜率种群选模指标：在 S 种群保持高分标杆的前提下夺冠胜率 + 对 S 的净胜差（防止挑早期 S 尚弱时的虚高胜率）
    win_bot_fitness = 12.0 * w_win_share + 0.50 * (w_avg - s_avg) + 0.40 * s_avg

    shutil.rmtree(cdir, ignore_errors=True)
    info = {
        "tag": tag,
        "ok": f"{len(ok_rows)}/{n_table_games}",
        "table_avg": round(t_avg, 2),
        "table_winner_avg": round(t_max, 2),
        "table_min_avg": round(t_min, 2),
        "table_built_fac": round(_avg(built_cnts), 2),
        "table_decl_sty": round(_avg(decl_stys), 2),
        "table_leftover_gold": round(_avg(golds), 2),
        "score_bot_avg": round(s_avg, 2),
        "score_bot_realtime": round(_avg(s_rts), 2),
        "score_bot_fac_vp": round(_avg(s_facs), 2),
        "score_bot_sty_vp": round(_avg(s_stys), 2),
        "score_bot_win_share": round(s_win_share, 3),
        "score_bot_fitness": round(score_bot_fitness, 3),
        "win_bot_avg": round(w_avg, 2),
        "win_bot_realtime": round(_avg(w_rts), 2),
        "win_bot_fac_vp": round(_avg(w_facs), 2),
        "win_bot_sty_vp": round(_avg(w_stys), 2),
        "win_bot_win_share": round(w_win_share, 3),
        "win_vs_score_margin": round(w_avg - s_avg, 2),
        "win_bot_fitness": round(win_bot_fitness, 3),
    }
    print(
        f"  => [CKPT {tag:10s}] Table: avg={info['table_avg']:.2f} (1st={info['table_winner_avg']:.2f}, 4th={info['table_min_avg']:.2f}, gold={info['table_leftover_gold']:.1f}) | "
        f"ScoreBot(S): avg={info['score_bot_avg']:.2f} (RT={info['score_bot_realtime']:.1f}, FacVP={info['score_bot_fac_vp']:.1f}, StyVP={info['score_bot_sty_vp']:.1f}) | "
        f"WinBot(W): avg={info['win_bot_avg']:.2f} (RT={info['win_bot_realtime']:.1f}, win={info['win_bot_win_share']*100:.1f}%, W-S={info['win_vs_score_margin']:+.2f})",
        flush=True,
    )
    return info


def main() -> None:
    p = argparse.ArgumentParser(description="高维（~329 维）2 分数导向 + 2 胜率导向双种群同局共演化 ES 训练器")
    p.add_argument("--mode", required=True, help="core | enterprise | infected | entrepreneur")
    p.add_argument("--init", choices=["factory", "neutral", "random"], default="factory", help="factory=从当前 C# ValueProfileFactory 热启动; neutral=全0平线起点; random=随机起点")
    p.add_argument("--init-summary", default="", help="可选：从既有 summary.json 热启动（支持双种群或单种群 summary）")
    p.add_argument("--gens", type=int, default=24, help="共演化迭代代数")
    p.add_argument("--pairs-per-gen", type=int, default=14, help="每代正交方向数 K（每方向跑同种子镜像 A/B 两局 = 2*K 局/代，每局 2 分数人机 + 2 胜率人机）")
    p.add_argument("--sigma0", type=float, default=0.32, help="初始归一化扰动半径")
    p.add_argument("--sigma-end", type=float, default=0.14, help="末代归一化扰动半径")
    p.add_argument("--lr0", type=float, default=0.18, help="Adam 初始学习率")
    p.add_argument("--lr-end", type=float, default=0.06, help="Adam 末代学习率")
    p.add_argument("--weight-decay", type=float, default=0.008, help="AdamW 对不敏感维度的温和 L2 回归")
    p.add_argument("--curve-smooth", type=float, default=0.035, help="8 回合独立曲线相邻回合温和离散拉普拉斯去噪正则（0 插值）")
    p.add_argument("--win-share-weight", type=float, default=12.0, help="胜率种群 F_W 中夺冠份额权重")
    p.add_argument("--leader-margin-weight", type=float, default=0.35, help="胜率种群 F_W 中对桌内最高分领跑者的净差权重")
    p.add_argument("--eval-every", type=int, default=4, help="每隔多少代跑一次无噪 2S+2W 同局验收")
    p.add_argument("--ckpt-games", type=int, default=16, help="检查点 2S+2W 同局验收局数")
    p.add_argument("--blind-games", type=int, default=28, help="最终独立盲测 2S+2W 同局验收局数")
    p.add_argument("--sim-exe", required=True)
    p.add_argument("--dotnet-exe", default="dotnet")
    p.add_argument("--out-dir", required=True)
    p.add_argument("--cwd", default="/ext/wang_zilong/NoMadCity")
    p.add_argument("--max-cores", type=int, default=28)
    p.add_argument("--min-cores", type=int, default=6)
    p.add_argument("--headroom", type=int, default=18)
    p.add_argument("--seed", type=int, default=20261212)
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
        print(
            f"[DRY-RUN CoEvo-ES mode={mode}] 2 ScoreBots + 2 WinBots per game | "
            f"total_dims={dim} (curve_dims={curve_dims}, non_curve_dims={non_curve_dims}), "
            f"dirs_per_gen={args.pairs_per_gen} ({2 * args.pairs_per_gen} mirrored CRN games/gen)"
        )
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
        prev_sum = json.loads(Path(args.init_summary).read_text(encoding="utf-8"))
        init_s = prev_sum.get("best_score_vec") or prev_sum["best_vec"]
        init_w = prev_sum.get("best_win_vec") or prev_sum["best_vec"]
        u_s = clamp_u(vec_to_u(init_s, specs), specs)
        u_w = clamp_u(vec_to_u(init_w, specs), specs)
        print(f"[INIT] Warm-started dual populations (S & W) from {args.init_summary}", flush=True)
    elif args.init == "factory":
        exp_path = out_dir / "_factory_export.json"
        subprocess.run([*sim_cmd, "export-profiles", "--out", str(exp_path)], cwd=args.cwd, env=env, check=True, capture_output=True)
        prof_doc = json.loads(exp_path.read_text(encoding="utf-8"))
        exp_path.unlink(missing_ok=True)
        env_prof = (prof_doc.get("EnvironmentProfiles") or {}).get(mode) or prof_doc
        fac_vec = parse_env_profile_to_vec(env_prof, specs)
        u_s = clamp_u(vec_to_u(fac_vec, specs), specs)
        u_w = clamp_u(vec_to_u(fac_vec, specs), specs)
        print(f"[INIT] Warm-started dual populations (S & W) from live C# ValueProfileFactory ({mode}, {dim} dims)", flush=True)
    elif args.init == "random":
        u_s = clamp_u(vec_to_u({k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}, specs), specs)
        u_w = clamp_u(vec_to_u({k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}, specs), specs)
        print(f"[INIT] Uniform random start for dual populations across {dim} dims", flush=True)
    else:
        u_s = [0.0] * dim
        u_w = [0.0] * dim
        print(f"[INIT] Neutral flat start (S & W both at 0.0 across {dim} dims)", flush=True)

    m_s, v_s = [0.0] * dim, [0.0] * dim
    m_w, v_w = [0.0] * dim, [0.0] * dim

    history: list[dict[str, Any]] = []
    ckpts: list[tuple[dict[str, Any], list[float], list[float]]] = []

    ck0 = evaluate_coevo_checkpoint(
        "gen00", mode, u_to_vec(u_s, specs), u_to_vec(u_w, specs),
        args.ckpt_games, out_dir, seed_gen, sim_cmd, env, args, err_dir, hard_errors,
    )
    ckpts.append((ck0, list(u_s), list(u_w)))

    k_dirs = args.pairs_per_gen
    for gen in range(1, args.gens + 1):
        frac = (gen - 1) / max(1, args.gens - 1) if args.gens > 1 else 1.0
        cos_w = 0.5 * (1.0 + math.cos(math.pi * frac))
        sigma = args.sigma_end + (args.sigma0 - args.sigma_end) * cos_w
        lr = args.lr_end + (args.lr0 - args.lr_end) * cos_w

        gdir = out_dir / f"gen_{gen:02d}"
        gdir.mkdir(parents=True, exist_ok=True)

        # S 与 W 各自独立采样严格块正交全维扰动方向
        eps_s_list = sample_orthogonal_directions(k_dirs, dim, rng)
        eps_w_list = sample_orthogonal_directions(k_dirs, dim, rng)

        eff_eps_s_list: list[list[float]] = []
        eff_eps_w_list: list[list[float]] = []
        jobs: list[dict[str, Any]] = []

        for k_idx in range(k_dirs):
            es = eps_s_list[k_idx]
            ew = eps_w_list[k_idx]

            us_p = clamp_u([u_s[i] + sigma * es[i] for i in range(dim)], specs)
            us_m = clamp_u([u_s[i] - sigma * es[i] for i in range(dim)], specs)
            eff_eps_s_list.append([(us_p[i] - us_m[i]) / max(1e-9, 2.0 * sigma) for i in range(dim)])

            uw_p = clamp_u([u_w[i] + sigma * ew[i] for i in range(dim)], specs)
            uw_m = clamp_u([u_w[i] - sigma * ew[i] for i in range(dim)], specs)
            eff_eps_w_list.append([(uw_p[i] - uw_m[i]) / max(1e-9, 2.0 * sigma) for i in range(dim)])

            cfg_sp = gdir / f"sp_{k_idx:02d}.json"
            cfg_sm = gdir / f"sm_{k_idx:02d}.json"
            cfg_wp = gdir / f"wp_{k_idx:02d}.json"
            cfg_wm = gdir / f"wm_{k_idx:02d}.json"
            cfg_sp.write_text(json.dumps(build_highdim_bundle(mode, u_to_vec(us_p, specs), f"g{gen}sp{k_idx}"), ensure_ascii=False), encoding="utf-8")
            cfg_sm.write_text(json.dumps(build_highdim_bundle(mode, u_to_vec(us_m, specs), f"g{gen}sm{k_idx}"), ensure_ascii=False), encoding="utf-8")
            cfg_wp.write_text(json.dumps(build_highdim_bundle(mode, u_to_vec(uw_p, specs), f"g{gen}wp{k_idx}"), ensure_ascii=False), encoding="utf-8")
            cfg_wm.write_text(json.dumps(build_highdim_bundle(mode, u_to_vec(uw_m, specs), f"g{gen}wm{k_idx}"), ensure_ascii=False), encoding="utf-8")

            s_seed = seed_gen.draw(1)[0]
            if k_idx % 2 == 0:
                s_seats = (1, 4)
                w_seats = (2, 3)
            else:
                s_seats = (2, 3)
                w_seats = (1, 4)

            # 对局 A：s_seats[0]=S+, s_seats[1]=S-；w_seats[0]=W+, w_seats[1]=W-
            map_a = {
                s_seats[0]: str(cfg_sp),
                s_seats[1]: str(cfg_sm),
                w_seats[0]: str(cfg_wp),
                w_seats[1]: str(cfg_wm),
            }
            # 对局 B（同种子镜像翻转）：s_seats[0]=S-, s_seats[1]=S+；w_seats[0]=W-, w_seats[1]=W+
            map_b = {
                s_seats[0]: str(cfg_sm),
                s_seats[1]: str(cfg_sp),
                w_seats[0]: str(cfg_wm),
                w_seats[1]: str(cfg_wp),
            }

            jobs.append({
                "k_idx": k_idx,
                "mirror": "A",
                "tag": f"g{gen:02d}_k{k_idx:02d}A",
                "seed": s_seed,
                "sp_seat": s_seats[0],
                "sm_seat": s_seats[1],
                "wp_seat": w_seats[0],
                "wm_seat": w_seats[1],
                "seat_configs": [map_a[1], map_a[2], map_a[3], map_a[4]],
                "out_json": gdir / f"game_{k_idx:02d}A_{s_seed}.json",
            })
            jobs.append({
                "k_idx": k_idx,
                "mirror": "B",
                "tag": f"g{gen:02d}_k{k_idx:02d}B",
                "seed": s_seed,
                "sp_seat": s_seats[1],
                "sm_seat": s_seats[0],
                "wp_seat": w_seats[1],
                "wm_seat": w_seats[0],
                "seat_configs": [map_b[1], map_b[2], map_b[3], map_b[4]],
                "out_json": gdir / f"game_{k_idx:02d}B_{s_seed}.json",
            })

        print(
            f"[Gen {gen:02d}/{args.gens}] {k_dirs} dirs x 2 mirrored CRN = {len(jobs)} games "
            f"(every game: 2 ScoreBots + 2 WinBots | dims={dim}, sigma={sigma:.3f}, lr={lr:.3f})",
            flush=True,
        )
        rows = run_batch_jobs(sim_cmd, f"gen{gen:02d}", mode, jobs, env, args.cwd, args.max_cores, args.min_cores, args.headroom, err_dir, hard_errors)
        shutil.rmtree(gdir, ignore_errors=True)

        by_k: dict[int, dict[str, dict[str, Any]]] = {}
        board_s_scores: list[float] = []
        board_w_scores: list[float] = []
        board_w_wins: list[float] = []

        for r in rows:
            if not r["ok"]:
                continue
            by_k.setdefault(int(r["k_idx"]), {})[str(r["mirror"])] = r

        valid_s_diffs: list[tuple[int, float]] = []
        valid_w_diffs: list[tuple[int, float]] = []

        for k_idx in sorted(by_k.keys()):
            pair = by_k[k_idx]
            if "A" not in pair or "B" not in pair:
                continue
            ra, rb = pair["A"], pair["B"]
            fs_a, fw_a, det_a = compute_seat_objectives(ra, args.win_share_weight, args.leader_margin_weight)
            fs_b, fw_b, det_b = compute_seat_objectives(rb, args.win_share_weight, args.leader_margin_weight)
            if len(fs_a) < 4 or len(fs_b) < 4:
                continue

            # 同种子镜像对称均值：严格抵消先后手席位偏差！
            diff_s = 0.5 * ((fs_a[ra["sp_seat"]] + fs_b[rb["sp_seat"]]) - (fs_a[ra["sm_seat"]] + fs_b[rb["sm_seat"]]))
            diff_w = 0.5 * ((fw_a[ra["wp_seat"]] + fw_b[rb["wp_seat"]]) - (fw_a[ra["wm_seat"]] + fw_b[rb["wm_seat"]]))
            valid_s_diffs.append((k_idx, diff_s))
            valid_w_diffs.append((k_idx, diff_w))

            for rx, detx in ((ra, det_a), (rb, det_b)):
                board_s_scores.extend([detx[rx["sp_seat"]]["total"], detx[rx["sm_seat"]]["total"]])
                board_w_scores.extend([detx[rx["wp_seat"]]["total"], detx[rx["wm_seat"]]["total"]])
                board_w_wins.append(detx[rx["wp_seat"]]["win_share"] + detx[rx["wm_seat"]]["win_share"])

        if not valid_s_diffs:
            print(f"  [WARN Gen {gen:02d}] No valid mirrored CRN pairs completed; skipping update.", flush=True)
            continue

        u_s, std_s, step_s, rms_s = adamw_step_population(
            u_s, m_s, v_s, valid_s_diffs, eff_eps_s_list, specs, curve_groups,
            gen, lr, args.weight_decay, args.curve_smooth,
        )
        u_w, std_w, step_w, rms_w = adamw_step_population(
            u_w, m_w, v_w, valid_w_diffs, eff_eps_w_list, specs, curve_groups,
            gen, lr, args.weight_decay, args.curve_smooth,
        )

        s_gen_avg = sum(board_s_scores) / len(board_s_scores)
        w_gen_avg = sum(board_w_scores) / len(board_w_scores)
        w_gen_win = sum(board_w_wins) / len(board_w_wins)
        l2_sw = math.sqrt(sum((a - b) ** 2 for a, b in zip(u_s, u_w)) / dim)

        rec = {
            "gen": gen,
            "sigma": round(sigma, 4),
            "lr": round(lr, 4),
            "valid_mirrored_pairs": len(valid_s_diffs),
            "gen_score_bot_avg": round(s_gen_avg, 2),
            "gen_win_bot_avg": round(w_gen_avg, 2),
            "gen_win_bot_win_share": round(w_gen_win, 3),
            "std_s": round(std_s, 2),
            "std_w": round(std_w, 2),
            "step_rms_s": round(step_s, 4),
            "step_rms_w": round(step_w, 4),
            "pop_divergence_rms": round(l2_sw, 4),
        }
        history.append(rec)
        print(
            f"  [Gen {gen:02d} CoEvo] S_avg={s_gen_avg:.2f} (std={std_s:.2f}, step={step_s:.4f}) | "
            f"W_avg={w_gen_avg:.2f} W_win={w_gen_win*100:.1f}% (std={std_w:.2f}, step={step_w:.4f}) | "
            f"S-W_div={l2_sw:.4f}",
            flush=True,
        )

        if gen % args.eval_every == 0 or gen == args.gens:
            ck = evaluate_coevo_checkpoint(
                f"gen{gen:02d}", mode, u_to_vec(u_s, specs), u_to_vec(u_w, specs),
                args.ckpt_games, out_dir, seed_gen, sim_cmd, env, args, err_dir, hard_errors,
            )
            ckpts.append((ck, list(u_s), list(u_w)))
            live_trained = ckpts[1:]
            live_s_ck, live_u_s, _ = max(live_trained, key=lambda item: item[0]["score_bot_fitness"])
            live_w_ck, _, live_u_w = max(live_trained, key=lambda item: item[0]["win_bot_fitness"])
            live_s_vec = u_to_vec(live_u_s, specs)
            live_w_vec = u_to_vec(live_u_w, specs)
            (out_dir / "best_score_bundle.json").write_text(json.dumps(build_highdim_bundle(mode, live_s_vec, "score_live"), ensure_ascii=False, indent=2), encoding="utf-8")
            (out_dir / "best_win_bundle.json").write_text(json.dumps(build_highdim_bundle(mode, live_w_vec, "win_live"), ensure_ascii=False, indent=2), encoding="utf-8")
            (out_dir / "best_bundle.json").write_text(json.dumps(build_highdim_bundle(mode, live_w_vec, "win_live"), ensure_ascii=False, indent=2), encoding="utf-8")
            (out_dir / "summary_live.json").write_text(json.dumps({
                "task": "highdim_dual_population_coevo_es_live",
                "mode": mode,
                "latest_gen": gen,
                "target_gens": args.gens,
                "best_score_ckpt_tag": live_s_ck["tag"],
                "best_win_ckpt_tag": live_w_ck["tag"],
                "gen0_eval": ckpts[0][0],
                "best_score_ckpt_eval": live_s_ck,
                "best_win_ckpt_eval": live_w_ck,
                "checkpoints": [c[0] for c in ckpts],
                "history": history,
                "best_score_vec": live_s_vec,
                "best_win_vec": live_w_vec,
                "best_vec": live_w_vec,
                "hard_error_count": len(hard_errors),
            }, ensure_ascii=False, indent=2), encoding="utf-8")

    trained_ckpts = ckpts[1:] if len(ckpts) > 1 else ckpts
    best_s_ck, best_u_s, _ = max(trained_ckpts, key=lambda item: item[0]["score_bot_fitness"])
    best_w_ck, _, best_u_w = max(trained_ckpts, key=lambda item: item[0]["win_bot_fitness"])

    best_score_vec = u_to_vec(best_u_s, specs)
    best_win_vec = u_to_vec(best_u_w, specs)

    score_cfg = out_dir / "best_score_bundle.json"
    win_cfg = out_dir / "best_win_bundle.json"
    best_cfg = out_dir / "best_bundle.json"

    score_bundle = build_highdim_bundle(mode, best_score_vec, "score_winner")
    win_bundle = build_highdim_bundle(mode, best_win_vec, "win_winner")
    score_cfg.write_text(json.dumps(score_bundle, ensure_ascii=False, indent=2), encoding="utf-8")
    win_cfg.write_text(json.dumps(win_bundle, ensure_ascii=False, indent=2), encoding="utf-8")
    best_cfg.write_text(json.dumps(win_bundle, ensure_ascii=False, indent=2), encoding="utf-8")

    quiz_s = run_quiz_gate(sim_cmd, score_cfg, env, args.cwd)
    quiz_w = run_quiz_gate(sim_cmd, win_cfg, env, args.cwd)
    print(
        f"[QUIZ {mode}] ScoreBot({best_s_ck['tag']})={quiz_s[1]}/{quiz_s[2]} | "
        f"WinBot({best_w_ck['tag']})={quiz_w[1]}/{quiz_w[2]}",
        flush=True,
    )

    final_eval = evaluate_coevo_checkpoint(
        "final_blind", mode, best_score_vec, best_win_vec,
        args.blind_games, out_dir, seed_gen, sim_cmd, env, args, err_dir, hard_errors,
    )

    summary = {
        "task": "highdim_dual_population_coevo_es",
        "mode": mode,
        "init": args.init,
        "total_dims": dim,
        "curve_dims": curve_dims,
        "non_curve_dims": non_curve_dims,
        "best_score_ckpt_tag": best_s_ck["tag"],
        "best_win_ckpt_tag": best_w_ck["tag"],
        "gen0_eval": ckpts[0][0],
        "best_score_ckpt_eval": best_s_ck,
        "best_win_ckpt_eval": best_w_ck,
        "final_blind_eval": final_eval,
        "quiz_score_bot": {"passed": quiz_s[0], "score": quiz_s[1], "total": quiz_s[2]},
        "quiz_win_bot": {"passed": quiz_w[0], "score": quiz_w[1], "total": quiz_w[2]},
        "history": history,
        "checkpoints": [c[0] for c in ckpts],
        "best_score_vec": best_score_vec,
        "best_win_vec": best_win_vec,
        "best_vec": best_win_vec,
        "best_score_bundle_path": str(score_cfg),
        "best_win_bundle_path": str(win_cfg),
        "best_bundle_path": str(best_cfg),
        "total_unique_seeds": len(seed_gen.used),
        "hard_error_count": len(hard_errors),
        "hard_errors": hard_errors,
    }
    (out_dir / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")

    lines = [
        f"# 高维（`{dim}` 维）双种群同局共演化 ES 训练报告（模式：`{mode}`，每局 2 分数导向 + 2 胜率导向）",
        "",
        f"- 参数总维度：**`{dim}` 维**（8 回合独立曲线 **`{curve_dims}` 维** + 非曲线公式与策略 **`{non_curve_dims}` 维**）",
        f"- 优胜检查点：纯分数种群 **`{best_s_ck['tag']}`** | 胜率种群 **`{best_w_ck['tag']}`**",
        f"- 独立真随机种子总数：`{len(seed_gen.used)}` | 硬报错数：**`{len(hard_errors)}`**",
        f"- Quiz 校验：纯分数种群 `{quiz_s[1]}/{quiz_s[2]}` | 胜率种群 `{quiz_w[1]}/{quiz_w[2]}`",
        f"- `gen00` 初始同局基准（2S + 2W）：桌均 **`{ck0['table_avg']:.2f}`**（1st `{ck0['table_winner_avg']:.2f}`, 4th `{ck0['table_min_avg']:.2f}`）| 分数人机 **`{ck0['score_bot_avg']:.2f}`**（实时分 `{ck0['score_bot_realtime']:.1f}`）| 胜率人机 **`{ck0['win_bot_avg']:.2f}`**（胜率 `{ck0['win_bot_win_share']*100:.1f}%`）",
        f"- **最终独立盲测（{args.blind_games} 局 2 分数人机 + 2 胜率人机同台）**：",
        f"  - 全桌均分：**`{final_eval['table_avg']:.2f}`**（第一名均分 **`{final_eval['table_winner_avg']:.2f}`**，第四名均分 `{final_eval['table_min_avg']:.2f}`，终局余金 `{final_eval['table_leftover_gold']:.2f}`）",
        f"  - 纯分数导向人机（S）：均分 **`{final_eval['score_bot_avg']:.2f}`**（实时分 `{final_eval['score_bot_realtime']:.2f}`，设施直分 `{final_eval['score_bot_fac_vp']:.2f}`，样式直分 `{final_eval['score_bot_sty_vp']:.2f}`，胜场份额 `{final_eval['score_bot_win_share']*100:.1f}%`）",
        f"  - 胜率导向人机（W）：均分 **`{final_eval['win_bot_avg']:.2f}`**（实时分 `{final_eval['win_bot_realtime']:.2f}`，设施直分 `{final_eval['win_bot_fac_vp']:.2f}`，样式直分 `{final_eval['win_bot_sty_vp']:.2f}`，**夺冠份额 `{final_eval['win_bot_win_share']*100:.1f}%`**，对 S 净差 `{final_eval['win_vs_score_margin']:+.2f}` VP）",
    ]
    if hard_errors:
        lines.extend(["", "## 捕获的硬报错明细", ""])
        for err in hard_errors[:30]:
            lines.append(f"- `{err['stage']}` / `{err['tag']}` / seed=`{err['seed']}` / rc=`{err['rc']}`: `{err['failure_reason'][:260]}`")
    (out_dir / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(
        f"[DONE CoEvo-ES mode={mode}] Table={final_eval['table_avg']:.2f} (1st={final_eval['table_winner_avg']:.2f}) | "
        f"ScoreBot={final_eval['score_bot_avg']:.2f} | WinBot={final_eval['win_bot_avg']:.2f} (win={final_eval['win_bot_win_share']*100:.1f}%) | "
        f"hard_errors={len(hard_errors)}",
        flush=True,
    )


if __name__ == "__main__":
    main()
