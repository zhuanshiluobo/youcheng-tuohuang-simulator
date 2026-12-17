#!/usr/bin/env python3
"""高维（enterprise=463 维）双赛场（4 分数人机纯引擎赛场 + 2v2 分数/胜率对抗赛场）大胆共演化训练器：

核心架构（专为 40 小时连续后台演进与服务器增量编译队列礼貌共存设计）：
1. 按企业与城市样式动态调节的条件策略参数层（enterprise 扩展至 463 维）：
   - 311 维全局 8 回合独立资源/效果曲线 + 路线姿态 + 战术公式（含大额金券直兑分数机会成本比 GoldToScoreOutletCostRatio 与慢热企业前瞻补偿）；
   - 64 维按 8 家企业专属策略叠加层（选企偏好、升级重心、特效倍率、后期金券曲线偏移、前期矿产曲线偏移、建设驱动、红区路线偏移、变现囤金激进度）；
   - 28 维 8 家企业两两开局双留与双轨协同矩阵（如罗德岛+约翰老妈、富森银行+约翰老妈、海德兄弟+雷神工业等）；
   - 60 维按 12 张城市样式专属策略叠加层（主攻锁定优先级、宣告紧迫度、样式特动发动倍率、摆图节奏驱动、路线偏移）。
2. 双赛场同步训练（Dual-Arena Synchronous Evaluation）：
   - 赛场 A（4S 纯分数引擎桌）：4 席全部为分数导向人机（2 席 S+ 对 2 席 S-，同种子 A/B 镜像翻转消除先后手偏差），模拟 4 位高水平老手同台飙分，彻底摆脱胜率人机螃蟹桶互拽，专攻 30+ 实时分与约翰老妈滚雪球上限；
   - 赛场 B（2v2 混合对抗桌）：2 席分数导向人机（S+, S-）+ 2 席胜率导向人机（W+, W-）同种子镜像对抗；
   - 分数种群 θ_S 融合梯度 = 0.65 * grad(4S) + 0.35 * grad(2v2)；胜率种群 θ_W 由 2v2 夺冠份额 + 领跑净差驱动。
3. 更大胆的多尺度寻参机制（Multi-Cycle Warm-Restart + Macro-Block Jumps + Elite Crossover/Cauchy Challenger）：
   - 支持按时长（--duration-hours 40）连续循环演进，每周期（默认 20 代）执行大半径（sigma=0.55 -> 0.16）余弦退火热重启并重置陈旧动量；
   - 每代 50% 全空间块正交扰动 + 50% 大振幅（1.75x~2.2x sigma）功能模块/单企业单样式聚光灯跳变，允许单家企业或单张样式打法在单代内彻底翻盘；
   - 维护名人堂（Hall of Fame）精英档案，定期由精英块交叉 + 柯西重尾跳变合成“大胆挑战者（Challenger）”同台实测跃迁。
4. 编译队列零干扰自适应 CPU 调度器（BuildQueueAwareCpuGovernor）：
   - 子进程统一以 chrt -i 0 (SCHED_IDLE) + nice -n 19 + ionice -c 3 启动；
   - 基于 /proc/stat 1.2 秒实时区分外部正常优先级负载（user+sys）与本训练 nice 负载，并扫描 load_guard.py / run_queue.sh / build.sh / ninja；
   - 检测到编译队列活跃时：严格压制整机总 CPU < 71.5%（远低于 load_guard.py 的 80% 扩容线与 98.5% 缩容线），反向绑定 load_guard 尾部核心，并在外部编译突发冲高时 1.2 秒内对多余 worker 发送 SIGSTOP 瞬时让核、回落后 SIGCONT 恢复；
   - 编译队列全部结束后：自动平滑扩容至空闲满血并发（默认 46 核 / 56 线程），最大化 40 小时吞吐。
"""
from __future__ import annotations

import argparse
import json
import math
import os
import random
import shutil
import signal
import subprocess
import sys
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


OFFICIAL_ENTERPRISE_KEYS: list[tuple[str, str]] = [
    ("enterprise.blacksteel",    "eo_bs"),
    ("enterprise.fussen_bank",   "eo_fb"),
    ("enterprise.hyde_brothers", "eo_hb"),
    ("enterprise.mama_johns",    "eo_mj"),
    ("enterprise.raythean",      "eo_rt"),
    ("enterprise.rhine_lab",     "eo_rl"),
    ("enterprise.rhodes_island", "eo_ri"),
    ("enterprise.rim_billiton",  "eo_rb"),
]

OFFICIAL_CITY_STYLE_KEYS: list[tuple[str, str]] = [
    ("city_style_city_construction_frontier",         "so_ccf"),
    ("city_style_composite_power_system",             "so_cps"),
    ("city_style_core_commercial_area",               "so_cca"),
    ("city_style_efficient_mobile_management_system", "so_emm"),
    ("city_style_large_enterprise_park",              "so_lep"),
    ("city_style_material_relay_station",             "so_mrs"),
    ("city_style_military_industrial_area",           "so_mia"),
    ("city_style_mobilization_support_system",        "so_mss"),
    ("city_style_pioneer_command_hub",                "so_pch"),
    ("city_style_pioneer_outpost",                    "so_po"),
    ("city_style_security_district",                  "so_sd"),
    ("city_style_source_stone_industrial_hub",        "so_ssi"),
]


def _enterprise_overlay_specs() -> list[tuple[str, float, float, float, float, str]]:
    out: list[tuple[str, float, float, float, float, str]] = []
    for ent_id, pfx in OFFICIAL_ENTERPRISE_KEYS:
        is_mj = ent_id == "enterprise.mama_johns"
        out.extend([
            (f"{pfx}_draft",  0.0,              -18.0, 26.0, 4.0,  "ent_cond"),
            (f"{pfx}_upg",    5.0 if is_mj else 0.0, -16.0, 26.0, 4.0,  "ent_cond"),
            (f"{pfx}_spec_m", 1.25 if is_mj else 1.0,  0.30,  2.80, 0.36, "ent_cond"),
            (f"{pfx}_lgold",  0.65 if is_mj else 0.0, -0.85,  2.40, 0.44, "ent_cond"),
            (f"{pfx}_bres",   0.0,              -0.75,  1.80, 0.35, "ent_cond"),
            (f"{pfx}_fbld",   0.0,              -12.0, 24.0, 3.8,  "ent_cond"),
            (f"{pfx}_rz",     0.0,              -18.0, 18.0, 3.4,  "ent_cond"),
            (f"{pfx}_sale_m", 1.65 if is_mj else 1.0,  0.30,  2.80, 0.40, "ent_cond"),
        ])
    for i in range(len(OFFICIAL_ENTERPRISE_KEYS)):
        for j in range(i + 1, len(OFFICIAL_ENTERPRISE_KEYS)):
            _, p1 = OFFICIAL_ENTERPRISE_KEYS[i]
            _, p2 = OFFICIAL_ENTERPRISE_KEYS[j]
            out.append((f"epair_{p1[3:]}_{p2[3:]}", 0.0, -16.0, 24.0, 3.6, "ent_cond"))
    return out


def _city_style_overlay_specs() -> list[tuple[str, float, float, float, float, str]]:
    out: list[tuple[str, float, float, float, float, str]] = []
    for _, spfx in OFFICIAL_CITY_STYLE_KEYS:
        out.extend([
            (f"{spfx}_plan",   0.0, -20.0, 30.0, 4.4,  "ent_cond"),
            (f"{spfx}_decl_m", 1.0,  0.30,  2.80, 0.36, "ent_cond"),
            (f"{spfx}_act_m",  1.0,  0.25,  2.80, 0.38, "ent_cond"),
            (f"{spfx}_tempo",  0.0, -12.0, 24.0, 3.6,  "ent_cond"),
            (f"{spfx}_rz",     0.0, -16.0, 16.0, 3.2,  "ent_cond"),
        ])
    return out


# ==============================================================================
# 1. 全量高维可配置参数目录（enterprise=463 维）
# ==============================================================================
HIGH_DIM_SPECS: list[tuple[str, float, float, float, float, str]] = [
    # --- A. 5 条资源 8 回合独立转化曲线 (40 维) ---
    *_curve8_specs("gold",  0.0, -0.95, 2.60, 0.36, "all"),
    *_curve8_specs("ori",   0.0, -0.95, 2.50, 0.34, "all"),
    *_curve8_specs("shard", 0.0, -0.95, 2.50, 0.36, "all"),
    *_curve8_specs("iron",  0.0, -0.95, 2.50, 0.34, "all"),
    *_curve8_specs("pure",  0.0, -0.95, 2.50, 0.36, "all"),

    # --- B. 全量 20 条原子效果 8 回合独立价值曲线 (160 维) ---
    *_curve8_specs("eff_place",      0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_remove",     0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_replace",    0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_move_inf",   0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_rem_own",    0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_rem_marker", 0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_discard",    0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_main_act",   0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_cover",      0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_build",      0.0, -1.00, 2.50, 0.34, "all"),
    *_curve8_specs("eff_city_move",  0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_harvest",    0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_ev_green",   0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_ev_yellow",  0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_ev_red",     0.0, -1.00, 2.50, 0.32, "all"),
    *_curve8_specs("eff_upg",        0.0, -1.00, 2.60, 0.36, "ent"),
    *_curve8_specs("eff_spec",       0.0, -1.00, 2.60, 0.36, "ent"),
    *_curve8_specs("eff_contract",   0.0, -1.00, 2.50, 0.32, "ent"),
    *_curve8_specs("eff_disp",       0.0, -1.00, 2.50, 0.32, "inf"),
    *_curve8_specs("eff_honor",      0.0, -1.00, 2.50, 0.32, "inf"),

    # --- C. 第三层战略规划与留牌参数 ---
    ("ar1_hold_scale",       0.75,   0.00,  3.00, 0.32, "all"),
    ("route_rz_bias",        0.00, -18.00, 18.00, 3.00, "all"),
    ("style_cell_penalty",   6.00,   0.00, 18.00, 2.20, "all"),
    ("reservation_scale",    1.00,   0.00,  4.00, 0.42, "all"),
    ("liquidation_scale",    1.00,   0.00,  4.00, 0.42, "all"),
    ("score_conv_scale",     1.00,   0.00,  4.00, 0.42, "all"),
    ("remove_own_syn_scale", 1.00,   0.00,  3.50, 0.36, "all"),
    ("ent_coop_scale",       1.00,   0.00,  4.00, 0.42, "ent"),
    ("wild_style_penalty",   4.20,   0.00, 15.00, 1.80, "inf"),
    ("wild_high_style_b",    4.00,  -5.00, 24.00, 3.00, "inf"),
    ("wild_build_early",     9.00,  -5.00, 28.00, 3.50, "inf"),
    ("wild_build_late",      5.00,  -5.00, 24.00, 3.00, "inf"),
    ("wild_retire_bonus",    4.00,  -5.00, 24.00, 3.00, "inf"),
    ("dispatch_uses_scale",  1.00,   0.00,  3.50, 0.38, "inf"),

    # --- D. 红区 / 蹲坑双姿态方向盘 (20 维) ---
    ("rz_opp_cost",          1.45,   0.20,  3.00, 0.30, "all"),
    ("rz_approach",          9.20,   0.00, 32.00, 3.40, "all"),
    ("rz_entry",            12.13,   0.00, 36.00, 3.80, "all"),
    ("rz_move_base",         2.00,  -6.00, 24.00, 3.00, "all"),
    ("rz_unrev_scale",       1.10,   0.00,  3.50, 0.34, "all"),
    ("rz_harvest_scale",     0.70,   0.05,  3.00, 0.30, "all"),
    ("rz_region_scale",      0.68,   0.05,  3.50, 0.34, "all"),
    ("rz_style_gap",         1.05,   0.05,  4.00, 0.38, "all"),
    ("rz_build_prog",       11.50,  -2.00, 32.00, 3.50, "all"),
    ("rz_special_scale",     1.08,   0.10,  3.20, 0.32, "all"),
    ("cp_opp_cost",          0.84,   0.20,  3.00, 0.30, "all"),
    ("cp_approach",          2.50,  -6.00, 24.00, 3.00, "all"),
    ("cp_entry",             4.00,   0.00, 28.00, 3.20, "all"),
    ("cp_move_base",         4.25,  -6.00, 24.00, 3.00, "all"),
    ("cp_unrev_scale",       1.34,   0.00,  3.50, 0.34, "all"),
    ("cp_harvest_scale",     0.49,   0.05,  3.00, 0.30, "all"),
    ("cp_region_scale",      1.13,   0.05,  3.50, 0.34, "all"),
    ("cp_style_gap",         1.65,   0.05,  4.00, 0.38, "all"),
    ("cp_build_prog",        9.50,  -2.00, 32.00, 3.50, "all"),
    ("cp_special_scale",     1.15,   0.10,  3.20, 0.32, "all"),

    # --- E1. 区控概率曲线与对抗核心 (13 维) ---
    ("ft_opp_harm",          0.37,   0.00,  1.20, 0.16, "all"),
    ("ft_reg_early_w",       0.25,   0.02,  1.00, 0.15, "all"),
    ("ft_reg_abandon",       2.41,   0.80,  8.00, 0.85, "all"),
    ("ft_reg_safe_lead",     3.70,   0.80,  8.00, 0.85, "all"),
    ("ft_reg_round_exp",     1.35,   0.30,  3.50, 0.36, "all"),
    ("ft_reg_lead_base",     0.65,   0.20,  1.50, 0.16, "all"),
    ("ft_reg_lead_decay",    0.30,   0.00,  0.60, 0.08, "all"),
    ("ft_reg_wintie_base",   0.28,   0.05,  0.70, 0.09, "all"),
    ("ft_reg_wintie_decay",  0.18,   0.00,  0.40, 0.06, "all"),
    ("ft_reg_tie_base",      0.24,   0.02,  0.60, 0.08, "all"),
    ("ft_reg_tie_decay",     0.16,   0.00,  0.35, 0.05, "all"),
    ("ft_reg_def_base",      0.20,   0.00,  0.55, 0.08, "all"),
    ("ft_reg_def_exp",       1.50,   0.50,  3.50, 0.35, "all"),

    # --- E2. 红区/外圈空间采集解耦、探索与未揭露期望 (10 维) ---
    ("ft_rz_loc_mult",       1.00,   0.20,  3.50, 0.36, "all"),
    ("ft_out_loc_mult",      1.00,   0.10,  2.50, 0.30, "all"),
    ("ft_harv_offset",       0.55,   0.00,  2.00, 0.24, "all"),
    ("ft_harv_slope",        0.38,   0.05,  1.20, 0.15, "all"),
    ("ft_harv_cap",          3.80,   1.00,  7.50, 0.75, "all"),
    ("ft_harv_slot_scale",   0.36,   0.05,  1.20, 0.15, "all"),
    ("ft_exp_yield_scale",   0.35,   0.00,  1.50, 0.20, "all"),
    ("ft_unrev_red_u",       2.20,   0.50,  5.00, 0.52, "all"),
    ("ft_unrev_yel_u",       1.80,   0.30,  4.50, 0.48, "all"),
    ("ft_unrev_grn_u",       1.50,   0.20,  4.00, 0.42, "all"),

    # --- E3. 城市目的地、邻接辐射、离开留子与红区推进斜率 (14 维) ---
    ("ft_cdest_self_w",      0.55,   0.10,  1.50, 0.18, "all"),
    ("ft_cdest_adj_w",       0.22,   0.00,  0.80, 0.10, "all"),
    ("ft_cdest_h_off",       0.70,   0.00,  2.20, 0.24, "all"),
    ("ft_cdest_h_slope",     0.45,   0.05,  1.20, 0.15, "all"),
    ("ft_cdest_h_cap",       4.50,   1.00,  8.50, 0.80, "all"),
    ("ft_cdep_retain",       0.45,   0.00,  1.00, 0.14, "all"),
    ("ft_rz_app_r1",         0.55,   0.00,  2.00, 0.25, "all"),
    ("ft_rz_app_r2",         0.85,   0.00,  2.50, 0.30, "all"),
    ("ft_rz_app_r3",         1.25,   0.00,  3.00, 0.34, "all"),
    ("ft_rz_ent_r4",         1.15,   0.00,  2.50, 0.30, "all"),
    ("ft_rz_ent_r5",         0.90,   0.00,  2.50, 0.30, "all"),
    ("ft_rz_ent_r6",         0.65,   0.00,  2.50, 0.30, "all"),
    ("ft_rz_ent_inner",      0.70,   0.00,  2.00, 0.25, "all"),
    ("ft_twohop_disc",       0.90,   0.20,  1.30, 0.15, "all"),

    # --- E4. 航道过路费与落子/移子/替换/拔子空间奖惩 (18 维) ---
    ("ft_rt_own_w",          2.50,   0.00,  6.50, 0.72, "all"),
    ("ft_rt_opp_w",          2.00,   0.00,  6.50, 0.72, "all"),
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
    ("ft_sty_gap_unit",      6.00,   1.00, 18.00, 2.00, "all"),
    ("ft_sty_prim_mult",     1.40,   0.80,  2.80, 0.25, "all"),
    ("ft_sty_tilt_base",     0.75,   0.20,  1.60, 0.18, "all"),
    ("ft_sty_tilt_slope",    0.15,   0.00,  0.50, 0.07, "all"),
    ("ft_sty_imm_mult",      7.50,   2.00, 18.00, 1.80, "all"),
    ("ft_sty_imm_flat",      8.00,  -4.00, 22.00, 2.60, "all"),
    ("ft_sty_multi_mult",    1.35,   0.80,  2.40, 0.20, "all"),
    ("ft_sty_resv_imp",      3.50,  -2.00, 14.00, 1.70, "all"),
    ("ft_sty_resv_prot",     4.00,   0.00, 14.00, 1.60, "all"),
    ("ft_prim_sty_act_b",    6.00,   0.00, 18.00, 2.00, "all"),

    # --- E6. 主行动机会成本、租期配对与交互关系账本 (6 维) ---
    ("ft_main_opp_base",     4.00,   0.00, 12.00, 1.40, "all"),
    ("ft_rent_early",        3.00,   0.00, 10.00, 1.20, "all"),
    ("ft_rent_late",         2.00,   0.00,  8.00, 1.00, "all"),
    ("ft_rel_lambda",        5.00,   0.00, 15.00, 1.60, "all"),
    ("ft_rel_half",         30.00,   5.00, 80.00, 8.00, "all"),
    ("ft_rel_clamp",        12.00,   2.00, 28.00, 2.80, "all"),

    # --- E7. 经济出售变现、大额金券兑分出口、企业前瞻与开局选企 (29 维) ---
    ("ft_sale_out_rate",     0.28,   0.00,  0.90, 0.12, "all"),
    ("ft_sale_out_cap",     10.00,   1.00, 26.00, 2.80, "all"),
    ("ft_sale_no_rate",      0.16,   0.00,  0.65, 0.09, "all"),
    ("ft_sale_no_cap",       6.00,   1.00, 18.00, 2.00, "all"),
    ("ft_resv_breach_p",     4.50,   0.00, 14.00, 1.60, "all"),
    ("ft_sale_prev_sp",      0.65,   0.00,  1.60, 0.20, "all"),
    ("ft_sale_prev_rem",     1.20,   0.00,  4.00, 0.45, "all"),
    ("ft_res_disc_val",      3.00,   0.50,  8.00, 0.85, "all"),
    ("ft_shared_inf_r",      0.45,   0.05,  1.20, 0.15, "all"),
    ("ft_ent_fut_slope",     0.34,   0.08,  0.90, 0.11, "ent"),
    ("ft_ent_step2_d",       0.42,   0.10,  0.90, 0.11, "ent"),
    ("ft_ent_step3_d",       0.26,   0.05,  0.75, 0.09, "ent"),
    ("ft_ent_neu_mult",      1.15,   0.50,  2.20, 0.20, "ent"),
    ("ft_ent_prog_scale",    0.55,   0.10,  1.60, 0.18, "ent"),
    ("ft_t1_track_scale",    0.55,   0.10,  1.60, 0.18, "ent"),
    ("ft_t1_lv1_w",          1.25,   0.10,  3.40, 0.38, "ent"),
    ("ft_t1_accel_b",        4.00,  -8.00, 22.00, 3.00, "ent"),
    ("ft_t1_act_spec_b",     4.50,  -8.00, 22.00, 3.00, "ent"),
    ("ft_t1_reseco_b",       3.00,  -8.00, 20.00, 2.80, "ent"),
    ("ft_t1_outlet_b",       3.50,  -8.00, 22.00, 3.00, "ent"),
    ("ft_t1_definf_b",       2.50,  -8.00, 20.00, 2.80, "ent"),
    ("ft_t1_shared_p",       1.50, -12.00, 18.00, 2.80, "ent"),
    ("ft_t1_multikeep_b",    4.00,  -6.00, 20.00, 2.60, "ent"),
    ("ft_disp_ret_basic",    8.00,   0.00, 20.00, 2.20, "inf"),
    ("ft_fac_vp_slot_b",     4.50,   0.00, 16.00, 1.80, "all"),
    ("ft_zero_vp_scar_p",    5.50,   0.00, 18.00, 2.00, "all"),
    ("ft_gold_liq_bld_s",    1.00,   0.10,  2.60, 0.28, "all"),
    ("ft_gold_outlet_cost_r",0.62,   0.18,  1.15, 0.14, "ent"),
    ("ft_ent_empty_lv1_b",   4.50,  -4.00, 22.00, 3.20, "ent"),

    # --- F. 按 8 家企业策略叠加层 (64 维) + 28 组双企协同矩阵 (28 维) + 12 张城市样式叠加层 (60 维) = 152 维 ---
    *_enterprise_overlay_specs(),
    *_city_style_overlay_specs(),
]


def active_specs_for_mode(mode: str) -> list[tuple[str, float, float, float, float]]:
    allowed = {"all"}
    if mode in ("enterprise", "infected", "standard", "entrepreneur"):
        allowed.add("ent")
    if mode == "enterprise":
        allowed.add("ent_cond")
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


def atomic_write_json(path: Path, data: Any, indent: int | None = 2) -> None:
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=indent), encoding="utf-8")
    os.replace(tmp, path)


def build_strategic_blocks(specs: list[tuple[str, float, float, float, float]]) -> dict[str, list[int]]:
    """将 463 维空间划分为高内聚功能模块，支持大胆模块跳变（Macro-Block Jump）与精英块交叉（Block Crossover）。"""
    blocks: dict[str, list[int]] = {
        "ent_overlays_pairs": [],
        "style_overlays_board": [],
        "economy_gold_outlet": [],
        "route_spatial_map": [],
        "enterprise_tempo_curves": [],
    }
    for idx, (k, *_) in enumerate(specs):
        if k.startswith("eo_") or k.startswith("epair_") or k.startswith("ft_t1_") or k.startswith("ft_ent_"):
            blocks["ent_overlays_pairs"].append(idx)
        elif k.startswith("so_") or k.startswith("ft_sty_") or k in (
            "style_cell_penalty", "ft_prim_sty_act_b", "ft_fac_vp_slot_b", "ft_zero_vp_scar_p",
            "rz_style_gap", "rz_build_prog", "cp_style_gap", "cp_build_prog",
        ) or k.startswith("eff_build_"):
            blocks["style_overlays_board"].append(idx)
        elif any(k.startswith(p) for p in ("gold_", "ori_", "shard_", "iron_", "pure_", "ft_sale_")) or k in (
            "reservation_scale", "liquidation_scale", "score_conv_scale",
            "ft_resv_breach_p", "ft_res_disc_val", "ft_gold_liq_bld_s", "ft_gold_outlet_cost_r",
        ):
            blocks["economy_gold_outlet"].append(idx)
        elif any(k.startswith(p) for p in (
            "rz_", "cp_", "ft_reg_", "ft_rz_", "ft_out_", "ft_harv_", "ft_exp_", "ft_unrev_",
            "ft_cdest_", "ft_cdep_", "ft_twohop_", "ft_rt_", "ft_slot_", "ft_mv_", "ft_rep_", "ft_rem_",
            "eff_place_", "eff_remove_", "eff_replace_", "eff_move_inf_", "eff_city_move_", "eff_harvest_",
        )) or k in ("route_rz_bias", "ft_opp_harm"):
            blocks["route_spatial_map"].append(idx)
        else:
            blocks["enterprise_tempo_curves"].append(idx)
    return {bk: idxs for bk, idxs in blocks.items() if idxs}


def sample_bold_hybrid_directions(
    k_dirs: int,
    specs: list[tuple[str, float, float, float, float]],
    blocks: dict[str, list[int]],
    rng: random.Random,
    block_jump_mult: float = 1.75,
    spotlight_mult: float = 2.20,
) -> list[list[float]]:
    """生成混合多尺度大胆探索方向：
    - 前半部分（k_dense）：全维修正 Gram-Schmidt 严格正交各向同性方向（覆盖全空间协同梯度）；
    - 后半部分（k_bold）：高振幅功能模块跳变 + 单企业/单样式聚光灯重尾跳变（快速突破局部盆地）。
    """
    dim = len(specs)
    k_dense = max(2, k_dirs // 2)
    k_bold = max(0, k_dirs - k_dense)

    dirs: list[list[float]] = []
    target_norm = math.sqrt(float(dim))
    while len(dirs) < k_dense:
        block_size = min(dim, k_dense - len(dirs))
        basis: list[list[float]] = []
        for _ in range(block_size):
            v = [rng.gauss(0.0, 1.0) for _ in range(dim)]
            for b in basis:
                dot = sum(vi * bi for vi, bi in zip(v, b))
                v = [vi - dot * bi for vi, bi in zip(v, b)]
            nrm = math.sqrt(sum(vi * vi for vi in v)) or 1.0
            unit_v = [vi / nrm for vi in v]
            basis.append(unit_v)
            dirs.append([ui * target_norm for ui in unit_v])

    spec_keys = [k for k, *_ in specs]
    has_cond = any(k.startswith("eo_") for k in spec_keys)
    block_names = list(blocks.keys())
    rng.shuffle(block_names)

    for b_i in range(k_bold):
        vec = [0.0] * dim
        if has_cond and b_i == k_bold - 1:
            # 聚光灯重尾方向：随机抽 2 家企业 + 3 张城市样式做 2.2x 大步翻转实验
            chosen_ents = [pfx for _, pfx in rng.sample(OFFICIAL_ENTERPRISE_KEYS, k=min(2, len(OFFICIAL_ENTERPRISE_KEYS)))]
            chosen_stys = [spfx for _, spfx in rng.sample(OFFICIAL_CITY_STYLE_KEYS, k=min(3, len(OFFICIAL_CITY_STYLE_KEYS)))]
            spot_idxs: list[int] = []
            for idx, k in enumerate(spec_keys):
                if any(k.startswith(ep + "_") for ep in chosen_ents) or any(k.startswith(sp + "_") for sp in chosen_stys):
                    spot_idxs.append(idx)
                elif k.startswith("epair_") and any(ep[3:] in k for ep in chosen_ents):
                    spot_idxs.append(idx)
            if spot_idxs:
                raw = [rng.gauss(0.0, 1.0) for _ in spot_idxs]
                rms = math.sqrt(sum(x * x for x in raw) / len(spot_idxs)) or 1.0
                for idx, val in zip(spot_idxs, raw):
                    vec[idx] = (val / rms) * spotlight_mult
                dirs.append(vec)
                continue

        bname = block_names[b_i % len(block_names)]
        idxs = blocks[bname]
        raw = [rng.gauss(0.0, 1.0) for _ in idxs]
        rms = math.sqrt(sum(x * x for x in raw) / len(idxs)) or 1.0
        for idx, val in zip(idxs, raw):
            vec[idx] = (val / rms) * block_jump_mult
        dirs.append(vec)

    return dirs


def synthesize_bold_challenger(
    elites: list[list[float]],
    current_u: list[float],
    specs: list[tuple[str, float, float, float, float]],
    blocks: dict[str, list[int]],
    rng: random.Random,
    cauchy_scale: float = 0.42,
) -> list[float]:
    """从名人堂精英池通过功能模块交叉（Block Uniform Crossover）+ 柯西重尾跳变合成大胆挑战者。"""
    dim = len(specs)
    child = list(current_u)
    if len(elites) >= 2:
        p1, p2 = rng.sample(elites[:min(4, len(elites))], 2)
        for idxs in blocks.values():
            src = p1 if rng.random() < 0.55 else p2
            for idx in idxs:
                child[idx] = src[idx]
    elif len(elites) == 1:
        child = list(elites[0])

    # 随机挑选 2 个功能模块施加截断柯西重尾突变，跨越大盆地
    jump_blocks = rng.sample(list(blocks.keys()), k=min(2, len(blocks)))
    for bk in jump_blocks:
        for idx in blocks[bk]:
            if rng.random() < 0.45:
                u_rand = max(1e-4, min(1.0 - 1e-4, rng.random()))
                cauchy = math.tan(math.pi * (u_rand - 0.5))
                step = max(-2.4, min(2.4, cauchy * cauchy_scale))
                child[idx] += step
    return clamp_u(child, specs)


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
        "GoldToScoreOutletCostRatio": round(vec.get("ft_gold_outlet_cost_r", 0.62), 4),
        "EnterpriseEmptyLv1LookaheadBoost": round(vec.get("ft_ent_empty_lv1_b", 4.50), 4),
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
    env_profile: dict[str, Any] = {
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

    if f"{OFFICIAL_ENTERPRISE_KEYS[0][1]}_draft" in vec:
        ent_strat_profiles: dict[str, Any] = {
            "default": {
                "EnterpriseId": "default",
                "DraftPreferenceBias": 0.0,
                "UpgradeFocusBias": 0.0,
                "SpecialPriorityMult": 1.0,
                "LateGoldCurveDelta": 0.0,
                "BasicResourceCurveDelta": 0.0,
                "FacilityBuildDriveDelta": 0.0,
                "RouteRedZoneBiasDelta": 0.0,
                "SaleAggressionMult": 1.0,
            }
        }
        for ent_id, pfx in OFFICIAL_ENTERPRISE_KEYS:
            ent_strat_profiles[ent_id] = {
                "EnterpriseId": ent_id,
                "DraftPreferenceBias": round(vec[f"{pfx}_draft"], 4),
                "UpgradeFocusBias": round(vec[f"{pfx}_upg"], 4),
                "SpecialPriorityMult": round(vec[f"{pfx}_spec_m"], 4),
                "LateGoldCurveDelta": round(vec[f"{pfx}_lgold"], 4),
                "BasicResourceCurveDelta": round(vec[f"{pfx}_bres"], 4),
                "FacilityBuildDriveDelta": round(vec[f"{pfx}_fbld"], 4),
                "RouteRedZoneBiasDelta": round(vec[f"{pfx}_rz"], 4),
                "SaleAggressionMult": round(vec[f"{pfx}_sale_m"], 4),
            }
        pair_synergies: dict[str, float] = {}
        for i in range(len(OFFICIAL_ENTERPRISE_KEYS)):
            for j in range(i + 1, len(OFFICIAL_ENTERPRISE_KEYS)):
                id_a, p1 = OFFICIAL_ENTERPRISE_KEYS[i]
                id_b, p2 = OFFICIAL_ENTERPRISE_KEYS[j]
                pk = f"{id_a}|{id_b}" if id_a < id_b else f"{id_b}|{id_a}"
                pair_synergies[pk] = round(vec[f"epair_{p1[3:]}_{p2[3:]}"], 4)

        style_strat_profiles: dict[str, Any] = {
            "default": {
                "CityStyleId": "default",
                "TargetPlanPriorityBias": 0.0,
                "DeclarationUrgencyMult": 1.0,
                "SpecialActionPriorityMult": 1.0,
                "BoardBuildTempoDelta": 0.0,
                "RouteRedZoneBiasDelta": 0.0,
            }
        }
        for sty_id, spfx in OFFICIAL_CITY_STYLE_KEYS:
            style_strat_profiles[sty_id] = {
                "CityStyleId": sty_id,
                "TargetPlanPriorityBias": round(vec[f"{spfx}_plan"], 4),
                "DeclarationUrgencyMult": round(vec[f"{spfx}_decl_m"], 4),
                "SpecialActionPriorityMult": round(vec[f"{spfx}_act_m"], 4),
                "BoardBuildTempoDelta": round(vec[f"{spfx}_tempo"], 4),
                "RouteRedZoneBiasDelta": round(vec[f"{spfx}_rz"], 4),
            }
        env_profile["EnterpriseStrategyProfiles"] = ent_strat_profiles
        env_profile["EnterprisePairSynergies"] = pair_synergies
        env_profile["CityStyleStrategyProfiles"] = style_strat_profiles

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
            "RelationStyleScale": 1.0,
            "Temperature": 0.0,
            "RedZoneOverlay": rz_ov,
            "CampOverlay": cp_ov,
        },
    }


def parse_env_profile_to_vec(env_prof: dict[str, Any], specs: list[tuple[str, float, float, float, float]]) -> dict[str, float]:
    """从 export-profiles 导出的当前代码内置 EnvironmentProfile 热启动解析全量参数字典。"""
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
        ("GoldToScoreOutletCostRatio", "ft_gold_outlet_cost_r"),
        ("EnterpriseEmptyLv1LookaheadBoost", "ft_ent_empty_lv1_b"),
    ]
    for json_k, vec_k in ft_pairs:
        if json_k in ft and vec_k in vec:
            vec[vec_k] = float(ft[json_k])

    esp = env_prof.get("EnterpriseStrategyProfiles") or {}
    for ent_id, pfx in OFFICIAL_ENTERPRISE_KEYS:
        eov = esp.get(ent_id) or {}
        for jk, sk in [
            ("DraftPreferenceBias", f"{pfx}_draft"),
            ("UpgradeFocusBias", f"{pfx}_upg"),
            ("SpecialPriorityMult", f"{pfx}_spec_m"),
            ("LateGoldCurveDelta", f"{pfx}_lgold"),
            ("BasicResourceCurveDelta", f"{pfx}_bres"),
            ("FacilityBuildDriveDelta", f"{pfx}_fbld"),
            ("RouteRedZoneBiasDelta", f"{pfx}_rz"),
            ("SaleAggressionMult", f"{pfx}_sale_m"),
        ]:
            if jk in eov and sk in vec:
                vec[sk] = float(eov[jk])

    epsyn = env_prof.get("EnterprisePairSynergies") or {}
    for i in range(len(OFFICIAL_ENTERPRISE_KEYS)):
        for j in range(i + 1, len(OFFICIAL_ENTERPRISE_KEYS)):
            id_a, p1 = OFFICIAL_ENTERPRISE_KEYS[i]
            id_b, p2 = OFFICIAL_ENTERPRISE_KEYS[j]
            pk = f"{id_a}|{id_b}" if id_a < id_b else f"{id_b}|{id_a}"
            vk = f"epair_{p1[3:]}_{p2[3:]}"
            if pk in epsyn and vk in vec:
                vec[vk] = float(epsyn[pk])

    csp = env_prof.get("CityStyleStrategyProfiles") or {}
    for sty_id, spfx in OFFICIAL_CITY_STYLE_KEYS:
        sov = csp.get(sty_id) or {}
        for jk, sk in [
            ("TargetPlanPriorityBias", f"{spfx}_plan"),
            ("DeclarationUrgencyMult", f"{spfx}_decl_m"),
            ("SpecialActionPriorityMult", f"{spfx}_act_m"),
            ("BoardBuildTempoDelta", f"{spfx}_tempo"),
            ("RouteRedZoneBiasDelta", f"{spfx}_rz"),
        ]:
            if jk in sov and sk in vec:
                vec[sk] = float(sov[jk])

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


# ==============================================================================
# 2. 编译队列感知自适应 CPU 调度器（与 load_guard.py 严格互补退让）
# ==============================================================================
class BuildQueueAwareCpuGovernor:
    """针对 56 线程 devServer 增量编译队列（load_guard.py: low_cpu=80%, high_cpu=98.5%）定制的四层自适应 CPU 调度器：
    1. 子进程采用 chrt -i 0 (SCHED_IDLE) + nice -n 19 + ionice -c 3；
    2. 实时采样 /proc/stat，精确分离外部正常优先级核数 ext_busy_cores 与本训练 nice_busy_cores；
    3. 扫描 /proc 检测活跃编译队列（load_guard.py / run_queue.sh / build.sh / ninja / soong_ui）：
       - 编译队列在线或 ext_busy_cores >= 3.5 时：严格限制整机总忙碌核 <= 39.5 核（~70.5% < 80.0%），绝不触发 load_guard 降核；
       - 编译队列离线且机器持续空闲 >= 15s 时：平滑扩容至 idle_max_cores（默认 46 核）；
    4. 反向核心亲和性（绑定 load_guard 核心序列的尾部）+ 毫秒级 SIGSTOP/SIGCONT 瞬时刹车。
    """

    BUILD_MARKERS = (
        "load_guard.py",
        "run_queue.sh",
        "/build/hb/main.py",
        "/bin/ninja",
        "soong_ui",
        "build.sh --product-name",
    )

    def __init__(
        self,
        idle_max_cores: int = 46,
        build_max_cores: int = 20,
        build_total_cpu_cap_pct: float = 71.0,
        min_mem_gib: float = 24.0,
        status_path: Path | None = None,
    ) -> None:
        self.total_cpus = os.cpu_count() or 56
        self.idle_max_cores = max(2, min(idle_max_cores, self.total_cpus - 4))
        self.build_max_cores = max(1, min(build_max_cores, self.idle_max_cores))
        self.build_total_core_cap = (build_total_cpu_cap_pct / 100.0) * self.total_cpus
        self.min_mem_gib = min_mem_gib
        self.status_path = status_path

        self.tail_cpu_order = list(reversed(self._load_guard_cpu_order()))
        self.has_chrt_idle = shutil.which("chrt") is not None
        self.has_ionice = shutil.which("ionice") is not None

        self._prev_stat = self._read_proc_stat()
        self._prev_stat_ts = time.monotonic()
        self._last_build_scan_ts = 0.0
        self._last_status_write_ts = 0.0
        self.build_queue_active = False
        self.build_marker_found = ""
        self.ext_busy_cores = 0.0
        self.nice_busy_cores = 0.0
        self.total_cpu_pct = 0.0
        self.mem_avail_gib = 64.0
        self.idle_since_ts: float | None = None
        self.current_allowed = min(8, self.build_max_cores)

    def _load_guard_cpu_order(self) -> list[int]:
        try:
            online = sorted(os.sched_getaffinity(0))
        except AttributeError:
            online = list(range(self.total_cpus))
        if len(online) == 56 and online == list(range(56)):
            ordered = [c for i in [*range(2, 14), 1] for c in (i, i + 28, i + 14, i + 42)]
            tail = [c for c in online if c not in ordered]
            return ordered + tail
        return online

    @staticmethod
    def _read_proc_stat() -> tuple[int, int, int] | None:
        try:
            parts = list(map(int, Path("/proc/stat").read_text().splitlines()[0].split()[1:9]))
            # parts: 0=user, 1=nice, 2=system, 3=idle, 4=iowait, 5=irq, 6=softirq, 7=steal
            total = sum(parts)
            ext_busy = parts[0] + parts[2] + parts[5] + parts[6] + parts[7]
            nice_busy = parts[1]
            return total, ext_busy, nice_busy
        except Exception:
            return None

    @staticmethod
    def _read_mem_avail_gib() -> float:
        try:
            for line in Path("/proc/meminfo").read_text().splitlines():
                if line.startswith("MemAvailable:"):
                    return int(line.split()[1]) / (1024 ** 2)
        except Exception:
            pass
        return 64.0

    def _scan_build_queue(self) -> tuple[bool, str]:
        proc_root = Path("/proc")
        if not proc_root.exists():
            return False, ""
        my_pid = os.getpid()
        for entry in proc_root.iterdir():
            name = entry.name
            if not name.isdigit() or int(name) == my_pid:
                continue
            try:
                raw = (entry / "cmdline").read_bytes()
                if not raw:
                    continue
                cmd_str = raw.replace(b"\x00", b" ").decode("utf-8", errors="ignore")
                for marker in self.BUILD_MARKERS:
                    if marker in cmd_str:
                        return True, marker
            except Exception:
                continue
        return False, ""

    def wrap_worker_cmd(self, base_cmd: list[str]) -> list[str]:
        prefix: list[str] = []
        if self.has_chrt_idle:
            prefix.extend(["chrt", "-i", "0"])
        if shutil.which("nice") is not None:
            prefix.extend(["nice", "-n", "19"])
        if self.has_ionice:
            prefix.extend(["ionice", "-c", "3"])
        return [*prefix, *base_cmd]

    def apply_tail_affinity(self, pid: int, slots: int) -> None:
        if not hasattr(os, "sched_setaffinity") or not self.tail_cpu_order:
            return
        keep_n = max(2, min(len(self.tail_cpu_order), max(slots + 2, 4)))
        cpu_set = set(self.tail_cpu_order[:keep_n])
        try:
            os.sched_setaffinity(pid, cpu_set)
        except Exception:
            pass

    def update(self) -> int:
        now = time.monotonic()
        cur_stat = self._read_proc_stat()
        if cur_stat is not None and self._prev_stat is not None:
            d_tot = cur_stat[0] - self._prev_stat[0]
            if d_tot >= 20:
                d_ext = max(0, cur_stat[1] - self._prev_stat[1])
                d_nice = max(0, cur_stat[2] - self._prev_stat[2])
                inst_ext = (d_ext / d_tot) * self.total_cpus
                inst_nice = (d_nice / d_tot) * self.total_cpus
                # 快升慢降滤波：外部负载冲高立即响应，回落平滑过渡
                alpha = 0.75 if inst_ext > self.ext_busy_cores else 0.35
                self.ext_busy_cores = alpha * inst_ext + (1.0 - alpha) * self.ext_busy_cores
                self.nice_busy_cores = 0.60 * inst_nice + 0.40 * self.nice_busy_cores
                self.total_cpu_pct = 100.0 * (inst_ext + inst_nice) / max(1, self.total_cpus)
                self._prev_stat = cur_stat
                self._prev_stat_ts = now

        if now - self._last_build_scan_ts >= 4.0:
            self._last_build_scan_ts = now
            self.build_queue_active, self.build_marker_found = self._scan_build_queue()
            self.mem_avail_gib = self._read_mem_avail_gib()

        if self.mem_avail_gib < self.min_mem_gib:
            self.current_allowed = 0
        elif self.build_queue_active or self.ext_busy_cores >= 3.5:
            self.idle_since_ts = None
            room = int(math.floor(self.build_total_core_cap - self.ext_busy_cores))
            if self.ext_busy_cores >= self.build_total_core_cap:
                self.current_allowed = 0
            else:
                self.current_allowed = max(1, min(self.build_max_cores, room))
        else:
            if self.idle_since_ts is None:
                self.idle_since_ts = now
            if now - self.idle_since_ts < 12.0:
                self.current_allowed = min(self.build_max_cores, max(4, self.current_allowed))
            else:
                # 机器空闲：每轮平滑扩容 +6 核直至 idle_max_cores (46 核)
                target_idle = min(self.idle_max_cores, int(self.total_cpus - 8 - self.ext_busy_cores))
                if target_idle > self.current_allowed:
                    self.current_allowed = min(target_idle, self.current_allowed + 6)
                else:
                    self.current_allowed = max(4, target_idle)

        if self.status_path is not None and (now - self._last_status_write_ts >= 10.0):
            self._last_status_write_ts = now
            try:
                atomic_write_json(self.status_path, {
                    "updated_at": time.strftime("%Y-%m-%d %H:%M:%S %z"),
                    "mode": "BUILD_YIELD" if (self.build_queue_active or self.ext_busy_cores >= 3.5) else "IDLE_FULL_HARVEST",
                    "build_queue_active": self.build_queue_active,
                    "build_marker": self.build_marker_found,
                    "ext_busy_cores": round(self.ext_busy_cores, 2),
                    "training_nice_cores": round(self.nice_busy_cores, 2),
                    "total_host_cpu_pct": round(self.total_cpu_pct, 1),
                    "mem_avail_gib": round(self.mem_avail_gib, 1),
                    "allowed_workers": self.current_allowed,
                })
            except Exception:
                pass

        return self.current_allowed


def resolve_sim_cmd(sim_exe: str, dotnet_exe: str) -> list[str]:
    return [dotnet_exe, sim_exe] if sim_exe.lower().endswith(".dll") else [sim_exe]


def _extract_error_snippet(log_path: Path, out_json: Path, rc: int) -> tuple[str, str]:
    fail_reason = ""
    if out_json.exists():
        try:
            d = json.loads(out_json.read_text(encoding="utf-8"))
            for gd in (d.get("GamesDetail") or []):
                if not gd.get("Succeeded", True) and gd.get("FailureReason"):
                    fail_reason = str(gd.get("FailureReason"))
                    break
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


class RunningWorker:
    def __init__(self, proc: subprocess.Popen[Any], jb: dict[str, Any], start_ts: float, fh: Any) -> None:
        self.proc = proc
        self.jb = jb
        self.start_ts = start_ts
        self.fh = fh
        self.is_paused = False
        self.paused_since = 0.0
        self.total_paused_sec = 0.0

    def active_elapsed(self, now: float) -> float:
        cur_pause = (now - self.paused_since) if self.is_paused else 0.0
        return max(0.0, (now - self.start_ts) - (self.total_paused_sec + cur_pause))

    def pause(self, now: float) -> None:
        if not self.is_paused and hasattr(signal, "SIGSTOP"):
            try:
                os.killpg(self.proc.pid, signal.SIGSTOP)
                self.is_paused = True
                self.paused_since = now
            except Exception:
                pass

    def resume(self, now: float) -> None:
        if self.is_paused and hasattr(signal, "SIGCONT"):
            try:
                os.killpg(self.proc.pid, signal.SIGCONT)
                self.total_paused_sec += max(0.0, now - self.paused_since)
                self.is_paused = False
                self.paused_since = 0.0
            except Exception:
                pass

    def force_kill(self) -> None:
        try:
            if self.is_paused and hasattr(signal, "SIGCONT"):
                os.killpg(self.proc.pid, signal.SIGCONT)
        except Exception:
            pass
        try:
            os.killpg(self.proc.pid, signal.SIGKILL)
        except Exception:
            try:
                self.proc.kill()
            except Exception:
                pass


_ACTIVE_WORKERS_REGISTRY: list[RunningWorker] = []


def _cleanup_all_workers_on_signal(signum: int, _frame: Any) -> None:
    for w in list(_ACTIVE_WORKERS_REGISTRY):
        w.force_kill()
    sys.exit(128 + signum)


def run_batch_jobs(
    sim_cmd: list[str],
    stage: str,
    mode: str,
    jobs: list[dict[str, Any]],
    env: dict[str, str],
    cwd: str,
    governor: BuildQueueAwareCpuGovernor,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
    job_active_timeout_sec: float = 240.0,
) -> list[dict[str, Any]]:
    """支持单进程单种子或多子批处理（seeds 列表）+ 编译队列瞬时 SIGSTOP/SIGCONT 弹性让核队列。"""
    t0 = time.time()
    pending = list(jobs)
    running: list[RunningWorker] = []
    finished: list[dict[str, Any]] = []
    cli_mode = "standard" if mode == "infected" else mode
    tot_games = sum(len(jb.get("seeds") or [jb["seed"]]) for jb in jobs)

    while pending or running:
        now = time.time()
        still: list[RunningWorker] = []
        for w in running:
            rc = w.proc.poll()
            if rc is None:
                if w.active_elapsed(now) > job_active_timeout_sec:
                    w.force_kill()
                    w.proc.wait(timeout=5)
                    rc = -999
                else:
                    still.append(w)
                    continue

            if w in _ACTIVE_WORKERS_REGISTRY:
                _ACTIVE_WORKERS_REGISTRY.remove(w)
            w.fh.close()
            dt = w.active_elapsed(now)
            jb = w.jb
            out_json: Path = jb["out_json"]
            log_path = Path(str(out_json).replace(".json", ".log"))
            seeds_list: list[int] = jb.get("seeds") or [int(jb["seed"])]

            parsed_games: list[dict[str, Any]] = []
            if rc == 0 and out_json.exists():
                try:
                    d = json.loads(out_json.read_text(encoding="utf-8"))
                    ba = d.get("BoardAvg") or {}
                    for gd in (d.get("GamesDetail") or []):
                        if gd.get("Succeeded", False):
                            parsed_games.append({
                                **jb,
                                "seed": int(gd.get("Seed", seeds_list[0])),
                                "rc": 0,
                                "ok": True,
                                "dt": round(dt / max(1, len(seeds_list)), 1),
                                "fac": float(ba.get("FacilitiesBuilt", 0.0)),
                                "sty": float(ba.get("DeclaredStyles", 0.0)),
                                "pure": float(ba.get("PureOriginium", 0.0)),
                                "gold": float(ba.get("GoldVoucher", 0.0)),
                                "public_enterprises": gd.get("PublicEnterprises") or [],
                                "players": gd.get("Players") or [],
                                "winners": set(gd.get("WinnerPlayerIds") or []),
                            })
                except Exception:
                    pass

            if len(parsed_games) == len(seeds_list):
                finished.extend(parsed_games)
            else:
                fail_reason, log_tail = _extract_error_snippet(log_path, out_json, rc)
                err_dir.mkdir(parents=True, exist_ok=True)
                seed_tag = "_".join(str(s) for s in seeds_list[:3])
                saved_log = err_dir / f"{stage}_{jb['tag']}_{seed_tag}.log"
                try:
                    saved_log.write_text(
                        f"stage={stage}\ntag={jb['tag']}\nseeds={seeds_list}\nrc={rc}\nreason={fail_reason}\n\n{log_tail}\n",
                        encoding="utf-8",
                    )
                except Exception:
                    pass
                err_rec = {
                    "stage": stage, "tag": jb["tag"], "seeds": seeds_list,
                    "rc": rc, "failure_reason": fail_reason, "saved_error_log": str(saved_log),
                }
                hard_errors.append(err_rec)
                print(f"    [HARD-ERROR] {stage} {jb['tag']} seeds={seeds_list} rc={rc} reason={fail_reason[:220]}", flush=True)
                if parsed_games:
                    finished.extend(parsed_games)
                else:
                    finished.append({**jb, "rc": rc, "ok": False, "dt": round(dt, 1)})

        running = still

        allowed = governor.update()
        unpaused = [w for w in running if not w.is_paused]
        paused = [w for w in running if w.is_paused]

        # 1) 外部编译冲高时瞬时 SIGSTOP 多余 worker，1.2 秒内释放核心
        if len(unpaused) > allowed:
            excess = len(unpaused) - allowed
            for w in reversed(unpaused[-excess:]):
                w.pause(now)
        # 2) 外部编译回落时优先 SIGCONT 唤醒已驻留内存的暂停 worker，避免额外进程膨胀
        elif len(unpaused) < allowed and paused:
            wake_n = min(len(paused), allowed - len(unpaused))
            for w in paused[:wake_n]:
                governor.apply_tail_affinity(w.proc.pid, allowed)
                w.resume(now)

        # 3) 仍有富余槽位且无暂停积压时再拉起新进程
        active_now = sum(1 for w in running if not w.is_paused)
        max_total_resident = governor.idle_max_cores
        while pending and active_now < allowed and len(running) < max_total_resident and not any(w.is_paused for w in running):
            jb = pending.pop(0)
            out_json = jb["out_json"]
            fh = open(str(out_json).replace(".json", ".log"), "w", encoding="utf-8")
            seeds_arg = ",".join(str(s) for s in (jb.get("seeds") or [jb["seed"]]))
            raw_cmd = [
                *sim_cmd,
                "benchmark",
                "--mode", cli_mode,
                "--players", "4",
                "--policy", "hard_auto",
                "--seeds", seeds_arg,
                "--parallel", "1",
                "--in-process",
                "--out", str(out_json),
            ]
            if "seat_configs" in jb:
                raw_cmd.extend(["--seat-configs", ",".join(jb["seat_configs"])])
            else:
                raw_cmd.extend(["--policy-config", str(jb["cfg_path"])])
            wrapped_cmd = governor.wrap_worker_cmd(raw_cmd)
            proc = subprocess.Popen(
                wrapped_cmd,
                cwd=cwd,
                env=env,
                stdout=fh,
                stderr=subprocess.STDOUT,
                start_new_session=True,
            )
            governor.apply_tail_affinity(proc.pid, allowed)
            w_obj = RunningWorker(proc, jb, time.time(), fh)
            running.append(w_obj)
            _ACTIVE_WORKERS_REGISTRY.append(w_obj)
            active_now += 1
            time.sleep(0.06)

        if running or (pending and allowed == 0):
            time.sleep(1.1)

    ok_cnt = sum(1 for r in finished if r.get("ok"))
    gov_tag = "BUILD-YIELD" if (governor.build_queue_active or governor.ext_busy_cores >= 3.5) else "IDLE-FAST"
    print(
        f"  [{stage}] {ok_cnt}/{tot_games} games in {time.time()-t0:.1f}s "
        f"({gov_tag}: allowed={governor.current_allowed}, ext_cores={governor.ext_busy_cores:.1f}, host_cpu={governor.total_cpu_pct:.1f}%)",
        flush=True,
    )
    return finished


def compute_seat_objectives(
    res: dict[str, Any],
    win_share_weight: float = 12.0,
    leader_margin_weight: float = 0.35,
) -> tuple[dict[int, float], dict[int, float], dict[int, dict[str, Any]]]:
    players = res.get("players") or []
    winners: set[int] = res.get("winners") or set()
    scores: dict[int, float] = {}
    details: dict[int, dict[str, Any]] = {}
    for p in players:
        pid = int(p.get("PlayerId", 0))
        tot = float(p.get("TotalScore", 0.0))
        base_s = float(p.get("BaseScore", 0.0))
        fac_s = float(p.get("FacilityScore", 0.0))
        sty_s = float(p.get("CityStyleScore", 0.0))
        reg_s = float(p.get("RegionScore", 0.0))
        res_s = float(p.get("ResourceScore", 0.0))
        ents = p.get("Enterprises") or []
        scores[pid] = tot
        details[pid] = {
            "total": tot,
            "realtime": base_s + fac_s + sty_s,
            "base": base_s,
            "fac_vp": fac_s,
            "sty_vp": sty_s,
            "reg_vp": reg_s,
            "res_vp": res_s,
            "gold": float(p.get("GoldVoucher", 0.0)),
            "fac_cnt": float(p.get("FacilitiesBuilt", 0.0)),
            "sty_cnt": float(p.get("DeclaredStyles", 0.0)),
            "enterprises": ents,
            "has_mama_johns": any(str(e).startswith("enterprise.mama_johns:") for e in ents),
            "win_share": (1.0 / len(winners)) if (winners and pid in winners) else 0.0,
        }

    f_score: dict[int, float] = {}
    f_win: dict[int, float] = {}
    for pid, tot in scores.items():
        others = [sc for opid, sc in scores.items() if opid != pid]
        max_other = max(others) if others else tot
        ws = float(details[pid]["win_share"])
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
    step_in_cycle: int,
    lr: float,
    weight_decay: float,
    curve_smooth: float,
    beta1: float = 0.78,
    beta2: float = 0.95,
    eps_adam: float = 1e-8,
) -> tuple[list[float], float, float, float]:
    dim = len(u)
    if not valid_diffs:
        u_rms = math.sqrt(sum(ui * ui for ui in u) / dim)
        return u, 0.0, 0.0, u_rms

    mean_d = sum(d for _, d in valid_diffs) / len(valid_diffs)
    var_d = sum((d - mean_d) ** 2 for _, d in valid_diffs) / max(1, len(valid_diffs) - 1)
    std_d = max(0.35, math.sqrt(var_d))

    grad = [0.0] * dim
    for k_idx, raw_d in valid_diffs:
        norm_d = max(-2.8, min(2.8, raw_d / std_d))
        e_vec = eff_eps_list[k_idx]
        for i in range(dim):
            grad[i] += norm_d * e_vec[i]
    inv_k = 1.0 / len(valid_diffs)
    grad = [g * inv_k for g in grad]

    bc1 = 1.0 - (beta1 ** max(1, step_in_cycle))
    bc2 = 1.0 - (beta2 ** max(1, step_in_cycle))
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


def evaluate_dual_arena_checkpoint(
    tag: str,
    mode: str,
    vec_s: dict[str, float],
    vec_w: dict[str, float],
    n_4s_games: int,
    n_2v2_games: int,
    work_dir: Path,
    seed_gen: FreshSeedGen,
    sim_cmd: list[str],
    env: dict[str, str],
    cwd: str,
    governor: BuildQueueAwareCpuGovernor,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
    fixed_seeds_4s: list[int] | None = None,
    fixed_seeds_2v2: list[int] | None = None,
) -> dict[str, Any]:
    """同步评估两个无噪赛场：
    1) 4S 纯分数引擎赛场（4 位 ScoreBot 同台，统计总分、实时分、含约翰老妈局实时分 vs 无约翰老妈局实时分）；
    2) 2v2 混合对抗赛场（2 位 ScoreBot + 2 位 WinBot 同台，统计对抗胜率与净胜差）。
    利用 --seeds 两局合并单进程执行，减少 50% .NET JIT 冷启动开销。
    """
    cdir = work_dir / f"ckpt_{tag}"
    cdir.mkdir(parents=True, exist_ok=True)
    cfg_s = cdir / "center_score.json"
    cfg_w = cdir / "center_win.json"
    cfg_s.write_text(json.dumps(build_highdim_bundle(mode, vec_s, f"{tag}_score"), ensure_ascii=False), encoding="utf-8")
    cfg_w.write_text(json.dumps(build_highdim_bundle(mode, vec_w, f"{tag}_win"), ensure_ascii=False), encoding="utf-8")

    jobs: list[dict[str, Any]] = []
    # 1. 4S 纯分数赛场（单种子全并行分发，吃满可用核缩短检查点墙钟耗时）
    seeds_4s = list(fixed_seeds_4s) if fixed_seeds_4s is not None else seed_gen.draw(n_4s_games)
    for b_idx, s in enumerate(seeds_4s):
        jobs.append({
            "arena": "4s",
            "tag": f"{tag}_4s_{b_idx}",
            "seed": s,
            "cfg_path": cfg_s,
            "out_json": cdir / f"4s_{b_idx}_{s}.json",
        })

    # 2. 2v2 混合赛场（奇偶席位镜像交替，单种子全并行分发）
    seeds_2v2 = list(fixed_seeds_2v2) if fixed_seeds_2v2 is not None else seed_gen.draw(n_2v2_games)
    for idx, s in enumerate(seeds_2v2):
        w_seats = (1, 4) if idx % 2 == 0 else (2, 3)
        s_seats = (2, 3) if idx % 2 == 0 else (1, 4)
        seat_cfgs = [str(cfg_w) if p in w_seats else str(cfg_s) for p in (1, 2, 3, 4)]
        jobs.append({
            "arena": "2v2",
            "tag": f"{tag}_2v2_{idx}",
            "seed": s,
            "w_seats": w_seats,
            "s_seats": s_seats,
            "seat_configs": seat_cfgs,
            "out_json": cdir / f"2v2_{idx}_{s}.json",
        })

    rows = run_batch_jobs(sim_cmd, f"ckpt_{tag}", mode, jobs, env, cwd, governor, err_dir, hard_errors)
    shutil.rmtree(cdir, ignore_errors=True)

    # 统计 4S 纯分数赛场
    s4_tots, s4_rts, s4_facs, s4_stys, s4_golds, s4_built = [], [], [], [], [], []
    s4_mj_game_rts, s4_nomj_game_rts, s4_mj_seat_rts = [], [], []
    ok_4s = 0
    # 统计 2v2 混合赛场
    s2_tots, w2_tots, s2_rts, w2_rts, s2_wins, w2_wins = [], [], [], [], [], []
    t2_maxs, t2_mins, t2_golds = [], [], []
    ok_2v2 = 0

    for r in rows:
        if not r.get("ok"):
            continue
        _, _, det = compute_seat_objectives(r)
        if len(det) < 4:
            continue
        pub_ents = r.get("public_enterprises") or []
        mama_in_game = ("enterprise.mama_johns" in pub_ents) or any(v["has_mama_johns"] for v in det.values())

        if r.get("arena") == "4s":
            ok_4s += 1
            game_rts = []
            for v in det.values():
                s4_tots.append(v["total"])
                s4_rts.append(v["realtime"])
                s4_facs.append(v["fac_vp"])
                s4_stys.append(v["sty_vp"])
                s4_golds.append(v["gold"])
                s4_built.append(v["fac_cnt"])
                game_rts.append(v["realtime"])
                if v["has_mama_johns"]:
                    s4_mj_seat_rts.append(v["realtime"])
            g_rt_avg = sum(game_rts) / 4.0
            if mama_in_game:
                s4_mj_game_rts.append(g_rt_avg)
            else:
                s4_nomj_game_rts.append(g_rt_avg)
        else:
            ok_2v2 += 1
            t2_maxs.append(max(v["total"] for v in det.values()))
            t2_mins.append(min(v["total"] for v in det.values()))
            t2_golds.append(sum(v["gold"] for v in det.values()) / 4.0)
            w_ws, s_ws = 0.0, 0.0
            for pid in r["s_seats"]:
                s2_tots.append(det[pid]["total"])
                s2_rts.append(det[pid]["realtime"])
                s_ws += det[pid]["win_share"]
            for pid in r["w_seats"]:
                w2_tots.append(det[pid]["total"])
                w2_rts.append(det[pid]["realtime"])
                w_ws += det[pid]["win_share"]
            s2_wins.append(s_ws)
            w2_wins.append(w_ws)

    def _avg(xs: list[float], default: float = 0.0) -> float:
        return sum(xs) / len(xs) if xs else default

    s4_avg = _avg(s4_tots)
    s4_rt = _avg(s4_rts)
    s2_avg = _avg(s2_tots)
    w2_avg = _avg(w2_tots)
    w2_win_share = _avg(w2_wins, 0.5)
    s2_win_share = _avg(s2_wins, 0.5)

    # 分数种群综合选模指标：0.65 * 4S 纯分数引擎桌均分 + 0.35 * 2v2 对抗下分数均分
    score_bot_fitness = (0.65 * s4_avg + 0.35 * s2_avg) if ok_4s > 0 else s2_avg
    win_bot_fitness = 12.0 * w2_win_share + 0.50 * (w2_avg - s2_avg) + 0.40 * s2_avg

    info = {
        "tag": tag,
        "ok_4s": f"{ok_4s}/{n_4s_games}",
        "ok_2v2": f"{ok_2v2}/{n_2v2_games}",
        "arena_4s_avg": round(s4_avg, 2),
        "arena_4s_realtime": round(s4_rt, 2),
        "arena_4s_mama_games": len(s4_mj_game_rts),
        "arena_4s_mama_game_rt": round(_avg(s4_mj_game_rts, 0.0), 2) if s4_mj_game_rts else None,
        "arena_4s_mama_seat_rt": round(_avg(s4_mj_seat_rts, 0.0), 2) if s4_mj_seat_rts else None,
        "arena_4s_nomama_games": len(s4_nomj_game_rts),
        "arena_4s_nomama_game_rt": round(_avg(s4_nomj_game_rts, 0.0), 2) if s4_nomj_game_rts else None,
        "arena_4s_fac_vp": round(_avg(s4_facs), 2),
        "arena_4s_sty_vp": round(_avg(s4_stys), 2),
        "arena_4s_built_fac": round(_avg(s4_built), 2),
        "arena_4s_leftover_gold": round(_avg(s4_golds), 2),
        "table_avg": round(0.5 * (s2_avg + w2_avg), 2),
        "table_winner_avg": round(_avg(t2_maxs), 2),
        "table_min_avg": round(_avg(t2_mins), 2),
        "table_leftover_gold": round(_avg(t2_golds), 2),
        "score_bot_avg": round(s2_avg, 2),
        "score_bot_realtime": round(_avg(s2_rts), 2),
        "score_bot_win_share": round(s2_win_share, 3),
        "score_bot_fitness": round(score_bot_fitness, 3),
        "win_bot_avg": round(w2_avg, 2),
        "win_bot_realtime": round(_avg(w2_rts), 2),
        "win_bot_win_share": round(w2_win_share, 3),
        "win_vs_score_margin": round(w2_avg - s2_avg, 2),
        "win_bot_fitness": round(win_bot_fitness, 3),
    }
    mj_str = f"{info['arena_4s_mama_game_rt']:.1f}(seat={info['arena_4s_mama_seat_rt']:.1f},n={len(s4_mj_game_rts)})" if s4_mj_game_rts else "n=0"
    nomj_str = f"{info['arena_4s_nomama_game_rt']:.1f}(n={len(s4_nomj_game_rts)})" if s4_nomj_game_rts else "n=0"
    print(
        f"  => [CKPT {tag:10s}] 4S-Engine: avg={info['arena_4s_avg']:.2f} RT={info['arena_4s_realtime']:.2f} "
        f"[MamaRT={mj_str} | NoMamaRT={nomj_str} | FacVP={info['arena_4s_fac_vp']:.1f}, StyVP={info['arena_4s_sty_vp']:.1f}, Gold={info['arena_4s_leftover_gold']:.1f}] | "
        f"2v2: S={info['score_bot_avg']:.2f}(RT={info['score_bot_realtime']:.1f}) vs W={info['win_bot_avg']:.2f}(win={info['win_bot_win_share']*100:.1f}%, W-S={info['win_vs_score_margin']:+.2f})",
        flush=True,
    )
    return info


def sync_specs_with_param_manifest(
    sim_cmd: list[str],
    specs: list[tuple[str, float, float, float, float]],
    env: dict[str, str],
    cwd: str,
    tmp_dir: Path | None = None,
) -> tuple[list[tuple[str, float, float, float, float]], dict[str, Any]]:
    """从 C# BotConfigResolver 导出的唯一参数清单同步搜索边界，并显式报告未映射字段与边界冲突。"""
    import tempfile
    out_file = (tmp_dir / "_param_manifest_sync.json") if tmp_dir is not None else Path(tempfile.gettempdir()) / f"yc_param_manifest_{os.getpid()}.json"
    try:
        proc = subprocess.run(
            [*sim_cmd, "export-param-manifest", "--out", str(out_file)],
            cwd=cwd,
            env=env,
            capture_output=True,
            text=True,
        )
        if proc.returncode != 0 or not out_file.exists():
            return specs, {
                "synced": 0,
                "mapped_count": 0,
                "total_specs": len(specs),
                "unmapped_keys": [k for k, *_ in specs],
                "bound_conflicts": [],
            }
        doc = json.loads(out_file.read_text(encoding="utf-8-sig"))
    finally:
        out_file.unlink(missing_ok=True)
    manifest_map = {
        p["Key"]: p
        for p in (doc.get("Parameters") or [])
        if isinstance(p, dict) and p.get("Key")
    }
    synced = 0
    mapped_count = 0
    unmapped_keys: list[str] = []
    bound_conflicts: list[dict[str, Any]] = []
    updated: list[tuple[str, float, float, float, float]] = []
    for k, default, lo, hi, span in specs:
        mp = manifest_map.get(k)
        if mp is not None:
            mapped_count += 1
            m_lo = float(mp.get("SearchMin", lo))
            m_hi = float(mp.get("SearchMax", hi))
            legal_lo = float(mp.get("LegalMin", m_lo))
            legal_hi = float(mp.get("LegalMax", m_hi))
            if lo < legal_lo - 1e-9 or hi > legal_hi + 1e-9 or abs(m_lo - lo) > 1e-9 or abs(m_hi - hi) > 1e-9:
                bound_conflicts.append({
                    "key": k,
                    "py_bounds": [lo, hi],
                    "manifest_search": [m_lo, m_hi],
                    "manifest_legal": [legal_lo, legal_hi],
                })
            new_lo = max(legal_lo, min(lo, m_lo))
            new_hi = min(legal_hi, max(hi, m_hi))
            if abs(new_lo - lo) > 1e-9 or abs(new_hi - hi) > 1e-9:
                synced += 1
            updated.append((k, default, new_lo, new_hi, span))
        else:
            unmapped_keys.append(k)
            updated.append((k, default, lo, hi, span))
    return updated, {
        "synced": synced,
        "mapped_count": mapped_count,
        "total_specs": len(specs),
        "manifest_total": len(manifest_map),
        "unmapped_keys": unmapped_keys,
        "bound_conflicts": bound_conflicts,
    }


def _wilson_ci_95(successes: float, total: int) -> tuple[float, float]:
    if total <= 0:
        return (0.0, 0.0)
    p = max(0.0, min(1.0, successes / total))
    z = 1.959963984540054
    z2 = z * z
    denom = 1.0 + z2 / total
    center = (p + z2 / (2.0 * total)) / denom
    half = (z / denom) * math.sqrt(max(0.0, (p * (1.0 - p) + z2 / (4.0 * total)) / total))
    return (round(max(0.0, center - half), 4), round(min(1.0, center + half), 4))


def evaluate_fixed_opponent_seat_rotation(
    tag: str,
    mode: str,
    cand_vec: dict[str, float],
    fixed_opp_vec: dict[str, float],
    seeds: list[int],
    work_dir: Path,
    sim_cmd: list[str],
    env: dict[str, str],
    cwd: str,
    governor: BuildQueueAwareCpuGovernor,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
) -> dict[str, Any]:
    """固定对手 + 同种子全 4 席位轮换（1 候选 vs 3 固定基线）：
    严格消除对手变化与席位先后手偏差，输出完整率、个人胜利份额（含 95% Wilson CI）、分差不确定性、P50/P95 耗时及失败清单。
    """
    rdir = work_dir / f"fixed_rot_{tag}"
    rdir.mkdir(parents=True, exist_ok=True)
    cfg_cand = rdir / "candidate.json"
    cfg_opp = rdir / "fixed_opponent.json"
    cfg_cand.write_text(json.dumps(build_highdim_bundle(mode, cand_vec, f"{tag}_cand"), ensure_ascii=False), encoding="utf-8")
    cfg_opp.write_text(json.dumps(build_highdim_bundle(mode, fixed_opp_vec, f"{tag}_fixed_opp"), ensure_ascii=False), encoding="utf-8")

    jobs: list[dict[str, Any]] = []
    for s in seeds:
        for seat in (1, 2, 3, 4):
            seat_cfgs = [str(cfg_cand) if p == seat else str(cfg_opp) for p in (1, 2, 3, 4)]
            jobs.append({
                "arena": "fixed_rot",
                "tag": f"{tag}_s{s}_p{seat}",
                "seed": s,
                "cand_seat": seat,
                "seat_configs": seat_cfgs,
                "out_json": rdir / f"rot_{s}_p{seat}.json",
            })

    rows = run_batch_jobs(sim_cmd, f"fixed_rot_{tag}", mode, jobs, env, cwd, governor, err_dir, hard_errors)
    total_games = len(jobs)
    succeeded = 0
    win_shares: list[float] = []
    cand_scores: list[float] = []
    opp_scores: list[float] = []
    score_deltas: list[float] = []
    elapsed_ms: list[float] = []
    failures: list[dict[str, Any]] = []

    for job, res in rows:
        if not res or not res.get("ok"):
            failures.append({"tag": job["tag"], "seed": job["seed"], "seat": job["cand_seat"], "error": (res or {}).get("error", "missing_result")})
            continue
        doc = res.get("doc") or {}
        games_detail = doc.get("GamesDetail") or []
        if not games_detail or not games_detail[0].get("Succeeded"):
            failures.append({"tag": job["tag"], "seed": job["seed"], "seat": job["cand_seat"], "error": (games_detail[0].get("FailureReason") if games_detail else "no_game_detail")})
            continue
        gd = games_detail[0]
        succeeded += 1
        elapsed_ms.append(float(gd.get("ElapsedSeconds", 0.0)) * 1000.0)
        seat = int(job["cand_seat"])
        winners = [int(w) for w in (gd.get("WinnerPlayerIds") or [])]
        ws = (1.0 / len(winners)) if (seat in winners and len(winners) > 0) else 0.0
        win_shares.append(ws)
        players = gd.get("Players") or []
        c_sc = [float(p.get("TotalScore", 0.0)) for p in players if int(p.get("PlayerId", -1)) == seat]
        o_sc = [float(p.get("TotalScore", 0.0)) for p in players if int(p.get("PlayerId", -1)) != seat]
        if c_sc and o_sc:
            cm = sum(c_sc) / len(c_sc)
            om = sum(o_sc) / len(o_sc)
            cand_scores.append(cm)
            opp_scores.append(om)
            score_deltas.append(cm - om)

    win_sum = sum(win_shares)
    n = len(win_shares)
    mean_ws = (win_sum / n) if n > 0 else 0.0
    ci_lo, ci_hi = _wilson_ci_95(win_sum, n)
    mean_delta = (sum(score_deltas) / len(score_deltas)) if score_deltas else 0.0
    delta_se = 0.0
    if len(score_deltas) > 1:
        var = sum((x - mean_delta) ** 2 for x in score_deltas) / (len(score_deltas) - 1)
        delta_se = math.sqrt(var / len(score_deltas))
    sorted_ms = sorted(elapsed_ms)
    p50_ms = sorted_ms[len(sorted_ms) // 2] if sorted_ms else 0.0
    p95_ms = sorted_ms[min(len(sorted_ms) - 1, int(math.ceil(0.95 * len(sorted_ms))) - 1)] if sorted_ms else 0.0

    return {
        "tag": tag,
        "mode": mode,
        "seed_count": len(seeds),
        "games_total": total_games,
        "games_succeeded": succeeded,
        "completion_rate": round(succeeded / max(1, total_games), 4),
        "baseline_expected_win_share": 0.25,
        "personal_win_share": round(mean_ws, 4),
        "personal_win_share_ci95": [ci_lo, ci_hi],
        "candidate_avg_score": round(sum(cand_scores) / max(1, len(cand_scores)), 3),
        "opponent_avg_score": round(sum(opp_scores) / max(1, len(opp_scores)), 3),
        "score_delta_mean": round(mean_delta, 3),
        "score_delta_se": round(delta_se, 3),
        "single_game_p50_ms": round(p50_ms, 1),
        "single_game_p95_ms": round(p95_ms, 1),
        "failures": failures,
    }


def select_best_checkpoints_including_gen0(
    ckpts: list[tuple[dict[str, Any], list[float], list[float]]],
) -> tuple[tuple[dict[str, Any], list[float], list[float]], tuple[dict[str, Any], list[float], list[float]]]:
    """候选选优必须包含第 0 代（ckpts[0]）基线；若所有训练代均退步，直接选回 gen000 而不是在退步版本中硬挑胜者。"""
    if not ckpts:
        raise ValueError("ckpts must not be empty")
    best_s = max(ckpts, key=lambda item: float(item[0].get("score_bot_fitness", float("-inf"))))
    best_w = max(
        ckpts,
        key=lambda item: (
            float(item[0].get("win_bot_win_share", float("-inf"))),
            float(item[0].get("win_bot_avg", float("-inf"))),
            float(item[0].get("win_bot_fitness", float("-inf"))),
        ),
    )
    return best_s, best_w


def evaluate_promotion_gate(
    gen0_tag: str,
    cand_s_tag: str,
    cand_w_tag: str,
    quiz_s: tuple[bool, int, int],
    quiz_w: tuple[bool, int, int],
    blind_cand: dict[str, Any],
    blind_gen0: dict[str, Any],
    hard_error_count: int,
    fixed_opp_win_eval: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """将候选选优与正式晋级分离：
    - 胜率型严格以个人胜利份额（win_bot_win_share / 固定对手轮换 personal_win_share）为首要裁定指标，
      严禁高均分抵消胜利份额下降；胜利份额持平时再按均分与净分差次级指标裁定。
    - 任一门禁不通过（硬报错、Quiz 失败、无改善或退步）时保留 gen000 基线并记录全部拒晋原因。
    """
    reasons_s: list[str] = []
    reasons_w: list[str] = []

    if hard_error_count > 0:
        reasons_s.append(f"hard_errors={hard_error_count}")
        reasons_w.append(f"hard_errors={hard_error_count}")
    if not quiz_s[0]:
        reasons_s.append(f"quiz_failed={quiz_s[1]}/{quiz_s[2]}")
    if not quiz_w[0]:
        reasons_w.append(f"quiz_failed={quiz_w[1]}/{quiz_w[2]}")

    if cand_s_tag == gen0_tag:
        reasons_s.append("no_trained_candidate_beat_gen0_on_ckpt")
    else:
        cand_4s = float(blind_cand.get("arena_4s_avg", 0.0))
        base_4s = float(blind_gen0.get("arena_4s_avg", 0.0))
        if cand_4s <= base_4s + 1e-6:
            reasons_s.append(f"blind_4s_regressed:{cand_4s:.2f}<={base_4s:.2f}")

    if cand_w_tag == gen0_tag:
        reasons_w.append("no_trained_candidate_beat_gen0_on_ckpt")
    else:
        cand_w_share = float(blind_cand.get("win_bot_win_share", 0.0))
        base_w_share = float(blind_gen0.get("win_bot_win_share", 0.0))
        cand_w_avg = float(blind_cand.get("win_bot_avg", 0.0))
        base_w_avg = float(blind_gen0.get("win_bot_avg", 0.0))
        cand_w_margin = float(blind_cand.get("win_vs_score_margin", cand_w_avg - float(blind_cand.get("score_bot_avg", 0.0))))
        base_w_margin = float(blind_gen0.get("win_vs_score_margin", base_w_avg - float(blind_gen0.get("score_bot_avg", 0.0))))

        if cand_w_share < base_w_share - 1e-6:
            reasons_w.append(f"blind_win_share_regressed:{cand_w_share:.4f}<{base_w_share:.4f}")
        elif abs(cand_w_share - base_w_share) <= 1e-6:
            # 首要胜利份额持平时，要求次级指标（均分与相对分差）严格改善且无退步
            if cand_w_avg <= base_w_avg + 1e-6 or cand_w_margin < base_w_margin - 1e-6:
                reasons_w.append(
                    f"blind_win_share_tied_without_secondary_gain:share={cand_w_share:.4f},avg={cand_w_avg:.2f}vs{base_w_avg:.2f},margin={cand_w_margin:+.2f}vs{base_w_margin:+.2f}"
                )
        else:
            # 首要胜利份额提升时，仍防止均分严重崩盘
            if cand_w_avg < base_w_avg - 0.50:
                reasons_w.append(f"blind_win_avg_collapsed:{cand_w_avg:.2f}<{base_w_avg - 0.50:.2f}")

        if fixed_opp_win_eval is not None:
            rot_comp = float(fixed_opp_win_eval.get("completion_rate", 0.0))
            rot_share = float(fixed_opp_win_eval.get("personal_win_share", 0.0))
            rot_base = float(fixed_opp_win_eval.get("baseline_expected_win_share", 0.25))
            rot_delta = float(fixed_opp_win_eval.get("score_delta_mean", 0.0))
            if rot_comp < 1.0 - 1e-6:
                reasons_w.append(f"fixed_rot_incomplete:{rot_comp:.4f}<1.0")
            if rot_share < rot_base - 1e-6:
                reasons_w.append(f"fixed_rot_win_share_below_baseline:{rot_share:.4f}<{rot_base:.4f}")
            elif abs(rot_share - rot_base) <= 1e-6 and rot_delta <= 0.0:
                reasons_w.append(f"fixed_rot_tied_without_score_gain:share={rot_share:.4f},delta={rot_delta:+.2f}")

    return {
        "promoted_score": len(reasons_s) == 0,
        "promoted_win": len(reasons_w) == 0,
        "score_rejection_reasons": reasons_s,
        "win_rejection_reasons": reasons_w,
        "candidate_score_tag": cand_s_tag,
        "candidate_win_tag": cand_w_tag,
        "retained_baseline_tag": gen0_tag,
        "primary_win_criterion": "personal_win_share",
    }


def main() -> None:
    p = argparse.ArgumentParser(description="高维（enterprise=463 维）4S纯引擎 + 2v2对抗双赛场大胆共演化 ES 训练器（支持 40 小时连续演进）")
    p.add_argument("--mode", required=True, help="core | enterprise | infected | entrepreneur")
    p.add_argument("--init", choices=["factory", "neutral", "random"], default="factory")
    p.add_argument("--init-summary", default="", help="可选：从既有 summary.json / summary_live.json 热启动")
    p.add_argument("--duration-hours", type=float, default=0.0, help="连续训练时长（小时，>0 时以墙钟时长为准无限代数循环演进，如 40.0）")
    p.add_argument("--gens", type=int, default=48, help="当 --duration-hours <= 0 时的固定迭代代数")
    p.add_argument("--cycle-gens", type=int, default=20, help="多周期大胆余弦退火热重启周期代数")
    p.add_argument("--pairs-per-gen", type=int, default=12, help="每代探索方向数 K（每方向同步跑 4S A/B 两局 + 2v2 A/B 两局 = 4*K 局/代）")
    p.add_argument("--score-arena-weight", type=float, default=0.65, help="分数种群梯度中 4S 纯分数赛场权重（其余 1-w 来自 2v2 赛场）")
    p.add_argument("--sigma0", type=float, default=0.55, help="每周期初始大胆归一化扰动半径")
    p.add_argument("--sigma-end", type=float, default=0.16, help="每周期末归一化精调半径")
    p.add_argument("--lr0", type=float, default=0.26, help="每周期初始 Adam 学习率")
    p.add_argument("--lr-end", type=float, default=0.07, help="每周期末 Adam 学习率")
    p.add_argument("--block-jump-mult", type=float, default=1.75, help="功能模块跳变方向振幅倍率")
    p.add_argument("--spotlight-mult", type=float, default=2.20, help="单企业/单样式聚光灯跳变振幅倍率")
    p.add_argument("--weight-decay", type=float, default=0.005, help="AdamW 对不敏感维度的温和 L2 正则")
    p.add_argument("--curve-smooth", type=float, default=0.025, help="8 回合独立曲线温和离散拉普拉斯去噪系数")
    p.add_argument("--win-share-weight", type=float, default=12.0)
    p.add_argument("--leader-margin-weight", type=float, default=0.35)
    p.add_argument("--eval-every", type=int, default=3, help="每隔多少代执行一次 4S + 2v2 双赛场无噪验收与实时落盘")
    p.add_argument("--challenger-every", type=int, default=6, help="每隔多少代发起一次精英块交叉+柯西重尾大胆挑战者跃迁赛")
    p.add_argument("--ckpt-4s-games", type=int, default=16, help="检查点 4S 纯分数赛场验收局数")
    p.add_argument("--ckpt-games", type=int, default=16, help="检查点 2v2 混合赛场验收局数")
    p.add_argument("--blind-games", type=int, default=24, help="结束时最终独立盲测每赛场局数")
    p.add_argument("--sim-exe", required=True)
    p.add_argument("--dotnet-exe", default="dotnet")
    p.add_argument("--out-dir", required=True)
    p.add_argument("--cwd", default="/ext/wang_zilong/NoMadCity")
    p.add_argument("--idle-max-cores", type=int, default=46, help="无编译任务空闲时最大并发核数（56 线程机器默认 46）")
    p.add_argument("--build-max-cores", type=int, default=20, help="增量编译队列运行期间尾部偷闲最大核数上限")
    p.add_argument("--build-cpu-cap-pct", type=float, default=71.0, help="增量编译队列运行期间整机总 CPU 百分比红线（必须 < load_guard 80%）")
    p.add_argument("--min-mem-gib", type=float, default=24.0, help="低于该可用内存 GiB 时暂停派生（高于 load_guard 20 GiB）")
    p.add_argument("--seed", type=int, default=20261212)
    p.add_argument("--dry-run", action="store_true")
    args = p.parse_args()

    signal.signal(signal.SIGTERM, _cleanup_all_workers_on_signal)
    signal.signal(signal.SIGINT, _cleanup_all_workers_on_signal)

    mode = "infected" if args.mode in ("standard", "enterprise_infected") else args.mode
    specs = active_specs_for_mode(mode)
    dim = len(specs)
    blocks = build_strategic_blocks(specs)
    spec_idx_by_key = {k: idx for idx, (k, *_) in enumerate(specs)}
    curve_groups: list[list[int]] = []
    for idx, (k, *_) in enumerate(specs):
        if not k.startswith(("ft_", "eo_", "so_", "epair_")) and k.endswith("_r1"):
            prefix = k[:-3]
            grp = [spec_idx_by_key[f"{prefix}_r{r}"] for r in range(1, 9) if f"{prefix}_r{r}" in spec_idx_by_key]
            if len(grp) == 8:
                curve_groups.append(grp)
    curve_dims = sum(len(g) for g in curve_groups)
    cond_dims = sum(1 for k, *_ in specs if k.startswith(("eo_", "so_", "epair_")))
    non_curve_dims = dim - curve_dims

    if args.dry_run:
        print(
            f"[DRY-RUN Bold-DualArena-ES mode={mode}] Dual-Arena (4S Engine + 2v2 CoEvo) | "
            f"total_dims={dim} (curve_dims={curve_dims}, non_curve_dims={non_curve_dims}, ent_style_cond_dims={cond_dims}) | "
            f"blocks={ {bk: len(v) for bk, v in blocks.items()} } | "
            f"dirs_per_gen={args.pairs_per_gen} ({4 * args.pairs_per_gen} dual-arena CRN games/gen) | "
            f"duration_hours={args.duration_hours}"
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
    governor = BuildQueueAwareCpuGovernor(
        idle_max_cores=args.idle_max_cores,
        build_max_cores=args.build_max_cores,
        build_total_cpu_cap_pct=args.build_cpu_cap_pct,
        min_mem_gib=args.min_mem_gib,
        status_path=out_dir / "cpu_governor_live.json",
    )

    rng = random.Random(args.seed)
    seed_gen = FreshSeedGen()
    hard_errors: list[dict[str, Any]] = []
    train_start_ts = time.time()
    deadline_ts = (train_start_ts + args.duration_hours * 3600.0) if args.duration_hours > 0.0 else None

    # 先与 C# 唯一参数清单对齐搜索边界并报告覆盖率/冲突，再导出工厂配置热启动
    specs, manifest_report = sync_specs_with_param_manifest(sim_cmd, specs, env, args.cwd, tmp_dir=out_dir)
    print(
        f"[MANIFEST] mapped={manifest_report['mapped_count']}/{manifest_report['total_specs']} "
        f"synced={manifest_report['synced']} unmapped={len(manifest_report['unmapped_keys'])} "
        f"conflicts={len(manifest_report['bound_conflicts'])}",
        flush=True,
    )

    # 热启动：未在旧 summary 中出现的新增企业/样式条件维度自动回退各自 neutral/先验初值
    exp_path = out_dir / "_factory_export.json"
    subprocess.run([*sim_cmd, "export-profiles", "--out", str(exp_path)], cwd=args.cwd, env=env, check=True, capture_output=True)
    prof_doc = json.loads(exp_path.read_text(encoding="utf-8"))
    exp_path.unlink(missing_ok=True)
    env_prof = (prof_doc.get("EnvironmentProfiles") or {}).get(mode) or prof_doc
    fac_vec = parse_env_profile_to_vec(env_prof, specs)

    if args.init_summary and Path(args.init_summary).exists():
        prev_sum = json.loads(Path(args.init_summary).read_text(encoding="utf-8"))
        init_s = {**fac_vec, **(prev_sum.get("best_score_vec") or prev_sum["best_vec"])}
        init_w = {**fac_vec, **(prev_sum.get("best_win_vec") or prev_sum["best_vec"])}
        u_s = clamp_u(vec_to_u(init_s, specs), specs)
        u_w = clamp_u(vec_to_u(init_w, specs), specs)
        print(f"[INIT] Warm-started S & W from {args.init_summary} + new {cond_dims} conditional dims ({dim} total dims)", flush=True)
    elif args.init == "factory":
        u_s = clamp_u(vec_to_u(fac_vec, specs), specs)
        u_w = clamp_u(vec_to_u(fac_vec, specs), specs)
        print(f"[INIT] Warm-started S & W from live C# ValueProfileFactory ({mode}, {dim} dims, cond_dims={cond_dims})", flush=True)
    elif args.init == "random":
        u_s = clamp_u(vec_to_u({k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}, specs), specs)
        u_w = clamp_u(vec_to_u({k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}, specs), specs)
        print(f"[INIT] Bold uniform random start across {dim} dims", flush=True)
    else:
        u_s = [0.0] * dim
        u_w = [0.0] * dim
        print(f"[INIT] Neutral start across {dim} dims", flush=True)

    m_s, v_s = [0.0] * dim, [0.0] * dim
    m_w, v_w = [0.0] * dim, [0.0] * dim

    history: list[dict[str, Any]] = []
    ckpts: list[tuple[dict[str, Any], list[float], list[float]]] = []
    hof_score: list[tuple[float, list[float], str]] = []
    hof_win: list[tuple[float, list[float], str]] = []

    ck0 = evaluate_dual_arena_checkpoint(
        "gen000", mode, u_to_vec(u_s, specs), u_to_vec(u_w, specs),
        args.ckpt_4s_games, args.ckpt_games, out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
    )
    ckpts.append((ck0, list(u_s), list(u_w)))
    hof_score.append((ck0["score_bot_fitness"], list(u_s), "gen000"))
    hof_win.append((ck0["win_bot_fitness"], list(u_w), "gen000"))

    k_dirs = args.pairs_per_gen
    cycle_len = max(4, args.cycle_gens)
    w_4s = max(0.0, min(1.0, args.score_arena_weight))
    gen = 0

    while True:
        if deadline_ts is not None:
            if time.time() >= deadline_ts:
                print(f"[TIME-BUDGET] Reached target {args.duration_hours:.2f} hours after {gen} generations.", flush=True)
                break
        else:
            if gen >= args.gens:
                break

        gen += 1
        step_in_cycle = ((gen - 1) % cycle_len) + 1
        cycle_idx = ((gen - 1) // cycle_len) + 1

        # 周期边界热重启：重置陈旧动量，若偏离历史最优过远则做 65% 精英回锚 + 35% 当前探索保留
        if step_in_cycle == 1 and gen > 1:
            m_s, v_s = [0.0] * dim, [0.0] * dim
            m_w, v_w = [0.0] * dim, [0.0] * dim
            if hof_score:
                best_u_s_hof = hof_score[0][1]
                u_s = clamp_u([0.65 * b + 0.35 * c for b, c in zip(best_u_s_hof, u_s)], specs)
            if hof_win:
                best_u_w_hof = hof_win[0][1]
                u_w = clamp_u([0.65 * b + 0.35 * c for b, c in zip(best_u_w_hof, u_w)], specs)
            print(f"[CYCLE {cycle_idx} RESTART @ Gen {gen:03d}] Reset Adam moments & re-anchored to Hall-of-Fame elites for bold sigma={args.sigma0:.2f} burst!", flush=True)

        frac = (step_in_cycle - 1) / max(1, cycle_len - 1)
        cos_w = 0.5 * (1.0 + math.cos(math.pi * frac))
        sigma = args.sigma_end + (args.sigma0 - args.sigma_end) * cos_w
        lr = args.lr_end + (args.lr0 - args.lr_end) * cos_w

        gdir = out_dir / f"gen_{gen:04d}"
        gdir.mkdir(parents=True, exist_ok=True)

        eps_s_list = sample_bold_hybrid_directions(k_dirs, specs, blocks, rng, args.block_jump_mult, args.spotlight_mult)
        eps_w_list = sample_bold_hybrid_directions(k_dirs, specs, blocks, rng, args.block_jump_mult, args.spotlight_mult)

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

            # --- 赛场 1：4S 纯分数导向人机同台（2 席 S+ vs 2 席 S-，同种子镜像 A/B） ---
            seed_4s = seed_gen.draw(1)[0]
            jobs.append({
                "arena": "4s",
                "k_idx": k_idx,
                "mirror": "A",
                "tag": f"g{gen:03d}_4s_k{k_idx:02d}A",
                "seed": seed_4s,
                "sp_seats": (1, 4),
                "sm_seats": (2, 3),
                "seat_configs": [str(cfg_sp), str(cfg_sm), str(cfg_sm), str(cfg_sp)],
                "out_json": gdir / f"4s_{k_idx:02d}A_{seed_4s}.json",
            })
            jobs.append({
                "arena": "4s",
                "k_idx": k_idx,
                "mirror": "B",
                "tag": f"g{gen:03d}_4s_k{k_idx:02d}B",
                "seed": seed_4s,
                "sp_seats": (2, 3),
                "sm_seats": (1, 4),
                "seat_configs": [str(cfg_sm), str(cfg_sp), str(cfg_sp), str(cfg_sm)],
                "out_json": gdir / f"4s_{k_idx:02d}B_{seed_4s}.json",
            })

            # --- 赛场 2：2v2 混合共演化赛场（2 席 ScoreBot + 2 席 WinBot，同种子镜像 A/B） ---
            seed_2v2 = seed_gen.draw(1)[0]
            s_seats = (1, 4) if k_idx % 2 == 0 else (2, 3)
            w_seats = (2, 3) if k_idx % 2 == 0 else (1, 4)
            map_a = {s_seats[0]: str(cfg_sp), s_seats[1]: str(cfg_sm), w_seats[0]: str(cfg_wp), w_seats[1]: str(cfg_wm)}
            map_b = {s_seats[0]: str(cfg_sm), s_seats[1]: str(cfg_sp), w_seats[0]: str(cfg_wm), w_seats[1]: str(cfg_wp)}
            jobs.append({
                "arena": "2v2",
                "k_idx": k_idx,
                "mirror": "A",
                "tag": f"g{gen:03d}_2v2_k{k_idx:02d}A",
                "seed": seed_2v2,
                "sp_seat": s_seats[0],
                "sm_seat": s_seats[1],
                "wp_seat": w_seats[0],
                "wm_seat": w_seats[1],
                "seat_configs": [map_a[1], map_a[2], map_a[3], map_a[4]],
                "out_json": gdir / f"2v2_{k_idx:02d}A_{seed_2v2}.json",
            })
            jobs.append({
                "arena": "2v2",
                "k_idx": k_idx,
                "mirror": "B",
                "tag": f"g{gen:03d}_2v2_k{k_idx:02d}B",
                "seed": seed_2v2,
                "sp_seat": s_seats[1],
                "sm_seat": s_seats[0],
                "wp_seat": w_seats[1],
                "wm_seat": w_seats[0],
                "seat_configs": [map_b[1], map_b[2], map_b[3], map_b[4]],
                "out_json": gdir / f"2v2_{k_idx:02d}B_{seed_2v2}.json",
            })

        elapsed_h = (time.time() - train_start_ts) / 3600.0
        rem_str = f"{max(0.0, args.duration_hours - elapsed_h):.2f}h left" if deadline_ts else f"target {args.gens}g"
        print(
            f"[Gen {gen:03d} | Cyc {cycle_idx}.{step_in_cycle:02d} | {elapsed_h:.2f}h ({rem_str})] "
            f"{k_dirs} bold dirs x (2x4S + 2x2v2) = {len(jobs)} games | dims={dim}, sigma={sigma:.3f}, lr={lr:.3f}",
            flush=True,
        )
        rows = run_batch_jobs(sim_cmd, f"gen{gen:03d}", mode, jobs, env, args.cwd, governor, err_dir, hard_errors)
        shutil.rmtree(gdir, ignore_errors=True)

        by_4s: dict[int, dict[str, dict[str, Any]]] = {}
        by_2v2: dict[int, dict[str, dict[str, Any]]] = {}
        for r in rows:
            if not r.get("ok"):
                continue
            if r.get("arena") == "4s":
                by_4s.setdefault(int(r["k_idx"]), {})[str(r["mirror"])] = r
            else:
                by_2v2.setdefault(int(r["k_idx"]), {})[str(r["mirror"])] = r

        valid_s_diffs: list[tuple[int, float]] = []
        valid_w_diffs: list[tuple[int, float]] = []
        board_4s_tots, board_4s_rts = [], []
        board_2s_tots, board_2w_tots, board_2w_wins = [], [], []

        for k_idx in range(k_dirs):
            p4 = by_4s.get(k_idx, {})
            p2 = by_2v2.get(k_idx, {})
            has_4s = "A" in p4 and "B" in p4
            has_2v2 = "A" in p2 and "B" in p2

            diff_s_4s = 0.0
            if has_4s:
                ra4, rb4 = p4["A"], p4["B"]
                fs_a4, _, det_a4 = compute_seat_objectives(ra4)
                fs_b4, _, det_b4 = compute_seat_objectives(rb4)
                if len(fs_a4) == 4 and len(fs_b4) == 4:
                    sp_sum = sum(fs_a4[p] for p in ra4["sp_seats"]) + sum(fs_b4[p] for p in rb4["sp_seats"])
                    sm_sum = sum(fs_a4[p] for p in ra4["sm_seats"]) + sum(fs_b4[p] for p in rb4["sm_seats"])
                    diff_s_4s = 0.25 * (sp_sum - sm_sum)
                    for detx in (det_a4, det_b4):
                        for v in detx.values():
                            board_4s_tots.append(v["total"])
                            board_4s_rts.append(v["realtime"])
                else:
                    has_4s = False

            diff_s_2v2 = 0.0
            if has_2v2:
                ra2, rb2 = p2["A"], p2["B"]
                fs_a2, fw_a2, det_a2 = compute_seat_objectives(ra2, args.win_share_weight, args.leader_margin_weight)
                fs_b2, fw_b2, det_b2 = compute_seat_objectives(rb2, args.win_share_weight, args.leader_margin_weight)
                if len(fs_a2) == 4 and len(fs_b2) == 4:
                    diff_s_2v2 = 0.5 * ((fs_a2[ra2["sp_seat"]] + fs_b2[rb2["sp_seat"]]) - (fs_a2[ra2["sm_seat"]] + fs_b2[rb2["sm_seat"]]))
                    diff_w_2v2 = 0.5 * ((fw_a2[ra2["wp_seat"]] + fw_b2[rb2["wp_seat"]]) - (fw_a2[ra2["wm_seat"]] + fw_b2[rb2["wm_seat"]]))
                    valid_w_diffs.append((k_idx, diff_w_2v2))
                    for rx, detx in ((ra2, det_a2), (rb2, det_b2)):
                        board_2s_tots.extend([detx[rx["sp_seat"]]["total"], detx[rx["sm_seat"]]["total"]])
                        board_2w_tots.extend([detx[rx["wp_seat"]]["total"], detx[rx["wm_seat"]]["total"]])
                        board_2w_wins.append(detx[rx["wp_seat"]]["win_share"] + detx[rx["wm_seat"]]["win_share"])
                else:
                    has_2v2 = False

            if has_4s and has_2v2:
                valid_s_diffs.append((k_idx, w_4s * diff_s_4s + (1.0 - w_4s) * diff_s_2v2))
            elif has_4s:
                valid_s_diffs.append((k_idx, diff_s_4s))
            elif has_2v2:
                valid_s_diffs.append((k_idx, diff_s_2v2))

        if not valid_s_diffs:
            print(f"  [WARN Gen {gen:03d}] No valid pairs completed; skipping update.", flush=True)
            continue

        u_s, std_s, step_s, rms_s = adamw_step_population(
            u_s, m_s, v_s, valid_s_diffs, eff_eps_s_list, specs, curve_groups,
            step_in_cycle, lr, args.weight_decay, args.curve_smooth,
        )
        u_w, std_w, step_w, rms_w = adamw_step_population(
            u_w, m_w, v_w, valid_w_diffs, eff_eps_w_list, specs, curve_groups,
            step_in_cycle, lr, args.weight_decay, args.curve_smooth,
        )

        s4_g_avg = sum(board_4s_tots) / max(1, len(board_4s_tots))
        s4_g_rt = sum(board_4s_rts) / max(1, len(board_4s_rts))
        s2_g_avg = sum(board_2s_tots) / max(1, len(board_2s_tots))
        w2_g_avg = sum(board_2w_tots) / max(1, len(board_2w_tots))
        w2_g_win = sum(board_2w_wins) / max(1, len(board_2w_wins))
        l2_sw = math.sqrt(sum((a - b) ** 2 for a, b in zip(u_s, u_w)) / dim)

        rec = {
            "gen": gen,
            "cycle": cycle_idx,
            "elapsed_hours": round((time.time() - train_start_ts) / 3600.0, 3),
            "sigma": round(sigma, 4),
            "lr": round(lr, 4),
            "valid_dirs": len(valid_s_diffs),
            "gen_4s_avg": round(s4_g_avg, 2),
            "gen_4s_rt": round(s4_g_rt, 2),
            "gen_2v2_score_avg": round(s2_g_avg, 2),
            "gen_2v2_win_avg": round(w2_g_avg, 2),
            "gen_2v2_win_share": round(w2_g_win, 3),
            "std_s": round(std_s, 2),
            "std_w": round(std_w, 2),
            "step_rms_s": round(step_s, 4),
            "step_rms_w": round(step_w, 4),
            "pop_divergence_rms": round(l2_sw, 4),
        }
        history.append(rec)
        print(
            f"  [Gen {gen:03d}] 4S: avg={s4_g_avg:.2f} RT={s4_g_rt:.2f} | "
            f"2v2: S={s2_g_avg:.2f} vs W={w2_g_avg:.2f} (W_win={w2_g_win*100:.1f}%) | "
            f"step_S={step_s:.4f} step_W={step_w:.4f} div={l2_sw:.4f}",
            flush=True,
        )

        if gen % args.eval_every == 0:
            ck = evaluate_dual_arena_checkpoint(
                f"gen{gen:03d}", mode, u_to_vec(u_s, specs), u_to_vec(u_w, specs),
                args.ckpt_4s_games, args.ckpt_games, out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
            )
            ckpts.append((ck, list(u_s), list(u_w)))
            hof_score.append((ck["score_bot_fitness"], list(u_s), ck["tag"]))
            hof_score.sort(key=lambda x: x[0], reverse=True)
            del hof_score[6:]

            hof_win.append((ck["win_bot_fitness"], list(u_w), ck["tag"]))
            hof_win.sort(key=lambda x: x[0], reverse=True)
            del hof_win[6:]

            # 大胆挑战者跃迁赛（Elite Block-Crossover + Cauchy Heavy-Tail Leap）
            if args.challenger_every > 0 and gen % args.challenger_every == 0 and len(hof_score) >= 2:
                chal_s = synthesize_bold_challenger([x[1] for x in hof_score], u_s, specs, blocks, rng)
                chal_w = synthesize_bold_challenger([x[1] for x in hof_win], u_w, specs, blocks, rng)
                ck_chal = evaluate_dual_arena_checkpoint(
                    f"chal{gen:03d}", mode, u_to_vec(chal_s, specs), u_to_vec(chal_w, specs),
                    max(8, args.ckpt_4s_games // 2), max(8, args.ckpt_games // 2),
                    out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
                )
                jumped = []
                if ck_chal["score_bot_fitness"] > ck["score_bot_fitness"] + 0.25:
                    u_s = list(chal_s)
                    m_s, v_s = [0.0] * dim, [0.0] * dim
                    hof_score.append((ck_chal["score_bot_fitness"], list(chal_s), ck_chal["tag"]))
                    hof_score.sort(key=lambda x: x[0], reverse=True)
                    del hof_score[6:]
                    jumped.append(f"ScoreBot->{ck_chal['score_bot_fitness']:.2f}")
                if ck_chal["win_bot_fitness"] > ck["win_bot_fitness"] + 0.35:
                    u_w = list(chal_w)
                    m_w, v_w = [0.0] * dim, [0.0] * dim
                    hof_win.append((ck_chal["win_bot_fitness"], list(chal_w), ck_chal["tag"]))
                    hof_win.sort(key=lambda x: x[0], reverse=True)
                    del hof_win[6:]
                    jumped.append(f"WinBot->{ck_chal['win_bot_fitness']:.2f}")
                if jumped:
                    ckpts.append((ck_chal, list(u_s), list(u_w)))
                    print(f"  *** [BOLD LEAP ACCEPTED @ Gen {gen:03d}] {', '.join(jumped)} ***", flush=True)

            live_trained = ckpts[1:] if len(ckpts) > 1 else ckpts
            live_s_ck, live_u_s, _ = max(live_trained, key=lambda item: item[0]["score_bot_fitness"])
            live_w_ck, _, live_u_w = max(live_trained, key=lambda item: item[0]["win_bot_fitness"])
            live_s_vec = u_to_vec(live_u_s, specs)
            live_w_vec = u_to_vec(live_u_w, specs)
            atomic_write_json(out_dir / "best_score_bundle.json", build_highdim_bundle(mode, live_s_vec, "score_live"))
            atomic_write_json(out_dir / "best_win_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_live"))
            atomic_write_json(out_dir / "best_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_live"))
            atomic_write_json(out_dir / "summary_live.json", {
                "task": "highdim_bold_dual_arena_coevo_es_live",
                "mode": mode,
                "total_dims": dim,
                "curve_dims": curve_dims,
                "cond_dims": cond_dims,
                "latest_gen": gen,
                "elapsed_hours": round((time.time() - train_start_ts) / 3600.0, 3),
                "target_duration_hours": args.duration_hours,
                "total_unique_seeds": len(seed_gen.used),
                "best_score_ckpt_tag": live_s_ck["tag"],
                "best_win_ckpt_tag": live_w_ck["tag"],
                "gen0_eval": ckpts[0][0],
                "best_score_ckpt_eval": live_s_ck,
                "best_win_ckpt_eval": live_w_ck,
                "checkpoints": [c[0] for c in ckpts],
                "history_tail": history[-60:],
                "best_score_vec": live_s_vec,
                "best_win_vec": live_w_vec,
                "best_vec": live_w_vec,
                "hard_error_count": len(hard_errors),
            })

    # 1) 候选选优必须包含 gen000 基线（不再丢弃 ckpts[0]）
    gen0_ck, gen0_u_s, gen0_u_w = ckpts[0]
    gen0_score_vec = u_to_vec(gen0_u_s, specs)
    gen0_win_vec = u_to_vec(gen0_u_w, specs)

    (best_s_ck, best_u_s, _), (best_w_ck, _, best_u_w) = select_best_checkpoints_including_gen0(ckpts)
    cand_score_vec = u_to_vec(best_u_s, specs)
    cand_win_vec = u_to_vec(best_u_w, specs)

    cand_score_cfg = out_dir / "candidate_score_bundle.json"
    cand_win_cfg = out_dir / "candidate_win_bundle.json"
    atomic_write_json(cand_score_cfg, build_highdim_bundle(mode, cand_score_vec, f"cand_{best_s_ck['tag']}"))
    atomic_write_json(cand_win_cfg, build_highdim_bundle(mode, cand_win_vec, f"cand_{best_w_ck['tag']}"))

    quiz_s = run_quiz_gate(sim_cmd, cand_score_cfg, env, args.cwd)
    quiz_w = run_quiz_gate(sim_cmd, cand_win_cfg, env, args.cwd)
    print(f"[QUIZ {mode}] ScoreBot({best_s_ck['tag']})={quiz_s[1]}/{quiz_s[2]} | WinBot({best_w_ck['tag']})={quiz_w[1]}/{quiz_w[2]}", flush=True)

    # 2) 独立留出集同种子配对盲测 + 固定对手(gen000)全 4 席位轮换晋级评估
    blind_seeds_4s = seed_gen.draw(args.blind_games)
    blind_seeds_2v2 = seed_gen.draw(args.blind_games)
    fixed_rot_seeds = seed_gen.draw(max(2, args.blind_games // 4))
    final_eval = evaluate_dual_arena_checkpoint(
        "final_blind_cand", mode, cand_score_vec, cand_win_vec,
        args.blind_games, args.blind_games, out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
        fixed_seeds_4s=blind_seeds_4s, fixed_seeds_2v2=blind_seeds_2v2,
    )
    gen0_blind_eval = evaluate_dual_arena_checkpoint(
        "final_blind_gen0", mode, gen0_score_vec, gen0_win_vec,
        args.blind_games, args.blind_games, out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
        fixed_seeds_4s=blind_seeds_4s, fixed_seeds_2v2=blind_seeds_2v2,
    )
    fixed_opp_win_eval = evaluate_fixed_opponent_seat_rotation(
        "win_vs_gen0", mode, cand_win_vec, gen0_win_vec, fixed_rot_seeds,
        out_dir, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
    )

    promotion_gate = evaluate_promotion_gate(
        gen0_ck["tag"], best_s_ck["tag"], best_w_ck["tag"],
        quiz_s, quiz_w, final_eval, gen0_blind_eval, len(hard_errors),
        fixed_opp_win_eval=fixed_opp_win_eval,
    )

    best_score_vec = cand_score_vec if promotion_gate["promoted_score"] else gen0_score_vec
    best_win_vec = cand_win_vec if promotion_gate["promoted_win"] else gen0_win_vec
    promoted_s_tag = best_s_ck["tag"] if promotion_gate["promoted_score"] else gen0_ck["tag"]
    promoted_w_tag = best_w_ck["tag"] if promotion_gate["promoted_win"] else gen0_ck["tag"]

    score_cfg = out_dir / "best_score_bundle.json"
    win_cfg = out_dir / "best_win_bundle.json"
    best_cfg = out_dir / "best_bundle.json"

    atomic_write_json(score_cfg, build_highdim_bundle(mode, best_score_vec, f"promoted_{promoted_s_tag}"))
    atomic_write_json(win_cfg, build_highdim_bundle(mode, best_win_vec, f"promoted_{promoted_w_tag}"))
    atomic_write_json(best_cfg, build_highdim_bundle(mode, best_win_vec, f"promoted_{promoted_w_tag}"))

    if not promotion_gate["promoted_score"]:
        atomic_write_json(out_dir / "rejected_candidate_score_bundle.json", build_highdim_bundle(mode, cand_score_vec, f"rejected_{best_s_ck['tag']}"))
    if not promotion_gate["promoted_win"]:
        atomic_write_json(out_dir / "rejected_candidate_win_bundle.json", build_highdim_bundle(mode, cand_win_vec, f"rejected_{best_w_ck['tag']}"))

    summary = {
        "task": "highdim_bold_dual_arena_coevo_es",
        "mode": mode,
        "init": args.init,
        "total_dims": dim,
        "curve_dims": curve_dims,
        "non_curve_dims": non_curve_dims,
        "ent_style_cond_dims": cond_dims,
        "completed_gens": gen,
        "elapsed_hours": round((time.time() - train_start_ts) / 3600.0, 3),
        "best_score_ckpt_tag": promoted_s_tag,
        "best_win_ckpt_tag": promoted_w_tag,
        "candidate_score_ckpt_tag": best_s_ck["tag"],
        "candidate_win_ckpt_tag": best_w_ck["tag"],
        "manifest_report": manifest_report,
        "fixed_opponent_win_rotation_eval": fixed_opp_win_eval,
        "promotion_gate": promotion_gate,
        "gen0_eval": ckpts[0][0],
        "gen0_blind_eval": gen0_blind_eval,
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
        "total_unique_seeds": len(seed_gen.used),
        "hard_error_count": len(hard_errors),
        "hard_errors": hard_errors,
    }
    atomic_write_json(out_dir / "summary.json", summary)

    lines = [
        f"# 高维（`{dim}` 维）4S纯引擎 + 2v2对抗双赛场大胆共演化训练报告（模式：`{mode}`）",
        "",
        f"- 参数总维度：**`{dim}` 维**（8 回合曲线 `{curve_dims}` 维 + 全局公式/姿态 `{non_curve_dims - cond_dims}` 维 + **企业/双企协同/城市样式专属策略 `{cond_dims}` 维**）",
        f"- 累计演进：**`{gen}` 代**（耗时 `{summary['elapsed_hours']:.2f}` 小时，独立种子 `{len(seed_gen.used)}` 局，硬报错 **`{len(hard_errors)}`**）",
        f"- 候选检查点：纯分数 **`{best_s_ck['tag']}`** | 胜率 **`{best_w_ck['tag']}`**；**正式晋级结果**：Score=`{promotion_gate['promoted_score']}`（生效 `{promoted_s_tag}`，拒晋原因 `{promotion_gate['score_rejection_reasons']}`） | Win=`{promotion_gate['promoted_win']}`（生效 `{promoted_w_tag}`，拒晋原因 `{promotion_gate['win_rejection_reasons']}`）",
        f"- Quiz 门禁：纯分数种群 `{quiz_s[1]}/{quiz_s[2]}` | 胜率种群 `{quiz_w[1]}/{quiz_w[2]}`",
        f"- **最终独立同种子盲测 — 4S 纯分数引擎桌（{args.blind_games} 局，候选 vs gen000 基线）**：",
        f"  - 候选全桌均分：**`{final_eval['arena_4s_avg']:.2f}`** vs gen000 基线 **`{gen0_blind_eval['arena_4s_avg']:.2f}`**（差值 `{final_eval['arena_4s_avg'] - gen0_blind_eval['arena_4s_avg']:+.2f}`） | 实时分均分 `{final_eval['arena_4s_realtime']:.2f}`",
        f"  - 面板拆解：设施直分 `{final_eval['arena_4s_fac_vp']:.2f}`（建房 `{final_eval['arena_4s_built_fac']:.2f}` 座），样式直分 `{final_eval['arena_4s_sty_vp']:.2f}`，终局余金 `{final_eval['arena_4s_leftover_gold']:.2f}`",
        f"- **最终独立同种子盲测 — 2v2 混合对抗桌（{args.blind_games} 局，候选 vs gen000 基线）**：",
        f"  - 候选分数人机（S）：均分 **`{final_eval['score_bot_avg']:.2f}`**（实时分 `{final_eval['score_bot_realtime']:.2f}`）",
        f"  - 候选胜率人机（W）：均分 **`{final_eval['win_bot_avg']:.2f}`** vs gen000 **`{gen0_blind_eval['win_bot_avg']:.2f}`**（夺冠份额 `{final_eval['win_bot_win_share']*100:.1f}%`，对 S 净差 `{final_eval['win_vs_score_margin']:+.2f}` VP）",
    ]
    (out_dir / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(
        f"[DONE Bold-DualArena-ES mode={mode}] 4S={final_eval['arena_4s_avg']:.2f}(RT={final_eval['arena_4s_realtime']:.2f}) | "
        f"2v2: S={final_eval['score_bot_avg']:.2f} vs W={final_eval['win_bot_avg']:.2f}(win={final_eval['win_bot_win_share']*100:.1f}%) | "
        f"hard_errors={len(hard_errors)}",
        flush=True,
    )


if __name__ == "__main__":
    main()
