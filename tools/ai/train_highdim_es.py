#!/usr/bin/env python3
"""高维全模式双赛场（4S 纯分数引擎赛场 + 3v1/2v2 胜率对抗赛场）大胆共演化 ES 训练器：

核心架构（专为 40 小时连续后台演进与服务器增量编译队列礼貌共存设计）：
1. 按企业与城市样式动态调节的条件策略参数层（enterprise 扩展至 468 维）：
   - 316 维全局 8 回合独立资源/效果曲线 + 路线姿态 + 战术公式（含企业 4×5 轨距 DP、补动/亏动统一倍率、大额金券直兑分数机会成本比与慢热企业前瞻补偿）；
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

from fractions import Fraction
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
    return [float(vec[f"{prefix}_r{r}"]) for r in range(1, 9)]


# (definition_id, prefix, scope):
# - "ent"      : enterprise / infected / entrepreneur 共享（7 家企业 + 12 张样式）
# - "ent_cond" : 仅 enterprise（原版罗德岛，感染者扩中被 infected.enterprise.rhodes_island 替换）
# - "inf"      : infected / entrepreneur 专属（3 家感染者扩企业 + 3 张感染者扩样式）
OFFICIAL_ENTERPRISE_KEYS: list[tuple[str, str, str]] = [
    ("enterprise.blacksteel",                    "eo_bs",  "ent"),
    ("enterprise.fussen_bank",                   "eo_fb",  "ent"),
    ("enterprise.hyde_brothers",                 "eo_hb",  "ent"),
    ("enterprise.mama_johns",                    "eo_mj",  "ent"),
    ("enterprise.raythean",                      "eo_rt",  "ent"),
    ("enterprise.rhine_lab",                     "eo_rl",  "ent"),
    ("enterprise.rhodes_island",                 "eo_ri",  "ent_cond"),
    ("enterprise.rim_billiton",                  "eo_rb",  "ent"),
    ("infected.enterprise.maylander_foundation", "eo_mf",  "inf"),
    ("infected.enterprise.rhodes_island",        "eo_iri", "inf"),
    ("infected.enterprise.stonehoove_security",  "eo_sh",  "inf"),
]

OFFICIAL_CITY_STYLE_KEYS: list[tuple[str, str, str]] = [
    ("city_style_city_construction_frontier",         "so_ccf", "ent"),
    ("city_style_composite_power_system",             "so_cps", "ent"),
    ("city_style_core_commercial_area",               "so_cca", "ent"),
    ("city_style_efficient_mobile_management_system", "so_emm", "ent"),
    ("city_style_large_enterprise_park",              "so_lep", "ent"),
    ("city_style_material_relay_station",             "so_mrs", "ent"),
    ("city_style_military_industrial_area",           "so_mia", "ent"),
    ("city_style_mobilization_support_system",        "so_mss", "ent"),
    ("city_style_pioneer_command_hub",                "so_pch", "ent"),
    ("city_style_pioneer_outpost",                    "so_po",  "ent"),
    ("city_style_security_district",                  "so_sd",  "ent"),
    ("city_style_source_stone_industrial_hub",        "so_ssi", "ent"),
    ("infected.city_style.district_management",       "so_dm",  "inf"),
    ("infected.city_style.emerging_buildings",        "so_eb",  "inf"),
    ("infected.city_style.enterprise_offices",        "so_eo",  "inf"),
]


def _enterprise_overlay_specs() -> list[tuple[str, float, float, float, float, str]]:
    out: list[tuple[str, float, float, float, float, str]] = []
    for ent_id, pfx, sc in OFFICIAL_ENTERPRISE_KEYS:
        is_mj = ent_id == "enterprise.mama_johns"
        out.extend([
            (f"{pfx}_draft",  0.0,              -18.0, 26.0, 4.0,  sc),
            (f"{pfx}_upg",    5.0 if is_mj else 0.0, -5.0,  14.0, 2.5,  sc),
            (f"{pfx}_spec_m", 1.25 if is_mj else 1.0,  0.30,  2.80, 0.36, sc),
            (f"{pfx}_lgold",  0.65 if is_mj else 0.0, -0.85,  2.40, 0.44, sc),
            (f"{pfx}_bres",   0.0,              -0.75,  1.80, 0.35, sc),
            (f"{pfx}_fbld",   0.0,              -12.0, 24.0, 3.8,  sc),
            (f"{pfx}_rz",     0.0,              -18.0, 18.0, 3.4,  sc),
            (f"{pfx}_sale_m", 1.65 if is_mj else 1.0,  0.30,  2.80, 0.40, sc),
            (f"{pfx}_ent_rz", 0.0,              -10.0, 12.0, 2.0,  sc),
            (f"{pfx}_ent_flk",0.0,              -10.0, 12.0, 2.0,  sc),
        ])
    for i in range(len(OFFICIAL_ENTERPRISE_KEYS)):
        for j in range(i + 1, len(OFFICIAL_ENTERPRISE_KEYS)):
            _, p1, sc1 = OFFICIAL_ENTERPRISE_KEYS[i]
            _, p2, sc2 = OFFICIAL_ENTERPRISE_KEYS[j]
            if (sc1 == "ent_cond" and sc2 == "inf") or (sc1 == "inf" and sc2 == "ent_cond"):
                continue
            pair_sc = "ent_cond" if ("ent_cond" in (sc1, sc2)) else ("inf" if ("inf" in (sc1, sc2)) else "ent")
            out.append((f"epair_{p1[3:]}_{p2[3:]}", 0.0, -16.0, 24.0, 3.6, pair_sc))
    return out


def _city_style_overlay_specs() -> list[tuple[str, float, float, float, float, str]]:
    out: list[tuple[str, float, float, float, float, str]] = []
    for _, spfx, sc in OFFICIAL_CITY_STYLE_KEYS:
        out.extend([
            (f"{spfx}_plan",   0.0, -20.0, 30.0, 4.4,  sc),
            (f"{spfx}_decl_m", 1.0,  0.30,  2.80, 0.36, sc),
            (f"{spfx}_act_m",  1.0,  0.25,  2.80, 0.38, sc),
            (f"{spfx}_tempo",   0.0, -12.0, 24.0, 3.6,  sc),
            (f"{spfx}_rz",      0.0, -16.0, 16.0, 3.2,  sc),
            (f"{spfx}_ent_rz",  0.0, -10.0, 12.0, 2.0,  sc),
            (f"{spfx}_ent_flk", 0.0, -10.0, 12.0, 2.0,  sc),
        ])
    return out


# 单源扩展 FormulaTuning 目录：(vec_key, json_field, neutral, lo, hi, sigma, scope)
# 与 C# TacticalFormulaParams & BotConfigResolver.ExportParameterManifest 1:1 严格对齐
EXTRA_FORMULA_SPECS: list[tuple[str, str, float, float, float, float, str]] = [
    # --- H. 空间估值深化：探红区边路亏动、强矿占领/清子封锁/失守/吸矿与多子折扣 (40 维) ---
    ("ft_loc_tgt_harv_s", "LocationTargetHarvestScale", 0.55, 0.15, 1.20, 0.15, "all"),
    ("ft_loc_tgt_reg_s", "LocationTargetRegionScale", 0.50, 0.10, 1.20, 0.15, "all"),
    ("ft_loc_fb_harv_s", "LocationFallbackHarvestScale", 0.50, 0.10, 1.20, 0.15, "all"),
    ("ft_dup_cube_ret", "DuplicateCubeHarvestRetention", 0.12, 0.00, 0.50, 0.07, "all"),
    ("ft_rem_own_foot_r", "RemoveOwnCityFootSynergyRatio", 0.45, 0.00, 1.00, 0.14, "all"),
    ("ft_rem_opp_foot_s", "RemoveOppCityFootScale", 0.55, 0.10, 1.00, 0.14, "all"),
    ("ft_rem_opp_dup_s", "RemoveOppDuplicateAnchorScale", 0.25, 0.00, 0.80, 0.11, "all"),
    ("ft_exppath_min_app", "ExploreRedPathMinApproach", 1.50, 0.00, 6.00, 0.70, "all"),
    ("ft_exppath_early_c", "ExploreRedPathEarlyHarvestCredit", 0.65, 0.10, 1.00, 0.14, "all"),
    ("ft_exppath_min_ls", "ExploreRedPathMinLostShare", 0.25, 0.05, 0.70, 0.10, "all"),
    ("ft_exppath_p1_thr", "ExploreRedPathBlockProb1Threat", 0.40, 0.05, 1.00, 0.14, "all"),
    ("ft_exppath_p1_saf", "ExploreRedPathBlockProb1Safe", 0.20, 0.00, 0.90, 0.12, "all"),
    ("ft_exppath_pm_thr", "ExploreRedPathBlockProbMultiThreat", 0.12, 0.00, 0.70, 0.09, "all"),
    ("ft_exppath_pm_saf", "ExploreRedPathBlockProbMultiSafe", 0.05, 0.00, 0.50, 0.07, "all"),
    ("ft_exppath_far_d", "ExploreRedPathFarHopDecay", 0.70, 0.20, 1.20, 0.15, "all"),
    ("ft_reg_def_decay", "RegionDeficitProbDecay", 0.10, 0.00, 0.30, 0.04, "all"),
    ("ft_rt_base_w", "RouteBaseTrafficWeight", 1.00, 0.00, 3.00, 0.38, "all"),
    ("ft_sh_h_cap", "StrongholdHorizonCap", 4.40, 1.50, 7.50, 0.75, "all"),
    ("ft_sh_h_off", "StrongholdHorizonOffset", 0.75, 0.00, 2.00, 0.25, "all"),
    ("ft_sh_h_slope", "StrongholdHorizonSlope", 0.75, 0.15, 1.40, 0.18, "all"),
    ("ft_sh_mine_thr", "StrongholdHighMineThreshold", 0.45, 0.15, 1.00, 0.12, "all"),
    ("ft_sh_empty_m", "StrongholdEmptyMult", 0.65, 0.10, 1.50, 0.18, "all"),
    ("ft_sh_full_b", "StrongholdFullSlotBonus", 0.25, 0.00, 0.80, 0.11, "all"),
    ("ft_sh_own_m", "StrongholdOwnCubeMult", 0.48, 0.05, 1.20, 0.15, "all"),
    ("ft_sh_rich_off", "StrongholdRichnessOffset", 0.65, 0.20, 1.20, 0.14, "all"),
    ("ft_sh_rich_cap", "StrongholdRichnessCap", 1.35, 0.80, 2.20, 0.18, "all"),
    ("ft_sh_deny_base", "StrongholdOppDenialBase", 0.40, 0.00, 1.10, 0.15, "all"),
    ("ft_sh_deny_harm", "StrongholdOppDenialHarmSlope", 0.50, 0.00, 1.50, 0.20, "all"),
    ("ft_sh_deny_ext", "StrongholdOppExtraSlope", 0.75, 0.10, 1.50, 0.18, "all"),
    ("ft_sh_deny_low_s", "StrongholdOppDenialLowMineScale", 0.35, 0.00, 1.20, 0.15, "all"),
    ("ft_sh_deny_toll_w", "StrongholdOppDenialTollWeight", 0.65, 0.00, 1.50, 0.18, "all"),
    ("ft_sh_deny_toll_f", "StrongholdOppDenialTollFloor", 0.20, 0.00, 1.00, 0.12, "all"),
    ("ft_rz_retreat_r", "RedApproachRetreatPenaltyRatio", 1.00, 0.00, 2.00, 0.25, "all"),
    ("ft_rz_gw_base", "RedGatewayLeaveBasePenalty", 0.55, 0.00, 2.00, 0.20, "all"),
    ("ft_rz_gw_first", "RedGatewayLeaveFirstOrderBonus", 0.75, 0.00, 2.50, 0.25, "all"),
    ("ft_sh_hold_cap", "StrongholdHoldLossResCap", 2.50, 1.00, 4.50, 0.45, "all"),
    ("ft_sh_hold_hoff", "StrongholdHoldHorizonOffset", 1.15, 0.20, 2.50, 0.30, "all"),
    ("ft_sh_hold_hcap", "StrongholdHoldHorizonCap", 4.60, 1.50, 7.50, 0.75, "all"),
    ("ft_sh_thr_adj", "StrongholdHoldThreatAdjMult", 1.35, 0.50, 2.50, 0.25, "all"),
    ("ft_sh_thr_base", "StrongholdHoldThreatBaseMult", 1.10, 0.30, 2.20, 0.24, "all"),
    ("ft_mpull_thr", "MinePullMinThreshold", 0.70, 0.30, 1.50, 0.16, "all"),
    ("ft_mpull_h1_w", "MinePullHop1Weight", 0.45, 0.00, 1.20, 0.16, "all"),
    ("ft_mpull_h2_w", "MinePullHop2Weight", 0.28, 0.00, 0.90, 0.12, "all"),
    ("ft_unb_multi_d", "UnboundMultiInfluenceDiscount", 0.85, 0.40, 1.00, 0.09, "all"),
    ("ft_unb_pl2_d", "UnboundPlace2ndDiscount", 0.90, 0.45, 1.00, 0.08, "all"),
    ("ft_unb_pl3_d", "UnboundPlace3rdDiscount", 0.80, 0.35, 1.00, 0.09, "all"),

    # --- I. 城市样式棋盘规划、互斥成本、宣告引擎与主攻目标 (16 维) ---
    ("ft_sty_tilt_cap", "StyleScoreTiltCap", 1.25, 0.50, 2.50, 0.25, "all"),
    ("ft_sty_fitdrop_p", "StylePrimaryFitDropPenalty", 8.00, 0.00, 20.00, 2.50, "all"),
    ("ft_sty_adj_syn_b", "StyleAdjReserveSynergyBonus", 2.50, 0.00, 8.00, 1.00, "all"),
    ("ft_sty_adj_syn_p", "StyleAdjReserveMismatchPenalty", 1.50, 0.00, 6.00, 0.75, "all"),
    ("ft_sty_excl_cr", "StyleExclBuildCostRatio", 0.35, 0.10, 0.80, 0.10, "all"),
    ("ft_sty_goal_ms", "ActiveStyleGoalMarginalScale", 0.25, 0.00, 0.65, 0.09, "all"),
    ("ft_sty_goal_cap", "ActiveStyleGoalCap", 12.00, 4.00, 24.00, 2.50, "all"),
    ("ft_sty_plan_eng_r", "StylePlanEngineUseRate", 0.70, 0.20, 1.30, 0.15, "all"),
    ("ft_sty_plan_eng_c", "StylePlanEngineUseCap", 3.50, 1.00, 6.50, 0.70, "all"),
    ("ft_sty_plan_rep_d", "StylePlanRepeatDiscount", 0.35, 0.05, 0.80, 0.11, "all"),
    ("ft_sty_plan_red_d", "StylePlanRedeclareDiscount", 0.15, 0.00, 0.50, 0.07, "all"),
    ("ft_sty_plan_ml2_d", "StylePlanMissedL2Discount", 0.25, 0.05, 0.70, 0.09, "all"),
    ("ft_sty_decl_eng_r", "StyleDeclareEngineRate", 0.45, 0.10, 1.00, 0.13, "all"),
    ("ft_sty_decl_eng_c", "StyleDeclareEngineCap", 18.00, 6.00, 36.00, 3.80, "all"),
    ("ft_sty_decl_ov_b", "StyleDeclareBeforeOverlayBonus", 5.00, 0.00, 14.00, 1.80, "all"),
    ("ft_wild_miss_r", "WildcardMissingCellRatio", 0.45, 0.10, 0.90, 0.12, "inf"),

    # --- J. 路线姿态评分、节奏变体、留牌阈值、经济预留与清算 (35 维) ---
    ("ft_rs_unrev_w", "RouteStanceUnrevRedWeight", 2.00, 0.00, 5.00, 0.65, "all"),
    ("ft_rs_rival_city", "RouteStanceRivalCityPenalty", 3.00, 0.00, 8.00, 1.00, "all"),
    ("ft_rs_rival_inf", "RouteStanceRivalInfWeight", 0.75, 0.00, 2.50, 0.32, "all"),
    ("ft_rs_self_red", "RouteStanceSelfInRedBonus", 6.00, 0.00, 14.00, 1.80, "all"),
    ("ft_rs_crowd_camp", "RouteStanceCrowdedRedCampBonus", 4.50, 0.00, 12.00, 1.50, "all"),
    ("ft_rs_shard_hi", "RouteStanceHighShardBonus", 4.50, 0.00, 11.00, 1.40, "all"),
    ("ft_rs_shard_mid", "RouteStanceMidShardBonus", 2.50, 0.00, 7.00, 0.90, "all"),
    ("ft_rs_rich_camp", "RouteStanceRichBoardCampBonus", 3.00, 0.00, 9.00, 1.10, "all"),
    ("ft_rs_full_red", "RouteStanceFullBoardRedBonus", 2.50, 0.00, 8.00, 1.00, "all"),
    ("ft_rs_sty_close", "RouteStanceStyleCloseCampBonus", 5.00, 0.00, 13.00, 1.60, "all"),
    ("ft_rs_comp_red", "RouteStanceCompositeRedBonus", 5.50, 0.00, 13.00, 1.60, "all"),
    ("ft_rs_smooth_cp", "RouteStanceSmoothCampBonus", 3.50, 0.00, 10.00, 1.20, "all"),
    ("ft_rs_poor_cp", "RouteStancePoorCampPenalty", 3.50, 0.00, 10.00, 1.20, "all"),
    ("ft_rs_hyst", "RouteStanceSwitchHysteresis", 2.50, 0.50, 8.00, 0.95, "all"),
    ("ft_tmp_comp_app", "TempoCompositeRedApproachBoost", 5.00, 0.00, 12.00, 1.50, "all"),
    ("ft_tmp_outp_dsp", "TempoOutpostDispatchBonus", 4.50, 0.00, 11.00, 1.40, "all"),
    ("ft_role_early_eco", "RolePrefEarlyEcoBonus", 4.50, 0.00, 12.00, 1.50, "all"),
    ("ft_role_late_gld", "RolePrefLateGoldFinisherBonus", 6.50, 0.00, 15.00, 1.90, "all"),
    ("ft_ar1_base_ear", "Ar1HoldBaseEarly", 8.00, 2.00, 16.00, 1.80, "all"),
    ("ft_ar1_base_lat", "Ar1HoldBaseLate", 6.00, 1.00, 14.00, 1.60, "all"),
    ("ft_ar1_nospec", "Ar1HoldNoEntSpecBonus", 10.00, 0.00, 20.00, 2.50, "ent"),
    ("ft_ar1_hispec", "Ar1HoldHighEntSpecBonus", 5.00, 0.00, 14.00, 1.70, "ent"),
    ("ft_ar1_anyspec", "Ar1HoldAnyEntSpecBonus", 3.00, 0.00, 10.00, 1.20, "ent"),
    ("ft_ar1_cons_w", "Ar1HoldConsumptionWaitBonus", 4.00, 0.00, 12.00, 1.50, "all"),
    ("ft_gold_rsv_def", "DefaultGoldReserveTarget", 18.00, 8.00, 32.00, 3.20, "all"),
    ("ft_gold_rsv_ent", "EnterpriseOutletGoldReserveBase", 30.00, 16.00, 50.00, 4.50, "ent"),
    ("ft_liq_out_bst", "LiquidationOutletPressureBoost", 0.25, 0.00, 0.65, 0.09, "all"),
    ("ft_liq_noout_m", "LiquidationNoOutletMult", 0.75, 0.20, 1.30, 0.15, "all"),
    ("ft_liq_cap", "LiquidationPressureCap", 2.20, 0.80, 4.00, 0.42, "all"),
    ("ft_sconv_base", "ScoreConversionBaseBoost", 2.50, 0.00, 8.00, 1.00, "all"),
    ("ft_sconv_slope", "ScoreConversionPressureSlope", 5.50, 1.00, 14.00, 1.70, "all"),
    ("ft_sconv_rich", "ScoreConversionRichOutletBonus", 2.50, 0.00, 8.00, 1.00, "all"),
    ("ft_ovf_act_flr", "OverflowActionFloor", 5.00, 1.00, 12.00, 1.40, "all"),
    ("ft_ovf_mval_cap", "OverflowMarginalValueCap", 22.00, 12.00, 36.00, 3.20, "all"),
    ("ft_opp_tie_reg_w", "OpponentTiedRegionWeight", 0.25, 0.00, 0.75, 0.10, "all"),

    # --- K. 动态边际定价与出口预留 (25 维) ---
    ("ft_dmp_shard_prem", "EarlyShardScarcityUnitPremium", 1.15, 0.00, 3.00, 0.40, "all"),
    ("ft_dmp_ovf_decay", "InventoryOverflowDecayRate", 0.30, 0.05, 0.80, 0.10, "all"),
    ("ft_dmp_r8_1in", "EndgameStepWeightR8OneActInOutlet", 0.15, 0.00, 0.50, 0.07, "all"),
    ("ft_dmp_r8_1ex", "EndgameStepWeightR8OneActExcess", 0.78, 0.30, 1.00, 0.10, "all"),
    ("ft_dmp_r8_2in", "EndgameStepWeightR8TwoActInOutlet", 0.10, 0.00, 0.45, 0.06, "all"),
    ("ft_dmp_r8_2ex", "EndgameStepWeightR8TwoActExcess", 0.50, 0.15, 0.90, 0.11, "all"),
    ("ft_dmp_r7_ex", "EndgameStepWeightR7Excess", 0.28, 0.00, 0.65, 0.09, "all"),
    ("ft_dmp_rem_base", "RemoveOwnObserverBaseRatio", 0.52, 0.20, 0.90, 0.10, "all"),
    ("ft_dmp_rem_odd", "RemoveOwnObserverOddPairRatio", 0.65, 0.30, 1.05, 0.11, "all"),
    ("ft_dmp_rem_r8e", "RemoveOwnObserverR8EmptyRatio", 0.40, 0.10, 0.75, 0.09, "all"),
    ("ft_dmp_rem_cln", "RemoveOwnObserverCleanupNetRatio", 0.55, 0.20, 0.95, 0.11, "all"),
    ("ft_dmp_rem_abi", "RemoveOwnAbilityObserverRatio", 0.48, 0.20, 0.85, 0.09, "all"),
    ("ft_dmp_ent_nxt", "NextLevelEnterpriseOutletDiscount", 0.60, 0.15, 1.00, 0.12, "ent"),
    ("ft_dmp_ent_actc", "EnterpriseOutletActionCostRatio", 0.30, 0.00, 0.75, 0.11, "ent"),
    ("ft_dmp_sty_actc", "CityStyleOutletActionCostRatio", 0.25, 0.00, 0.75, 0.11, "all"),
    ("ft_dmp_gfin_flr", "GoldFinisherReserveFloorRatio", 0.90, 0.45, 1.40, 0.13, "all"),
    ("ft_dmp_bres_m", "StrategicBasicReserveFloorMult", 1.12, 0.85, 1.55, 0.10, "all"),
    ("ft_dmp_fac_def", "NearFacilityDeficitBoost", 1.15, 0.00, 2.60, 0.35, "all"),
    ("ft_dmp_fac_def_s", "NearFacilityDeficitBoostWithSub", 0.50, 0.00, 1.60, 0.22, "all"),
    ("ft_dmp_gsat_s", "GoldSaturationCapScale", 1.00, 0.55, 1.60, 0.15, "all"),
    ("ft_dmp_bsat_s", "BasicSaturationCapScale", 1.00, 0.55, 1.60, 0.15, "all"),
    ("ft_dmp_out_pt", "FuelOutletFloorPassThroughRatio", 0.76, 0.40, 1.05, 0.09, "all"),
    ("ft_dmp_out_fix", "FuelOutletFixedPartPremium", 1.15, 0.95, 1.45, 0.07, "all"),
    ("ft_dmp_out_gcap", "FuelOutletGoldFloorCapMult", 2.20, 1.20, 3.60, 0.32, "all"),
    ("ft_dmp_out_bcap", "FuelOutletBasicFloorCapMult", 2.60, 1.40, 4.20, 0.38, "all"),

    # --- L. 企业估值、4×5 轨距 DP 与企业战略规划深化 (35 维) ---
    ("ft_ent_anc_disc", "EnterpriseSpecialAnchorRoundDiscount", 0.03, 0.00, 0.12, 0.02, "ent"),
    ("ft_ent_dept_max", "EnterpriseDepartmentMaxBlendWeight", 0.35, 0.00, 1.00, 0.15, "ent"),
    ("ft_ent_spec_lvb", "EnterpriseSpecialLevelBonus", 0.40, 0.00, 2.50, 0.35, "ent"),
    ("ft_ent_off_ovf", "EnterpriseOfficeSpecialOverflowRatio", 0.65, 0.00, 1.25, 0.18, "ent"),
    ("ft_ent_fut_cap", "EnterpriseFutureTriggersCap", 2.00, 1.00, 4.20, 0.45, "ent"),
    ("ft_ent_hi_thr", "EnterpriseHighUpperPayoffThreshold", 12.00, 6.00, 24.00, 2.50, "ent"),
    ("ft_ent_ms_cap", "EnterpriseMilestoneValueCap", 56.00, 32.00, 100.00, 9.00, "ent"),
    ("ft_ent_del_dec", "EnterpriseDelayedTriggerStepDecay", 0.25, 0.05, 0.50, 0.07, "ent"),
    ("ft_ent_off_trg", "EnterpriseOfficeExtraTriggerBonus", 0.45, 0.00, 1.20, 0.18, "ent"),
    ("ft_ent_spec_cmp", "EnterpriseSpecialComplementRatio", 0.36, 0.00, 0.80, 0.12, "ent"),
    ("ft_ent_s4_rel", "EnterpriseStep4RelativeRatio", 0.68, 0.25, 0.98, 0.11, "ent"),
    ("ft_ent_s5_rel", "EnterpriseStep5RelativeRatio", 0.45, 0.10, 0.85, 0.11, "ent"),
    ("ft_ent_unreach", "EnterpriseUnreachableStepDiscount", 0.25, 0.00, 0.65, 0.10, "ent"),
    ("ft_ent_foc_late", "EnterpriseUpgradeFocusLateDecay", 0.65, 0.20, 1.00, 0.12, "ent"),
    ("ft_ent_sat_dec", "EnterpriseSameTrackSpecialSatDecay", 0.78, 0.35, 1.00, 0.10, "ent"),
    ("ft_ent_dp_s2b", "EnterpriseDpStep2Base", 0.78, 0.35, 0.96, 0.09, "ent"),
    ("ft_ent_dp_s3b", "EnterpriseDpStep3Base", 0.72, 0.30, 0.92, 0.09, "ent"),
    ("ft_ent_dp_s4b", "EnterpriseDpStep4PlusBase", 0.68, 0.25, 0.90, 0.09, "ent"),
    ("ft_ent_ord_cap1", "EnterpriseEarlyOrderStep1Cap", 8.00, 2.00, 16.00, 2.00, "ent"),
    ("ft_ent_lv1_ords", "EnterpriseEmptyLv1OrderScale", 0.55, 0.00, 1.25, 0.18, "ent"),
    ("ft_ent_prog_cap", "EnterpriseProgressionDeltaStepCap", 46.00, 25.00, 80.00, 7.50, "ent"),
    ("ft_ent_sh_pool_b", "EnterpriseSharedPoolBaseBonus", 6.00, 0.00, 14.00, 2.00, "ent"),
    ("ft_ent_sh_pool_p", "EnterpriseSharedPoolSoloPenalty", 4.00, 0.00, 12.00, 1.60, "ent"),
    ("ft_ent_pair_foc", "EnterpriseFocusPairSynergyWeight", 0.35, 0.00, 1.00, 0.15, "ent"),
    ("ft_ent_t1_unlk_c", "EnterpriseUnlockedLevelTrackCredit", 6.50, 0.00, 14.00, 1.90, "ent"),
    ("ft_ent_t1_splvb", "T1EnterpriseSpecialLevelBonus", 2.00, 0.00, 5.50, 0.75, "ent"),
    ("ft_ent_t1_exrole", "T1MultiKeepExtraRoleSlope", 0.15, 0.00, 0.45, 0.07, "ent"),
    ("ft_ent_upg_pri_b", "EnterpriseUpgradePrimaryFocusBonus", 1.80, 0.00, 6.00, 0.85, "ent"),
    ("ft_ent_upg_sec_b", "EnterpriseUpgradeSecondaryFocusBonus", 0.60, 0.00, 4.00, 0.55, "ent"),
    ("ft_ent_acc_lv1_b", "EnterpriseAccelLv1UnlockBonus", 8.50, 0.00, 18.00, 2.40, "ent"),
    ("ft_ent_acc_lv2_b", "EnterpriseAccelLv2UnlockBonus", 5.00, 0.00, 14.00, 1.80, "ent"),
    ("ft_ent_dept_r2", "RhineDeptRank2Discount", 0.68, 0.25, 0.98, 0.11, "ent"),
    ("ft_ent_dept_r3", "RhineDeptRank3Discount", 0.45, 0.10, 0.85, 0.11, "ent"),
    ("ft_ent_all_pen", "EnterpriseUpgradeAllPlayersPenalty", 1.50, 0.00, 6.00, 0.85, "ent"),
    ("ft_ent_sw_dept", "SwitchDepartmentValue", 6.00, 1.00, 14.00, 1.80, "ent"),

    # --- M. 效果估值、建设/余金/售卖、角色与特动候选塑造 (41 维) ---
    ("ft_pin_strand_r", "PinnedPlacementStrandedRatio", 0.60, 0.20, 1.00, 0.12, "all"),
    ("ft_lost_act_cap", "LostActionValueCap", 28.00, 16.00, 45.00, 4.00, "all"),
    ("ft_opp_ben_ratio", "OpponentBenefitPenaltyRatio", 0.60, 0.15, 1.25, 0.16, "all"),
    ("ft_cmv_red_exh", "CityMoveRedExhaustedFactor", 0.20, 0.05, 0.65, 0.09, "all"),
    ("ft_cmv_notgt", "CityMoveNoTargetFactor", 0.25, 0.05, 0.65, 0.09, "all"),
    ("ft_cmv_allrev", "CityMoveAllRevealedFactor", 0.35, 0.10, 0.75, 0.10, "all"),
    ("ft_cmv_waive_b", "CityMoveWaiveCostBonus", 3.00, 0.00, 8.00, 1.10, "all"),
    ("ft_exp_flat_val", "ExploreFlatMechanismValue", 8.00, 2.00, 16.00, 2.00, "all"),
    ("ft_char_dbl_val", "CharacterDoubleUseGrantValue", 10.00, 3.00, 20.00, 2.40, "all"),
    ("ft_sty_lost_chg", "CityStyleLostChargePenalty", 6.00, 1.50, 14.00, 1.70, "all"),
    ("ft_char_tohand", "CharacterCardToHandValue", 6.00, 1.50, 14.00, 1.70, "all"),
    ("ft_car_starve_p", "CarrierSupplyStarvationPenalty", 18.00, 6.00, 32.00, 3.60, "all"),
    ("ft_car_drain_p", "CubeCarrierDrainUnitPenalty", 3.50, 0.00, 8.50, 1.20, "all"),
    ("ft_sale_iron_w", "SalePreviewIronRemWeight", 1.25, 0.75, 1.85, 0.16, "all"),
    ("ft_sale_late_c", "SalePreviewLateCap", 16.00, 8.00, 30.00, 3.00, "all"),
    ("ft_sale_ear_r", "SalePreviewEarlyRemRatio", 0.45, 0.00, 1.00, 0.14, "all"),
    ("ft_bld_vp_s", "BuildSpecDirectVpSlotScale", 0.50, 0.00, 1.25, 0.18, "all"),
    ("ft_bld_entry_e", "BuildSpecEntryEffectEstimate", 8.00, 2.00, 16.00, 2.00, "all"),
    ("ft_bld_dksrch_b", "BuildSpecDeckSearchBonus", 5.50, 0.00, 12.00, 1.70, "all"),
    ("ft_pers_char_sl", "PersistentCharacterRoundSlope", 0.12, 0.00, 0.28, 0.04, "all"),
    ("ft_char_sec_w", "CharacterSecondaryModeWeight", 0.25, 0.00, 0.65, 0.09, "all"),
    ("ft_char_dbl_cst", "CharacterDoubleUseConsumeCost", 4.00, 0.00, 10.00, 1.40, "all"),
    ("ft_unlk_hurdle", "SameTurnUnlockHurdle", 16.00, 8.00, 28.00, 2.80, "all"),
    ("ft_unlk_gain_d", "SameTurnUnlockGainDiscount", 0.85, 0.30, 1.20, 0.13, "all"),
    ("ft_bld_negvp_p", "NegativeVpFacilityPenalty", 10.00, 2.00, 22.00, 2.60, "all"),
    ("ft_bld_sconv_p", "BuildScoreConvPrimaryMult", 0.70, 0.15, 1.40, 0.18, "all"),
    ("ft_bld_sconv_s", "BuildScoreConvSecondaryMult", 0.55, 0.10, 1.20, 0.16, "all"),
    ("ft_exg_r6_r", "ExcessGoldRatioR6", 0.52, 0.15, 0.95, 0.12, "all"),
    ("ft_exg_r7_r", "ExcessGoldRatioR7", 0.68, 0.25, 1.00, 0.11, "all"),
    ("ft_exg_r8_r", "ExcessGoldRatioR8", 0.88, 0.40, 1.20, 0.11, "all"),
    ("ft_exg_zvp_d", "ExcessGoldZeroVpDiscount", 0.45, 0.05, 1.00, 0.14, "all"),
    ("ft_ov_decl_p", "OverlayDeclarableSlotPenalty", 12.00, 2.00, 24.00, 2.80, "all"),
    ("ft_ov_resv_p", "OverlayReservedSlotPenalty", 6.00, 0.00, 16.00, 2.00, "all"),
    ("ft_fin_2u_pen", "Finite2UseSavePenalty", 5.00, 0.00, 14.00, 1.80, "all"),
    ("ft_fin_1u_pen", "Finite1UseSavePenalty", 8.00, 0.00, 18.00, 2.20, "all"),
    ("ft_msty_2x_b", "MultiStyleSpecial2xBonus", 4.00, 0.00, 12.00, 1.50, "all"),
    ("ft_msty_3x_b", "MultiStyleSpecial3xBonus", 7.00, 0.00, 18.00, 2.20, "all"),
    ("ft_sale_dead_m", "SaleDeadGoldMult", 1.05, 0.40, 1.80, 0.20, "all"),
    ("ft_sup_ret_u_b", "SupplyRetireOwnedUniqueBase", 14.00, 4.00, 28.00, 3.00, "inf"),
    ("ft_sup_ret_w_b", "SupplyRetireWeakZeroVpBonus", 8.00, 0.00, 18.00, 2.20, "inf"),
    ("ft_wild_pan_ret", "WildcardPanelRetireBonus", 6.00, -2.00, 18.00, 2.40, "inf"),

    # --- N. 企业家模式专属战术与选角公式 (12 维) ---
    ("ft_ep_maj_spr", "EntrepreneurMajoritySprintBonus", 4.50, 0.00, 12.00, 1.60, "ep"),
    ("ft_ep_r8_prot", "EntrepreneurR8ProtectInfPenalty", 5.00, 0.00, 14.00, 1.80, "ep"),
    ("ft_ep_prst_pr", "EntrepreneurPreservePrestigePenalty", 4.50, 0.00, 12.00, 1.60, "ep"),
    ("ft_ep_prst_hld", "EntrepreneurHoldPrestigePenalty", 22.00, 6.00, 38.00, 4.00, "ep"),
    ("ft_ep_gang_rec", "EntrepreneurGangRecycleBonus", 14.00, 4.00, 28.00, 3.00, "ep"),
    ("ft_ep_gang_ref", "EntrepreneurGangReplaceRefundUnit", 9.50, 3.00, 16.00, 1.80, "ep"),
    ("ft_ep_f_rem", "EntrepreneurFaceRemoveObserverBonus", 11.00, 3.00, 22.00, 2.50, "ep"),
    ("ft_ep_f_score", "EntrepreneurFaceScoringModBonus", 10.00, 3.00, 20.00, 2.20, "ep"),
    ("ft_ep_f_fcol", "EntrepreneurFaceFreeCollectBonus", 10.00, 3.00, 20.00, 2.20, "ep"),
    ("ft_ep_f_cdest", "EntrepreneurFaceCityDestBonus", 8.00, 2.00, 16.00, 1.90, "ep"),
    ("ft_ep_bp_stk_b", "EntrepreneurBlueprintStackBonus", 19.50, 6.00, 34.00, 3.50, "ep"),
    ("ft_ep_stor_rem", "EntrepreneurStorageRemoveOwnBonus", 4.50, 0.00, 12.00, 1.60, "ep"),

    # --- O. 岩蹄安保公司影响力操作与升级矩阵公式 (34 维) ---
    ("ft_comp_plc_sh_m", "CompanyPlaceSharedContractMult", 0.72, 0.15, 1.20, 0.16, "inf"),
    ("ft_comp_plc_pr_b", "CompanyPlaceProspectBase", 0.30, 0.00, 0.85, 0.14, "inf"),
    ("ft_comp_plc_pr_s", "CompanyPlaceProspectSlope", 0.70, 0.10, 1.40, 0.18, "inf"),
    ("ft_comp_plc_leak", "CompanyPlaceOppLeakScale", 0.35, 0.00, 1.20, 0.18, "inf"),
    ("ft_comp_plc_feed", "CompanyPlaceFeedOppPenalty", 0.45, 0.00, 1.40, 0.20, "inf"),
    ("ft_comp_mv_act_s", "CompanyMoveActiveScale", 0.65, 0.10, 1.40, 0.18, "inf"),
    ("ft_comp_mv_pr_b", "CompanyMoveProspectBase", 0.20, 0.00, 0.80, 0.13, "inf"),
    ("ft_comp_mv_pr_s", "CompanyMoveProspectSlope", 0.45, 0.00, 1.20, 0.17, "inf"),
    ("ft_comp_mv_noc_s", "CompanyMoveNoContractScale", 0.05, 0.00, 0.50, 0.08, "inf"),
    ("ft_comp_ct_self_lo", "CompanyContractExpectedSelfLowLvAdd", 1.50, 0.00, 4.00, 0.55, "inf"),
    ("ft_comp_ct_self_hi", "CompanyContractExpectedSelfHighLvAdd", 0.50, 0.00, 2.50, 0.35, "inf"),
    ("ft_comp_ct_opp_add", "CompanyContractExpectedOppCoPlayAdd", 1.80, 0.00, 4.00, 0.55, "inf"),
    ("ft_comp_ct_mk_base", "CompanyContractMarkerScaleBase", 0.25, 0.00, 0.90, 0.14, "inf"),
    ("ft_comp_ct_mk_slope", "CompanyContractMarkerScaleSlope", 0.1875, 0.02, 0.45, 0.06, "inf"),
    ("ft_comp_ct_mk_cap", "CompanyContractMarkerScaleCap", 1.75, 1.00, 3.00, 0.28, "inf"),
    ("ft_comp_ct_race2", "CompanyContractRaceBehind2Factor", 0.60, 0.10, 1.00, 0.14, "inf"),
    ("ft_comp_ct_race1", "CompanyContractRaceBehind1Factor", 0.85, 0.30, 1.10, 0.12, "inf"),
    ("ft_comp_pr_lv4", "CompanyProspectWeightLv4", 0.70, 0.20, 1.00, 0.12, "inf"),
    ("ft_comp_pr_lv3", "CompanyProspectWeightLv3", 0.50, 0.10, 0.95, 0.12, "inf"),
    ("ft_comp_pr_lv2", "CompanyProspectWeightLv2", 0.35, 0.05, 0.85, 0.12, "inf"),
    ("ft_comp_pr_lv1", "CompanyProspectWeightLv1", 0.25, 0.00, 0.70, 0.11, "inf"),
    ("ft_comp_pr_lv0", "CompanyProspectWeightLv0", 0.15, 0.00, 0.55, 0.10, "inf"),
    ("ft_comp_pair_add", "CompanyPairSetupAddWeight", 0.35, 0.00, 0.85, 0.13, "inf"),
    ("ft_comp_pair_rem", "CompanyPairSetupRemoveWeight", 0.30, 0.00, 0.85, 0.13, "inf"),
    ("ft_comp_pr_reg_s", "CompanyProspectRegionScale", 0.25, 0.00, 0.85, 0.13, "inf"),
    ("ft_comp_rt_ear_p", "CompanyEarlyRoutePenalty", 0.15, 0.00, 3.00, 0.40, "inf"),
    ("ft_comp_dup_loc_p", "CompanyDuplicateLocPenalty", 0.35, 0.00, 4.00, 0.50, "inf"),
    ("ft_comp_pr_harv_s", "CompanyProspectHarvestScale", 0.55, 0.05, 1.20, 0.17, "inf"),
    ("ft_comp_mv_pr_loss", "CompanyMoveProspectFromLossScale", 0.45, 0.00, 1.20, 0.17, "inf"),
    ("ft_comp_rem_un_pr", "CompanyRemoveUnownedProspectPenalty", 1.00, 0.00, 6.00, 0.80, "inf"),
    ("ft_comp_rem_un_b", "CompanyRemoveUnownedBasePenalty", 0.25, 0.00, 4.00, 0.50, "inf"),
    ("ft_comp_rem_opp_b", "CompanyRemoveOppBaseScale", 0.50, 0.00, 1.40, 0.20, "inf"),
    ("ft_comp_rep_ret_b", "CompanyReplaceSelfOwnedRetentionBonus", 1.00, 0.00, 6.00, 0.80, "inf"),
    ("ft_comp_rep_tmp_s", "CompanyReplaceOppTempoScale", 0.60, 0.00, 1.40, 0.20, "inf"),

    # --- P. 入场落点优先级：拓扑、顺位、已入场城市(顺位/企业家/企业)、在场企业、自选企业、城市样式、初始设施供应区与企业家驱动 (29 维) ---
    ("ft_ent_loc_rz_d", "EntranceRedDistWeight", 4.50, 0.00, 14.00, 1.50, "all"),
    ("ft_ent_loc_fwd_e", "EntranceForwardExitWeight", 2.20, 0.00, 8.00, 0.80, "all"),
    ("ft_ent_loc_yel_a", "EntranceYellowAdjWeight", 1.40, -3.00, 7.00, 0.70, "all"),
    ("ft_ent_loc_hub_w", "EntranceHubDegreeWeight", 0.80, -6.00, 8.00, 1.00, "all"),
    ("ft_ent_loc_sreg_p", "EntranceSameRegionRivalPenalty", 5.50, -4.00, 16.00, 1.80, "all"),
    ("ft_ent_loc_adjr_p", "EntranceAdjRivalPenalty", 2.20, -4.00, 10.00, 1.00, "all"),
    ("ft_ent_loc_shre_p", "EntranceSharedExitRivalPenalty", 2.00, -3.00, 10.00, 1.00, "all"),
    ("ft_ent_loc_2hop_p", "EntranceTwoHopRivalPenalty", 0.75, -2.00, 5.00, 0.55, "all"),
    ("ft_ent_loc_rv_ord", "EntranceRivalOrderThreatScale", 0.45, -0.50, 2.00, 0.25, "all"),
    ("ft_ent_loc_ord_rz", "EntranceOrderRedBiasSlope", 2.50, -8.00, 12.00, 1.40, "all"),
    ("ft_ent_loc_ord_hb", "EntranceOrderHubBiasSlope", 1.20, -8.00, 10.00, 1.20, "all"),
    ("ft_ent_loc_ord_av", "EntranceOrderAvoidRivalSlope", 1.50, -6.00, 10.00, 1.00, "all"),
    ("ft_ent_loc_erz_s", "EntranceEntRouteBiasScale", 0.25, -0.50, 1.50, 0.22, "ent"),
    ("ft_ent_loc_tr_s", "EntranceTableEntRedScale", 0.35, -1.00, 1.50, 0.25, "ent"),
    ("ft_ent_loc_tc_s", "EntranceTableEntCrowdScale", 0.30, -1.00, 1.50, 0.25, "ent"),
    ("ft_ent_loc_rv_ent", "EntranceRivalEntThreatScale", 0.15, -0.80, 1.00, 0.15, "ent"),
    ("ft_ent_loc_sty_rz", "EntranceTableStyleRedScale", 0.25, -1.00, 1.50, 0.20, "ent"),
    ("ft_ent_loc_sty_flk", "EntranceTableStyleFlankScale", 0.25, -1.00, 1.50, 0.20, "ent"),
    ("ft_ent_sty_req_flk", "EntranceStyleReqFlankWeight", 0.80, -6.00, 6.00, 1.00, "all"),
    ("ft_ent_fac_aff_rz", "EntranceFacAffordRedWeight", 0.00, -8.00, 8.00, 1.20, "all"),
    ("ft_ent_fac_aff_flk", "EntranceFacAffordFlankWeight", 1.20, -8.00, 8.00, 1.20, "all"),
    ("ft_ent_fac_syn_rz", "EntranceFacStyleSynRedWeight", -0.60, -8.00, 8.00, 1.20, "all"),
    ("ft_ent_fac_syn_flk", "EntranceFacStyleSynFlankWeight", 1.50, -8.00, 8.00, 1.20, "all"),
    ("ft_ent_fac_ent_rz", "EntranceFacEntryRedWeight", 0.80, -8.00, 8.00, 1.20, "all"),
    ("ft_ent_fac_bas_yl", "EntranceFacBasicDemandYellowWeight", 1.20, -8.00, 8.00, 1.20, "all"),
    ("ft_ep_ent_rz_s", "EntrepreneurEntranceRedRushScale", 1.00, 0.00, 2.50, 0.30, "ep"),
    ("ft_ep_ent_flk_s", "EntrepreneurEntranceFlankScale", 1.00, 0.00, 2.50, 0.30, "ep"),
    ("ft_ep_rv_cor_s", "EntranceRivalEpCorridorScale", 0.15, -0.80, 1.00, 0.15, "ep"),
    ("ft_ep_rv_nbr_s", "EntranceRivalEpNeighborScale", 0.20, -0.80, 1.20, 0.15, "ep"),
    # --- Q. 特殊计分规则牵引、无出口金券饱和、主动企业升级加速与采集过路费离散预算表 (7 维) ---
    ("ft_cust_end_slope", "CustomEndgameBlendSlope", 0.22, 0.00, 0.50, 0.08, "all"),
    ("ft_cust_end_cap", "CustomEndgameBlendCap", 0.80, 0.10, 1.00, 0.12, "all"),
    ("ft_no_out_gold_sat", "NoOutletGoldSaturationScale", 0.62, 0.25, 1.25, 0.12, "all"),
    ("ft_ent_imm_accel_w", "EnterpriseImmediateAccelTempoWeight", 0.38, 0.00, 1.00, 0.10, "ent"),
    ("ft_harv_toll_pot_w", "HarvestTollPotentialWeight", 0.60, 0.00, 1.50, 0.15, "all"),
    ("ft_harv_toll_ramp", "HarvestTollCliffRampRatio", 0.15, 0.00, 0.65, 0.10, "all"),
    ("ft_harv_toll_next_d", "HarvestTollNextRoundDiscount", 0.45, 0.00, 1.00, 0.12, "all"),
    # --- R. A 类高价值参数扩展：第 2/4/5/6 组 (37 维) ---
    ("ft_rt_own_sav_s", "RouteOwnActiveSavingScale", 1.35, 0.30, 3.00, 0.28, "all"),
    ("ft_rt_multi_mine_b", "RouteMultiMineSavingBoost", 1.15, 1.00, 2.00, 0.14, "all"),
    ("ft_rt_deny_opp_f", "RouteDenyOppTollFactor", 0.50, 0.00, 1.80, 0.22, "all"),
    ("ft_rt_opp_toll_s", "RouteOppActiveTollScale", 1.05, 0.20, 2.80, 0.26, "all"),
    ("ft_rt_share_bias", "RouteSharedOwnerDenomBias", 2.00, 1.00, 5.00, 0.45, "all"),
    ("ft_rt_mhop_cert", "RouteMultiHopTollCertainty", 0.65, 0.15, 1.00, 0.12, "all"),
    ("ft_rt_spec_self_s", "RouteSpecSelfTrafficScale", 0.28, 0.00, 1.00, 0.12, "all"),
    ("ft_rt_spec_oppf_s", "RouteSpecOppForwardScale", 0.38, 0.00, 1.20, 0.14, "all"),
    ("ft_rt_spec_opps_s", "RouteSpecOppSideScale", 0.18, 0.00, 0.80, 0.10, "all"),
    ("ft_loc_free_rt_b", "LocationFreeRouteHarvestBonus", 1.15, 1.00, 1.60, 0.08, "all"),
    ("ft_loc_toll_disc", "LocationEstTollCostDiscount", 0.55, 0.10, 1.20, 0.14, "all"),
    ("ft_ent_ord_s2_cap", "EnterpriseEarlyOrderStep2Cap", 5.00, 0.00, 12.00, 1.40, "ent"),
    ("ft_ent_ord_s2_r", "EnterpriseEarlyOrderStep2Ratio", 0.57, 0.00, 1.20, 0.16, "ent"),
    ("ft_ent_gen_upg_b", "EnterpriseEarlyGenericUpgradeBonus", 4.00, 0.00, 12.00, 1.40, "ent"),
    ("ft_ent_hnd_acc_b", "EnterpriseHandSpecialAccelBonus", 7.00, 0.00, 16.00, 1.80, "ent"),
    ("ft_ent_bud_1face", "EnterpriseBudgetSingleFaceProb", 0.72, 0.25, 1.00, 0.10, "ent"),
    ("ft_ent_bud_pers", "EnterpriseBudgetPersistUpgFactor", 0.60, 0.10, 1.20, 0.14, "ent"),
    ("ft_ent_bud_sty", "EnterpriseBudgetStyleUpgFactor", 0.85, 0.20, 1.20, 0.14, "ent"),
    ("ft_ent_bud_strig", "EnterpriseBudgetSpecialTrigFactor", 0.45, 0.05, 1.20, 0.14, "ent"),
    ("ft_liq_early_slp", "LiquidationEarlyRoundSlope", 0.35, 0.05, 0.80, 0.10, "all"),
    ("ft_liq_out_thr", "LiquidationOutletBasicThreshold", 12.00, 4.00, 24.00, 2.50, "all"),
    ("ft_liq_no_thr", "LiquidationNoOutletBasicThreshold", 20.00, 8.00, 36.00, 3.20, "all"),
    ("ft_liq_rem_pres", "LiquidationEndgameRemainderPressure", 0.55, 0.05, 1.00, 0.12, "all"),
    ("ft_bld_gres_out", "BuildGoldReserveWithOutlet", 24.00, 10.00, 38.00, 3.20, "all"),
    ("ft_bld_gres_no", "BuildGoldReserveNoOutlet", 14.00, 4.00, 26.00, 2.60, "all"),
    ("ft_bld_esurp_cap", "BuildEarlySurplusGoldRatioCap", 0.50, 0.05, 1.00, 0.12, "all"),
    ("ft_fin_2u_thr", "Finite2UseSaveNetThreshold", 18.00, 6.00, 32.00, 3.00, "ent"),
    ("ft_fin_1u_thr", "Finite1UseSaveNetThreshold", 22.00, 8.00, 38.00, 3.50, "ent"),
    ("ft_disp_t_early", "DispatchTimeCurveEarlyScale", 1.50, 0.60, 2.50, 0.24, "inf"),
    ("ft_disp_t_r7", "DispatchTimeCurveR7Scale", 0.45, 0.10, 1.20, 0.14, "inf"),
    ("ft_ent_aff_den", "EntranceFacAffordNormDenom", 24.00, 12.00, 40.00, 3.50, "all"),
    ("ft_ent_fsyn_m", "EntranceFacStyleSynMult", 2.00, 0.50, 4.00, 0.40, "all"),
    ("ft_ent_st_rz_w", "EntranceStyleRouteToRedWeight", 0.25, 0.00, 1.00, 0.12, "ent"),
    ("ft_ent_st_flk_w", "EntranceStyleTempoToFlankWeight", 0.15, 0.00, 1.00, 0.12, "ent"),
    ("ft_ent_flk_thr", "EntranceFlankToNeighborThreat", 0.25, 0.00, 1.00, 0.12, "all"),
    ("ft_ent_pri_w", "EnterprisePrimaryBlendWeight", 0.65, 0.35, 0.90, 0.08, "ent"),
    ("ft_ent_lg_r4", "EnterpriseLateGoldR4LeadIn", 0.50, 0.00, 1.00, 0.14, "ent"),
]


# ==============================================================================
# 1. 全量高维可配置参数目录（按模式自动裁剪）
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
    ("ft_reg_abandon",       2.4113, 0.80,  8.00, 0.85, "all"),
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

    # --- E6. 主行动机会成本、边际亏动倍率、租期配对与交互关系账本 (7 维) ---
    ("ft_main_opp_base",     4.00,   0.00, 12.00, 1.40, "all"),
    ("ft_lost_act_mult",     1.08,   0.85,  1.50, 0.10, "all"),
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
    ("ft_ent_neu_mult",      0.95,   0.50,  2.20, 0.20, "ent"),
    ("ft_ent_prog_scale",    0.70,   0.10,  1.60, 0.18, "ent"),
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
    ("ft_ent_empty_lv1_b",   4.50,   0.00,  8.00, 1.50, "ent"),
    ("ft_ent_budg_scale",    1.00,   0.45,  1.65, 0.18, "ent"),
    ("ft_ent_opp_spill",     0.18,   0.00,  0.50, 0.08, "ent"),
    ("ft_ent_early_ord",     0.14,   0.00,  0.40, 0.06, "ent"),
    ("ft_ent_disp_scale",    1.00,   0.40,  1.80, 0.22, "ent"),

    # --- E8. 全量抽取扩展 TacticalFormulaParams (204 维) ---
    *[(k, n, lo, hi, s, sc) for k, _, n, lo, hi, s, sc in EXTRA_FORMULA_SPECS],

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
    if mode == "entrepreneur":
        allowed.add("ep")
    return [(k, n, lo, hi, s) for k, n, lo, hi, s, sc in HIGH_DIM_SPECS if sc in allowed]


def u_to_vec(u: list[float], specs: list[tuple[str, float, float, float, float]]) -> dict[str, float]:
    out: dict[str, float] = {}
    for idx, (k, neutral, lo, hi, sigma) in enumerate(specs):
        raw = neutral + u[idx] * sigma
        clamped = max(lo, min(hi, raw))
        rounded = round(clamped, 4)
        out[k] = rounded if (lo <= rounded <= hi) else clamped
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
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=indent, allow_nan=False), encoding="utf-8")
    os.replace(tmp, path)


def build_strategic_blocks(specs: list[tuple[str, float, float, float, float]]) -> dict[str, list[int]]:
    """将高维参数空间划分为高内聚功能模块，支持大胆模块跳变（Macro-Block Jump）与精英块交叉（Block Crossover）。"""
    blocks: dict[str, list[int]] = {
        "ent_overlays_pairs": [],
        "style_overlays_board": [],
        "economy_gold_outlet": [],
        "route_spatial_map": [],
        "enterprise_tempo_curves": [],
    }
    for idx, (k, *_) in enumerate(specs):
        if k.startswith("eo_") or k.startswith("epair_") or k.startswith("ft_t1_") or k.startswith("ft_ent_") or k.startswith("ft_comp_ct_") or k in (
            "ft_ar1_nospec", "ft_ar1_hispec", "ft_ar1_anyspec", "ft_dmp_ent_nxt", "ft_dmp_ent_actc",
        ):
            blocks["ent_overlays_pairs"].append(idx)
        elif k.startswith("so_") or k.startswith("ft_sty_") or any(k.startswith(p) for p in (
            "ft_bld_", "ft_ov_", "ft_fin_", "ft_msty_", "ft_sup_", "ft_wild_", "wild_",
        )) or k in (
            "style_cell_penalty", "ft_prim_sty_act_b", "ft_fac_vp_slot_b", "ft_zero_vp_scar_p",
            "rz_style_gap", "rz_build_prog", "cp_style_gap", "cp_build_prog", "ft_dmp_sty_actc",
        ) or k.startswith("eff_build_"):
            blocks["style_overlays_board"].append(idx)
        elif any(k.startswith(p) for p in (
            "gold_", "ori_", "shard_", "iron_", "pure_", "ft_sale_", "ft_dmp_", "ft_gold_", "ft_liq_", "ft_sconv_", "ft_exg_",
        )) or k in (
            "reservation_scale", "liquidation_scale", "score_conv_scale",
            "ft_resv_breach_p", "ft_res_disc_val", "ft_gold_liq_bld_s", "ft_gold_outlet_cost_r",
            "ft_ar1_cons_w",
        ):
            blocks["economy_gold_outlet"].append(idx)
        elif any(k.startswith(p) for p in (
            "rz_", "cp_", "ft_reg_", "ft_rz_", "ft_out_", "ft_harv_", "ft_exp_", "ft_exppath_", "ft_unrev_",
            "ft_cdest_", "ft_cdep_", "ft_twohop_", "ft_rt_", "ft_slot_", "ft_mv_", "ft_rep_", "ft_rem_",
            "ft_loc_", "ft_dup_", "ft_sh_", "ft_mpull_", "ft_unb_", "ft_rs_", "ft_tmp_", "ft_cmv_", "ft_pin_", "ft_opp_",
            "ft_comp_",
            "eff_place_", "eff_remove_", "eff_replace_", "eff_move_inf_", "eff_city_move_", "eff_harvest_",
        )) or k in ("route_rz_bias",):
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
            # 聚光灯重尾方向：从当前模式实际启用的企业/城市样式中随机抽 2 家企业 + 3 张城市样式做 2.2x 大步翻转实验
            spec_key_set = set(spec_keys)
            active_ent_pfxs = [pfx for _, pfx, _ in OFFICIAL_ENTERPRISE_KEYS if f"{pfx}_draft" in spec_key_set]
            active_sty_pfxs = [spfx for _, spfx, _ in OFFICIAL_CITY_STYLE_KEYS if f"{spfx}_plan" in spec_key_set]
            chosen_ents = rng.sample(active_ent_pfxs, k=min(2, len(active_ent_pfxs))) if active_ent_pfxs else []
            chosen_stys = rng.sample(active_sty_pfxs, k=min(3, len(active_sty_pfxs))) if active_sty_pfxs else []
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
        "ActionOpportunityCostScale": float(vec["rz_opp_cost"]),
        "RedZoneApproachPotential": float(vec["rz_approach"]),
        "RedZoneEntryBonus": float(vec["rz_entry"]),
        "CityMoveBaseBonus": float(vec["rz_move_base"]),
        "UnrevealedCityMoveEventScale": float(vec["rz_unrev_scale"]),
        "HarvestSpatialScale": float(vec["rz_harvest_scale"]),
        "RegionControlScale": float(vec["rz_region_scale"]),
        "CityStyleGapScale": float(vec["rz_style_gap"]),
        "BuildFacilityBoardProgressBonus": float(vec["rz_build_prog"]),
        "SpecialActionScale": float(vec["rz_special_scale"]),
    }
    cp_ov = {
        "ActionOpportunityCostScale": float(vec["cp_opp_cost"]),
        "RedZoneApproachPotential": float(vec["cp_approach"]),
        "RedZoneEntryBonus": float(vec["cp_entry"]),
        "CityMoveBaseBonus": float(vec["cp_move_base"]),
        "UnrevealedCityMoveEventScale": float(vec["cp_unrev_scale"]),
        "HarvestSpatialScale": float(vec["cp_harvest_scale"]),
        "RegionControlScale": float(vec["cp_region_scale"]),
        "CityStyleGapScale": float(vec["cp_style_gap"]),
        "BuildFacilityBoardProgressBonus": float(vec["cp_build_prog"]),
        "SpecialActionScale": float(vec["cp_special_scale"]),
    }
    formula_tuning = {
        "OpponentHarmWeight": float(vec["ft_opp_harm"]),
        "RegionEarlyWeight": float(vec["ft_reg_early_w"]),
        "RegionAbandonDeficit": float(vec["ft_reg_abandon"]),
        "RegionSafeLead": float(vec["ft_reg_safe_lead"]),
        "RegionRoundExponent": float(vec["ft_reg_round_exp"]),
        "RegionLeadScaleBase": float(vec["ft_reg_lead_base"]),
        "RegionLeadScaleDecay": float(vec["ft_reg_lead_decay"]),
        "RegionWinTieBaseProb": float(vec["ft_reg_wintie_base"]),
        "RegionWinTieDecay": float(vec["ft_reg_wintie_decay"]),
        "RegionTieProbBase": float(vec["ft_reg_tie_base"]),
        "RegionTieProbDecay": float(vec["ft_reg_tie_decay"]),
        "RegionDeficitProbBase": float(vec["ft_reg_def_base"]),
        "RegionDeficitExponent": float(vec["ft_reg_def_exp"]),
        "RedZoneLocationHarvestMult": float(vec["ft_rz_loc_mult"]),
        "OuterZoneLocationHarvestMult": float(vec["ft_out_loc_mult"]),
        "HarvestBaseOffset": float(vec["ft_harv_offset"]),
        "HarvestPerRoundSlope": float(vec["ft_harv_slope"]),
        "HarvestHorizonCap": float(vec["ft_harv_cap"]),
        "HarvestSlotScale": float(vec["ft_harv_slot_scale"]),
        "ExploreFutureYieldScale": float(vec["ft_exp_yield_scale"]),
        "UnrevealedRedExpectedUnits": float(vec["ft_unrev_red_u"]),
        "UnrevealedYellowExpectedUnits": float(vec["ft_unrev_yel_u"]),
        "UnrevealedGreenExpectedUnits": float(vec["ft_unrev_grn_u"]),
        "CityDestSelfWeight": float(vec["ft_cdest_self_w"]),
        "CityDestAdjWeight": float(vec["ft_cdest_adj_w"]),
        "CityDestHorizonOffset": float(vec["ft_cdest_h_off"]),
        "CityDestHorizonSlope": float(vec["ft_cdest_h_slope"]),
        "CityDestHorizonCap": float(vec["ft_cdest_h_cap"]),
        "CityDepartureRetentionRatio": float(vec["ft_cdep_retain"]),
        "RedApproachRampR1": float(vec["ft_rz_app_r1"]),
        "RedApproachRampR2": float(vec["ft_rz_app_r2"]),
        "RedApproachRampR3": float(vec["ft_rz_app_r3"]),
        "RedEntryRampR4": float(vec["ft_rz_ent_r4"]),
        "RedEntryRampR5": float(vec["ft_rz_ent_r5"]),
        "RedEntryRampR6": float(vec["ft_rz_ent_r6"]),
        "RedEntryInnerUnrevealedRatio": float(vec["ft_rz_ent_inner"]),
        "TwoHopSecondMoveDiscount": float(vec["ft_twohop_disc"]),
        "RouteOwnCityTrafficWeight": float(vec["ft_rt_own_w"]),
        "RouteOppCityTrafficWeight": float(vec["ft_rt_opp_w"]),
        "RouteHorizonOffset": float(vec["ft_rt_h_off"]),
        "RouteHorizonSlope": float(vec["ft_rt_h_slope"]),
        "RouteHorizonCap": float(vec["ft_rt_h_cap"]),
        "SlotOwnCityFootPenalty": float(vec["ft_slot_city_pen"]),
        "SlotDuplicateOwnPenalty": float(vec["ft_slot_dup_pen"]),
        "MoveOwnFromHarvestLossRatio": float(vec["ft_mv_own_loss"]),
        "MoveOppHarvestSwingScale": float(vec["ft_mv_opp_swing"]),
        "ReplaceOwnSlotPenalty": float(vec["ft_rep_own_pen"]),
        "ReplaceOppHarvestBonusRatio": float(vec["ft_rep_opp_harv"]),
        "ReplaceTempoFlatBonus": float(vec["ft_rep_flat_b"]),
        "RemoveOwnHarvestLossRatio": float(vec["ft_rem_own_hloss"]),
        "RemoveOwnBasePenalty": float(vec["ft_rem_own_base_p"]),
        "RemoveOwnDuplicatePenalty": float(vec["ft_rem_own_dup_p"]),
        "RemoveOppBaseBonus": float(vec["ft_rem_opp_base_b"]),
        "RemoveOppLocResourceScale": float(vec["ft_rem_opp_loc_s"]),
        "RemoveOppRouteScale": float(vec["ft_rem_opp_rt_s"]),
        "StyleGapBaseUnit": float(vec["ft_sty_gap_unit"]),
        "StylePrimaryDirectionMult": float(vec["ft_sty_prim_mult"]),
        "StyleScoreTiltBase": float(vec["ft_sty_tilt_base"]),
        "StyleScoreTiltSlope": float(vec["ft_sty_tilt_slope"]),
        "StyleImmediateScoreMult": float(vec["ft_sty_imm_mult"]),
        "StyleImmediateFlatBonus": float(vec["ft_sty_imm_flat"]),
        "StyleMultiDeclareMult": float(vec["ft_sty_multi_mult"]),
        "StyleReservedSlotImproveBonus": float(vec["ft_sty_resv_imp"]),
        "StyleReservedSlotProtectPenalty": float(vec["ft_sty_resv_prot"]),
        "PrimaryStyleActionBonus": float(vec["ft_prim_sty_act_b"]),
        "MainActionOpportunityBaseCost": float(vec["ft_main_opp_base"]),
        "LostActionValueMultiplier": float(vec["ft_lost_act_mult"]),
        "DelayedRemoveRentalBonusEarly": float(vec["ft_rent_early"]),
        "DelayedRemoveRentalBonusLate": float(vec["ft_rent_late"]),
        "RelationLambda": float(vec["ft_rel_lambda"]),
        "RelationHalfScale": float(vec["ft_rel_half"]),
        "RelationClampLimit": float(vec["ft_rel_clamp"]),
        "SaleLiqWithOutletRate": float(vec["ft_sale_out_rate"]),
        "SaleLiqWithOutletCap": float(vec["ft_sale_out_cap"]),
        "SaleLiqNoOutletRate": float(vec["ft_sale_no_rate"]),
        "SaleLiqNoOutletCap": float(vec["ft_sale_no_cap"]),
        "ReservationBreachUnitPenalty": float(vec["ft_resv_breach_p"]),
        "SalePreviewSpreadScale": float(vec["ft_sale_prev_sp"]),
        "SalePreviewRemainderUnitBonus": float(vec["ft_sale_prev_rem"]),
        "ResourceDiscountUnitValue": float(vec["ft_res_disc_val"]),
        "SharedCompanyInfluencePlaceRatio": float(vec["ft_shared_inf_r"]),
        "EnterpriseFutureTriggerSlope": float(vec.get("ft_ent_fut_slope", 0.34)),
        "EnterpriseStep2Discount": float(vec.get("ft_ent_step2_d", 0.42)),
        "EnterpriseStep3Discount": float(vec.get("ft_ent_step3_d", 0.26)),
        "EnterpriseProgressionNeutralMult": float(vec.get("ft_ent_neu_mult", 0.95)),
        "EnterpriseProgressionDeltaScale": float(vec.get("ft_ent_prog_scale", 0.70)),
        "T1EnterpriseTrackScoreScale": float(vec.get("ft_t1_track_scale", 0.55)),
        "T1InitialLevel1Weight": float(vec.get("ft_t1_lv1_w", 1.25)),
        "T1EarlyAcceleratorBonus": float(vec.get("ft_t1_accel_b", 4.00)),
        "T1BuildOrActionSpecialBonus": float(vec.get("ft_t1_act_spec_b", 4.50)),
        "T1ResourceEconomyBonus": float(vec.get("ft_t1_reseco_b", 3.00)),
        "T1ScoreOutletBonus": float(vec.get("ft_t1_outlet_b", 3.50)),
        "T1DefenseOrInfluenceBonus": float(vec.get("ft_t1_definf_b", 2.50)),
        "T1SharedPoolPreference": float(vec.get("ft_t1_shared_p", 1.50)),
        "T1MultiKeepComplementaryBonus": float(vec.get("ft_t1_multikeep_b", 4.00)),
        "DispatchReturnBasicCardBonus": float(vec.get("ft_disp_ret_basic", 8.0)),
        "FacilityDirectVpSlotBonus": float(vec.get("ft_fac_vp_slot_b", 4.50)),
        "ZeroVpSlotScarcityPenalty": float(vec.get("ft_zero_vp_scar_p", 5.50)),
        "ExcessGoldBuildLiquidationScale": float(vec.get("ft_gold_liq_bld_s", 1.00)),
        "GoldToScoreOutletCostRatio": float(vec.get("ft_gold_outlet_cost_r", 0.62)),
        "EnterpriseEmptyLv1LookaheadBoost": float(vec.get("ft_ent_empty_lv1_b", 4.50)),
        "EnterpriseUpgradeBudgetScale": float(vec.get("ft_ent_budg_scale", 1.00)),
        "EnterpriseOppSpilloverRate": float(vec.get("ft_ent_opp_spill", 0.18)),
        "EnterpriseEarlySpecialOrderWeight": float(vec.get("ft_ent_early_ord", 0.14)),
        "EnterpriseExtraDispatchScale": float(vec.get("ft_ent_disp_scale", 1.00)),
    }
    for _vk, _jf, _neut, *_ in EXTRA_FORMULA_SPECS:
        formula_tuning[_jf] = float(vec.get(_vk, _neut))
    strat_tuning = {
        "RouteStanceRedZoneBias": float(vec["route_rz_bias"]),
        "StyleCellPenalty": float(vec["style_cell_penalty"]),
        "WildcardStyleCellPenalty": float(vec.get("wild_style_penalty", 4.2)),
        "WildcardHighStyleBonus": float(vec.get("wild_high_style_b", 4.0)),
        "WildcardBuildBonusEarly": float(vec.get("wild_build_early", 9.0)),
        "WildcardBuildBonusLate": float(vec.get("wild_build_late", 5.0)),
        "WildcardRetireSlotBonus": float(vec.get("wild_retire_bonus", 4.0)),
        "DispatchExpectedUsesScale": float(vec.get("dispatch_uses_scale", 1.0)),
        "ReservationWeightScale": float(vec["reservation_scale"]),
        "LiquidationPressureScale": float(vec["liquidation_scale"]),
        "ScoreConversionScale": float(vec["score_conv_scale"]),
        "EnterpriseCoopBonusScale": float(vec.get("ent_coop_scale", 1.0)),
        "RemoveOwnSynergyScale": float(vec["remove_own_syn_scale"]),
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
        "Ar1CharacterHoldThresholdScale": float(vec["ar1_hold_scale"]),
        "RedZoneOverlay": rz_ov,
        "CampOverlay": cp_ov,
        "StrategicTuning": strat_tuning,
        "FormulaTuning": formula_tuning,
    }

    if any(f"{pfx}_draft" in vec for _, pfx, _ in OFFICIAL_ENTERPRISE_KEYS):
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
                "EntranceRedRushBias": 0.0,
                "EntranceFlankAloneBias": 0.0,
            }
        }
        for ent_id, pfx, _ in OFFICIAL_ENTERPRISE_KEYS:
            if f"{pfx}_draft" not in vec:
                continue
            ent_strat_profiles[ent_id] = {
                "EnterpriseId": ent_id,
                "DraftPreferenceBias": float(vec[f"{pfx}_draft"]),
                "UpgradeFocusBias": float(vec[f"{pfx}_upg"]),
                "SpecialPriorityMult": float(vec[f"{pfx}_spec_m"]),
                "LateGoldCurveDelta": float(vec[f"{pfx}_lgold"]),
                "BasicResourceCurveDelta": float(vec[f"{pfx}_bres"]),
                "FacilityBuildDriveDelta": float(vec[f"{pfx}_fbld"]),
                "RouteRedZoneBiasDelta": float(vec[f"{pfx}_rz"]),
                "SaleAggressionMult": float(vec[f"{pfx}_sale_m"]),
                "EntranceRedRushBias": float(vec.get(f"{pfx}_ent_rz", 0.0)),
                "EntranceFlankAloneBias": float(vec.get(f"{pfx}_ent_flk", 0.0)),
            }
        pair_synergies: dict[str, float] = {}
        for i in range(len(OFFICIAL_ENTERPRISE_KEYS)):
            for j in range(i + 1, len(OFFICIAL_ENTERPRISE_KEYS)):
                id_a, p1, _ = OFFICIAL_ENTERPRISE_KEYS[i]
                id_b, p2, _ = OFFICIAL_ENTERPRISE_KEYS[j]
                vk = f"epair_{p1[3:]}_{p2[3:]}"
                if vk not in vec:
                    continue
                pk = f"{id_a}|{id_b}" if id_a < id_b else f"{id_b}|{id_a}"
                pair_synergies[pk] = float(vec[vk])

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
        for sty_id, spfx, _ in OFFICIAL_CITY_STYLE_KEYS:
            if f"{spfx}_plan" not in vec:
                continue
            style_strat_profiles[sty_id] = {
                "CityStyleId": sty_id,
                "TargetPlanPriorityBias": float(vec[f"{spfx}_plan"]),
                "DeclarationUrgencyMult": float(vec[f"{spfx}_decl_m"]),
                "SpecialActionPriorityMult": float(vec[f"{spfx}_act_m"]),
                "BoardBuildTempoDelta": float(vec[f"{spfx}_tempo"]),
                "RouteRedZoneBiasDelta": float(vec[f"{spfx}_rz"]),
                "EntranceRedRushBias": float(vec.get(f"{spfx}_ent_rz", 0.0)),
                "EntranceFlankAloneBias": float(vec.get(f"{spfx}_ent_flk", 0.0)),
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
        ("LostActionValueMultiplier", "ft_lost_act_mult"),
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
        ("EnterpriseUpgradeBudgetScale", "ft_ent_budg_scale"),
        ("EnterpriseOppSpilloverRate", "ft_ent_opp_spill"),
        ("EnterpriseEarlySpecialOrderWeight", "ft_ent_early_ord"),
        ("EnterpriseExtraDispatchScale", "ft_ent_disp_scale"),
    ]
    ft_pairs.extend((_jf, _vk) for _vk, _jf, *_ in EXTRA_FORMULA_SPECS)
    for json_k, vec_k in ft_pairs:
        if json_k in ft and vec_k in vec:
            vec[vec_k] = float(ft[json_k])

    esp = env_prof.get("EnterpriseStrategyProfiles") or {}
    for ent_id, pfx, _ in OFFICIAL_ENTERPRISE_KEYS:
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
            ("EntranceRedRushBias", f"{pfx}_ent_rz"),
            ("EntranceFlankAloneBias", f"{pfx}_ent_flk"),
        ]:
            if jk in eov and sk in vec:
                vec[sk] = float(eov[jk])

    epsyn = env_prof.get("EnterprisePairSynergies") or {}
    for i in range(len(OFFICIAL_ENTERPRISE_KEYS)):
        for j in range(i + 1, len(OFFICIAL_ENTERPRISE_KEYS)):
            id_a, p1, _ = OFFICIAL_ENTERPRISE_KEYS[i]
            id_b, p2, _ = OFFICIAL_ENTERPRISE_KEYS[j]
            pk = f"{id_a}|{id_b}" if id_a < id_b else f"{id_b}|{id_a}"
            vk = f"epair_{p1[3:]}_{p2[3:]}"
            if pk in epsyn and vk in vec:
                vec[vk] = float(epsyn[pk])

    csp = env_prof.get("CityStyleStrategyProfiles") or {}
    for sty_id, spfx, _ in OFFICIAL_CITY_STYLE_KEYS:
        sov = csp.get(sty_id) or {}
        for jk, sk in [
            ("TargetPlanPriorityBias", f"{spfx}_plan"),
            ("DeclarationUrgencyMult", f"{spfx}_decl_m"),
            ("SpecialActionPriorityMult", f"{spfx}_act_m"),
            ("BoardBuildTempoDelta", f"{spfx}_tempo"),
            ("RouteRedZoneBiasDelta", f"{spfx}_rz"),
            ("EntranceRedRushBias", f"{spfx}_ent_rz"),
            ("EntranceFlankAloneBias", f"{spfx}_ent_flk"),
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


_INT32_MIN = -(1 << 31)
_INT32_MAX = (1 << 31) - 1
_RT_SEAT_MIN = 3 * _INT32_MIN
_RT_SEAT_MAX = 3 * _INT32_MAX
_INT64_MIN = -(1 << 63)
_INT64_MAX = (1 << 63) - 1
_FIXED_4P_BASELINE_WIN_SHARE = 0.25


def _strict_int(val: Any) -> int | None:
    """严格无损整数解析：仅接受原生 int（排除 bool、float 截断、字符串及非有限值）。"""
    if isinstance(val, bool) or not isinstance(val, int):
        return None
    return val


def _strict_int32(val: Any, min_val: int = _INT32_MIN, max_val: int = _INT32_MAX) -> int | None:
    """严格 C# int32 整数契约解析：拒绝 bool、非 int 及越界大整数（防止汇总除法/差值溢出）。"""
    iv = _strict_int(val)
    if iv is None or iv < min_val or iv > max_val:
        return None
    return iv


def _strict_finite_float(val: Any) -> float | None:
    """严格有限数值解析：拒绝 bool、None、字符串、NaN、Inf 与溢出大整数。"""
    if isinstance(val, bool) or not isinstance(val, (int, float)):
        return None
    try:
        fv = float(val)
    except (TypeError, ValueError, OverflowError):
        return None
    return fv if math.isfinite(fv) else None


def _strict_unit_float(val: Any) -> float | None:
    """严格闭区间 [0, 1] 概率/胜利份额/完成率数值解析。"""
    fv = _strict_finite_float(val)
    if fv is None or fv < 0.0 or fv > 1.0:
        return None
    return fv


def _finite_or_neginf(val: Any) -> float:
    """排序键辅助：显式区分合法 0.0 与缺失/非法值，杜绝 `0.0 or -inf` 误判。"""
    fv = _strict_finite_float(val)
    return fv if fv is not None else float("-inf")


def _strict_json_object_pairs_hook(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    """严格 JSON 对象解码钩子：拒绝任意层级的重名键，杜绝后续同名键覆盖先前失败/异常字段。"""
    obj: dict[str, Any] = {}
    for k, v in pairs:
        if k in obj:
            raise ValueError(f"duplicate_json_key:{k}")
        obj[k] = v
    return obj


def _reject_json_constant(val: str) -> Any:
    """拒绝非标准 JSON 常量 NaN / Infinity / -Infinity。"""
    raise ValueError(f"invalid_json_constant:{val}")


def _strict_json_loads(raw_text: str) -> Any:
    return json.loads(
        raw_text,
        object_pairs_hook=_strict_json_object_pairs_hook,
        parse_constant=_reject_json_constant,
    )


def _get_metric_raw_or_rounded(doc: dict[str, Any], raw_key: str, rounded_key: str) -> Any:
    """优先读取高精度 _raw 键；若 _raw 键显式存在但值非法，严禁静默回退到舍入键。"""
    if not isinstance(doc, dict):
        return None
    if raw_key in doc:
        return doc[raw_key]
    return doc.get(rounded_key)


def _float_matches_exact_ratio(reported: float, num: int, denom: int) -> bool:
    """M20-03: 校验浮点原始均分/份额/净差与精确整数商 num / denom 一致。
    严禁使用随数值线性放大的 1e-12 * abs(val) 容差；仅允许至多 4 ULP 且绝不超过 0.25 / denom，
    保证任意两个不同整数分子在合法 int32 全域内绝不可混淆。
    """
    if denom <= 0 or not math.isfinite(reported):
        return False
    exact = num / float(denom)
    if not math.isfinite(exact):
        return False
    if reported == exact:
        return True
    ulp_bound = 4.0 * math.ulp(exact)
    half_grid = 0.25 / float(denom)
    return abs(reported - exact) <= min(ulp_bound, half_grid)


def _float_matches_rounded_display(disp_v: float, expected_disp: float, disp_decimals: int) -> bool:
    """M20-03: 校验展示值精确匹配生产端 round(exact, disp_decimals) 并满足小数位契约。"""
    if not math.isfinite(disp_v) or not math.isfinite(expected_disp):
        return False
    return disp_v == expected_disp and disp_v == round(disp_v, disp_decimals)


def _parse_metric_pair(
    doc: dict[str, Any],
    raw_key: str,
    disp_key: str,
    label: str,
    reasons: list[str],
    *,
    unit_bound: bool = False,
    disp_decimals: int = 2,
    required: bool = True,
    require_raw: bool = False,
) -> float | None:
    """统一校验高精度 _raw 键与展示舍入键：
    - 二者并存时必须都合法且展示值符合生产端舍入精度（绝不放行越界或自相矛盾的展示值）；
    - require_raw=True 时强制要求高精度 _raw 键存在（杜绝删掉 _raw 后降级用舍入展示值掩盖退步）；
    - 任一键显式为 None / 非有限 / 越界均记错，绝不静默回退。
    """
    if not isinstance(doc, dict):
        if required:
            reasons.append(f"{label}_{disp_key}_invalid_dict")
        return None
    parser = _strict_unit_float if unit_bound else _strict_finite_float
    has_raw = raw_key in doc
    has_disp = disp_key in doc
    if require_raw and not has_raw:
        reasons.append(f"{label}_missing_{raw_key}")
        return None
    if not has_raw and not has_disp:
        if required:
            reasons.append(f"{label}_missing_{disp_key}")
        return None
    raw_v = parser(doc[raw_key]) if has_raw else None
    disp_v = parser(doc[disp_key]) if has_disp else None
    if has_raw and raw_v is None:
        reasons.append(f"{label}_invalid_{raw_key}:{doc[raw_key]!r}")
        return None
    if has_disp and disp_v is None:
        reasons.append(f"{label}_invalid_{disp_key}:{doc[disp_key]!r}")
        return None
    if has_raw and has_disp:
        # m11-03 / M20-03: 精确对齐生产端 Python round(raw, disp_decimals)，杜绝大数相对容差与半末位反向舍入
        expected_disp = round(raw_v, disp_decimals)
        if not _float_matches_rounded_display(disp_v, expected_disp, disp_decimals):
            reasons.append(f"{label}_{disp_key}_raw_mismatch:raw={raw_v},disp={disp_v},expected={expected_disp}")
            return None
        return raw_v
    return raw_v if has_raw else disp_v


def _validate_avg_score_integer_sum(
    doc: dict[str, Any],
    raw_key: str,
    disp_key: str,
    sum_key: str,
    seat_count: int | None,
    label: str,
    reasons: list[str],
    *,
    disp_decimals: int = 2,
    required: bool = True,
    require_raw: bool = False,
    require_sum: bool = False,
    allow_sum_only: bool = False,
) -> tuple[float | None, int | None]:
    """M11-03 / m12-01 / m12-04 / m12-05 / M20-03 / m20-02: 校验均分（4S 按 4*N 席、2v2 按 2*N 席）严格来自整数总分、
    无条件校验显式整数字段类型范围、防止极大浮点反推溢出，并以 ULP+格点上界校验原始与展示值精确对齐整数来源。
    """
    has_sum = isinstance(doc, dict) and (sum_key in doc)
    explicit_sum: int | None = None
    if has_sum:
        min_sum = (_INT32_MIN * seat_count) if (seat_count is not None and seat_count > 0) else _INT64_MIN
        max_sum = (_INT32_MAX * seat_count) if (seat_count is not None and seat_count > 0) else _INT64_MAX
        s_int = _strict_int(doc[sum_key])
        if s_int is None or s_int < min_sum or s_int > max_sum:
            reasons.append(f"{label}_invalid_{sum_key}:{doc[sum_key]!r}")
            return None, None
        explicit_sum = s_int

    has_raw = isinstance(doc, dict) and (raw_key in doc)
    has_disp = isinstance(doc, dict) and (disp_key in doc)
    pair_required = required and not (allow_sum_only and has_sum and explicit_sum is not None)
    avg_v = _parse_metric_pair(
        doc, raw_key, disp_key, label, reasons,
        disp_decimals=disp_decimals, required=pair_required, require_raw=require_raw,
    )
    if avg_v is None:
        if (not has_raw and not has_disp) and has_sum and seat_count is not None and seat_count > 0 and explicit_sum is not None:
            return explicit_sum / float(seat_count), explicit_sum
        return None, None
    if seat_count is None or seat_count <= 0:
        if require_sum:
            reasons.append(f"{label}_{sum_key}_invalid_seat_count")
            return None, None
        return avg_v, None
    min_sum = _INT32_MIN * seat_count
    max_sum = _INT32_MAX * seat_count
    if has_sum:
        assert explicit_sum is not None
        exact_avg = explicit_sum / float(seat_count)
        if has_raw and not _float_matches_exact_ratio(avg_v, explicit_sum, seat_count):
            reasons.append(f"{label}_{raw_key}_sum_mismatch:reported={avg_v},sum={explicit_sum}/{seat_count}")
            return None, None
        if has_disp:
            disp_v = _strict_finite_float(doc[disp_key])
            expected_disp = round(exact_avg, disp_decimals)
            if disp_v is None or not _float_matches_rounded_display(disp_v, expected_disp, disp_decimals):
                reasons.append(f"{label}_{disp_key}_sum_mismatch:reported={doc[disp_key]!r},expected={expected_disp}")
                return None, None
        return exact_avg, explicit_sum
    if require_sum:
        reasons.append(f"{label}_missing_{sum_key}")
        return None, None
    # m12-05: 乘以席位数前先校验合法 int32 均分值域，杜绝 1e308 * seat_count 溢出抛出 OverflowError
    if avg_v < _INT32_MIN - 1.0 or avg_v > _INT32_MAX + 1.0:
        reasons.append(f"{label}_{raw_key if has_raw else disp_key}_out_of_int32_avg_range:{avg_v}")
        return None, None
    scaled = avg_v * seat_count
    if not math.isfinite(scaled):
        reasons.append(f"{label}_{raw_key if has_raw else disp_key}_scaled_overflow:{avg_v}")
        return None, None
    if has_raw:
        raw_bounds = _feasible_raw_ratio_int_interval(avg_v, seat_count, min_sum=min_sum, max_sum=max_sum)
        if raw_bounds is None:
            reasons.append(f"{label}_{raw_key}_unrealizable_integer_avg:avg={avg_v},seats={seat_count}")
            return None, None
        if has_disp:
            disp_v = _strict_finite_float(doc[disp_key])
            expected_lo = round(raw_bounds[0] / float(seat_count), disp_decimals)
            expected_hi = round(raw_bounds[1] / float(seat_count), disp_decimals)
            if disp_v is None or (
                not _float_matches_rounded_display(disp_v, expected_lo, disp_decimals)
                and not _float_matches_rounded_display(disp_v, expected_hi, disp_decimals)
            ):
                reasons.append(f"{label}_{disp_key}_sum_mismatch:reported={doc[disp_key]!r},expected={expected_lo}")
                return None, None
        if raw_bounds[0] == raw_bounds[1]:
            k_only = raw_bounds[0]
            return k_only / float(seat_count), k_only
        return avg_v, None
    # m12-01 / m13-02 / m14-01: 仅提供展示均分（无 _raw 且无显式整数总分）时，O(log N) 精确计算完整可行整数总和区间；
    # 若仅存在唯一匹配整数总分，直接返回该精确整数以便单局联合约束继续核验
    bounds = _feasible_rounded_int_sum_interval(avg_v, seat_count, disp_decimals)
    if bounds is None:
        reasons.append(f"{label}_{disp_key}_unrealizable_display_avg:disp={avg_v},seats={seat_count}")
        return None, None
    if bounds[0] == bounds[1]:
        k_only = bounds[0]
        return k_only / float(seat_count), k_only
    return avg_v, None


def _feasible_raw_ratio_int_interval(
    raw_val: float,
    denom: int,
    *,
    min_sum: int,
    max_sum: int,
) -> tuple[int, int] | None:
    """m21-02: 使用精确有理数 + 单调二分 O(log) 计算满足 _float_matches_exact_ratio(raw_val, k, denom) 的完整整数原像区间 [k_lo, k_hi]。
    彻底消除 raw_val * denom 超过 2^53 时的浮点截断，也绝不将多整数原像塌缩为单一整数。
    """
    if denom <= 0 or not math.isfinite(raw_val):
        return None
    from fractions import Fraction
    q_center = Fraction(raw_val) * denom
    k_center = int(round(q_center))
    half_span = max(4, int(math.ceil(5.0 * math.ulp(max(1.0, abs(raw_val))) * denom)) + 4)
    lo_s = max(min_sum, k_center - half_span)
    hi_s = min(max_sum, k_center + half_span)
    if lo_s > hi_s:
        return None
    if (hi_s - lo_s) <= 64:
        k_lo: int | None = None
        k_hi: int | None = None
        for k in range(lo_s, hi_s + 1):
            if _float_matches_exact_ratio(raw_val, k, denom):
                if k_lo is None:
                    k_lo = k
                k_hi = k
        return (k_lo, k_hi) if (k_lo is not None and k_hi is not None) else None

    lo, hi = lo_s, hi_s
    k_mid: int | None = None
    while lo <= hi:
        mid = (lo + hi) // 2
        if _float_matches_exact_ratio(raw_val, mid, denom):
            k_mid = mid
            break
        if (mid / float(denom)) < raw_val:
            lo = mid + 1
        else:
            hi = mid - 1
    if k_mid is None:
        return None
    l_lo, l_hi = lo_s, k_mid
    while l_lo < l_hi:
        mid = (l_lo + l_hi) // 2
        if _float_matches_exact_ratio(raw_val, mid, denom):
            l_hi = mid
        else:
            l_lo = mid + 1
    r_lo, r_hi = k_mid, hi_s
    while r_lo < r_hi:
        mid = (r_lo + r_hi + 1) // 2
        if _float_matches_exact_ratio(raw_val, mid, denom):
            r_lo = mid
        else:
            r_hi = mid - 1
    return l_lo, r_lo


def _feasible_rounded_int_sum_interval(
    disp_val: float,
    count: int,
    disp_decimals: int = 2,
    *,
    min_per_unit: int = _INT32_MIN,
    max_per_unit: int = _INT32_MAX,
) -> tuple[int, int] | None:
    """精确 O(log(count)) 计算满足 round(k / count, disp_decimals) == disp_val 的完整整数总和区间 [k_lo, k_hi]。"""
    if count <= 0 or not math.isfinite(disp_val):
        return None
    if disp_val != round(disp_val, disp_decimals):
        return None
    min_sum = min_per_unit * count
    max_sum = max_per_unit * count
    if disp_val < min_per_unit - 1.0 or disp_val > max_per_unit + 1.0:
        return None
    scaled = disp_val * count
    if not math.isfinite(scaled):
        return None
    half_step = 0.5 * (10.0 ** (-disp_decimals))
    pad = max(2, int(abs(scaled) * 1e-12) + 2)
    raw_lo = max(min_sum, int(math.floor((disp_val - half_step) * count)) - pad)
    raw_hi = min(max_sum, int(math.ceil((disp_val + half_step) * count)) + pad)
    if raw_lo > raw_hi:
        return None

    def _r(k: int) -> float:
        return round(k / float(count), disp_decimals)

    def _matches(k: int) -> bool:
        return _r(k) == disp_val

    if (raw_hi - raw_lo) <= 64:
        k_lo: int | None = None
        k_hi: int | None = None
        for k in range(raw_lo, raw_hi + 1):
            if _matches(k):
                if k_lo is None:
                    k_lo = k
                k_hi = k
        return (k_lo, k_hi) if (k_lo is not None and k_hi is not None) else None

    lo, hi = raw_lo, raw_hi
    k_mid: int | None = None
    while lo <= hi:
        mid = (lo + hi) // 2
        rv = _r(mid)
        if rv == disp_val:
            k_mid = mid
            break
        if rv < disp_val:
            lo = mid + 1
        else:
            hi = mid - 1
    if k_mid is None:
        return None

    l_lo, l_hi = raw_lo, k_mid
    while l_lo < l_hi:
        mid = (l_lo + l_hi) // 2
        if _matches(mid):
            l_hi = mid
        else:
            l_lo = mid + 1

    r_lo, r_hi = k_mid, raw_hi
    while r_lo < r_hi:
        mid = (r_lo + r_hi + 1) // 2
        if _matches(mid):
            r_lo = mid
        else:
            r_hi = mid - 1
    return l_lo, r_lo


def _validate_avg_score_integer_bounds(
    doc: dict[str, Any],
    raw_key: str,
    disp_key: str,
    sum_key: str,
    seat_count: int | None,
    label: str,
    reasons: list[str],
    *,
    disp_decimals: int = 2,
    required: bool = True,
    require_raw: bool = False,
    require_sum: bool = False,
    allow_sum_only: bool = False,
) -> tuple[float | None, int | None, tuple[int, int] | None]:
    """m14-01 / m20-02: 返回 (avg_val, exact_sum_or_None, feasible_int_bounds_or_None)，
    使多解展示均分在后续桌面均值、极值、净差与适应度核验中保留完整精确整数可行区间。
    """
    avg_v, exact_sum = _validate_avg_score_integer_sum(
        doc, raw_key, disp_key, sum_key, seat_count, label, reasons,
        disp_decimals=disp_decimals, required=required, require_raw=require_raw,
        require_sum=require_sum, allow_sum_only=allow_sum_only,
    )
    if avg_v is None:
        return None, None, None
    if exact_sum is not None:
        return avg_v, exact_sum, (exact_sum, exact_sum)
    if seat_count is None or seat_count <= 0:
        return avg_v, None, None
    if isinstance(doc, dict) and (raw_key in doc):
        bounds = _feasible_raw_ratio_int_interval(
            avg_v, seat_count,
            min_sum=_INT32_MIN * seat_count,
            max_sum=_INT32_MAX * seat_count,
        )
        if bounds is None:
            reasons.append(f"{label}_{raw_key}_unrealizable_integer_avg:avg={avg_v},seats={seat_count}")
            return None, None, None
    else:
        bounds = _feasible_rounded_int_sum_interval(avg_v, seat_count, disp_decimals)
        if bounds is None:
            reasons.append(f"{label}_{disp_key}_unrealizable_display_avg:disp={avg_v},seats={seat_count}")
            return None, None, None
    if bounds[0] == bounds[1]:
        k_only = bounds[0]
        return k_only / float(seat_count), k_only, bounds
    return avg_v, None, bounds


def _tighten_realizable_2v2_unit_interval(lo: int, hi: int, n_games: int) -> tuple[int, int] | None:
    """将 2v2 胜利单位整数区间 [lo, hi] 收紧到首尾均为可实现 2v2 单位的精确区间。"""
    if n_games <= 0:
        return None
    denom = 12 * n_games
    a = max(0, lo)
    b = min(denom, hi)
    if a % 2 != 0:
        a += 1
    if b % 2 != 0:
        b -= 1
    while a <= b and not _is_realizable_2v2_units_12(a, n_games):
        a += 2
    while b >= a and not _is_realizable_2v2_units_12(b, n_games):
        b -= 2
    if a > b:
        return None
    return a, b


_PERSONAL_UNREACHABLE_LOW = frozenset((1, 2, 5))
_PERSONAL_UNREACHABLE_DEFICIT = frozenset((1, 2, 3, 4, 5, 7, 10, 11, 13, 19))


def _is_realizable_2v2_units_12(units: int, n_games: int) -> bool:
    """精确 O(1) 判定：四人 2v2 单局 W 组可获 12-单位集合为 {0, 4, 6, 8, 12}，
    任意 N >= 1 局累计单位 u 可实现当且仅当 0 <= u <= 12*N、u 为偶数且 u ∉ {2, 12*N - 2}。
    """
    if n_games <= 0 or units < 0 or units > 12 * n_games:
        return False
    return (units % 2 == 0) and (units != 2) and (units != 12 * n_games - 2)


def _is_realizable_personal_units_12(units: int, n_games: int) -> bool:
    """精确 O(1) 判定：四人单席单局可获 12-单位集合为 {0, 3, 4, 6, 12}，
    任意 N >= 1 局累计单位 u 可实现当且仅当 0 <= u <= 12*N、u ∉ {1, 2, 5}
    且距满分亏空 (12*N - u) ∉ {1, 2, 3, 4, 5, 7, 10, 11, 13, 19}。
    """
    if n_games <= 0 or units < 0 or units > 12 * n_games:
        return False
    return (units not in _PERSONAL_UNREACHABLE_LOW) and ((12 * n_games - units) not in _PERSONAL_UNREACHABLE_DEFICIT)


def _validate_share_lattice_units(
    share: float,
    n_games: int,
    label: str,
    reasons: list[str],
    *,
    arena_kind: str = "personal",
    units_doc: dict[str, Any] | None = None,
    units_key: str | None = None,
    require_units: bool = False,
    from_rounded_display: bool = False,
    disp_decimals: int = 3,
) -> int | None:
    """校验四人局胜利份额满足 1/(12*N) 离散格、对应赛场数学可实现集合，以及显式整数单位字段严格一致。
    m11-01: 若已提供显式整数单位，优先以显式整数核验可实现性与精确份额/展示舍入值，
    绝不再由舍入展示值反推整数而误拒 125/200/250/500 局等合法结果。
    """
    if n_games <= 0 or not math.isfinite(share) or share < 0.0 or share > 1.0:
        reasons.append(f"{label}_invalid_lattice_input")
        return None
    denom = 12 * n_games
    is_realizable = _is_realizable_2v2_units_12 if arena_kind == "2v2" else _is_realizable_personal_units_12

    if units_doc is not None and units_key and units_key in units_doc:
        u_int = _strict_int32(units_doc[units_key], min_val=0, max_val=denom)
        if u_int is None:
            reasons.append(f"{label}_invalid_{units_key}:{units_doc[units_key]!r}")
            return None
        if not is_realizable(u_int, n_games):
            reasons.append(f"{label}_unrealizable_{arena_kind}_units:{u_int}/{denom}")
            return None
        exact_share = u_int / float(denom)
        if from_rounded_display:
            expected_disp = round(exact_share, disp_decimals)
            if not _float_matches_rounded_display(share, expected_disp, disp_decimals):
                reasons.append(f"{label}_{units_key}_display_mismatch:share={share},units={u_int}/{denom},expected_disp={expected_disp}")
                return None
        else:
            if not _float_matches_exact_ratio(share, u_int, denom):
                reasons.append(f"{label}_{units_key}_mismatch:reported={u_int},share={share},exact={exact_share}")
                return None
        return u_int

    if units_doc is not None and units_key and require_units:
        reasons.append(f"{label}_missing_{units_key}")
        return None

    if from_rounded_display:
        if share != round(share, disp_decimals):
            reasons.append(f"{label}_unrealizable_{arena_kind}_display_share:{share}(n={n_games})")
            return None
        # 仅存在舍入展示值且未提供显式整数与原始值时，扫描落入该展示值的精确候选整数
        half_step = 0.5 * (10.0 ** (-disp_decimals))
        lo_u = max(0, int(math.floor((share - half_step) * denom)) - 1)
        hi_u = min(denom, int(math.ceil((share + half_step) * denom)) + 1)
        matches = [
            u for u in range(lo_u, hi_u + 1)
            if is_realizable(u, n_games) and round(u / float(denom), disp_decimals) == share
        ]
        if not matches:
            reasons.append(f"{label}_unrealizable_{arena_kind}_display_share:{share}(n={n_games})")
            return None
        return min(matches, key=lambda u: abs((u / float(denom)) - share))

    nearest = int(round(share * denom))
    if nearest < 0 or nearest > denom:
        reasons.append(f"{label}_lattice_out_of_range:{share}")
        return None
    exact_share = nearest / float(denom)
    if not _float_matches_exact_ratio(share, nearest, denom):
        reasons.append(f"{label}_impossible_share_for_n={n_games}:share={share},nearest={nearest}/{denom}")
        return None
    if not is_realizable(nearest, n_games):
        reasons.append(f"{label}_unrealizable_{arena_kind}_units:{nearest}/{denom}")
        return None
    return nearest


def _strict_winners_from_raw(raw_winners: Any, require_list: bool = False) -> set[int] | None:
    """严格解析获胜席位集合：拒绝字符串拆字、浮点截断、重复项及空集合。"""
    allowed_types = (list,) if require_list else (list, tuple, set)
    if not isinstance(raw_winners, allowed_types):
        return None
    winners: set[int] = set()
    for w in raw_winners:
        w_int = _strict_int(w)
        if w_int is None or w_int not in (1, 2, 3, 4):
            return None
        if isinstance(raw_winners, (list, tuple)) and w_int in winners:
            return None
        winners.add(w_int)
    return winners if winners else None


def _parse_strict_4p_game_row(r: dict[str, Any]) -> tuple[dict[int, int], set[int], dict[int, dict[str, Any]]]:
    """统一四人正式成绩单严格解析器（供固定轮换、检查点、训练目标与最终盲测共用）：
    - 要求 players 恰好 4 条且席位编号无损等于 {1,2,3,4}；
    - 要求每席 TotalScore、GoldVoucher、PureOriginium 存在且为严格整数（与 FinalScoringService 合同一致）；
    - 完整复算领域三段同分决胜（TotalScore -> GoldVoucher -> PureOriginium -> 并列全员保留），要求上报 winners 与复算集合严格相等。
    """
    raw_players = r.get("players")
    if not isinstance(raw_players, list) or len(raw_players) != 4:
        raise ValueError(f"invalid_players_count:{len(raw_players) if isinstance(raw_players, list) else type(raw_players).__name__}")

    def _opt_int32(d: dict[str, Any], key: str, default: int = 0, min_val: int = _INT32_MIN) -> float:
        if key not in d:
            return float(default)
        iv = _strict_int32(d[key], min_val=min_val)
        if iv is None:
            raise ValueError(f"invalid_int32_field:{key}:{d[key]!r}")
        return float(iv)

    scores_by_seat: dict[int, int] = {}
    gold_by_seat: dict[int, int] = {}
    pure_by_seat: dict[int, int] = {}
    details: dict[int, dict[str, Any]] = {}
    for p_entry in raw_players:
        if not isinstance(p_entry, dict):
            raise ValueError("invalid_player_entry_type")
        pid = _strict_int(p_entry.get("PlayerId"))
        if pid is None or pid not in (1, 2, 3, 4):
            raise ValueError(f"invalid_player_id:{p_entry.get('PlayerId')!r}")
        if pid in scores_by_seat:
            raise ValueError(f"duplicate_player_id:{pid}")
        if "TotalScore" not in p_entry:
            raise ValueError(f"missing_total_score_for_p{pid}")
        tot_int = _strict_int32(p_entry["TotalScore"])
        if tot_int is None:
            raise ValueError(f"invalid_int32_total_score_for_p{pid}:{p_entry['TotalScore']!r}")
        if "GoldVoucher" not in p_entry:
            raise ValueError(f"missing_gold_voucher_for_p{pid}")
        gold_int = _strict_int32(p_entry["GoldVoucher"], min_val=0)
        if gold_int is None:
            raise ValueError(f"invalid_int32_gold_voucher_for_p{pid}:{p_entry['GoldVoucher']!r}")
        if "PureOriginium" not in p_entry:
            raise ValueError(f"missing_pure_originium_for_p{pid}")
        pure_int = _strict_int32(p_entry["PureOriginium"], min_val=0)
        if pure_int is None:
            raise ValueError(f"invalid_int32_pure_originium_for_p{pid}:{p_entry['PureOriginium']!r}")
        base_s = _opt_int32(p_entry, "BaseScore", 0)
        fac_s = _opt_int32(p_entry, "FacilityScore", 0)
        sty_s = _opt_int32(p_entry, "CityStyleScore", 0)
        realtime_s = base_s + fac_s + sty_s
        if not math.isfinite(realtime_s):
            raise ValueError(f"non_finite_realtime_score_for_p{pid}")
        reg_s = _opt_int32(p_entry, "RegionScore", 0)
        res_s = _opt_int32(p_entry, "ResourceScore", 0)
        fac_cnt = _opt_int32(p_entry, "FacilitiesBuilt", 0, min_val=0)
        sty_cnt = _opt_int32(p_entry, "DeclaredStyles", 0, min_val=0)
        ents = p_entry.get("Enterprises")
        if ents is None:
            ents = []
        elif not isinstance(ents, list):
            raise ValueError(f"invalid_enterprises_type_for_p{pid}:{type(ents).__name__}")
        scores_by_seat[pid] = tot_int
        gold_by_seat[pid] = gold_int
        pure_by_seat[pid] = pure_int
        details[pid] = {
            "total": float(tot_int),
            "total_int": tot_int,
            "realtime": realtime_s,
            "base": base_s,
            "fac_vp": fac_s,
            "sty_vp": sty_s,
            "reg_vp": reg_s,
            "res_vp": res_s,
            "gold": float(gold_int),
            "gold_int": gold_int,
            "pure": float(pure_int),
            "pure_int": pure_int,
            "fac_cnt": fac_cnt,
            "sty_cnt": sty_cnt,
            "enterprises": ents,
            "has_mama_johns": any(str(e).startswith("enterprise.mama_johns:") for e in ents),
            "win_share": 0.0,
            "win_share_units": 0,
        }

    if set(scores_by_seat.keys()) != {1, 2, 3, 4}:
        raise ValueError(f"incomplete_seat_set:{sorted(scores_by_seat.keys())}")

    winners = _strict_winners_from_raw(r.get("winners"), require_list=False)
    if winners is None:
        raise ValueError(f"invalid_winners:{r.get('winners')!r}")

    # 严格复算 FinalScoringService.ResolveWinners 三段裁定：(TotalScore, GoldVoucher, PureOriginium)
    best_key = max((scores_by_seat[p], gold_by_seat[p], pure_by_seat[p]) for p in (1, 2, 3, 4))
    expected_winners = {
        p for p in (1, 2, 3, 4)
        if (scores_by_seat[p], gold_by_seat[p], pure_by_seat[p]) == best_key
    }
    if winners != expected_winners:
        raise ValueError(
            f"winner_mismatch_domain_tiebreak:reported={sorted(winners)},expected={sorted(expected_winners)},best_key={best_key}"
        )

    units_each = 12 // len(winners)
    share = units_each / 12.0
    for w_id in winners:
        details[w_id]["win_share"] = share
        details[w_id]["win_share_units"] = units_each

    return scores_by_seat, winners, details


def _safe_cluster_se(values: list[float]) -> float | None:
    """尺度归一化样本标准误计算，避免极大合法数值平方时触发 OverflowError。"""
    n = len(values)
    if n < 2:
        return None
    try:
        mean_v = sum(values) / n
        if not math.isfinite(mean_v):
            return None
        diffs = [x - mean_v for x in values]
        scale = max(abs(d) for d in diffs)
        if not math.isfinite(scale):
            return None
        if scale == 0.0:
            return 0.0
        norm_sq = sum((d / scale) ** 2 for d in diffs)
        se = scale * math.sqrt(norm_sq / ((n - 1) * n))
        return se if math.isfinite(se) else None
    except (TypeError, ValueError, OverflowError):
        return None


def _expected_sim_identity(mode: str) -> tuple[str, str, list[str]] | None:
    """M14-01: 返回训练模式对应的 C# 模拟器期望任务身份 (Mode, RuleModeId, Expansions)。"""
    raw = (mode or "").strip().lower()
    if raw == "core":
        return "core", "standard", ["core"]
    if raw == "enterprise":
        return "enterprise", "standard", ["core", "enterprise"]
    if raw in ("infected", "standard"):
        return "standard", "standard", ["core", "enterprise", "infected"]
    if raw == "enterprise_infected":
        return "enterprise_infected", "standard", ["core", "enterprise", "infected"]
    if raw == "entrepreneur":
        return "entrepreneur", "entrepreneur", ["core", "enterprise", "infected"]
    return None


_CLI_JOB_TIMEOUT_OVERRIDE_SEC: float = 0.0


def _resolve_job_active_timeout_sec(mode: str, explicit_timeout: float | None = None) -> float:
    """按模式与显式覆写解析单局活跃超时阈值，避免复杂模式（尤其 entrepreneur/infected）被 240s 误杀。"""
    if explicit_timeout is not None:
        return float(explicit_timeout)
    if _CLI_JOB_TIMEOUT_OVERRIDE_SEC > 0.0:
        return float(_CLI_JOB_TIMEOUT_OVERRIDE_SEC)
    m = (mode or "").strip().lower()
    if m in ("entrepreneur", "infected", "standard", "enterprise_infected"):
        return 900.0
    if m == "enterprise":
        return 600.0
    return 360.0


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
    job_active_timeout_sec: float | None = None,
) -> list[dict[str, Any]]:
    """支持单进程单种子或多子批处理（seeds 列表）+ 编译队列瞬时 SIGSTOP/SIGCONT 弹性让核队列。"""
    t0 = time.time()
    eff_timeout_sec = _resolve_job_active_timeout_sec(mode, job_active_timeout_sec)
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
                if w.active_elapsed(now) > eff_timeout_sec:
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
            wall_sec = max(0.0, now - w.start_ts)
            jb = w.jb
            out_json: Path = jb["out_json"]
            log_path = Path(str(out_json).replace(".json", ".log"))
            seeds_list: list[int] = [int(s) for s in (jb.get("seeds") or [int(jb["seed"])])]
            expected_seed_set = set(seeds_list)
            seen_any_seeds: set[int] = set()
            succeeded_seeds: set[int] = set()
            failed_seeds: set[int] = set()
            structural_error = ""
            partial_fail_reason = ""

            parsed_games: list[dict[str, Any]] = []
            if rc == 0 and out_json.exists():
                try:
                    d = _strict_json_loads(out_json.read_text(encoding="utf-8"))
                    if not isinstance(d, dict):
                        structural_error = f"invalid_batch_json_root:{type(d).__name__}"
                    else:
                        # M14-01: 严格核验模拟器结果顶层任务身份（Mode / RuleModeId / Expansions / Policy / Players），防止错模式/错扩展/错策略污染训练与盲测
                        exp_ident = _expected_sim_identity(mode)
                        if exp_ident is None:
                            structural_error = f"unsupported_requested_mode:{mode!r}"
                        else:
                            exp_mode, exp_rule_mode, exp_exps = exp_ident
                            actual_mode = d.get("Mode")
                            actual_rule_mode = d.get("RuleModeId")
                            actual_exps = d.get("Expansions")
                            actual_policy = d.get("Policy")
                            actual_players = _strict_int(d.get("Players"))
                            if not isinstance(actual_mode, str) or actual_mode != exp_mode:
                                structural_error = f"sim_mode_mismatch:expected={exp_mode},actual={actual_mode!r}"
                            elif not isinstance(actual_rule_mode, str) or actual_rule_mode != exp_rule_mode:
                                structural_error = f"sim_rule_mode_mismatch:expected={exp_rule_mode},actual={actual_rule_mode!r}"
                            elif (
                                not isinstance(actual_exps, list)
                                or not all(isinstance(x, str) for x in actual_exps)
                                or len(actual_exps) != len(set(actual_exps))
                                or set(actual_exps) != set(exp_exps)
                            ):
                                structural_error = f"sim_expansions_mismatch:expected={exp_exps},actual={actual_exps!r}"
                            elif not isinstance(actual_policy, str) or actual_policy != "hard_auto":
                                structural_error = f"sim_policy_mismatch:expected=hard_auto,actual={actual_policy!r}"
                            elif actual_players != 4:
                                structural_error = f"sim_players_mismatch:expected=4,actual={d.get('Players')!r}"

                        ba = d.get("BoardAvg") if isinstance(d.get("BoardAvg"), dict) else {}
                        per_game_active_sec = dt / max(1, len(seeds_list))
                        per_game_wall_sec = wall_sec / max(1, len(seeds_list))
                        raw_details = d.get("GamesDetail")
                        if structural_error:
                            pass
                        elif not isinstance(raw_details, list):
                            structural_error = f"invalid_games_detail_type:{type(raw_details).__name__}"
                        elif len(raw_details) != len(seeds_list):
                            structural_error = f"games_detail_count_mismatch:expected={len(seeds_list)},actual={len(raw_details)}"
                        else:
                            def _safe_board_float(val: Any) -> float:
                                fv = _strict_finite_float(val)
                                return fv if fv is not None else 0.0

                            for gd in raw_details:
                                if not isinstance(gd, dict):
                                    structural_error = "invalid_game_detail_entry"
                                    break
                                actual_seed = _strict_int(gd.get("Seed"))
                                if actual_seed is None:
                                    structural_error = f"invalid_seed_in_game_detail:{gd.get('Seed')!r}"
                                    break
                                if actual_seed not in expected_seed_set:
                                    structural_error = f"seed_mismatch:expected={seeds_list},actual={actual_seed}"
                                    break
                                if actual_seed in seen_any_seeds:
                                    structural_error = f"duplicate_seed_in_game_detail:{actual_seed}"
                                    break
                                seen_any_seeds.add(actual_seed)

                                raw_succeeded = gd.get("Succeeded")
                                if raw_succeeded is False:
                                    failed_seeds.add(actual_seed)
                                    if not partial_fail_reason:
                                        partial_fail_reason = str(gd.get("Error") or gd.get("FailureReason") or "game_failed")
                                    continue
                                if raw_succeeded is not True:
                                    structural_error = f"invalid_succeeded_type:{raw_succeeded!r}"
                                    break

                                # B9-01: 标记为成功的对局明细严禁携带非空 FailureReason / Error
                                if "FailureReason" in gd:
                                    raw_fr = gd["FailureReason"]
                                    if not isinstance(raw_fr, str) or raw_fr.strip() != "":
                                        structural_error = f"succeeded_game_has_failure_reason:seed={actual_seed},reason={raw_fr!r}"
                                        break
                                if "Error" in gd:
                                    raw_err = gd["Error"]
                                    if raw_err is not None and (not isinstance(raw_err, str) or raw_err.strip() != ""):
                                        structural_error = f"succeeded_game_has_error:seed={actual_seed},error={raw_err!r}"
                                        break

                                parsed_winners = _strict_winners_from_raw(gd.get("WinnerPlayerIds"), require_list=True)
                                if parsed_winners is None:
                                    structural_error = f"invalid_winner_player_ids:{gd.get('WinnerPlayerIds')!r}"
                                    break

                                if "PublicEnterprises" not in gd:
                                    pub_ents_clean: list[str] = []
                                else:
                                    raw_pub_ents = gd["PublicEnterprises"]
                                    if isinstance(raw_pub_ents, list) and all(isinstance(x, str) for x in raw_pub_ents):
                                        pub_ents_clean = list(raw_pub_ents)
                                    else:
                                        structural_error = f"invalid_public_enterprises:{type(raw_pub_ents).__name__}"
                                        break

                                raw_players = gd.get("Players")
                                if not isinstance(raw_players, list):
                                    structural_error = f"invalid_players_field:{type(raw_players).__name__}"
                                    break

                                # M11-02: 在批处理成功入口即统一执行四人正式成绩与三段同分决胜复算，杜绝矛盾成绩静默跳过而不记硬错误
                                try:
                                    _row_scores, _, _row_det = _parse_strict_4p_game_row({"players": raw_players, "winners": parsed_winners})
                                except ValueError as row_exc:
                                    structural_error = f"invalid_game_row_payload:seed={actual_seed}:{row_exc}"
                                    break

                                succeeded_seeds.add(actual_seed)

                                sim_ms: float | None = None
                                raw_elapsed = gd.get("ElapsedSeconds")
                                ev = _strict_finite_float(raw_elapsed)
                                if ev is not None and ev >= 0.0:
                                    try:
                                        cand_ms = ev * 1000.0
                                        if math.isfinite(cand_ms):
                                            sim_ms = cand_ms
                                    except OverflowError:
                                        sim_ms = None

                                parsed_games.append({
                                    **jb,
                                    "seed": actual_seed,
                                    "rc": 0,
                                    "ok": True,
                                    "dt": round(per_game_active_sec, 1),
                                    "worker_active_ms": per_game_active_sec * 1000.0,
                                    "wall_elapsed_ms": per_game_wall_sec * 1000.0,
                                    "sim_elapsed_ms": sim_ms,
                                    "fac": _safe_board_float(ba.get("FacilitiesBuilt", 0.0)),
                                    "sty": _safe_board_float(ba.get("DeclaredStyles", 0.0)),
                                    "pure": _safe_board_float(ba.get("PureOriginium", 0.0)),
                                    "gold": _safe_board_float(ba.get("GoldVoucher", 0.0)),
                                    "public_enterprises": pub_ents_clean,
                                    "players": raw_players,
                                    "winners": parsed_winners,
                                })

                            if not structural_error and seen_any_seeds != expected_seed_set:
                                structural_error = f"missing_seeds_in_game_detail:expected={sorted(expected_seed_set)},seen={sorted(seen_any_seeds)}"

                            # 核对顶层汇总字段与 GamesDetail 严格一致，任何自相矛盾整批作废
                            if not structural_error and "Games" in d:
                                top_games = _strict_int(d["Games"])
                                if top_games != len(seeds_list):
                                    structural_error = f"top_level_games_mismatch:top={d['Games']!r},expected={len(seeds_list)}"
                            if not structural_error and "Succeeded" in d:
                                top_ok = _strict_int(d["Succeeded"])
                                if top_ok != len(succeeded_seeds):
                                    structural_error = f"top_level_succeeded_mismatch:top={d['Succeeded']!r},detail={len(succeeded_seeds)}"
                            if not structural_error and "Failed" in d:
                                top_fail = _strict_int(d["Failed"])
                                if top_fail != len(failed_seeds):
                                    structural_error = f"top_level_failed_mismatch:top={d['Failed']!r},detail={len(failed_seeds)}"
                            if not structural_error and "CompletionRate" in d:
                                top_cr = _strict_unit_float(d["CompletionRate"])
                                n_seeds = len(seeds_list)
                                n_ok = len(succeeded_seeds)
                                exp_cr = n_ok / max(1, n_seeds)
                                if top_cr is None:
                                    structural_error = f"top_level_completion_rate_invalid:{d['CompletionRate']!r}"
                                elif n_ok == n_seeds:
                                    if top_cr != 1.0:
                                        structural_error = f"top_level_completion_rate_mismatch:top={top_cr!r},expected=1.0"
                                elif n_ok == 0:
                                    if top_cr != 0.0:
                                        structural_error = f"top_level_completion_rate_mismatch:top={top_cr!r},expected=0.0"
                                else:
                                    if abs(top_cr - exp_cr) > 5e-5 + 1e-12:
                                        structural_error = f"top_level_completion_rate_mismatch:top={top_cr!r},expected={exp_cr:.6f}"
                            # B9-01: 严格校验顶层 Failures 列表与 failed_seeds 一致，全成功时严禁非空 Failures
                            if not structural_error and "Failures" in d:
                                raw_top_fails = d["Failures"]
                                if not isinstance(raw_top_fails, list):
                                    structural_error = f"invalid_top_level_failures_type:{type(raw_top_fails).__name__}"
                                elif len(raw_top_fails) != len(failed_seeds):
                                    structural_error = f"top_level_failures_count_mismatch:top={len(raw_top_fails)},detail_failed={len(failed_seeds)}"
                                else:
                                    seen_fail_seeds: set[int] = set()
                                    for f_item in raw_top_fails:
                                        if not isinstance(f_item, dict):
                                            structural_error = f"invalid_top_level_failure_entry:{type(f_item).__name__}"
                                            break
                                        if "Succeeded" in f_item and f_item["Succeeded"] is not False:
                                            structural_error = f"invalid_top_level_failure_succeeded:{f_item['Succeeded']!r}"
                                            break
                                        f_seed = _strict_int(f_item.get("Seed"))
                                        if f_seed is None or f_seed not in failed_seeds or f_seed in succeeded_seeds or f_seed in seen_fail_seeds:
                                            structural_error = f"top_level_failure_seed_mismatch:seed={f_item.get('Seed')!r},failed_seeds={sorted(failed_seeds)}"
                                            break
                                        seen_fail_seeds.add(f_seed)
                                    if not structural_error and seen_fail_seeds != failed_seeds:
                                        structural_error = f"top_level_failures_seed_set_mismatch:top={sorted(seen_fail_seeds)},detail={sorted(failed_seeds)}"
                            # M12-03: 核验模拟器顶层成绩汇总字段与已解析成功局逐席成绩严格一致，任何矛盾整批作废并记硬错误
                            if not structural_error:
                                ok_games_sorted = sorted(parsed_games, key=lambda g: int(g["seed"]))
                                all_seat_scores: list[int] = []
                                exp_winner_scores: list[int] = []
                                exp_lowest_scores: list[int] = []
                                all_seat_rows: list[dict[str, Any]] = []
                                for pg in ok_games_sorted:
                                    pg_scores = [int(p["TotalScore"]) for p in pg["players"]]
                                    all_seat_scores.extend(pg_scores)
                                    exp_winner_scores.append(max(pg_scores))
                                    exp_lowest_scores.append(min(pg_scores))
                                    all_seat_rows.extend(pg["players"])
                                all_seat_scores_sorted = sorted(all_seat_scores)

                                def _matches_c_round2(reported_v: Any, num: int, den: int) -> bool:
                                    # m13-01: 严格对齐 .NET 9 Math.Round((double)num / den, 2) 唯一合同（20,160 组交叉验证零差异）
                                    rv = _strict_finite_float(reported_v)
                                    if rv is None:
                                        return False
                                    expected_r = 0.0 if den == 0 else (round((num / float(den)) * 100.0) / 100.0)
                                    return rv == expected_r

                                if "AllSeatMinScore" in d:
                                    top_min = _strict_int32(d["AllSeatMinScore"])
                                    exp_min = all_seat_scores_sorted[0] if all_seat_scores_sorted else 0
                                    if top_min is None or top_min != exp_min:
                                        structural_error = f"top_level_all_seat_min_score_mismatch:top={d['AllSeatMinScore']!r},expected={exp_min}"
                                if not structural_error and "AllSeatMaxScore" in d:
                                    top_max = _strict_int32(d["AllSeatMaxScore"])
                                    exp_max = all_seat_scores_sorted[-1] if all_seat_scores_sorted else 0
                                    if top_max is None or top_max != exp_max:
                                        structural_error = f"top_level_all_seat_max_score_mismatch:top={d['AllSeatMaxScore']!r},expected={exp_max}"
                                if not structural_error and "WinnerScores" in d:
                                    raw_ws_list = d["WinnerScores"]
                                    if not isinstance(raw_ws_list, list) or len(raw_ws_list) != len(exp_winner_scores):
                                        structural_error = f"top_level_winner_scores_mismatch:top={raw_ws_list!r},expected={exp_winner_scores}"
                                    else:
                                        parsed_ws = [_strict_int32(x) for x in raw_ws_list]
                                        if any(x is None for x in parsed_ws) or parsed_ws != exp_winner_scores:
                                            structural_error = f"top_level_winner_scores_mismatch:top={raw_ws_list!r},expected={exp_winner_scores}"
                                if not structural_error and "AllSeatAvgScore" in d:
                                    if not _matches_c_round2(d["AllSeatAvgScore"], sum(all_seat_scores), len(all_seat_scores)):
                                        structural_error = f"top_level_all_seat_avg_score_mismatch:top={d['AllSeatAvgScore']!r},sum={sum(all_seat_scores)},cnt={len(all_seat_scores)}"
                                if not structural_error and "AllSeatMedianScore" in d:
                                    n_sc = len(all_seat_scores_sorted)
                                    if n_sc == 0:
                                        med_num, med_den = 0, 1
                                    elif n_sc % 2 == 1:
                                        med_num, med_den = all_seat_scores_sorted[n_sc // 2], 1
                                    else:
                                        med_num, med_den = all_seat_scores_sorted[n_sc // 2 - 1] + all_seat_scores_sorted[n_sc // 2], 2
                                    if not _matches_c_round2(d["AllSeatMedianScore"], med_num, med_den):
                                        structural_error = f"top_level_all_seat_median_score_mismatch:top={d['AllSeatMedianScore']!r},expected={med_num}/{med_den}"
                                if not structural_error and "WinnerAvgScore" in d:
                                    if not _matches_c_round2(d["WinnerAvgScore"], sum(exp_winner_scores), len(exp_winner_scores)):
                                        structural_error = f"top_level_winner_avg_score_mismatch:top={d['WinnerAvgScore']!r},sum={sum(exp_winner_scores)},cnt={len(exp_winner_scores)}"
                                if not structural_error and "LowestSeatAvgScore" in d:
                                    if not _matches_c_round2(d["LowestSeatAvgScore"], sum(exp_lowest_scores), len(exp_lowest_scores)):
                                        structural_error = f"top_level_lowest_seat_avg_score_mismatch:top={d['LowestSeatAvgScore']!r},sum={sum(exp_lowest_scores)},cnt={len(exp_lowest_scores)}"
                                if not structural_error and "ScoreBreakdownAvg" in d:
                                    sba = d["ScoreBreakdownAvg"]
                                    if not isinstance(sba, dict):
                                        structural_error = f"invalid_score_breakdown_avg_type:{type(sba).__name__}"
                                    else:
                                        # M13-01: 只要顶层提供分项汇总，即无条件校验有限数值并要求全部成功局对应逐席明细完整，禁止缺失单席跳过核验
                                        for sb_key, p_key in [
                                            ("Base", "BaseScore"),
                                            ("Region", "RegionScore"),
                                            ("Resource", "ResourceScore"),
                                            ("Facility", "FacilityScore"),
                                            ("CityStyle", "CityStyleScore"),
                                        ]:
                                            if sb_key in sba:
                                                if _strict_finite_float(sba[sb_key]) is None:
                                                    structural_error = f"invalid_top_level_score_breakdown_value:{sb_key}={sba[sb_key]!r}"
                                                    break
                                                if all_seat_rows and not all(p_key in pr for pr in all_seat_rows):
                                                    structural_error = f"incomplete_score_breakdown_detail_for_summary:{sb_key}"
                                                    break
                                                sb_sum = sum(int(pr[p_key]) for pr in all_seat_rows)
                                                if not _matches_c_round2(sba[sb_key], sb_sum, len(all_seat_rows)):
                                                    structural_error = f"top_level_score_breakdown_mismatch:{sb_key}={sba[sb_key]!r},sum={sb_sum},cnt={len(all_seat_rows)}"
                                                    break
                                if not structural_error and "BoardAvg" in d:
                                    bav = d["BoardAvg"]
                                    if not isinstance(bav, dict):
                                        structural_error = f"invalid_board_avg_type:{type(bav).__name__}"
                                    else:
                                        for b_key in ("FacilitiesBuilt", "DeclaredStyles", "GoldVoucher", "PureOriginium"):
                                            if b_key in bav:
                                                bv_f = _strict_finite_float(bav[b_key])
                                                if bv_f is None or bv_f < 0.0:
                                                    structural_error = f"invalid_top_level_board_avg_value:{b_key}={bav[b_key]!r}"
                                                    break
                                                if all_seat_rows and not all(b_key in pr for pr in all_seat_rows):
                                                    structural_error = f"incomplete_board_detail_for_summary:{b_key}"
                                                    break
                                                b_sum = sum(int(pr[b_key]) for pr in all_seat_rows)
                                                if not _matches_c_round2(bav[b_key], b_sum, len(all_seat_rows)):
                                                    structural_error = f"top_level_board_avg_mismatch:{b_key}={bav[b_key]!r},sum={b_sum},cnt={len(all_seat_rows)}"
                                                    break
                except Exception as exc:
                    structural_error = f"batch_json_parse_error:{exc}"

            if (
                rc == 0
                and not structural_error
                and len(parsed_games) == len(seeds_list)
                and succeeded_seeds == expected_seed_set
                and not failed_seeds
            ):
                finished.extend(parsed_games)
            else:
                fail_reason, log_tail = _extract_error_snippet(log_path, out_json, rc)
                if structural_error:
                    fail_reason = f"{structural_error}; {fail_reason}"
                elif failed_seeds:
                    fail_reason = f"partial_game_failures:{sorted(failed_seeds)}({partial_fail_reason}); {fail_reason}"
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
                    "arena": jb.get("arena"), "mirror": jb.get("mirror"),
                    "rc": rc, "failure_reason": fail_reason, "saved_error_log": str(saved_log),
                }
                hard_errors.append(err_rec)
                print(f"    [HARD-ERROR] {stage} {jb['tag']} seeds={seeds_list} rc={rc} reason={fail_reason[:220]}", flush=True)
                # 凡结构自相矛盾（重复 seed、越界 seed、顶层汇总冲突、JSON/类型错误）或非零退出码：整批作废，绝不放行任何 ok=True
                if rc == 0 and not structural_error and parsed_games:
                    finished.extend(parsed_games)
                    for fail_s in seeds_list:
                        if fail_s not in succeeded_seeds:
                            finished.append({
                                **jb,
                                "seed": fail_s,
                                "rc": rc,
                                "ok": False,
                                "dt": round(dt / max(1, len(seeds_list)), 1),
                                "worker_active_ms": (dt / max(1, len(seeds_list))) * 1000.0,
                                "wall_elapsed_ms": (wall_sec / max(1, len(seeds_list))) * 1000.0,
                                "error": fail_reason,
                            })
                else:
                    for fail_s in seeds_list:
                        finished.append({
                            **jb,
                            "seed": fail_s,
                            "rc": rc,
                            "ok": False,
                            "dt": round(dt / max(1, len(seeds_list)), 1),
                            "worker_active_ms": (dt / max(1, len(seeds_list))) * 1000.0,
                            "wall_elapsed_ms": (wall_sec / max(1, len(seeds_list))) * 1000.0,
                            "error": fail_reason,
                        })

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
    """统一复用严格四人成绩单解析器，杜绝畸形/NaN/Inf/非法胜者污染 ES 训练目标。"""
    if not isinstance(res, dict):
        return {}, {}, {}
    try:
        scores_int, _, details = _parse_strict_4p_game_row(res)
    except ValueError:
        return {}, {}, {}

    f_score: dict[int, float] = {}
    f_win: dict[int, float] = {}
    for pid, tot_int in scores_int.items():
        tot = float(tot_int)
        others = [float(sc) for opid, sc in scores_int.items() if opid != pid]
        max_other = max(others) if others else tot
        ws = float(details[pid]["win_share"])
        margin = tot - max_other
        val_w = win_share_weight * ws + leader_margin_weight * margin
        if not (math.isfinite(tot) and math.isfinite(margin) and math.isfinite(val_w)):
            return {}, {}, {}
        f_score[pid] = tot
        f_win[pid] = val_w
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


def run_quiz_gate(
    sim_cmd: list[str],
    cfg_path: Path,
    env: dict[str, str],
    cwd: str,
    min_expected_total: int = 32,
) -> tuple[bool, int, int]:
    """严格 Quiz 门禁（M15-02 / M16-03）：强制候选配置文件真实存在、子进程正常退出、无重复 JSON 键、绑定返回策略身份 Policy=='hard_auto' 与实际加载配置 SHA-256 指纹、严格 int32 计数与 FailedItems/PassRate 精确一致。"""
    import hashlib
    if not isinstance(cfg_path, Path) or not cfg_path.is_file():
        return (False, 0, min_expected_total)
    try:
        expected_cfg_sha256 = hashlib.sha256(cfg_path.read_bytes()).hexdigest().lower()
    except Exception:
        return (False, 0, min_expected_total)
    proc = subprocess.run(
        [*sim_cmd, "quiz", "--policy", "hard_auto", "--policy-config", str(cfg_path)],
        cwd=cwd, env=env, capture_output=True, text=True, check=False,
    )
    if proc.returncode != 0:
        return (False, 0, min_expected_total)
    try:
        d = _strict_json_loads(proc.stdout)
        if not isinstance(d, dict):
            return (False, 0, min_expected_total)
        # M15-02 / M16-03: 强制绑定 C# Quiz 输出的策略身份与实际加载配置文件 SHA-256，彻底杜绝缺文件静默回退内置策略或错配置冒充
        raw_policy = d.get("Policy")
        if not isinstance(raw_policy, str) or raw_policy != "hard_auto":
            return (False, 0, min_expected_total)
        if d.get("ConfigLoaded") is not True:
            return (False, 0, min_expected_total)
        raw_cfg_sha = d.get("ConfigSha256")
        if not isinstance(raw_cfg_sha, str) or raw_cfg_sha.strip().lower() != expected_cfg_sha256:
            return (False, 0, min_expected_total)
        if "Passed" not in d or "Total" not in d or "FailedItems" not in d or "PassRate" not in d:
            return (False, 0, min_expected_total)
        passed = _strict_int32(d["Passed"], min_val=0)
        total = _strict_int32(d["Total"], min_val=1)
        if passed is None or total is None or passed > total or total < min_expected_total:
            return (False, passed if passed is not None else 0, total if total is not None else min_expected_total)
        failed_items = d["FailedItems"]
        if not isinstance(failed_items, list) or len(failed_items) != (total - passed):
            return (False, passed, total)
        pr = _strict_unit_float(d["PassRate"])
        if pr is None:
            return (False, passed, total)
        expected_pr = round((passed / float(total)) * 10000.0) / 10000.0
        if pr != expected_pr:
            return (False, passed, total)
        return (passed == total, passed, total)
    except Exception:
        return (False, 0, min_expected_total)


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
    s4_tots, s4_facs, s4_stys, s4_golds, s4_built = [], [], [], [], []
    s4_total_score_sum = 0
    s4_rt_sum = 0
    s4_mj_games = 0
    s4_mj_game_rt_sum = 0
    s4_nomj_games = 0
    s4_nomj_game_rt_sum = 0
    s4_mj_seats = 0
    s4_mj_seat_rt_sum = 0
    ok_4s = 0
    # 统计 2v2 混合赛场
    s2_tots, w2_tots, s2_wins, w2_wins = [], [], [], []
    s2_total_score_sum = 0
    w2_total_score_sum = 0
    s2_rt_sum = 0
    w2_rt_sum = 0
    s2_win_units_total = 0
    w2_win_units_total = 0
    t2_maxs, t2_mins, t2_golds = [], [], []
    ok_2v2 = 0
    ckpt_failures: list[dict[str, Any]] = []
    expected_ckpt_keys = {(str(j["arena"]), str(j["tag"]), int(j["seed"])) for j in jobs}
    seen_ckpt_keys: set[tuple[str, str, int]] = set()

    for r in (rows or []):
        if not isinstance(r, dict):
            ckpt_failures.append({"tag": tag, "error": f"invalid_row_type:{type(r).__name__}"})
            continue
        r_arena = str(r.get("arena") or "")
        r_tag = str(r.get("tag") or tag)
        r_seed = _strict_int(r.get("seed"))
        key = (r_arena, r_tag, r_seed if r_seed is not None else -1)
        if r_seed is None or key not in expected_ckpt_keys:
            ckpt_failures.append({"tag": r_tag, "seed": r.get("seed"), "arena": r_arena, "error": "unexpected_checkpoint_job_key"})
            continue
        if key in seen_ckpt_keys:
            ckpt_failures.append({"tag": r_tag, "seed": r_seed, "arena": r_arena, "error": "duplicate_checkpoint_job_key"})
            continue
        seen_ckpt_keys.add(key)

        if r.get("ok") is not True:
            ckpt_failures.append({
                "tag": r_tag,
                "seed": r_seed,
                "arena": r_arena,
                "error": str(r.get("error") or r.get("failure_reason") or f"batch_failed_rc={r.get('rc')}"),
            })
            continue

        try:
            _, _, det = _parse_strict_4p_game_row(r)
        except Exception as exc:
            ckpt_failures.append({"tag": r_tag, "seed": r_seed, "arena": r_arena, "error": f"invalid_row_payload:{exc}"})
            continue

        if "public_enterprises" not in r:
            pub_ents: list[str] = []
        else:
            raw_pub_ents = r["public_enterprises"]
            if isinstance(raw_pub_ents, list) and all(isinstance(x, str) for x in raw_pub_ents):
                pub_ents = raw_pub_ents
            else:
                ckpt_failures.append({"tag": r_tag, "seed": r_seed, "arena": r_arena, "error": f"invalid_public_enterprises:{type(raw_pub_ents).__name__}"})
                continue
        mama_in_game = ("enterprise.mama_johns" in pub_ents) or any(v["has_mama_johns"] for v in det.values())

        if r_arena == "4s":
            ok_4s += 1
            game_rt_sum = 0
            for v in det.values():
                rt_i = int(v["realtime"])
                s4_total_score_sum += int(v["total_int"])
                s4_tots.append(v["total"])
                s4_rt_sum += rt_i
                s4_facs.append(v["fac_vp"])
                s4_stys.append(v["sty_vp"])
                s4_golds.append(v["gold"])
                s4_built.append(v["fac_cnt"])
                game_rt_sum += rt_i
                if v["has_mama_johns"]:
                    s4_mj_seats += 1
                    s4_mj_seat_rt_sum += rt_i
            if mama_in_game:
                s4_mj_games += 1
                s4_mj_game_rt_sum += game_rt_sum
            else:
                s4_nomj_games += 1
                s4_nomj_game_rt_sum += game_rt_sum
        else:
            s_seats = r.get("s_seats")
            w_seats = r.get("w_seats")
            if not isinstance(s_seats, (list, tuple)) or not isinstance(w_seats, (list, tuple)) or (set(s_seats) | set(w_seats)) != {1, 2, 3, 4}:
                ckpt_failures.append({"tag": r_tag, "seed": r_seed, "arena": r_arena, "error": "invalid_2v2_seat_assignment"})
                continue
            ok_2v2 += 1
            t2_maxs.append(max(v["total"] for v in det.values()))
            t2_mins.append(min(v["total"] for v in det.values()))
            t2_golds.append(sum(v["gold"] for v in det.values()) / 4.0)
            w_ws_units, s_ws_units = 0, 0
            for pid in s_seats:
                s2_total_score_sum += int(det[pid]["total_int"])
                s2_tots.append(det[pid]["total"])
                s2_rt_sum += int(det[pid]["realtime"])
                s_ws_units += int(det[pid]["win_share_units"])
            for pid in w_seats:
                w2_total_score_sum += int(det[pid]["total_int"])
                w2_tots.append(det[pid]["total"])
                w2_rt_sum += int(det[pid]["realtime"])
                w_ws_units += int(det[pid]["win_share_units"])
            s2_win_units_total += s_ws_units
            w2_win_units_total += w_ws_units
            s2_wins.append(s_ws_units / 12.0)
            w2_wins.append(w_ws_units / 12.0)

    for j in jobs:
        k = (str(j["arena"]), str(j["tag"]), int(j["seed"]))
        if k not in seen_ckpt_keys:
            ckpt_failures.append({"tag": k[1], "seed": k[2], "arena": k[0], "error": "missing_checkpoint_result_row"})

    def _avg(xs: list[float], default: float = 0.0) -> float:
        return sum(xs) / len(xs) if xs else default

    s4_avg = (s4_total_score_sum / (4.0 * ok_4s)) if ok_4s > 0 else 0.0
    s4_rt = (s4_rt_sum / (4.0 * ok_4s)) if ok_4s > 0 else 0.0
    s2_avg = (s2_total_score_sum / (2.0 * ok_2v2)) if ok_2v2 > 0 else 0.0
    w2_avg = (w2_total_score_sum / (2.0 * ok_2v2)) if ok_2v2 > 0 else 0.0
    s2_rt = (s2_rt_sum / (2.0 * ok_2v2)) if ok_2v2 > 0 else 0.0
    w2_rt = (w2_rt_sum / (2.0 * ok_2v2)) if ok_2v2 > 0 else 0.0
    w_vs_s_margin_raw = ((w2_total_score_sum - s2_total_score_sum) / (2.0 * ok_2v2)) if ok_2v2 > 0 else 0.0
    w2_win_share = (w2_win_units_total / (12.0 * ok_2v2)) if ok_2v2 > 0 else 0.5
    s2_win_share = (s2_win_units_total / (12.0 * ok_2v2)) if ok_2v2 > 0 else 0.5

    # 分数种群综合选模指标：0.65 * 4S 纯分数引擎桌均分 + 0.35 * 2v2 对抗下分数均分
    score_bot_fitness = (0.65 * s4_avg + 0.35 * s2_avg) if ok_4s > 0 else s2_avg
    win_bot_fitness = 12.0 * w2_win_share + 0.50 * w_vs_s_margin_raw + 0.40 * s2_avg

    info = {
        "tag": tag,
        "ok_4s": f"{ok_4s}/{len(seeds_4s)}",
        "ok_2v2": f"{ok_2v2}/{len(seeds_2v2)}",
        "expected_4s_games": len(seeds_4s),
        "expected_2v2_games": len(seeds_2v2),
        "ok_4s_count": ok_4s,
        "ok_2v2_count": ok_2v2,
        "failures": ckpt_failures,
        "arena_4s_total_score_sum": s4_total_score_sum,
        "arena_4s_avg": round(s4_avg, 2),
        "arena_4s_avg_raw": s4_avg,
        "arena_4s_realtime": round(s4_rt, 2),
        "arena_4s_mama_games": s4_mj_games,
        "arena_4s_mama_game_rt": round(s4_mj_game_rt_sum / (4.0 * s4_mj_games), 2) if s4_mj_games > 0 else None,
        "arena_4s_mama_seat_rt": round(s4_mj_seat_rt_sum / float(s4_mj_seats), 2) if s4_mj_seats > 0 else None,
        "arena_4s_nomama_games": s4_nomj_games,
        "arena_4s_nomama_game_rt": round(s4_nomj_game_rt_sum / (4.0 * s4_nomj_games), 2) if s4_nomj_games > 0 else None,
        "arena_4s_fac_vp": round(_avg(s4_facs), 2),
        "arena_4s_sty_vp": round(_avg(s4_stys), 2),
        "arena_4s_built_fac": round(_avg(s4_built), 2),
        "arena_4s_leftover_gold": round(_avg(s4_golds), 2),
        "table_avg": round((s2_total_score_sum + w2_total_score_sum) / (4.0 * ok_2v2), 2) if ok_2v2 > 0 else 0.0,
        "table_winner_avg": round(_avg(t2_maxs), 2),
        "table_min_avg": round(_avg(t2_mins), 2),
        "table_leftover_gold": round(_avg(t2_golds), 2),
        "score_bot_total_score_sum": s2_total_score_sum,
        "score_bot_avg": round(s2_avg, 2),
        "score_bot_avg_raw": s2_avg,
        "score_bot_realtime": round(s2_rt, 2),
        "score_bot_win_share": round(s2_win_share, 3),
        "score_bot_win_share_raw": s2_win_share,
        "score_bot_win_units_12": s2_win_units_total,
        "score_bot_fitness": round(score_bot_fitness, 3),
        "win_bot_total_score_sum": w2_total_score_sum,
        "win_bot_avg": round(w2_avg, 2),
        "win_bot_avg_raw": w2_avg,
        "win_bot_realtime": round(w2_rt, 2),
        "win_bot_win_share": round(w2_win_share, 3),
        "win_bot_win_share_raw": w2_win_share,
        "win_bot_win_units_12": w2_win_units_total,
        "win_vs_score_margin": round(w_vs_s_margin_raw, 2),
        "win_vs_score_margin_raw": w_vs_s_margin_raw,
        "win_bot_fitness": round(win_bot_fitness, 3),
    }
    mj_seat_str = f"{info['arena_4s_mama_seat_rt']:.1f}" if info["arena_4s_mama_seat_rt"] is not None else "n/a"
    mj_str = f"{info['arena_4s_mama_game_rt']:.1f}(seat={mj_seat_str},n={s4_mj_games})" if s4_mj_games > 0 else "n=0"
    nomj_str = f"{info['arena_4s_nomama_game_rt']:.1f}(n={s4_nomj_games})" if s4_nomj_games > 0 else "n=0"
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
                "export_succeeded": False,
                "passed": False,
                "synced": 0,
                "mapped_count": 0,
                "total_specs": len(specs),
                "manifest_total": 0,
                "unmapped_keys": [k for k, *_ in specs],
                "duplicate_keys": [],
                "invalid_entries": [],
                "bound_conflicts": [],
                "legal_bound_violations": [],
            }
        try:
            doc = _strict_json_loads(out_file.read_text(encoding="utf-8-sig"))
        except Exception:
            return specs, {
                "export_succeeded": False,
                "passed": False,
                "synced": 0,
                "mapped_count": 0,
                "total_specs": len(specs),
                "manifest_total": 0,
                "unmapped_keys": [k for k, *_ in specs],
                "duplicate_keys": [],
                "invalid_entries": ["manifest_json_parse_error"],
                "bound_conflicts": [],
                "legal_bound_violations": [],
            }
    finally:
        out_file.unlink(missing_ok=True)
    if not isinstance(doc, dict) or not isinstance(doc.get("Parameters"), list):
        return specs, {
            "export_succeeded": False,
            "passed": False,
            "synced": 0,
            "mapped_count": 0,
            "total_specs": len(specs),
            "manifest_total": 0,
            "unmapped_keys": [k for k, *_ in specs],
            "duplicate_keys": [],
            "invalid_entries": ["invalid_parameters_list"],
            "bound_conflicts": [],
            "legal_bound_violations": [],
        }
    manifest_map: dict[str, dict[str, Any]] = {}
    manifest_bounds: dict[str, tuple[float, float, float, float]] = {}
    duplicate_keys: list[str] = []
    invalid_entries: list[dict[str, Any]] = []
    bound_conflicts: list[dict[str, Any]] = []
    legal_bound_violations: list[dict[str, Any]] = []
    # M11-01: 对清单中全部参数（含非当前模式参数）统一执行完整结构、严格有序（无容差）与严格包含（Search ⊆ Legal，无容差）核验
    for idx, p in enumerate(doc["Parameters"]):
        if not isinstance(p, dict):
            invalid_entries.append({"index": idx, "error": "non_dict_parameter_entry"})
            continue
        raw_k = p.get("Key")
        if not isinstance(raw_k, str) or not raw_k.strip():
            invalid_entries.append({"index": idx, "error": "invalid_or_empty_key"})
            continue
        if raw_k in manifest_map:
            duplicate_keys.append(raw_k)
            continue
        manifest_map[raw_k] = p
        missing_f = [f for f in ("LegalMin", "LegalMax", "SearchMin", "SearchMax") if f not in p]
        if missing_f:
            invalid_entries.append({"key": raw_k, "error": f"missing_bounds:{','.join(missing_f)}"})
            continue
        legal_lo = _strict_finite_float(p["LegalMin"])
        legal_hi = _strict_finite_float(p["LegalMax"])
        m_lo = _strict_finite_float(p["SearchMin"])
        m_hi = _strict_finite_float(p["SearchMax"])
        if any(v is None for v in (legal_lo, legal_hi, m_lo, m_hi)):
            invalid_entries.append({"key": raw_k, "error": "non_finite_or_invalid_bound_type"})
            continue
        assert legal_lo is not None and legal_hi is not None and m_lo is not None and m_hi is not None
        if legal_lo > legal_hi or m_lo > m_hi:
            invalid_entries.append({
                "key": raw_k,
                "error": "inverted_manifest_bounds",
                "manifest_search": [m_lo, m_hi],
                "manifest_legal": [legal_lo, legal_hi],
            })
            continue
        if m_lo < legal_lo or m_hi > legal_hi:
            legal_bound_violations.append({
                "key": raw_k,
                "error": "manifest_search_exceeds_legal",
                "manifest_search": [m_lo, m_hi],
                "manifest_legal": [legal_lo, legal_hi],
            })
            continue
        manifest_bounds[raw_k] = (legal_lo, legal_hi, m_lo, m_hi)

    synced = 0
    mapped_count = 0
    unmapped_keys: list[str] = []
    updated: list[tuple[str, float, float, float, float]] = []
    for k, default, lo, hi, span in specs:
        mp = manifest_map.get(k)
        if mp is not None:
            mapped_count += 1
            b = manifest_bounds.get(k)
            if b is None:
                updated.append((k, default, lo, hi, span))
                continue
            legal_lo, legal_hi, m_lo, m_hi = b
            legal_violation = (lo < legal_lo) or (hi > legal_hi)
            search_diff = (m_lo != lo) or (m_hi != hi)
            if legal_violation:
                legal_bound_violations.append({
                    "key": k,
                    "py_bounds": [lo, hi],
                    "manifest_legal": [legal_lo, legal_hi],
                })
            if legal_violation or search_diff:
                bound_conflicts.append({
                    "key": k,
                    "py_bounds": [lo, hi],
                    "manifest_search": [m_lo, m_hi],
                    "manifest_legal": [legal_lo, legal_hi],
                    "legal_violation": legal_violation,
                })
            # M11-01: 严格以 C# 清单 SearchMin/SearchMax 作为优化器唯一权威搜索域，严禁被 Python 旧范围扩张
            new_lo = m_lo
            new_hi = m_hi
            if new_lo != lo or new_hi != hi:
                synced += 1
            updated.append((k, default, new_lo, new_hi, span))
        else:
            unmapped_keys.append(k)
            updated.append((k, default, lo, hi, span))
    manifest_passed = (
        len(specs) > 0
        and mapped_count == len(specs)
        and len(manifest_map) >= mapped_count
        and len(unmapped_keys) == 0
        and len(duplicate_keys) == 0
        and len(invalid_entries) == 0
        and len(legal_bound_violations) == 0
    )
    # M11-01: 清单校验失败时禁止其异常边界进入实际搜索或改写留任基线，原样退回未篡改的 specs
    final_specs = updated if manifest_passed else list(specs)
    return final_specs, {
        "export_succeeded": True,
        "passed": manifest_passed,
        "synced": synced if manifest_passed else 0,
        "mapped_count": mapped_count,
        "total_specs": len(specs),
        "manifest_total": len(manifest_map),
        "unmapped_keys": unmapped_keys,
        "duplicate_keys": duplicate_keys,
        "invalid_entries": invalid_entries,
        "bound_conflicts": bound_conflicts,
        "legal_bound_violations": legal_bound_violations,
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


def _paired_cluster_bootstrap_ci95(
    values: list[float],
    n_resamples: int = 2000,
    seed: int = 20261218,
    clamp_bounds: tuple[float, float] | None = None,
) -> tuple[float, float] | None:
    """对同种子完整四席轮换簇均值执行确定性配对重采样（Paired Cluster Bootstrap），输出 95% 百分位区间。"""
    n = len(values)
    if n < 2:
        return None
    rng = random.Random(seed)
    means: list[float] = []
    for _ in range(n_resamples):
        acc = 0.0
        for _i in range(n):
            acc += values[rng.randrange(n)]
        means.append(acc / n)
    means.sort()
    lo_idx = max(0, min(n_resamples - 1, int(0.025 * (n_resamples - 1))))
    hi_idx = max(0, min(n_resamples - 1, int(0.975 * (n_resamples - 1))))
    lo = means[lo_idx]
    hi = means[hi_idx]
    if clamp_bounds is not None:
        lo = max(clamp_bounds[0], min(clamp_bounds[1], lo))
        hi = max(clamp_bounds[0], min(clamp_bounds[1], hi))
    return (lo, hi)


def evaluate_fixed_opponent_seat_rotation(
    tag: str,
    mode: str,
    cand_vec: dict[str, float],
    fixed_opp_vec: dict[str, float] | None,
    seeds: list[int],
    work_dir: Path,
    sim_cmd: list[str],
    env: dict[str, str],
    cwd: str,
    governor: BuildQueueAwareCpuGovernor,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
    fixed_opp_cfg_path: Path | None = None,
) -> dict[str, Any]:
    """固定对手 + 同种子全 4 席位轮换（1 候选 vs 3 固定基线）：
    严格校验预期 (seed, cand_seat) 任务集合与四人有效成绩，按同种子完整 4 席位簇聚合统计个人胜利份额、
    对三对手平均分差与最高对手分差（leader margin），通过确定性同种子簇配对重采样输出 95% CI 与簇级 SE，
    同时分别报告 worker 有效耗时、墙钟耗时、模拟内耗时及完整失败清单。
    """
    rdir = work_dir / f"fixed_rot_{tag}"
    rdir.mkdir(parents=True, exist_ok=True)
    cfg_cand = rdir / "candidate.json"
    cfg_opp = rdir / "fixed_opponent.json"
    cfg_cand.write_text(json.dumps(build_highdim_bundle(mode, cand_vec, f"{tag}_cand"), ensure_ascii=False), encoding="utf-8")
    if fixed_opp_cfg_path is not None and Path(fixed_opp_cfg_path).is_file():
        shutil.copy2(fixed_opp_cfg_path, cfg_opp)
    else:
        cfg_opp.write_text(json.dumps(build_highdim_bundle(mode, fixed_opp_vec or {}, f"{tag}_fixed_opp"), ensure_ascii=False), encoding="utf-8")

    failures: list[dict[str, Any]] = []
    unique_seeds: list[int] = []
    seen_input_seeds: set[int] = set()
    for raw_s in (seeds or []):
        s_int = _strict_int(raw_s)
        if s_int is None:
            failures.append({"tag": tag, "seed": None, "seat": None, "error": f"invalid_input_seed:{raw_s!r}"})
            continue
        if s_int in seen_input_seeds:
            failures.append({"tag": tag, "seed": s_int, "seat": None, "error": f"duplicate_input_seed:{s_int}"})
            continue
        seen_input_seeds.add(s_int)
        unique_seeds.append(s_int)

    if not unique_seeds:
        failures.append({"tag": tag, "seed": None, "seat": None, "error": "empty_seed_list"})

    jobs: list[dict[str, Any]] = []
    expected_keys: set[tuple[int, int]] = set()
    for s in unique_seeds:
        for seat in (1, 2, 3, 4):
            seat_cfgs = [str(cfg_cand) if p == seat else str(cfg_opp) for p in (1, 2, 3, 4)]
            expected_keys.add((s, seat))
            jobs.append({
                "arena": "fixed_rot",
                "tag": f"{tag}_s{s}_p{seat}",
                "seed": s,
                "cand_seat": seat,
                "seat_configs": seat_cfgs,
                "out_json": rdir / f"rot_{s}_p{seat}.json",
            })

    rows = run_batch_jobs(sim_cmd, f"fixed_rot_{tag}", mode, jobs, env, cwd, governor, err_dir, hard_errors) if jobs else []
    total_games = len(jobs)
    seen_keys: set[tuple[int, int]] = set()
    valid_keys: set[tuple[int, int]] = set()
    by_seed: dict[int, dict[int, dict[str, float]]] = {}
    all_valid_records: list[dict[str, float]] = []
    batch_wall_ms: list[float] = []
    worker_active_ms: list[float] = []
    sim_game_ms: list[float] = []

    def _parse_optional_nonneg_ms(val: Any, scale: float = 1.0) -> float | None:
        fv = _strict_finite_float(val)
        if fv is None or fv < 0.0:
            return None
        try:
            scaled = fv * scale
            return scaled if (math.isfinite(scaled) and scaled >= 0.0) else None
        except OverflowError:
            return None

    for r in (rows or []):
        if not isinstance(r, dict):
            failures.append({"tag": tag, "seed": None, "seat": None, "error": f"invalid_row_type:{type(r).__name__}"})
            continue
        r_tag = str(r.get("tag") or tag)
        r_seed = _strict_int(r.get("seed"))
        r_seat = _strict_int(r.get("cand_seat"))
        if r_seed is None or r_seat is None:
            failures.append({"tag": r_tag, "seed": r.get("seed"), "seat": r.get("cand_seat"), "error": "invalid_non_int_seed_or_seat"})
            continue

        key = (r_seed, r_seat)
        if key not in expected_keys:
            failures.append({
                "tag": r_tag,
                "seed": r_seed,
                "seat": r_seat,
                "error": f"unexpected_job_key:({r_seed},{r_seat})",
            })
            continue
        if key in seen_keys:
            failures.append({
                "tag": r_tag,
                "seed": r_seed,
                "seat": r_seat,
                "error": f"duplicate_job_key:({r_seed},{r_seat})",
            })
            continue
        seen_keys.add(key)

        if r.get("ok") is not True:
            failures.append({
                "tag": r_tag,
                "seed": r_seed,
                "seat": r_seat,
                "rc": r.get("rc"),
                "error": str(r.get("error") or r.get("failure_reason") or f"batch_failed_rc={r.get('rc')}"),
            })
            continue

        try:
            scores_by_seat, winners, _ = _parse_strict_4p_game_row(r)
        except Exception as exc:
            failures.append({
                "tag": r_tag,
                "seed": r_seed,
                "seat": r_seat,
                "error": f"invalid_row_payload:{exc}",
            })
            continue

        ws_units = (12 // len(winners)) if (r_seat in winners) else 0
        ws = ws_units / 12.0
        cm_int = scores_by_seat[r_seat]
        opp_ints = [scores_by_seat[p] for p in (1, 2, 3, 4) if p != r_seat]
        opp_int_sum = sum(opp_ints)
        om = opp_int_sum / 3.0
        max_opp = max(opp_ints)
        # 全链路整数精确分子累计（3*cm - sum(opp)），彻底杜绝 /3.0 与浮点累计残差
        delta_num = 3 * cm_int - opp_int_sum
        delta = delta_num / 3.0
        leader_margin_int = cm_int - max_opp
        leader_margin = float(leader_margin_int)

        rec = {
            "win_share": ws,
            "win_units_12": ws_units,
            "cand_score_int": cm_int,
            "cand_score": float(cm_int),
            "opp_score_sum_int": opp_int_sum,
            "opp_score": om,
            "score_delta_num": delta_num,
            "score_delta": delta,
            "leader_margin_int": leader_margin_int,
            "leader_margin": leader_margin,
        }
        valid_keys.add(key)
        all_valid_records.append(rec)
        by_seed.setdefault(r_seed, {})[r_seat] = rec

        # 可选计时字段独立解析，不因异常计时或溢出破坏已校验对局成绩
        wall_ms = _parse_optional_nonneg_ms(r.get("wall_elapsed_ms"))
        active_ms = _parse_optional_nonneg_ms(r.get("worker_active_ms"))
        if active_ms is None:
            active_ms = _parse_optional_nonneg_ms(r.get("dt"), scale=1000.0)
        if wall_ms is None:
            wall_ms = active_ms
        if wall_ms is not None:
            batch_wall_ms.append(wall_ms)
        if active_ms is not None:
            worker_active_ms.append(active_ms)
        sim_ms = _parse_optional_nonneg_ms(r.get("sim_elapsed_ms"))
        if sim_ms is not None:
            sim_game_ms.append(sim_ms)

    # 显式补记批处理缺失的任务，防止缺局被静默忽略
    for j in jobs:
        key = (int(j["seed"]), int(j["cand_seat"]))
        if key not in seen_keys:
            failures.append({
                "tag": str(j["tag"]),
                "seed": key[0],
                "seat": key[1],
                "error": "missing_batch_result_row",
            })

    succeeded = len(valid_keys)

    # 按同种子完整 4 席位轮换簇汇总（保留同种子组内相关性，且所有均值使用完全一致的有效样本集合）
    cluster_win_units: list[int] = []
    cluster_win_shares: list[float] = []
    cluster_cand_score_sums: list[int] = []
    cluster_opp_score_sums: list[int] = []
    cluster_cand_scores: list[float] = []
    cluster_opp_scores: list[float] = []
    cluster_score_delta_nums: list[int] = []
    cluster_score_deltas: list[float] = []
    cluster_leader_margin_sums: list[int] = []
    cluster_leader_margins: list[float] = []
    complete_seed_clusters = 0
    incomplete_seed_clusters = 0
    for s in unique_seeds:
        seat_map = by_seed.get(s) or {}
        if all(p in seat_map for p in (1, 2, 3, 4)):
            complete_seed_clusters += 1
            c_win_u = sum(int(seat_map[p]["win_units_12"]) for p in (1, 2, 3, 4))
            cluster_win_units.append(c_win_u)
            cluster_win_shares.append(c_win_u / 48.0)
            c_cand_sum = sum(int(seat_map[p]["cand_score_int"]) for p in (1, 2, 3, 4))
            c_opp_sum = sum(int(seat_map[p]["opp_score_sum_int"]) for p in (1, 2, 3, 4))
            cluster_cand_score_sums.append(c_cand_sum)
            cluster_opp_score_sums.append(c_opp_sum)
            cluster_cand_scores.append(c_cand_sum / 4.0)
            cluster_opp_scores.append(c_opp_sum / 12.0)
            c_delta_num = 3 * c_cand_sum - c_opp_sum
            cluster_score_delta_nums.append(c_delta_num)
            cluster_score_deltas.append(c_delta_num / 12.0)
            c_lm_sum = sum(int(seat_map[p]["leader_margin_int"]) for p in (1, 2, 3, 4))
            cluster_leader_margin_sums.append(c_lm_sum)
            cluster_leader_margins.append(c_lm_sum / 4.0)
        else:
            incomplete_seed_clusters += 1

    if complete_seed_clusters > 0:
        sample_basis = "complete_seed_clusters"
        basis_games = 4 * len(cluster_win_units)
        win_units_12_sum: int = sum(cluster_win_units)
        mean_ws_raw = win_units_12_sum / (12.0 * basis_games)
        cand_score_sum: int | None = sum(cluster_cand_score_sums)
        opp_score_sum: int | None = sum(cluster_opp_score_sums)
        mean_cand_raw: float | None = cand_score_sum / float(basis_games)
        mean_opp_raw: float | None = opp_score_sum / (3.0 * basis_games)
        delta_num_sum: int = 3 * cand_score_sum - opp_score_sum
        mean_delta_raw = delta_num_sum / (3.0 * basis_games)
        leader_margin_sum: int | None = sum(cluster_leader_margin_sums)
        mean_margin_raw = leader_margin_sum / float(basis_games)
    elif all_valid_records:
        sample_basis = "partial_valid_games"
        basis_games = len(all_valid_records)
        win_units_12_sum = sum(int(x["win_units_12"]) for x in all_valid_records)
        mean_ws_raw = win_units_12_sum / (12.0 * basis_games)
        cand_score_sum = sum(int(x["cand_score_int"]) for x in all_valid_records)
        opp_score_sum = sum(int(x["opp_score_sum_int"]) for x in all_valid_records)
        mean_cand_raw = cand_score_sum / float(basis_games)
        mean_opp_raw = opp_score_sum / (3.0 * basis_games)
        delta_num_sum = 3 * cand_score_sum - opp_score_sum
        mean_delta_raw = delta_num_sum / (3.0 * basis_games)
        leader_margin_sum = sum(int(x["leader_margin_int"]) for x in all_valid_records)
        mean_margin_raw = leader_margin_sum / float(basis_games)
    else:
        sample_basis = "empty"
        win_units_12_sum = 0
        mean_ws_raw = 0.0
        cand_score_sum = None
        opp_score_sum = None
        mean_cand_raw = None
        mean_opp_raw = None
        delta_num_sum = 0
        mean_delta_raw = 0.0
        leader_margin_sum = None
        mean_margin_raw = 0.0

    ws_se: float | None = None
    ws_ci95: list[float] | None = None
    delta_se: float | None = None
    delta_ci95: list[float] | None = None
    margin_se: float | None = None
    margin_ci95: list[float] | None = None
    if len(cluster_win_shares) >= 2:
        ws_se_raw = _safe_cluster_se(cluster_win_shares)
        ws_se = round(ws_se_raw, 4) if ws_se_raw is not None else None
        ws_boot = _paired_cluster_bootstrap_ci95(cluster_win_shares, clamp_bounds=(0.0, 1.0))
        ws_ci95 = [round(ws_boot[0], 4), round(ws_boot[1], 4)] if ws_boot is not None else None

        delta_se_raw = _safe_cluster_se(cluster_score_deltas)
        delta_se = round(delta_se_raw, 3) if delta_se_raw is not None else None
        d_boot = _paired_cluster_bootstrap_ci95(cluster_score_deltas)
        delta_ci95 = [round(d_boot[0], 3), round(d_boot[1], 3)] if d_boot is not None else None

        margin_se_raw = _safe_cluster_se(cluster_leader_margins)
        margin_se = round(margin_se_raw, 3) if margin_se_raw is not None else None
        m_boot = _paired_cluster_bootstrap_ci95(cluster_leader_margins)
        margin_ci95 = [round(m_boot[0], 3), round(m_boot[1], 3)] if m_boot is not None else None

    def _pct_ms(values: list[float]) -> tuple[float | None, float | None]:
        if not values:
            return (None, None)
        sv = sorted(values)
        p50 = sv[len(sv) // 2]
        p95 = sv[min(len(sv) - 1, int(math.ceil(0.95 * len(sv))) - 1)]
        return (round(p50, 1), round(p95, 1))

    batch_p50_ms, batch_p95_ms = _pct_ms(batch_wall_ms)
    active_p50_ms, active_p95_ms = _pct_ms(worker_active_ms)
    sim_p50_ms, sim_p95_ms = _pct_ms(sim_game_ms)
    comp_rate_raw = (succeeded / total_games) if total_games > 0 else 0.0

    return {
        "tag": tag,
        "mode": mode,
        "seed_count": len(unique_seeds),
        "complete_seed_clusters": complete_seed_clusters,
        "incomplete_seed_clusters": incomplete_seed_clusters,
        "games_total": total_games,
        "games_succeeded": succeeded,
        "completion_rate": round(comp_rate_raw, 4),
        "completion_rate_raw": comp_rate_raw,
        "sample_basis": sample_basis,
        "baseline_expected_win_share": 0.25,
        "personal_win_units_12_sum": win_units_12_sum,
        "personal_win_share": round(mean_ws_raw, 4),
        "personal_win_share_raw": mean_ws_raw,
        "personal_win_share_cluster_se": ws_se,
        "personal_win_share_cluster_ci95": ws_ci95,
        "ci_method": "seed_cluster_paired_bootstrap_2000" if ws_ci95 is not None else "insufficient_clusters",
        "candidate_score_sum": cand_score_sum,
        "candidate_avg_score": round(mean_cand_raw, 3) if mean_cand_raw is not None else None,
        "candidate_avg_score_raw": mean_cand_raw,
        "opponent_score_sum": opp_score_sum,
        "opponent_avg_score": round(mean_opp_raw, 3) if mean_opp_raw is not None else None,
        "opponent_avg_score_raw": mean_opp_raw,
        "score_delta_num_sum": delta_num_sum,
        "score_delta_mean": round(mean_delta_raw, 3),
        "score_delta_mean_raw": mean_delta_raw,
        "score_delta_cluster_se": delta_se,
        "score_delta_cluster_ci95": delta_ci95,
        "leader_margin_sum": leader_margin_sum,
        "leader_margin_mean": round(mean_margin_raw, 3),
        "leader_margin_mean_raw": mean_margin_raw,
        "leader_margin_cluster_se": margin_se,
        "leader_margin_cluster_ci95": margin_ci95,
        "timing_source": "sim_elapsed_ms" if sim_p50_ms is not None else ("wall_elapsed_ms" if batch_p50_ms is not None else "unavailable"),
        "batch_wall_p50_ms": batch_p50_ms,
        "batch_wall_p95_ms": batch_p95_ms,
        "worker_active_p50_ms": active_p50_ms,
        "worker_active_p95_ms": active_p95_ms,
        "sim_game_p50_ms": sim_p50_ms,
        "sim_game_p95_ms": sim_p95_ms,
        "failures": failures,
    }


def _parse_ascii_pos_int32(tok: str) -> int | None:
    """严格解析 ASCII 正 int32 字符串（拒绝 Unicode ² 等上标数字及超长数字触发 int 限制异常）。"""
    if not tok or len(tok) > 10 or not tok.isascii() or not tok.isdigit():
        return None
    try:
        val = int(tok)
    except ValueError:
        return None
    return _strict_int32(val, min_val=1)


def _extract_arena_counts(doc: dict[str, Any], a_name: str) -> tuple[int | None, int | None, str | None]:
    """解析并校验单赛场完成局数 (ok, expected)：
    - 严格区分键缺失与显式 null（显式 null 绝不静默回退到字符串表示）；
    - 字符串解析限定 ASCII 正 int32（最多 10 位）并安全处理异常；
    - 数字计数与字符串 `ok_{arena}` 并存时必须严格一致。
    """
    exp_key = f"expected_{a_name}_games"
    ok_key = f"ok_{a_name}_count"
    str_key = f"ok_{a_name}"
    has_num = (exp_key in doc) or (ok_key in doc)
    has_str = str_key in doc
    if not has_num and not has_str:
        return None, None, f"{a_name}_missing_completeness"

    num_pair: tuple[int, int] | None = None
    if has_num:
        exp_i = _strict_int32(doc.get(exp_key), min_val=1)
        ok_i = _strict_int32(doc.get(ok_key), min_val=1)
        if exp_i is None or ok_i is None or ok_i != exp_i:
            return None, None, f"{a_name}_incomplete:{doc.get(ok_key)!r}/{doc.get(exp_key)!r}"
        num_pair = (ok_i, exp_i)

    str_pair: tuple[int, int] | None = None
    if has_str:
        raw_str = doc[str_key]
        if not isinstance(raw_str, str) or "/" not in raw_str:
            return None, None, f"{a_name}_ok_unparseable:{raw_str!r}"
        parts = raw_str.split("/", 1)
        a_i = _parse_ascii_pos_int32(parts[0].strip())
        b_i = _parse_ascii_pos_int32(parts[1].strip())
        if a_i is None or b_i is None:
            return None, None, f"{a_name}_ok_unparseable:{raw_str!r}"
        if a_i != b_i:
            return None, None, f"{a_name}_incomplete:{a_i}/{b_i}"
        str_pair = (a_i, b_i)

    if num_pair is not None and str_pair is not None and num_pair != str_pair:
        return None, None, f"{a_name}_count_string_mismatch:{num_pair[0]}/{num_pair[1]}!={str_pair[0]}/{str_pair[1]}"

    final_pair = num_pair if num_pair is not None else str_pair
    assert final_pair is not None
    return final_pair[0], final_pair[1], None


_CKPT_AUX_NONNULL_FLOATS = (
    "arena_4s_realtime",
    "arena_4s_fac_vp",
    "arena_4s_sty_vp",
    "arena_4s_built_fac",
    "arena_4s_leftover_gold",
    "table_avg",
    "table_winner_avg",
    "table_min_avg",
    "table_leftover_gold",
    "score_bot_realtime",
    "win_bot_realtime",
)
_CKPT_AUX_NULLABLE_FLOATS = (
    "arena_4s_mama_game_rt",
    "arena_4s_mama_seat_rt",
    "arena_4s_nomama_game_rt",
)
_CKPT_AUX_NONNEG_INTS = (
    "arena_4s_mama_games",
    "arena_4s_nomama_games",
)


def _check_checkpoint_integrity(doc: dict[str, Any], label: str, arena: str, reasons: list[str]) -> dict[str, int]:
    """统一核验双赛场检查点/盲测汇总的完整性证据：禁止缺失计数字段、缺失或非空 failures、残缺局数、矛盾表示、非有限辅助指标及异常辅助计数。"""
    counts: dict[str, int] = {}
    if not isinstance(doc, dict):
        reasons.append(f"{label}_invalid_dict")
        return counts
    if "failures" not in doc:
        reasons.append(f"{label}_missing_failures_field")
    else:
        fail_list = doc.get("failures")
        if isinstance(fail_list, list):
            if len(fail_list) > 0:
                reasons.append(f"{label}_has_failures:{len(fail_list)}")
        else:
            reasons.append(f"{label}_invalid_failures_field")

    arenas = ("4s", "2v2") if arena == "both" else (arena,)
    for a_name in arenas:
        ok_i, exp_i, err = _extract_arena_counts(doc, a_name)
        if err is not None:
            reasons.append(f"{label}_{err}")
        elif exp_i is not None:
            counts[a_name] = exp_i

    for k in _CKPT_AUX_NONNULL_FLOATS:
        if k in doc and _strict_finite_float(doc[k]) is None:
            reasons.append(f"{label}_non_finite_{k}")
    for k in _CKPT_AUX_NULLABLE_FLOATS:
        if k in doc and doc[k] is not None and _strict_finite_float(doc[k]) is None:
            reasons.append(f"{label}_non_finite_{k}")
    # m9-02 / m10-02 / m11-02: 校验辅助局数计数为严格非负 int32；
    # 只要出现任一项即核验 <= ok_4s_count、强制成对出现，并跨赛场入口校验与 4s 局数守恒
    aux_int_vals: dict[str, int] = {}
    for k in _CKPT_AUX_NONNEG_INTS:
        if k in doc:
            iv = _strict_int32(doc[k], min_val=0)
            if iv is None:
                reasons.append(f"{label}_invalid_int32_{k}:{doc[k]!r}")
            else:
                aux_int_vals[k] = iv
    has_mama_aux = "arena_4s_mama_games" in doc
    has_nomama_aux = "arena_4s_nomama_games" in doc
    if has_mama_aux or has_nomama_aux:
        n_4s_for_aux: int | None = counts.get("4s")
        aux_4s_err = False
        if n_4s_for_aux is None:
            if any(k in doc for k in ("expected_4s_games", "ok_4s_count", "ok_4s")):
                _, exp_4s_aux, err_4s_aux = _extract_arena_counts(doc, "4s")
                if err_4s_aux is not None:
                    reasons.append(f"{label}_aux_{err_4s_aux}")
                    aux_4s_err = True
                else:
                    n_4s_for_aux = exp_4s_aux
            else:
                # m12-03: 只要提供任意 4S 辅助局数，即要求存在可验证的 4S 总局数字段，禁止缺失全部 4S 局数时放行不可核验计数
                reasons.append(f"{label}_aux_missing_4s_games_count")
                aux_4s_err = True
        if n_4s_for_aux is not None:
            for k, iv in aux_int_vals.items():
                if iv > n_4s_for_aux:
                    reasons.append(f"{label}_{k}_exceeds_4s_games:{iv}>{n_4s_for_aux}")
        if has_mama_aux != has_nomama_aux:
            reasons.append(f"{label}_mama_games_incomplete_pair")
        elif not aux_4s_err and "arena_4s_mama_games" in aux_int_vals and "arena_4s_nomama_games" in aux_int_vals:
            if n_4s_for_aux is not None and (aux_int_vals["arena_4s_mama_games"] + aux_int_vals["arena_4s_nomama_games"] != n_4s_for_aux):
                reasons.append(
                    f"{label}_mama_games_sum_mismatch:{aux_int_vals['arena_4s_mama_games']}+{aux_int_vals['arena_4s_nomama_games']}!={n_4s_for_aux}"
                )
    # m21-03: 辅助统计生产语义核验（非负整数来源、mama/nomama 可空性及整体/分组实时分加权一致性）
    n_4s_sem: int | None = counts.get("4s")
    if n_4s_sem is None and any(k in doc for k in ("expected_4s_games", "ok_4s_count", "ok_4s")):
        _, exp_4s_sem, err_4s_sem = _extract_arena_counts(doc, "4s")
        if err_4s_sem is None:
            n_4s_sem = exp_4s_sem
    n_2v2_sem: int | None = counts.get("2v2")
    if n_2v2_sem is None and any(k in doc for k in ("expected_2v2_games", "ok_2v2_count", "ok_2v2")):
        _, exp_2v2_sem, err_2v2_sem = _extract_arena_counts(doc, "2v2")
        if err_2v2_sem is None:
            n_2v2_sem = exp_2v2_sem

    for nonneg_k, denom_n in (
        ("arena_4s_leftover_gold", (4 * n_4s_sem) if n_4s_sem is not None else None),
        ("arena_4s_built_fac", (4 * n_4s_sem) if n_4s_sem is not None else None),
        ("table_leftover_gold", (4 * n_2v2_sem) if n_2v2_sem is not None else None),
    ):
        if nonneg_k in doc:
            nv = _strict_finite_float(doc[nonneg_k])
            if nv is not None:
                if nv < 0.0:
                    reasons.append(f"{label}_negative_{nonneg_k}:{nv}")
                elif nv != round(nv, 2):
                    reasons.append(f"{label}_{nonneg_k}_not_2dec:{nv}")
                elif denom_n is not None and denom_n > 0:
                    if _feasible_rounded_int_sum_interval(nv, denom_n, 2, min_per_unit=0) is None:
                        reasons.append(f"{label}_{nonneg_k}_unrealizable_nonneg_int_avg:{nv}(seats={denom_n})")

    # m22-01 / m22-02 / m22-03: 辅助实时分独立整数来源校验（统一生产值域 [3*INT32_MIN, 3*INT32_MAX]，不依赖分组计数存在性，删除大数容差）
    tot_rt_rng_indep: tuple[int, int] | None = None
    rt_all_indep = _strict_finite_float(doc["arena_4s_realtime"]) if "arena_4s_realtime" in doc else None
    if rt_all_indep is not None and n_4s_sem is not None and n_4s_sem > 0:
        tot_rt_rng_indep = _feasible_rounded_int_sum_interval(
            rt_all_indep, 4 * n_4s_sem, 2, min_per_unit=_RT_SEAT_MIN, max_per_unit=_RT_SEAT_MAX,
        )
        if tot_rt_rng_indep is None:
            reasons.append(f"{label}_arena_4s_realtime_unrealizable:{rt_all_indep}(n={n_4s_sem})")
    if n_2v2_sem is not None and n_2v2_sem > 0:
        for rt_2v2_k in ("score_bot_realtime", "win_bot_realtime"):
            if rt_2v2_k in doc:
                rt_2v2_v = _strict_finite_float(doc[rt_2v2_k])
                if rt_2v2_v is not None:
                    if _feasible_rounded_int_sum_interval(
                        rt_2v2_v, 2 * n_2v2_sem, 2, min_per_unit=_RT_SEAT_MIN, max_per_unit=_RT_SEAT_MAX,
                    ) is None:
                        reasons.append(f"{label}_{rt_2v2_k}_unrealizable:{rt_2v2_v}(n={n_2v2_sem})")
    def _has_rt_subset_capacity_witness(
        rt_sub: float,
        total_seats: int,
        game_rt_rng: tuple[int, int] | None,
        precomputed_sub_rngs: list[tuple[int, int, int]] | None = None,
    ) -> bool:
        """m23-01 / m23-03 / m24-02: 判定席位子集实时分在给定总席位数与所属游戏共同整数区间下是否存在真实席位子集见证。"""
        if total_seats <= 0 or rt_sub != round(rt_sub, 2) or rt_sub < float(_RT_SEAT_MIN) or rt_sub > float(_RT_SEAT_MAX):
            return False
        if precomputed_sub_rngs is not None:
            for k_s, s_lo, s_hi in precomputed_sub_rngs:
                if k_s > total_seats:
                    break
                if game_rt_rng is None:
                    return True
                rem_s = total_seats - k_s
                need_lo = game_rt_rng[0] - rem_s * _RT_SEAT_MAX
                need_hi = game_rt_rng[1] - rem_s * _RT_SEAT_MIN
                if max(s_lo, need_lo) <= min(s_hi, need_hi):
                    return True
            if total_seats > 400:
                sub_rng = _feasible_rounded_int_sum_interval(
                    rt_sub, total_seats, 2, min_per_unit=_RT_SEAT_MIN, max_per_unit=_RT_SEAT_MAX,
                )
                if sub_rng is not None:
                    if game_rt_rng is None or max(sub_rng[0], game_rt_rng[0]) <= min(sub_rng[1], game_rt_rng[1]):
                        return True
            return False
        k_cands = list(range(1, min(total_seats, 400) + 1))
        if total_seats > 400:
            k_cands.append(total_seats)
        for k_s in k_cands:
            sub_rng = _feasible_rounded_int_sum_interval(
                rt_sub, k_s, 2, min_per_unit=_RT_SEAT_MIN, max_per_unit=_RT_SEAT_MAX,
            )
            if sub_rng is None:
                continue
            if game_rt_rng is None:
                return True
            rem_s = total_seats - k_s
            need_lo = game_rt_rng[0] - rem_s * _RT_SEAT_MAX
            need_hi = game_rt_rng[1] - rem_s * _RT_SEAT_MIN
            if max(sub_rng[0], need_lo) <= min(sub_rng[1], need_hi):
                return True
        return False

    if has_mama_aux and has_nomama_aux and "arena_4s_mama_games" in aux_int_vals and "arena_4s_nomama_games" in aux_int_vals:
        m_g = aux_int_vals["arena_4s_mama_games"]
        nm_g = aux_int_vals["arena_4s_nomama_games"]
        if m_g == 0:
            if "arena_4s_mama_game_rt" in doc and doc["arena_4s_mama_game_rt"] is not None:
                reasons.append(f"{label}_mama_game_rt_nonnull_when_zero_games:{doc['arena_4s_mama_game_rt']!r}")
            if "arena_4s_mama_seat_rt" in doc and doc["arena_4s_mama_seat_rt"] is not None:
                reasons.append(f"{label}_mama_seat_rt_nonnull_when_zero_games:{doc['arena_4s_mama_seat_rt']!r}")
        else:
            if "arena_4s_mama_game_rt" in doc and doc["arena_4s_mama_game_rt"] is None:
                reasons.append(f"{label}_mama_game_rt_null_when_positive_games:{m_g}")
        if nm_g == 0:
            if "arena_4s_nomama_game_rt" in doc and doc["arena_4s_nomama_game_rt"] is not None:
                reasons.append(f"{label}_nomama_game_rt_nonnull_when_zero_games:{doc['arena_4s_nomama_game_rt']!r}")
        else:
            if "arena_4s_nomama_game_rt" in doc and doc["arena_4s_nomama_game_rt"] is None:
                reasons.append(f"{label}_nomama_game_rt_null_when_positive_games:{nm_g}")

    # m24-01 / m24-02: 统一 4S 辅助实时分共同整数见证求解器（联立 g_m+g_n=N、S_m+S_n=S_all 与席位子集容量约束，无论分组计数是否缺省均要求共同见证）
    if n_4s_sem is not None and n_4s_sem > 0:
        has_rt_m_k = "arena_4s_mama_game_rt" in doc
        has_rt_nm_k = "arena_4s_nomama_game_rt" in doc
        has_rt_ms_k = "arena_4s_mama_seat_rt" in doc
        rt_m_val = _strict_finite_float(doc["arena_4s_mama_game_rt"]) if (has_rt_m_k and doc["arena_4s_mama_game_rt"] is not None) else None
        rt_nm_val = _strict_finite_float(doc["arena_4s_nomama_game_rt"]) if (has_rt_nm_k and doc["arena_4s_nomama_game_rt"] is not None) else None
        rt_ms_val = _strict_finite_float(doc["arena_4s_mama_seat_rt"]) if (has_rt_ms_k and doc["arena_4s_mama_seat_rt"] is not None) else None
        if any(v is not None for v in (rt_m_val, rt_nm_val, rt_ms_val)) or (has_rt_m_k or has_rt_nm_k or has_rt_ms_k):
            rt_bounds_ok = True
            for rk_n, rv_n in (
                ("arena_4s_mama_game_rt", rt_m_val),
                ("arena_4s_nomama_game_rt", rt_nm_val),
                ("arena_4s_mama_seat_rt", rt_ms_val),
            ):
                if rv_n is not None and (rv_n != round(rv_n, 2) or rv_n < float(_RT_SEAT_MIN) or rv_n > float(_RT_SEAT_MAX)):
                    reasons.append(f"{label}_{rk_n}_unrealizable:{rv_n}(n={n_4s_sem})")
                    rt_bounds_ok = False
            if rt_bounds_ok and (rt_all_indep is None or tot_rt_rng_indep is not None):
                exact_counts_ready = (
                    has_mama_aux and has_nomama_aux
                    and "arena_4s_mama_games" in aux_int_vals and "arena_4s_nomama_games" in aux_int_vals
                    and (aux_int_vals["arena_4s_mama_games"] + aux_int_vals["arena_4s_nomama_games"] == n_4s_sem)
                )
                if exact_counts_ready:
                    gm_lo = gm_hi = aux_int_vals["arena_4s_mama_games"]
                else:
                    gm_lo, gm_hi = 0, n_4s_sem
                    if has_rt_m_k:
                        if doc["arena_4s_mama_game_rt"] is None:
                            gm_hi = min(gm_hi, 0)
                        elif rt_m_val is not None:
                            gm_lo = max(gm_lo, 1)
                    if has_rt_nm_k:
                        if doc["arena_4s_nomama_game_rt"] is None:
                            gm_lo = max(gm_lo, n_4s_sem)
                        elif rt_nm_val is not None:
                            gm_hi = min(gm_hi, n_4s_sem - 1)
                    if rt_ms_val is not None:
                        gm_lo = max(gm_lo, 1)
                if gm_lo > gm_hi:
                    reasons.append(f"{label}_realtime_group_count_inconsistent:gm=[{gm_lo},{gm_hi}],n={n_4s_sem}")
                else:
                    c_lo, c_hi = gm_lo, gm_hi
                    if rt_all_indep is not None and rt_m_val is not None and rt_nm_val is not None:
                        diff_rt = rt_m_val - rt_nm_val
                        if abs(diff_rt) <= 1e-9:
                            if abs(rt_all_indep - rt_m_val) > 0.015:
                                c_lo, c_hi = 1, 0
                        else:
                            g_star = n_4s_sem * (rt_all_indep - rt_nm_val) / diff_rt
                            rad = max(32, int(math.ceil(0.015 * n_4s_sem / abs(diff_rt))) + 4)
                            c_lo = max(c_lo, int(math.floor(g_star)) - rad)
                            c_hi = min(c_hi, int(math.ceil(g_star)) + rad)
                    if c_lo > c_hi:
                        gm_cands: list[int] = []
                    elif (c_hi - c_lo) <= 32768:
                        # m25-01: 对收紧后的分组区间在常见及万级局数内完整穷举，杜绝唯一合法分组漏检
                        gm_cands = list(range(c_lo, c_hi + 1))
                    else:
                        cand_set: set[int] = set(range(c_lo, min(c_hi, c_lo + 32) + 1))
                        cand_set.update(range(max(c_lo, c_hi - 32), c_hi + 1))
                        for step_i in range(1, 64):
                            cand_set.add(c_lo + ((c_hi - c_lo) * step_i) // 64)
                        breakpoints: list[int] = []
                        if rt_all_indep is not None and rt_m_val is not None and rt_nm_val is not None and abs(rt_m_val - rt_nm_val) > 1e-9:
                            g_mid = int(round(n_4s_sem * (rt_all_indep - rt_nm_val) / (rt_m_val - rt_nm_val)))
                            breakpoints.append(g_mid)
                        if rt_ms_val is not None:
                            def_ms_hi = max(0.0, float(_RT_SEAT_MAX) - rt_ms_val - 0.0055)
                            def_ms_lo = max(0.0, rt_ms_val - float(_RT_SEAT_MIN) - 0.0055)
                            if rt_m_val is not None:
                                def_m_hi = float(_RT_SEAT_MAX) - rt_m_val + 0.0055
                                if def_m_hi > 1e-9 and def_ms_hi > 0.0:
                                    breakpoints.append(int(math.ceil(def_ms_hi / (4.0 * def_m_hi))))
                                def_m_lo = rt_m_val - float(_RT_SEAT_MIN) + 0.0055
                                if def_m_lo > 1e-9 and def_ms_lo > 0.0:
                                    breakpoints.append(int(math.ceil(def_ms_lo / (4.0 * def_m_lo))))
                            if rt_all_indep is not None and rt_nm_val is not None:
                                def_nm_hi = float(_RT_SEAT_MAX) - rt_nm_val - 0.0055
                                if def_nm_hi > 1e-9:
                                    tot_def_hi = 4.0 * n_4s_sem * max(0.0, float(_RT_SEAT_MAX) - rt_all_indep + 0.0055) - def_ms_hi
                                    breakpoints.append(n_4s_sem - int(math.floor(max(0.0, tot_def_hi) / (4.0 * def_nm_hi))))
                                def_nm_lo = rt_nm_val - float(_RT_SEAT_MIN) - 0.0055
                                if def_nm_lo > 1e-9:
                                    tot_def_lo = 4.0 * n_4s_sem * max(0.0, rt_all_indep - float(_RT_SEAT_MIN) + 0.0055) - def_ms_lo
                                    breakpoints.append(n_4s_sem - int(math.floor(max(0.0, tot_def_lo) / (4.0 * def_nm_lo))))
                        for bp in breakpoints:
                            bp_c = max(c_lo, min(c_hi, bp))
                            cand_set.update(range(max(c_lo, bp_c - 32), min(c_hi, bp_c + 32) + 1))
                        gm_cands = sorted(cand_set)

                    tot_rng_eff = tot_rt_rng_indep if tot_rt_rng_indep is not None else (4 * n_4s_sem * _RT_SEAT_MIN, 4 * n_4s_sem * _RT_SEAT_MAX)
                    rt_ms_precomp: list[tuple[int, int, int]] | None = None
                    if rt_ms_val is not None and gm_cands:
                        max_k_pre = min(4 * max(gm_cands), 400)
                        rt_ms_precomp = []
                        for k_s in range(1, max_k_pre + 1):
                            sr_p = _feasible_rounded_int_sum_interval(
                                rt_ms_val, k_s, 2, min_per_unit=_RT_SEAT_MIN, max_per_unit=_RT_SEAT_MAX,
                            )
                            if sr_p is not None:
                                rt_ms_precomp.append((k_s, sr_p[0], sr_p[1]))
                    joint_rt_found = False
                    for g_m_c in gm_cands:
                        g_n_c = n_4s_sem - g_m_c
                        if g_m_c == 0:
                            if rt_m_val is not None or rt_ms_val is not None:
                                continue
                            m_rng_c: tuple[int, int] | None = (0, 0)
                        elif rt_m_val is not None:
                            m_rng_c = _feasible_rounded_int_sum_interval(rt_m_val, 4 * g_m_c, 2, min_per_unit=_RT_SEAT_MIN, max_per_unit=_RT_SEAT_MAX)
                        else:
                            m_rng_c = (4 * g_m_c * _RT_SEAT_MIN, 4 * g_m_c * _RT_SEAT_MAX)
                        if m_rng_c is None:
                            continue

                        if g_n_c == 0:
                            if rt_nm_val is not None:
                                continue
                            nm_rng_c: tuple[int, int] | None = (0, 0)
                        elif rt_nm_val is not None:
                            nm_rng_c = _feasible_rounded_int_sum_interval(rt_nm_val, 4 * g_n_c, 2, min_per_unit=_RT_SEAT_MIN, max_per_unit=_RT_SEAT_MAX)
                        else:
                            nm_rng_c = (4 * g_n_c * _RT_SEAT_MIN, 4 * g_n_c * _RT_SEAT_MAX)
                        if nm_rng_c is None:
                            continue

                        # m24-02: 按 S_m + S_n = S_all 收紧共同 mama 组整数总分区间，再校验席位子集容量
                        eff_m_lo = max(m_rng_c[0], tot_rng_eff[0] - nm_rng_c[1])
                        eff_m_hi = min(m_rng_c[1], tot_rng_eff[1] - nm_rng_c[0])
                        if eff_m_lo > eff_m_hi:
                            continue
                        if rt_ms_val is not None:
                            if g_m_c <= 0 or not _has_rt_subset_capacity_witness(
                                rt_ms_val, 4 * g_m_c, (eff_m_lo, eff_m_hi), precomputed_sub_rngs=rt_ms_precomp,
                            ):
                                continue
                        joint_rt_found = True
                        break
                    if not joint_rt_found:
                        reasons.append(
                            f"{label}_realtime_joint_witness_infeasible:all={rt_all_indep},mama={rt_m_val},nomama={rt_nm_val},seat={rt_ms_val},n={n_4s_sem}"
                        )
    return counts


def _is_realizable_2v2_single_game_with_extremes(
    w_units: int,
    w_sum: int,
    s_sum: int,
    t_win: int,
    t_min: int,
) -> bool:
    """M14-02: 单局 2v2 已知 (U_W, K_W, K_S, T, R) 的精确充要可实现判定（覆盖同分后续决胜的任意非空最高分子集与 int32 边界）。"""
    if not (_INT32_MIN <= t_min <= t_win <= _INT32_MAX):
        return False
    if w_sum < 2 * t_min or w_sum > 2 * t_win or s_sum < 2 * t_min or s_sum > 2 * t_win:
        return False
    if w_units == 8:
        return w_sum == 2 * t_win and s_sum == t_win + t_min
    if w_units == 4:
        return s_sum == 2 * t_win and w_sum == t_win + t_min
    if w_units == 6:
        w2 = w_sum - t_win
        s2 = s_sum - t_win
        return (t_min <= w2 <= t_win) and (t_min <= s2 <= t_win) and (w2 == t_min or s2 == t_min or t_win == t_min)
    if w_units == 12:
        w2 = w_sum - t_win
        if not (t_min <= w2 <= t_win):
            return False
        if w2 == t_min or t_win == t_min:
            return True
        return s_sum <= t_win + t_min
    if w_units == 0:
        s2 = s_sum - t_win
        if not (t_min <= s2 <= t_win):
            return False
        if s2 == t_min or t_win == t_min:
            return True
        return w_sum <= t_win + t_min
    return False


def _is_realizable_2v2_single_game(
    w_units: int,
    w_sum: int,
    s_sum: int,
    t_win: int | None,
    t_min: int | None,
) -> bool:
    """M14-02: 单局 2v2 在任意 (t_win, t_min) 缺失/并存组合下的精确充要可实现判定。"""
    if w_units not in (0, 4, 6, 8, 12):
        return False
    if t_win is not None and t_min is not None:
        return _is_realizable_2v2_single_game_with_extremes(w_units, w_sum, s_sum, t_win, t_min)
    if t_win is not None:
        if w_units == 8:
            r_cand = s_sum - t_win
        elif w_units == 4:
            r_cand = w_sum - t_win
        elif w_units == 6:
            r_cand = min(t_win, w_sum - t_win, s_sum - t_win)
        elif w_units == 12:
            r_cand = min(t_win, w_sum - t_win, s_sum // 2)
        else:
            r_cand = min(t_win, s_sum - t_win, w_sum // 2)
        return _is_realizable_2v2_single_game_with_extremes(w_units, w_sum, s_sum, t_win, r_cand)
    if t_min is not None:
        if w_units == 8:
            if w_sum % 2 != 0:
                return False
            return _is_realizable_2v2_single_game_with_extremes(8, w_sum, s_sum, w_sum // 2, t_min)
        if w_units == 4:
            if s_sum % 2 != 0:
                return False
            return _is_realizable_2v2_single_game_with_extremes(4, w_sum, s_sum, s_sum // 2, t_min)
        if w_units == 6:
            return any(
                _is_realizable_2v2_single_game_with_extremes(6, w_sum, s_sum, t_cand, t_min)
                for t_cand in (t_min, w_sum - t_min, s_sum - t_min)
            )
        if w_units == 12:
            t_cand = min(w_sum - t_min, _INT32_MAX)
            return _is_realizable_2v2_single_game_with_extremes(12, w_sum, s_sum, t_cand, t_min)
        t_cand = min(s_sum - t_min, _INT32_MAX)
        return _is_realizable_2v2_single_game_with_extremes(0, w_sum, s_sum, t_cand, t_min)
    # 两者均未提供：构造可行最小最高分
    if w_units == 8:
        if w_sum % 2 != 0:
            return False
        t_cand = w_sum // 2
        return _is_realizable_2v2_single_game_with_extremes(8, w_sum, s_sum, t_cand, s_sum - t_cand)
    if w_units == 4:
        if s_sum % 2 != 0:
            return False
        t_cand = s_sum // 2
        return _is_realizable_2v2_single_game_with_extremes(4, w_sum, s_sum, t_cand, w_sum - t_cand)
    t_cand = max((w_sum + 1) // 2, (s_sum + 1) // 2)
    return _is_realizable_2v2_single_game(w_units, w_sum, s_sum, t_cand, None)


def _2v2_unit_range_forces_every_game_win(u_lo: int, u_hi: int, n_games: int) -> bool:
    """M15-01: 精确 O(1) 判定区间 [u_lo, u_hi] 内所有 N 局可达 2v2 胜利单位是否均不可能在 N-1 局内组成（即每局必获正胜利份额）。
    因为 R_N \\ R_{N-1} = {12*(N-1)-2} U {12*(N-1)+2, ..., 12*N}，u_lo 与 u_hi 均为 R_N 元素时：
    - 若 u_lo > 12*(N-1)，全部元素均大于 12*(N-1) -> True；
    - 若 u_lo == 12*(N-1)-2，仅当区间不包含 12*(N-1)（即 u_hi < 12*(N-1)）时无 N-1 局可达解 -> True；
    - 否则 u_lo ∈ R_{N-1}，允许至少一局为 0 单位 -> False。
    """
    if n_games <= 0 or u_lo > u_hi:
        return False
    if n_games == 1:
        return u_lo > 0
    cap_prev = 12 * (n_games - 1)
    if u_lo > cap_prev:
        return True
    if u_lo == cap_prev - 2:
        return u_hi < cap_prev
    return False


def _parse_margin_bounds(
    doc: dict[str, Any],
    n_2v2: int,
    label: str,
    reasons: list[str],
    *,
    known_margin_sum: int | None = None,
) -> tuple[int, int] | None:
    """m21-02: 解析 win_vs_score_margin(_raw) 对应的精确整数差值区间 [m_lo, m_hi]（用于 K_W - K_S）。
    - 当 W、S 精确整数总分均已存在时，优先校验 known_margin_sum = W - S 与报告浮点商一致，绝不通过浮点乘法覆盖精确整数；
    - 当仅提供原始浮点时，使用精确有理数反演返回完整整数原像区间 [m_lo, m_hi]，避免 >2^53 浮点精度截断误拒合法大样本。
    """
    m_val = _parse_metric_pair(doc, "win_vs_score_margin_raw", "win_vs_score_margin", label, reasons, disp_decimals=2, required=False)
    if m_val is None or n_2v2 <= 0:
        return None
    seats = 2 * n_2v2
    min_m_sum = (_INT32_MIN - _INT32_MAX) * seats
    max_m_sum = (_INT32_MAX - _INT32_MIN) * seats
    if "win_vs_score_margin_raw" in doc:
        if m_val < float(_INT32_MIN - _INT32_MAX) - 1.0 or m_val > float(_INT32_MAX - _INT32_MIN) + 1.0:
            reasons.append(f"{label}_margin_inconsistent")
            return None
        if known_margin_sum is not None:
            if not _float_matches_exact_ratio(m_val, known_margin_sum, seats):
                reasons.append(f"{label}_margin_inconsistent")
                return None
            if "win_vs_score_margin" in doc:
                md = _strict_finite_float(doc["win_vs_score_margin"])
                exp_md = round(known_margin_sum / float(seats), 2)
                if md is None or not _float_matches_rounded_display(md, exp_md, 2):
                    reasons.append(f"{label}_margin_inconsistent")
                    return None
            return (known_margin_sum, known_margin_sum)
        m_bounds = _feasible_raw_ratio_int_interval(m_val, seats, min_sum=min_m_sum, max_sum=max_m_sum)
        if m_bounds is None:
            reasons.append(f"{label}_margin_inconsistent")
            return None
        if "win_vs_score_margin" in doc:
            md = _strict_finite_float(doc["win_vs_score_margin"])
            exp_lo = round(m_bounds[0] / float(seats), 2)
            exp_hi = round(m_bounds[1] / float(seats), 2)
            if md is None or (
                not _float_matches_rounded_display(md, exp_lo, 2)
                and not _float_matches_rounded_display(md, exp_hi, 2)
            ):
                reasons.append(f"{label}_margin_inconsistent")
                return None
        return m_bounds
    m_bounds = _feasible_rounded_int_sum_interval(
        m_val, seats, 2,
        min_per_unit=(_INT32_MIN - _INT32_MAX),
        max_per_unit=(_INT32_MAX - _INT32_MIN),
    )
    if m_bounds is None:
        reasons.append(f"{label}_margin_inconsistent")
        return None
    return m_bounds


def _single_game_has_valid_w_for_s(
    u_v: int,
    s_v: int,
    w_lo: int,
    w_hi: int,
    tw_bounds: tuple[int, int],
    tm_bounds: tuple[int, int],
    tot_bounds: tuple[int, int] | None = None,
    m_bounds: tuple[int, int] | None = None,
) -> bool:
    """M18-03: 单局 2v2 (N=1) 给定 (u_v, s_v) 时，O(1) 无视 W 区间宽度精确充要判定是否存在合法 (w_v, T, R) 满足五档可实现性与全部耦合约束。"""
    if u_v not in (0, 4, 6, 8, 12):
        return False
    tw_lo = max(_INT32_MIN, tw_bounds[0])
    tw_hi = min(_INT32_MAX, tw_bounds[1])
    tm_lo = max(_INT32_MIN, tm_bounds[0])
    tm_hi = min(_INT32_MAX, tm_bounds[1])
    if tw_lo > tw_hi or tm_lo > tm_hi:
        return False
    wl = max(w_lo, 2 * tm_lo, 2 * _INT32_MIN)
    wh = min(w_hi, 2 * tw_hi, 2 * _INT32_MAX)
    if tot_bounds is not None:
        wl = max(wl, tot_bounds[0] - s_v)
        wh = min(wh, tot_bounds[1] - s_v)
    if m_bounds is not None:
        wl = max(wl, s_v + m_bounds[0])
        wh = min(wh, s_v + m_bounds[1])
    if wl > wh:
        return False
    if s_v < 2 * tm_lo or s_v > 2 * tw_hi:
        return False

    if u_v == 4:
        # 1W + 2S 并列最高分 T -> K_S = 2*T (必为偶数!), K_W = T + R, R <= T
        if s_v % 2 != 0:
            return False
        t_v = s_v // 2
        if not (tw_lo <= t_v <= tw_hi):
            return False
        r_lo = max(tm_lo, wl - t_v)
        r_hi = min(tm_hi, t_v, wh - t_v)
        return r_lo <= r_hi

    if u_v == 8:
        # 2W + 1S 并列最高分 T -> K_W = 2*T (必为偶数!), K_S = T + R, R <= T
        t_lo = max(tw_lo, (wl + 1) // 2, (s_v + 1) // 2, s_v - tm_hi)
        t_hi = min(tw_hi, wh // 2, s_v - tm_lo)
        return t_lo <= t_hi

    if u_v == 6:
        # 1W + 1S 并列最高分 T: s2 = s_v - T, w2 = w_v - T, R = min(w2, s2) in [tm_lo, tm_hi]
        # 情形 6a: R = s2 <= w2 <= T  <=>  s_v <= w_v <= 2*T, tm_lo <= s_v - T <= tm_hi, T >= ceil(s_v/2)
        wl_a = max(wl, s_v)
        if wl_a <= wh:
            t_lo_a = max(tw_lo, (s_v + 1) // 2, (wl_a + 1) // 2, s_v - tm_hi)
            t_hi_a = min(tw_hi, s_v - tm_lo)
            if t_lo_a <= t_hi_a:
                return True
        # 情形 6b: R = w2 <= s2 <= T  <=>  w_v <= s_v, T + tm_lo <= w_v <= T + tm_hi, s_v - T >= tm_lo, T >= ceil(s_v/2)
        wh_b = min(wh, s_v)
        if wl <= wh_b:
            t_lo_b = max(tw_lo, (s_v + 1) // 2, wl - tm_hi)
            t_hi_b = min(tw_hi, s_v - tm_lo, wh_b - tm_lo)
            if t_lo_b <= t_hi_b:
                return True
        return False

    if u_v == 12:
        # 与 _is_realizable_2v2_single_game_with_extremes(12, w_v, s_v, T, R) 严格等价:
        # 需 T in [max(tw_lo, ceil(s_v/2)), tw_hi], R in [tm_lo, min(tm_hi, s_v//2)], R <= T,
        # w2 = w_v - T in [R, T], 且 (w2 == R 或 T == R 或 s_v <= T + R)
        t_lo_12 = max(tw_lo, (s_v + 1) // 2, (wl + 1) // 2)
        t_hi_12 = tw_hi
        r_hi_base = min(tm_hi, s_v // 2)
        if t_lo_12 > t_hi_12 or tm_lo > r_hi_base:
            return False
        # 情形 12a: w_v == T + R (即 w2 == R; 也涵盖 T == R)
        # 需存在 T in [t_lo_12, t_hi_12], R in [tm_lo, min(r_hi_base, T)] 使 wl <= T + R <= wh
        # 对固定 T, R 区间 [max(tm_lo, wl - T), min(r_hi_base, T, wh - T)] 非空
        cands_12a = [
            t_lo_12, t_hi_12,
            (wl + 1) // 2, wl // 2, (wh + 1) // 2, wh // 2,
            wl - tm_lo, wl - r_hi_base, wh - tm_lo, wh - r_hi_base,
            r_hi_base, r_hi_base - 1, r_hi_base + 1,
        ]
        for t_raw in cands_12a:
            t_v = max(t_lo_12, min(t_hi_12, t_raw))
            if max(tm_lo, wl - t_v) <= min(r_hi_base, t_v, wh - t_v):
                return True
        # 情形 12b: s_v <= T + R 且存在 w_v in [wl, wh] 满足 T + R <= w_v <= 2*T  <=>  T + R <= wh 且 s_v <= T + R
        if wh >= s_v:
            cands_12b = [
                t_lo_12, t_hi_12,
                (s_v + 1) // 2, s_v // 2, (wh + 1) // 2, wh // 2,
                s_v - tm_lo, s_v - r_hi_base, wh - tm_lo, wh - r_hi_base,
                r_hi_base, r_hi_base - 1, r_hi_base + 1,
            ]
            for t_raw in cands_12b:
                t_v = max(t_lo_12, min(t_hi_12, t_raw))
                if max(tm_lo, s_v - t_v) <= min(r_hi_base, t_v, wh - t_v):
                    return True
        return False

    # u_v == 0: 与 _is_realizable_2v2_single_game_with_extremes(0, w_v, s_v, T, R) 严格等价:
    # s2 = s_v - T in [R, T], 且 (s2 == R 或 T == R 或 w_v <= T + R), 且 2*R <= w_v <= 2*T
    t_lo_0 = max(tw_lo, (s_v + 1) // 2, (wl + 1) // 2)
    t_hi_0 = min(tw_hi, s_v - tm_lo)
    if t_lo_0 > t_hi_0:
        return False
    # 情形 0a: s2 == R (即 R = s_v - T in [tm_lo, tm_hi], 2*R <= wh)
    t_lo_0a = max(t_lo_0, s_v - tm_hi, s_v - (wh // 2))
    if t_lo_0a <= t_hi_0:
        return True
    # 情形 0b: w_v <= T + R 且 2*R <= w_v, R <= min(tm_hi, s_v - T, T), w_v in [wl, wh]
    # 存在 w_v in [wl, wh] 满足 2*R <= w_v <= T + R  <=>  R <= wh // 2 且 T + R >= wl
    r_hi_0b = min(tm_hi, wh // 2)
    if tm_lo <= r_hi_0b:
        cands_0b = [
            t_lo_0, t_hi_0,
            (wl + 1) // 2, wl // 2, (s_v + 1) // 2, s_v // 2,
            wl - tm_lo, wl - r_hi_0b, s_v - tm_lo, s_v - r_hi_0b,
            r_hi_0b, r_hi_0b - 1, r_hi_0b + 1,
        ]
        for t_raw in cands_0b:
            t_v = max(t_lo_0, min(t_hi_0, t_raw))
            if max(tm_lo, wl - t_v) <= min(r_hi_0b, s_v - t_v, t_v):
                return True
    return False


def _has_int_2d_strip(
    x_lo: int,
    x_hi: int,
    lower_lines: list[tuple[int, int]],
    upper_lines: list[tuple[int, int]],
) -> bool:
    """精确 O(|L|*|U|) 判定是否存在整数 (x, y) 满足 x ∈ [x_lo, x_hi] 且 max(a*x+b) <= y <= min(c*x+d)。"""
    lo, hi = x_lo, x_hi
    if lo > hi:
        return False
    for a, b in lower_lines:
        for c, d in upper_lines:
            k = a - c
            rhs = d - b
            if k == 0:
                if rhs < 0:
                    return False
            elif k > 0:
                hi = min(hi, rhs // k)
            else:
                nk = -k
                lo = max(lo, (-rhs + nk - 1) // nk)
            if lo > hi:
                return False
    return lo <= hi


def _has_int_2d_linear_feasible(
    t_lo: int,
    t_hi: int,
    ineqs: list[tuple[int, int, int]],
) -> bool:
    """M20-01: 精确 O(1) 模 6 分解判定是否存在整数 (T, R) 满足 T ∈ [t_lo, t_hi] 及全部线性不等式 a*T + b*R <= c
    （要求含 T 项的不等式满足 |b| <= 3，不含 T 项的不等式允许任意 b != 0）。
    """
    lo_t, hi_t = t_lo, t_hi
    if lo_t > hi_t:
        return False
    r_ineqs: list[tuple[int, int, int]] = []
    for a, b, c in ineqs:
        if b == 0:
            if a == 0:
                if c < 0:
                    return False
            elif a > 0:
                hi_t = min(hi_t, c // a)
            else:
                na = -a
                lo_t = max(lo_t, (-c + na - 1) // na)
            if lo_t > hi_t:
                return False
        elif a == 0:
            if b > 0:
                r_ineqs.append((0, 1, c // b))
            else:
                nb = -b
                r_lo_c = (-c + nb - 1) // nb
                r_ineqs.append((0, -1, -r_lo_c))
        else:
            r_ineqs.append((a, b, c))
    for rem in range(6):
        q_lo = (lo_t - rem + 5) // 6
        q_hi = (hi_t - rem) // 6
        if q_lo > q_hi:
            continue
        lower_lines: list[tuple[int, int]] = []
        upper_lines: list[tuple[int, int]] = []
        for a, b, c in r_ineqs:
            if b > 0:
                upper_lines.append(((-a) * (6 // b), (c - a * rem) // b))
            else:
                d = -b
                lower_lines.append((a * (6 // d), (a * rem - c + d - 1) // d))
        if _has_int_2d_strip(q_lo, q_hi, lower_lines, upper_lines):
            return True
    return False


def _has_int_2d_linear_feasible_lcm(
    t_lo: int,
    t_hi: int,
    ineqs: list[tuple[int, int, int]],
) -> bool:
    """M22-01: 精确 O(1) 模 L=lcm(|b_i|) 分解判定是否存在整数 (qx, qy) 满足 qx ∈ [t_lo, t_hi] 及全部线性不等式 a*qx + b*qy <= c
    （先按 gcd(|a|, |b|) 精确整数约简，再对每个余类调用 O(1) 凸包/下上包络带判定 _has_int_2d_strip）。
    """
    lo_t, hi_t = t_lo, t_hi
    if lo_t > hi_t:
        return False
    r_ineqs: list[tuple[int, int, int]] = []
    denoms: set[int] = set()
    for a, b, c in ineqs:
        if b == 0:
            if a == 0:
                if c < 0:
                    return False
            elif a > 0:
                hi_t = min(hi_t, c // a)
            else:
                na = -a
                lo_t = max(lo_t, (-c + na - 1) // na)
            if lo_t > hi_t:
                return False
        elif a == 0:
            if b > 0:
                r_ineqs.append((0, 1, c // b))
            else:
                nb = -b
                r_lo_c = (-c + nb - 1) // nb
                r_ineqs.append((0, -1, -r_lo_c))
        else:
            g = math.gcd(abs(a), abs(b))
            a //= g
            b //= g
            c //= g
            r_ineqs.append((a, b, c))
            denoms.add(abs(b))
    lcm_mod = 1
    for d in denoms:
        lcm_mod = math.lcm(lcm_mod, d)
    if (hi_t - lo_t + 1) <= lcm_mod and (hi_t - lo_t) <= 64:
        for tv in range(lo_t, hi_t + 1):
            r_lo_v: int | None = None
            r_hi_v: int | None = None
            for a, b, c in r_ineqs:
                if b > 0:
                    ub = (c - a * tv) // b
                    r_hi_v = ub if r_hi_v is None else min(r_hi_v, ub)
                else:
                    d = -b
                    lb = (a * tv - c + d - 1) // d
                    r_lo_v = lb if r_lo_v is None else max(r_lo_v, lb)
            if r_lo_v is None or r_hi_v is None or r_lo_v <= r_hi_v:
                return True
        return False
    for rem in range(lcm_mod):
        q_lo = (lo_t - rem + lcm_mod - 1) // lcm_mod
        q_hi = (hi_t - rem) // lcm_mod
        if q_lo > q_hi:
            continue
        lower_lines: list[tuple[int, int]] = []
        upper_lines: list[tuple[int, int]] = []
        for a, b, c in r_ineqs:
            if b > 0:
                upper_lines.append(((-a) * (lcm_mod // b), (c - a * rem) // b))
            else:
                d = -b
                lower_lines.append((a * (lcm_mod // d), (a * rem - c + d - 1) // d))
        if _has_int_2d_strip(q_lo, q_hi, lower_lines, upper_lines):
            return True
    return False


def _ceil_div_pos(a: int, b: int) -> int:
    return (a + b - 1) // b if a > 0 else 0


def _check_2v2_exact_interval_O1(
    n_2v2: int,
    span_b: int,
    u_v: int,
    a_lo: int,
    a_hi: int,
    e_lo: int,
    e_hi: int,
    t_shift: int,
    r_shift: int,
) -> bool:
    """M22-01: 任意局数 N >= 1、任意跨度 B > 0 的 2v2 五档离散分解与逐局四席成绩联合充要判定（O(1) 精确无松弛）。
    给定偏移至 [0, B] 的 (T_shift, R_shift) 与缺口区间 A = 2T - W ∈ [a_lo, a_hi]、E = 2T - S ∈ [e_lo, e_hi]，
    充要判定是否存在 N 局真实 int32 四席对局满足总胜利单位 U、桌面极值和 (T, R) 与两侧总分落入指定区间。
    """
    if n_2v2 <= 0 or span_b <= 0:
        return False
    d_val = t_shift - r_shift
    if d_val < 0 or r_shift < 0 or t_shift > n_2v2 * span_b:
        return False
    a_lo = max(0, a_lo)
    a_hi = min(2 * d_val, a_hi)
    e_lo = max(0, e_lo)
    e_hi = min(2 * d_val, e_hi)
    if a_lo > a_hi or e_lo > e_hi or a_hi + e_hi < d_val:
        return False
    if u_v < 0 or u_v > 12 * n_2v2 or (u_v % 2) != 0:
        return False
    if u_v in (2, 12 * n_2v2 - 2):
        return False
    n6 = 1 if (u_v % 4 == 2) else 0
    m_u = (u_v - 6 * n6) // 4
    n0_rem = n_2v2 - n6
    if n0_rem < 0 or m_u < 0:
        return False

    c_a = _ceil_div_pos(d_val - a_hi, span_b)
    c_e = _ceil_div_pos(d_val - e_hi, span_b)
    d_hi = min(d_val, (3 * d_val - a_lo - e_lo) // 2)
    c1 = 2 * d_val - a_lo
    c2 = 2 * d_val - e_lo
    if d_hi < 0 or c1 < 0 or c2 < 0:
        return False

    def _lin_le(lf1: tuple[int, int, int], lf2: tuple[int, int, int]) -> tuple[int, int, int]:
        return (lf1[0] - lf2[0], lf1[1] - lf2[1], lf2[2] - lf1[2])

    def _lin_add(lf1: tuple[int, int, int], lf2: tuple[int, int, int]) -> tuple[int, int, int]:
        return (lf1[0] + lf2[0], lf1[1] + lf2[1], lf1[2] + lf2[2])

    def _lin_sub(lf1: tuple[int, int, int], lf2: tuple[int, int, int]) -> tuple[int, int, int]:
        return (lf1[0] - lf2[0], lf1[1] - lf2[1], lf1[2] - lf2[2])

    def _lin_scale(k: int, lf: tuple[int, int, int]) -> tuple[int, int, int]:
        return (k * lf[0], k * lf[1], k * lf[2])

    def _lin_const(c: int) -> tuple[int, int, int]:
        return (0, 0, c)

    zero_lf = (0, 0, 0)
    for rx in (0, 1, 2):
        ry = ((m_u - rx) * 2) % 3
        cz = (m_u - rx - 2 * ry) // 3
        c0 = n0_rem - rx - ry - cz
        cm = n_2v2 - rx - ry
        qx_hi = (n0_rem - rx) // 3
        if qx_hi < 0:
            continue

        lf_x = (3, 0, rx)
        lf_y = (0, 3, ry)
        lf_z = (-1, -2, cz)
        lf_w0 = (-2, -1, c0)
        lf_mp = (-3, -3, cm)

        base_ineqs = [
            _lin_le(zero_lf, lf_x),
            _lin_le(zero_lf, lf_y),
            _lin_le(zero_lf, lf_z),
            _lin_le(zero_lf, lf_w0),
            _lin_le(_lin_const(e_lo - d_val), _lin_scale(span_b, lf_z)),
            _lin_le(_lin_const(a_lo - d_val), _lin_scale(span_b, lf_w0)),
        ]
        u4_list = [_lin_scale(span_b, lf_x), _lin_const(a_hi), _lin_add(_lin_scale(span_b, lf_z), _lin_const(d_val - e_lo))]
        u8_list = [_lin_scale(span_b, lf_y), _lin_const(e_hi), _lin_add(_lin_scale(span_b, lf_w0), _lin_const(d_val - a_lo))]

        def _check_regime(
            lf_l4: tuple[int, int, int],
            lf_l8: tuple[int, int, int],
            lf_smin: tuple[int, int, int],
            extra: list[tuple[int, int, int]],
        ) -> bool:
            ineqs = list(base_ineqs) + list(extra)
            ineqs.append(_lin_le(lf_smin, _lin_const(d_hi)))
            ineqs.append(_lin_le(_lin_scale(3, lf_smin), _lin_const(c1 + c2)))
            ineqs.append(_lin_le(_lin_add(lf_l4, lf_l8), lf_smin))
            ineqs.append(_lin_le(_lin_add(lf_smin, lf_l4), _lin_const(c2)))
            ineqs.append(_lin_le(_lin_add(lf_smin, lf_l8), _lin_const(c1)))
            for u4 in u4_list:
                ineqs.append(_lin_le(lf_l4, u4))
                ineqs.append(_lin_le(_lin_sub(_lin_scale(2, lf_smin), u4), _lin_const(c1)))
            for u8 in u8_list:
                ineqs.append(_lin_le(lf_l8, u8))
                ineqs.append(_lin_le(_lin_sub(_lin_scale(2, lf_smin), u8), _lin_const(c2)))
            for u4 in u4_list:
                for u8 in u8_list:
                    ineqs.append(_lin_le(lf_smin, _lin_add(u4, u8)))
            return _has_int_2d_linear_feasible_lcm(0, qx_hi, ineqs)

        lf_dlow_pos = _lin_sub(_lin_const(d_val), _lin_scale(span_b, lf_mp))

        # Regime A: L4 = 0, L8 = 0, MP >= c_a + c_e
        reg_a_extra = [_lin_le(_lin_const(c_a + c_e), lf_mp)]
        if _check_regime(zero_lf, zero_lf, zero_lf, reg_a_extra + [_lin_le(_lin_const(d_val), _lin_scale(span_b, lf_mp))]):
            return True
        if _check_regime(zero_lf, zero_lf, lf_dlow_pos, reg_a_extra + [_lin_le(_lin_scale(span_b, lf_mp), _lin_const(d_val - 1))]):
            return True

        # Regime B: L8 = 0, L4 = D - E_hi - (MP - c_a)*B >= 1
        lf_l4_b = _lin_sub(_lin_const(d_val - e_hi + c_a * span_b), _lin_scale(span_b, lf_mp))
        reg_b_extra = [_lin_le(_lin_const(c_a), lf_mp), _lin_le(_lin_const(1), lf_l4_b)]
        if _check_regime(lf_l4_b, zero_lf, lf_l4_b, reg_b_extra + [_lin_le(lf_dlow_pos, lf_l4_b)]):
            return True
        if _check_regime(lf_l4_b, zero_lf, lf_dlow_pos, reg_b_extra + [_lin_le(lf_l4_b, lf_dlow_pos)]):
            return True

        # Regime C: L4 = 0, L8 = D - A_hi - (MP - c_e)*B >= 1
        lf_l8_c = _lin_sub(_lin_const(d_val - a_hi + c_e * span_b), _lin_scale(span_b, lf_mp))
        reg_c_extra = [_lin_le(_lin_const(c_e), lf_mp), _lin_le(_lin_const(1), lf_l8_c)]
        if _check_regime(zero_lf, lf_l8_c, lf_l8_c, reg_c_extra + [_lin_le(lf_dlow_pos, lf_l8_c)]):
            return True
        if _check_regime(zero_lf, lf_l8_c, lf_dlow_pos, reg_c_extra + [_lin_le(lf_l8_c, lf_dlow_pos)]):
            return True

        # Regime D: L4 >= 1 and L8 >= 1 -> S_min = D_low = D - MP*B, eliminate integer k exactly
        if c_e >= 1 and c_a >= 1:
            k_lo_list = [zero_lf, _lin_sub(lf_mp, _lin_const(c_a - 1)), _lin_sub(_lin_const(c_e), lf_x)]
            k_hi_list = [lf_mp, _lin_const(c_e - 1), _lin_sub(_lin_add(lf_mp, lf_y), _lin_const(c_a))]
            reg_d_extra = [
                _lin_le(_lin_scale(span_b, lf_mp), _lin_const(d_val - 1)),
                _lin_le(lf_dlow_pos, _lin_const(d_hi)),
                _lin_le(_lin_scale(3, lf_dlow_pos), _lin_const(c1 + c2)),
            ]
            for kl in k_lo_list:
                for kh in k_hi_list:
                    reg_d_extra.append(_lin_le(kl, kh))
            for u4 in u4_list:
                reg_d_extra.append(_lin_le(_lin_sub(_lin_scale(2, lf_dlow_pos), u4), _lin_const(c1)))
            for u8 in u8_list:
                reg_d_extra.append(_lin_le(_lin_sub(_lin_scale(2, lf_dlow_pos), u8), _lin_const(c2)))
            for u4 in u4_list:
                for u8 in u8_list:
                    reg_d_extra.append(_lin_le(lf_dlow_pos, _lin_add(u4, u8)))
            if _has_int_2d_linear_feasible_lcm(0, qx_hi, base_ineqs + reg_d_extra):
                return True

    return False


def _solve_lp_exact_fraction(
    A: list[list[int]],
    b: list[int],
) -> tuple[list[Fraction], list[list[Fraction]], list[int]] | None:
    """M25-02: 精确 Fraction 两阶段单纯形（稀疏行消元 + Dantzig/Bland 防循环切换），用于无截断 MILP 完整性证明。"""
    m_rows = len(A)
    n_vars = len(A[0])
    art_rows = [i for i in range(m_rows) if b[i] < 0]
    n_art = len(art_rows)
    total_cols = n_vars + m_rows + n_art
    f0 = Fraction(0)
    f1 = Fraction(1)
    fm1 = Fraction(-1)
    tab: list[list[Fraction]] = []
    basis: list[int] = []
    art_idx = 0
    for i in range(m_rows):
        row = [f0] * (total_cols + 1)
        ai = A[i]
        bi = b[i]
        if bi >= 0:
            for j in range(n_vars):
                v = ai[j]
                if v:
                    row[j] = Fraction(v)
            row[n_vars + i] = f1
            row[-1] = Fraction(bi)
            basis.append(n_vars + i)
        else:
            for j in range(n_vars):
                v = ai[j]
                if v:
                    row[j] = Fraction(-v)
            row[n_vars + i] = fm1
            col_a = n_vars + m_rows + art_idx
            row[col_a] = f1
            row[-1] = Fraction(-bi)
            basis.append(col_a)
            art_idx += 1
        tab.append(row)

    if n_art > 0:
        obj = [f0] * (total_cols + 1)
        for k in range(n_art):
            obj[n_vars + m_rows + k] = f1
        for i in range(m_rows):
            if basis[i] >= n_vars + m_rows:
                ri = tab[i]
                for j in range(total_cols + 1):
                    if ri[j]:
                        obj[j] -= ri[j]
        iters = 0
        while True:
            iters += 1
            enter = -1
            if iters <= 64:
                best_neg = f0
                for j in range(total_cols):
                    if obj[j] < best_neg:
                        best_neg = obj[j]
                        enter = j
            else:
                for j in range(total_cols):
                    if obj[j] < 0:
                        enter = j
                        break
            if enter == -1:
                break
            leave = -1
            best_ratio: Fraction | None = None
            for i in range(m_rows):
                aij = tab[i][enter]
                if aij > 0:
                    ratio = tab[i][-1] / aij
                    if best_ratio is None or ratio < best_ratio or (ratio == best_ratio and basis[i] < basis[leave]):
                        best_ratio = ratio
                        leave = i
            if leave == -1:
                return None
            piv_row = tab[leave]
            piv = piv_row[enter]
            if piv != f1:
                piv_row = [v / piv if v else f0 for v in piv_row]
                tab[leave] = piv_row
            nz_cols = [j for j in range(total_cols + 1) if piv_row[j]]
            for i in range(m_rows):
                if i != leave:
                    ri = tab[i]
                    fac = ri[enter]
                    if fac:
                        for j in nz_cols:
                            ri[j] -= fac * piv_row[j]
            fac = obj[enter]
            if fac:
                for j in nz_cols:
                    obj[j] -= fac * piv_row[j]
            basis[leave] = enter
        if obj[-1] != 0:
            return None

    x = [f0] * n_vars
    for i in range(m_rows):
        if basis[i] < n_vars:
            x[basis[i]] = tab[i][-1]
    return x, tab, basis


def _gomory_cut_from_tableau(
    A: list[list[int]],
    b: list[int],
    tab: list[list[Fraction]],
    basis: list[int],
    n_vars: int,
    row_idx: int,
) -> tuple[list[int], int] | None:
    """M25-02: 从精确单纯形终表提取纯整数有效 Gomory 割平面并映射回原变量，永不切掉任何合法整数解。"""
    m_rows = len(A)
    row = tab[row_idx]
    b_val = row[-1]
    f0 = b_val - math.floor(b_val)
    if f0 == 0:
        return None
    coeffs = [Fraction(0)] * n_vars
    rhs = -f0
    basic_set = set(basis)
    for j in range(n_vars + m_rows):
        if j in basic_set:
            continue
        aj = row[j]
        if aj == 0:
            continue
        fj = aj - math.floor(aj)
        if fj == 0:
            continue
        if j < n_vars:
            coeffs[j] -= fj
        else:
            r_idx = j - n_vars
            ar = A[r_idx]
            for k in range(n_vars):
                if ar[k]:
                    coeffs[k] += fj * ar[k]
            rhs += fj * b[r_idx]
    den = rhs.denominator
    for c in coeffs:
        if c:
            den = math.lcm(den, c.denominator)
    int_c = [int(c * den) for c in coeffs]
    int_rhs = int(rhs * den)
    g = abs(int_rhs)
    for c in int_c:
        if c:
            g = math.gcd(g, abs(c))
    if g > 1:
        int_c = [c // g for c in int_c]
        int_rhs //= g
    return int_c, int_rhs


def _check_2v2_milp_exact(
    n_2v2: int,
    span_b: int,
    u_lo: int,
    u_hi: int,
    w_lo: int,
    w_hi: int,
    s_lo: int,
    s_hi: int,
    tw_lo: int,
    tw_hi: int,
    tm_lo: int,
    tm_hi: int,
) -> bool:
    """M24-01 / M25-01 / M25-02: 统一精确 12 变量整数规划（精确 Fraction 单纯形 + Gomory 割平面 + 分支定界）
    判定任意局数 N >= 1、任意宽度 [u_lo, u_hi] x [w_lo, w_hi] x [s_lo, s_hi] x [tw_lo, tw_hi] x [tm_lo, tm_hi]（已偏移至 [0, B]）
    的 2v2 五档离散分解联合可实现性：
    - 任何 True 均经 _check_2v2_exact_interval_O1 具象整数见证核验（0 FP 数学保证）；
    - 任何 False 均由容量屏障或完整精确割平面分支定界证明剩余整数可行域为空（0 FN 数学保证）。
    """
    if n_2v2 <= 0 or span_b <= 0 or u_lo > u_hi:
        return False
    u_lo = max(0, u_lo)
    u_hi = min(12 * n_2v2, u_hi)
    if u_lo > u_hi:
        return False
    tw_lo = max(0, tw_lo, (w_lo + 1) // 2, (s_lo + 1) // 2)
    tw_hi = min(n_2v2 * span_b, tw_hi)
    tm_lo = max(0, tm_lo)
    tm_hi = min(n_2v2 * span_b, tm_hi, w_hi // 2, s_hi // 2, tw_hi)
    tw_lo = max(tw_lo, tm_lo)
    if tw_lo > tw_hi or tm_lo > tm_hi or w_lo > w_hi or s_lo > s_hi:
        return False
    if tw_lo + 3 * tm_lo > w_hi + s_hi or 3 * tw_hi + tm_hi < w_lo + s_lo:
        return False

    # 逐局最低分/最高分承担席位精确容量下界（与网格大小及 U 宽度无关）
    if _ceil_div_pos(w_lo - tm_hi - n_2v2 * span_b, span_b) + _ceil_div_pos(s_lo - tm_hi - n_2v2 * span_b, span_b) > n_2v2:
        return False
    if _ceil_div_pos(tw_lo - w_hi, span_b) + _ceil_div_pos(tw_lo - s_hi, span_b) > n_2v2:
        return False

    def _verify_utr(u_v: int, t_v: int, r_v: int) -> bool:
        if not (u_lo <= u_v <= u_hi and tw_lo <= t_v <= tw_hi and tm_lo <= r_v <= min(tm_hi, t_v)):
            return False
        return _check_2v2_exact_interval_O1(
            n_2v2, span_b, u_v, 2 * t_v - w_hi, 2 * t_v - w_lo, 2 * t_v - s_hi, 2 * t_v - s_lo, t_v, r_v,
        )

    # 快速 O(1) 极点与中点构造性见证探针
    u_probes: set[int] = set()
    if u_lo == u_hi:
        if (u_lo % 2) != 0 or u_lo in (2, 12 * n_2v2 - 2):
            return False
        u_probes.add(u_lo)
    else:
        for cand_u in (u_lo, u_lo + 1, u_hi, u_hi - 1, (u_lo + u_hi) // 2):
            cu = cand_u - (cand_u & 1)
            if u_lo <= cu <= u_hi and _is_realizable_2v2_units_12(cu, n_2v2):
                u_probes.add(cu)
        z_bal = (n_2v2 * span_b + w_hi - s_hi) // (2 * span_b)
        for z_c in (
            max(0, (u_lo + 11) // 12),
            min(n_2v2, u_hi // 12),
            max(0, min(n_2v2, z_bal)),
            max(0, min(n_2v2, z_bal + 1)),
        ):
            if u_lo <= 12 * z_c <= u_hi:
                u_probes.add(12 * z_c)
    r_at_lo = min(tm_hi, tw_lo)
    r_at_hi = min(tm_hi, tw_hi)
    t_mid = (tw_lo + tw_hi) // 2
    r_mid = min(tm_hi, (tm_lo + r_at_hi) // 2, t_mid)
    for uv in u_probes:
        for t_p, r_p in (
            (tw_lo, r_at_lo),
            (tw_hi, r_at_hi),
            (tw_hi, tm_lo),
            (tw_lo, tm_lo),
            (t_mid, r_mid),
        ):
            if _verify_utr(uv, t_p, r_p):
                return True

    # 精确 12 变量整数规划（无任何阈值截断）：
    # 0:x(U=4), 1:y(U=8), 2:z(U=12), 3:mW, 4:T, 5:R, 6:W, 7:S, 8:d4, 9:d8, 10:dmW, 11:dmS
    n6_cands = (1 if (u_lo % 4 == 2) else 0,) if u_lo == u_hi else (0, 1)
    int_order = (0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11)
    for n6 in n6_cands:
        n0_rem = n_2v2 - n6
        if n0_rem < 0:
            continue
        m_lo = max(0, (u_lo - 6 * n6 + 3) // 4)
        m_hi = min(3 * n0_rem, (u_hi - 6 * n6) // 4)
        if m_lo > m_hi:
            continue
        rows: list[tuple[list[int], int]] = []

        def _add_row(coeffs: dict[int, int], rhs: int) -> None:
            r = [0] * 12
            for idx, val in coeffs.items():
                r[idx] += val
            rows.append((r, rhs))

        _add_row({0: 1, 1: 1, 2: 1}, n0_rem)
        _add_row({0: -1, 1: -2, 2: -3}, -m_lo)
        _add_row({0: 1, 1: 2, 2: 3}, m_hi)
        _add_row({0: 1, 1: 1, 3: 1}, n_2v2)
        _add_row({4: -1}, -tw_lo)
        _add_row({4: 1}, tw_hi)
        _add_row({5: -1}, -tm_lo)
        _add_row({5: 1}, tm_hi)
        _add_row({5: 1, 4: -1}, 0)
        _add_row({6: -1}, -w_lo)
        _add_row({6: 1}, w_hi)
        _add_row({7: -1}, -s_lo)
        _add_row({7: 1}, s_hi)
        _add_row({6: 1, 4: -2}, 0)
        _add_row({5: 2, 6: -1}, 0)
        _add_row({7: 1, 4: -2}, 0)
        _add_row({5: 2, 7: -1}, 0)
        _add_row({8: 1, 0: -span_b}, 0)
        _add_row({9: 1, 1: -span_b}, 0)
        _add_row({10: 1, 3: -span_b}, 0)
        _add_row({11: 1, 0: span_b, 1: span_b, 3: span_b}, n_2v2 * span_b)
        _add_row({8: 1, 9: 1, 10: 1, 11: 1, 4: -1, 5: 1}, 0)
        _add_row({8: -1, 9: -1, 10: -1, 11: -1, 4: 1, 5: -1}, 0)
        _add_row({8: 1, 10: 1, 4: -2, 6: 1}, 0)
        _add_row({9: 1, 11: 1, 4: -2, 7: 1}, 0)
        _add_row({4: 2, 6: -1, 8: -1, 10: -2, 11: -2}, 0)
        _add_row({4: 2, 7: -1, 9: -1, 10: -2, 11: -2}, 0)
        _add_row({4: 2, 6: -1, 8: -1, 10: -1, 11: -1, 0: span_b, 1: span_b, 2: span_b}, n0_rem * span_b)
        _add_row({4: 2, 7: -1, 9: -1, 10: -1, 11: -1, 2: -span_b}, 0)
        _add_row({4: 4, 6: -1, 7: -1, 8: -1, 9: -1, 10: -3, 11: -3}, 0)

        base_A = [r for r, _ in rows]
        base_b = [rhs for _, rhs in rows]
        stack: list[tuple[list[list[int]], list[int], int]] = [(base_A, base_b, 0)]
        while stack:
            cur_A, cur_b, cut_rounds = stack.pop()
            lp_res = _solve_lp_exact_fraction(cur_A, cur_b)
            if lp_res is None:
                continue
            sol, tab, basis = lp_res
            # 精确整数向下取整构造探针（不经过 float64，避免 53-bit 大数截断）
            x_f = sol[0].numerator // sol[0].denominator
            y_f = sol[1].numerator // sol[1].denominator
            z_f = sol[2].numerator // sol[2].denominator
            t_f = sol[4].numerator // sol[4].denominator
            r_f = sol[5].numerator // sol[5].denominator
            u_base = 4 * x_f + 8 * y_f + 12 * z_f + 6 * n6
            u_cands = {max(u_lo, min(u_hi, u_base + du)) for du in (0, 4, 8, 12, -4, 2, -2)}
            for uv in u_cands:
                for dt in (0, 1, -1):
                    for dr in (0, 1, -1):
                        if _verify_utr(uv, t_f + dt, r_f + dr):
                            return True
            frac_idx = -1
            frac_row = -1
            for idx in int_order:
                if sol[idx].denominator != 1:
                    frac_idx = idx
                    for r_i, b_col in enumerate(basis):
                        if b_col == idx:
                            frac_row = r_i
                            break
                    break
            if frac_idx == -1:
                uv = 4 * int(sol[0]) + 8 * int(sol[1]) + 12 * int(sol[2]) + 6 * n6
                if _verify_utr(uv, int(sol[4]), int(sol[5])):
                    return True
                continue
            if cut_rounds < 3 and frac_row != -1:
                cuts_A = list(cur_A)
                cuts_b = list(cur_b)
                added_cut = False
                for r_i, b_col in enumerate(basis):
                    if b_col < 12 and tab[r_i][-1].denominator != 1:
                        cut = _gomory_cut_from_tableau(cur_A, cur_b, tab, basis, 12, r_i)
                        if cut is not None:
                            cuts_A.append(cut[0])
                            cuts_b.append(cut[1])
                            added_cut = True
                            if len(cuts_A) - len(cur_A) >= 4:
                                break
                if added_cut:
                    stack.append((cuts_A, cuts_b, cut_rounds + 1))
                    continue
            fl = math.floor(sol[frac_idx])
            row_le = [0] * 12
            row_le[frac_idx] = 1
            row_ge = [0] * 12
            row_ge[frac_idx] = -1
            stack.append((cur_A + [row_ge], cur_b + [-(fl + 1)], 0))
            stack.append((cur_A + [row_le], cur_b + [fl], 0))
    return False


def _check_2v2_wide_tr_exact_u(
    n_2v2: int,
    span_b: int,
    u_v: int,
    w_lo: int,
    w_hi: int,
    s_lo: int,
    s_hi: int,
    tw_lo: int,
    tw_hi: int,
    tm_lo: int,
    tm_hi: int,
) -> bool:
    """M23-01 / M24-01 / M25-02: 固定单位 U、任意宽度极值区间 [tw_lo, tw_hi] x [tm_lo, tm_hi]（已偏移至 [0, N*B]）的精确充要判定。"""
    return _check_2v2_milp_exact(
        n_2v2, span_b, u_v, u_v, w_lo, w_hi, s_lo, s_hi, tw_lo, tw_hi, tm_lo, tm_hi,
    )


def _has_realizable_2v2_multi_game_decomp(
    n_2v2: int,
    u_rng: tuple[int, int],
    w_rng: tuple[int, int] | None,
    s_rng: tuple[int, int] | None,
    tw_rng: tuple[int, int],
    tm_rng: tuple[int, int],
) -> bool:
    """M22-01 / M23-01 / M25-01 / M25-02: 多局 2v2 离散档位分解精确联合可实现性判定（覆盖任意精确或宽/全缺胜利单位区间与任意宽极值区间）。"""
    if n_2v2 <= 0:
        return False
    u_lo, u_hi = u_rng
    if u_lo > u_hi:
        return False
    tw_lo = max(tw_rng[0], n_2v2 * _INT32_MIN)
    tw_hi = min(tw_rng[1], n_2v2 * _INT32_MAX)
    tm_lo = max(tm_rng[0], n_2v2 * _INT32_MIN)
    tm_hi = min(tm_rng[1], n_2v2 * _INT32_MAX)
    if tw_lo > tw_hi or tm_lo > tm_hi or tm_lo > tw_hi:
        return False
    span_b = _INT32_MAX - _INT32_MIN
    base_shift = n_2v2 * _INT32_MIN
    w_lo, w_hi = w_rng if w_rng is not None else (2 * tm_lo, 2 * tw_hi)
    s_lo, s_hi = s_rng if s_rng is not None else (2 * tm_lo, 2 * tw_hi)
    w_lo_sh, w_hi_sh = w_lo - 2 * base_shift, w_hi - 2 * base_shift
    s_lo_sh, s_hi_sh = s_lo - 2 * base_shift, s_hi - 2 * base_shift
    tw_lo_sh, tw_hi_sh = tw_lo - base_shift, tw_hi - base_shift
    tm_lo_sh, tm_hi_sh = tm_lo - base_shift, tm_hi - base_shift
    return _check_2v2_milp_exact(
        n_2v2, span_b, u_lo, u_hi, w_lo_sh, w_hi_sh, s_lo_sh, s_hi_sh, tw_lo_sh, tw_hi_sh, tm_lo_sh, tm_hi_sh,
    )


def _is_realizable_fixed_rot_exact_O1(
    games: int,
    cand_sum: int,
    opp_sum: int,
    lm_sum: int,
    win_units: int,
    *,
    min_score: int = _INT32_MIN,
    max_score: int = _INT32_MAX,
) -> bool:
    """M22-02: 固定轮换四席个人胜利单位与候选/对手总分/领先分联合精确 O(1) 充要判定（覆盖全 5 档 {0,3,4,6,12} 及任意局数 G >= 1）。"""
    span_b = max_score - min_score
    if games <= 0 or span_b <= 0:
        return False
    c_sh = cand_sum - games * min_score
    o_sh = opp_sum - 3 * games * min_score
    if c_sh < 0 or c_sh > games * span_b or o_sh < 0 or o_sh > 3 * games * span_b:
        return False
    p_sh = c_sh - lm_sum
    if p_sh < 0 or p_sh > games * span_b:
        return False
    q_val = 3 * p_sh - o_sh
    if q_val < 0 or q_val > 2 * p_sh:
        return False
    min_n12 = _ceil_div_pos(lm_sum, span_b)
    min_n0 = _ceil_div_pos(-lm_sum, span_b)
    if min_n12 + min_n0 > games:
        return False
    g_rem = games - min_n12 - min_n0
    u_rem = win_units - 12 * min_n12
    if u_rem < 0 or u_rem > 12 * g_rem:
        return False
    m_pos = lm_sum if lm_sum > 0 else 0
    cap_43 = games - _ceil_div_pos(q_val - p_sh + m_pos, span_b)
    cap_423 = 2 * games - _ceil_div_pos(q_val + 2 * m_pos, span_b)
    for n4 in (0, 1, 2):
        for n3 in (0, 1):
            if n4 + n3 > g_rem or n4 + n3 > cap_43 or n4 + 2 * n3 > cap_423:
                continue
            rem_u = u_rem - 4 * n4 - 3 * n3
            if rem_u >= 0 and (rem_u % 6) == 0 and rem_u <= 12 * (g_rem - n4 - n3):
                return True
    return False


def _is_realizable_fixed_rot_bounds_O1(
    games: int,
    cand_sum: int,
    opp_sum: int,
    lm_bounds: tuple[int, int] | None,
    win_units: int,
    *,
    min_score: int = _INT32_MIN,
    max_score: int = _INT32_MAX,
) -> bool:
    """M22-02 / M23-02: 精确 O(1) 共同领先分见证区间交集判定（对每组 (n4, n3) ∈ {0,1,2}x{0,1} 分别在 M>=0 与 M<=0
    分支联立同一个领先分变量 M 的全部充要不等式，覆盖精确/raw反演/完全缺省领先分全部场景，0 FP / 0 FN）。
    """
    span_b = max_score - min_score
    if games <= 0 or span_b <= 0:
        return False
    c_sh = cand_sum - games * min_score
    o_sh = opp_sum - 3 * games * min_score
    if c_sh < 0 or c_sh > games * span_b or o_sh < 0 or o_sh > 3 * games * span_b:
        return False
    p_phys_lo = max(games * min_score, (opp_sum + 2) // 3)
    p_phys_hi = min(games * max_score, opp_sum - 2 * games * min_score)
    if p_phys_lo > p_phys_hi:
        return False
    m_lo = cand_sum - p_phys_hi
    m_hi = cand_sum - p_phys_lo
    if lm_bounds is not None:
        m_lo = max(m_lo, lm_bounds[0])
        m_hi = min(m_hi, lm_bounds[1])
    if m_lo > m_hi:
        return False
    for n4 in (0, 1, 2):
        for n3 in (0, 1):
            g_rem = games - n4 - n3
            if g_rem < 0:
                continue
            u_rem = win_units - 4 * n4 - 3 * n3
            if u_rem < 0 or (u_rem % 6) != 0 or u_rem > 12 * g_rem:
                continue
            k6 = u_rem // 6
            max_n12 = k6 // 2
            max_n0 = g_rem - ((k6 + 1) // 2)
            # 分支 1：存在共同 M >= 0 同时满足独胜上限与对手最高分人数容量约束
            pos_lo = max(0, m_lo)
            pos_hi = min(m_hi, max_n12 * span_b)
            if pos_lo <= pos_hi:
                req1 = 2 * c_sh - o_sh - g_rem * span_b
                req2 = 3 * c_sh - o_sh - (2 * games - n4 - 2 * n3) * span_b
                if max(pos_lo, req1, req2) <= pos_hi:
                    return True
            # 分支 2：存在共同 M <= 0 同时满足落败上限与对手最高分人数容量约束
            neg_lo = max(m_lo, -max_n0 * span_b)
            neg_hi = min(0, m_hi)
            if neg_lo <= neg_hi:
                r1_num = 2 * c_sh - o_sh - g_rem * span_b
                r2_num = 3 * c_sh - o_sh - (2 * games - n4 - 2 * n3) * span_b
                req1 = (r1_num + 1) // 2
                req2 = (r2_num + 2) // 3
                if max(neg_lo, req1, req2) <= neg_hi:
                    return True
    return False


def _single_game_exists_for_tier(
    u_v: int,
    w_rng: tuple[int, int] | None,
    s_rng: tuple[int, int] | None,
    tw_rng: tuple[int, int],
    tm_rng: tuple[int, int],
    tot_rng: tuple[int, int] | None,
    m_rng: tuple[int, int] | None,
) -> bool:
    """M20-01: 单局 2v2 (N=1) 即使 W 与 S 均未锁定精确值且双方适应度均缺失，
    仍按 O(1) 精确整数线性可行性判定给定档位 u_v ∈ {0,4,6,8,12} 是否存在真实四席整数成绩 (T, R, W, S)。
    """
    if u_v not in (0, 4, 6, 8, 12):
        return False
    if u_v in (0, 8):
        neg_m = (-m_rng[1], -m_rng[0]) if m_rng is not None else None
        return _single_game_exists_for_tier(12 - u_v, s_rng, w_rng, tw_rng, tm_rng, tot_rng, neg_m)

    t_lo = max(_INT32_MIN, tw_rng[0])
    t_hi = min(_INT32_MAX, tw_rng[1])
    r_lo = max(_INT32_MIN, tm_rng[0])
    r_hi = min(_INT32_MAX, tm_rng[1])
    if t_lo > t_hi or r_lo > r_hi or r_lo > t_hi:
        return False
    w_lo, w_hi = w_rng if w_rng is not None else (2 * _INT32_MIN, 2 * _INT32_MAX)
    s_lo, s_hi = s_rng if s_rng is not None else (2 * _INT32_MIN, 2 * _INT32_MAX)
    tot_lo, tot_hi = tot_rng if tot_rng is not None else (4 * _INT32_MIN, 4 * _INT32_MAX)
    m_lo, m_hi = m_rng if m_rng is not None else (2 * (_INT32_MIN - _INT32_MAX), 2 * (_INT32_MAX - _INT32_MIN))
    if w_lo > w_hi or s_lo > s_hi or tot_lo > tot_hi or m_lo > m_hi:
        return False

    base_ineqs: list[tuple[int, int, int]] = [(0, -1, -r_lo), (0, 1, r_hi), (-1, 1, 0)]

    def _elim_1d(
        lbs: list[tuple[int, int, int]],
        ubs: list[tuple[int, int, int]],
    ) -> list[tuple[int, int, int]]:
        res_ineqs: list[tuple[int, int, int]] = []
        for al, bl, cl in lbs:
            for au, bu, cu in ubs:
                res_ineqs.append((al - au, bl - bu, cu - cl))
        return res_ineqs

    if u_v == 4:
        # 1W + 2S 并列最高分 T -> S = 2*T, W = T + R, W - S = R - T <= 0, W + S = 3*T + R
        t_lo4 = max(t_lo, (s_lo + 1) // 2)
        t_hi4 = min(t_hi, s_hi // 2)
        ineqs4 = base_ineqs + [
            (1, 1, w_hi), (-1, -1, -w_lo),
            (3, 1, tot_hi), (-3, -1, -tot_lo),
            (-1, 1, m_hi), (1, -1, -m_lo),
        ]
        return _has_int_2d_linear_feasible(t_lo4, t_hi4, ineqs4)

    if u_v == 6:
        # 1W + 1S 并列最高分 T: 情形 6a (s2 = R <= w2 <= T) 与对偶 6b (w2 = R <= s2 <= T)
        def _u6_sub(wl: int, wh: int, sl: int, sh: int, ml: int, mh: int) -> bool:
            lbs = [(0, 1, 0), (-1, 0, wl), (-2, -1, tot_lo), (0, 1, ml)]
            ubs = [(1, 0, 0), (-1, 0, wh), (-2, -1, tot_hi), (0, 1, mh)]
            ineqs6 = base_ineqs + [(-1, -1, -sl), (1, 1, sh)] + _elim_1d(lbs, ubs)
            return _has_int_2d_linear_feasible(t_lo, t_hi, ineqs6)

        return _u6_sub(w_lo, w_hi, s_lo, s_hi, m_lo, m_hi) or _u6_sub(s_lo, s_hi, w_lo, w_hi, -m_hi, -m_lo)

    # u_v == 12: 情形 12a (W = T + R, 2R <= S <= 2T) 或情形 12b (T + R <= W <= 2T, 2R <= S <= T + R)
    lbs_12a = [(0, 0, s_lo), (0, 2, 0), (-1, -1, tot_lo), (1, 1, -m_hi)]
    ubs_12a = [(0, 0, s_hi), (2, 0, 0), (-1, -1, tot_hi), (1, 1, -m_lo)]
    ineqs_12a = base_ineqs + [(-1, -1, -w_lo), (1, 1, w_hi)] + _elim_1d(lbs_12a, ubs_12a)
    if _has_int_2d_linear_feasible(t_lo, t_hi, ineqs_12a):
        return True

    lbs_12b = [
        (0, 0, w_lo), (1, 1, 0), (0, 0, tot_lo - s_hi), (-1, -1, tot_lo),
        (0, 0, s_lo + m_lo), (0, 2, m_lo), (0, 0, (tot_lo + m_lo + 1) // 2),
    ]
    ubs_12b = [
        (0, 0, w_hi), (2, 0, 0), (0, 0, tot_hi - s_lo), (0, -2, tot_hi),
        (0, 0, s_hi + m_hi), (1, 1, m_hi), (0, 0, (tot_hi + m_hi) // 2),
    ]
    ineqs_12b = base_ineqs + [(0, 2, s_hi), (-1, -1, -s_lo)] + _elim_1d(lbs_12b, ubs_12b)
    return _has_int_2d_linear_feasible(t_lo, t_hi, ineqs_12b)


def _sf_prod_expr(s4_v: int, s_v: int, n_4s: int, n_2v2: int) -> float:
    """生产端 ScoreBot 适应度精确浮点表达（与 evaluate_dual_arena_checkpoint 逐比特一致）。"""
    return round(0.65 * (s4_v / (4.0 * n_4s)) + 0.35 * (s_v / (2.0 * n_2v2)), 3)


def _wf_prod_expr(u_v: int, w_v: int, s_v: int, n_2v2: int) -> float:
    """生产端 WinBot 适应度精确浮点表达（与 evaluate_dual_arena_checkpoint 逐比特一致）。"""
    return round(12.0 * (u_v / (12.0 * n_2v2)) + 0.50 * ((w_v - s_v) / (2.0 * n_2v2)) + 0.40 * (s_v / (2.0 * n_2v2)), 3)


def _bisect_monotone_inc_ge(lo: int, hi: int, fn: Any, target: float) -> int | None:
    """在单调不减整数函数 fn 上二分求 [lo, hi] 内使 fn(x) >= target 的最小整数。"""
    if lo > hi or fn(hi) < target:
        return None
    while lo < hi:
        mid = (lo + hi) // 2
        if fn(mid) < target:
            lo = mid + 1
        else:
            hi = mid
    return lo


def _bisect_monotone_inc_le(lo: int, hi: int, fn: Any, target: float) -> int | None:
    """在单调不减整数函数 fn 上二分求 [lo, hi] 内使 fn(x) <= target 的最大整数。"""
    if lo > hi or fn(lo) > target:
        return None
    while lo < hi:
        mid = (lo + hi + 1) // 2
        if fn(mid) > target:
            hi = mid - 1
        else:
            lo = mid
    return lo


def _find_min_valid_s4_for_s(
    s_v: int,
    n_2v2: int,
    n_4s: int,
    eff_s4_bounds: tuple[int, int],
    sf_val: float,
    sf_lo_q: Any = None,
    sf_hi_q: Any = None,
) -> int | None:
    """M18-01 / m19-03: 与生产浮点公式逐比特同构的单调二分查找，求给定 s_v 下满足 _sf_prod_expr(s4, s_v) == sf_val 的最小合法整数 s4。
    彻底消除有理数到浮点的固定松弛误差与 n_s4<=500 上限，对任意 N_4S 与 int32 边界均为 O(log span) 精确求解。
    """
    s4_lo, s4_hi = eff_s4_bounds
    if s4_lo > s4_hi:
        return None
    s2_f = 0.35 * (s_v / (2.0 * n_2v2))
    denom_4s = 4.0 * n_4s
    def _eval(t_v: int) -> float:
        return round(0.65 * (t_v / denom_4s) + s2_f, 3)
    cand = _bisect_monotone_inc_ge(s4_lo, s4_hi, _eval, sf_val)
    if cand is None or _eval(cand) != sf_val:
        return None
    return cand


def _can_sum_2v2_no4(u_rem: int, n_rem: int) -> bool:
    """精确 O(1) 判定是否存在非负整数 (n8, n6, n0) 满足 n8+n6+n0 = n_rem 且 8*n8 + 6*n6 = u_rem。"""
    if n_rem < 0 or u_rem < 0 or (u_rem % 2 != 0) or u_rem > 8 * n_rem:
        return False
    m = u_rem // 2
    n6_min = (-m) % 4
    n8 = (m - 3 * n6_min) // 4
    return n8 >= 0 and (n8 + n6_min) <= n_rem


def _max_2v2_n12(u_v: int, n_games: int) -> int:
    """M21-01: 精确 O(1) 求 N 局总胜利单位 U 下，至多允许多少局为 u_i=12（S 侧不占最高分）。"""
    if n_games <= 0 or not _is_realizable_2v2_units_12(u_v, n_games):
        return -1
    k_start = min(n_games, u_v // 12)
    for k in range(k_start, max(-1, k_start - 4), -1):
        rem_n = n_games - k
        rem_u = u_v - 12 * k
        if (rem_n == 0 and rem_u == 0) or (rem_n > 0 and _is_realizable_2v2_units_12(rem_u, rem_n)):
            return k
    return 0


def _max_2v2_n12_minus_n4(u_v: int, n_games: int) -> int:
    """M21-01: 精确 O(1) 求 N 局总胜利单位 U 下，max(n_12 - n_4)（因为 12+4=8+8 保持 n_12-n_4 不变，必存在最优解使 min(n_12, n_4)=0）。"""
    if n_games <= 0 or not _is_realizable_2v2_units_12(u_v, n_games):
        return -(n_games + 1)
    k_start = min(n_games, u_v // 12)
    for k in range(k_start, max(-1, k_start - 6), -1):
        if _can_sum_2v2_no4(u_v - 12 * k, n_games - k):
            return k
    for r in range(1, min(n_games, u_v // 4) + 1):
        if _can_sum_2v2_no4(u_v - 4 * r, n_games - r):
            return -r
    return -n_games


def _2v2_unit_range_capacities(u_lo: int, u_hi: int, n_games: int) -> tuple[int, int, int, int]:
    """M21-01: 对可达 2v2 胜利单位区间 [u_lo, u_hi] 返回精确 O(1) 容量上界四元组 (max_n12, max_n0, max_n12_minus_n4, max_n0_minus_n8)。"""
    denom = 12 * n_games
    lo = max(0, u_lo)
    hi = min(denom, u_hi)
    # 检验区间顶端至多 8 个可达偶数点即可锁定 max_n12 与 max(n12-n4)（因 u//12 每降 12 减 1）；底端至多 8 个可达点锁定对偶侧
    c_w = -1
    f_w = -(n_games + 1)
    checked = 0
    u_c = hi - (hi & 1)
    while u_c >= lo and checked < 10:
        if _is_realizable_2v2_units_12(u_c, n_games):
            c_w = max(c_w, _max_2v2_n12(u_c, n_games))
            f_w = max(f_w, _max_2v2_n12_minus_n4(u_c, n_games))
            checked += 1
        u_c -= 2
    c_s = -1
    f_s = -(n_games + 1)
    checked = 0
    u_c = lo + (lo & 1)
    while u_c <= hi and checked < 10:
        if _is_realizable_2v2_units_12(u_c, n_games):
            u_opp = denom - u_c
            c_s = max(c_s, _max_2v2_n12(u_opp, n_games))
            f_s = max(f_s, _max_2v2_n12_minus_n4(u_opp, n_games))
            checked += 1
        u_c += 2
    if c_w < 0:
        c_w = n_games
        f_w = n_games
    if c_s < 0:
        c_s = n_games
        f_s = n_games
    return c_w, c_s, f_w, f_s


def _has_common_table_extremes_bounds(
    tw_lo: int,
    tw_hi: int,
    tm_lo: int,
    tm_hi: int,
    min_tr_diff: int = 0,
    cap_sum_tr: int | None = None,
    tot_lo: int | None = None,
    tot_hi: int | None = None,
) -> bool:
    """M17-01 / m17-01: 严格 O(1) 无区间宽度限制判定是否存在至少一对共同整数 (SumT, SumR) 满足全部桌面极值耦合不等式：
    - tw_lo <= T <= tw_hi, tm_lo <= R <= tm_hi
    - R <= T - min_tr_diff (min_tr_diff >= 0)
    - cap_sum_tr is not None => T + R <= cap_sum_tr
    - tot_lo is not None => R >= tot_lo - 3*T
    - tot_hi is not None => 3*R <= tot_hi - T
    证明：r_min(T) = max(tm_lo, tot_lo - 3T) 在 T <= T_sw 斜率为 -3（比 r_max 任意分支斜率 >= -1 更陡），故 gap(T)=r_max(T)-r_min(T) 严格递增；
    在 T >= T_sw+1 上 r_min(T)=tm_lo 为常数，r_max(T)=min(T - min_tr_diff, g(T)) 为单峰函数（g(T) 单调不增）。
    因此 gap(T) 的最大值必在端点及各分段交点的 ±1 邻域内（至多 14 个整数点）取得。
    """
    if tw_lo > tw_hi or tm_lo > tm_hi:
        return False
    d_min = max(0, min_tr_diff)
    cands: list[int] = [tw_lo, tw_hi]
    if tot_lo is not None:
        t_sw = (tot_lo - tm_lo) // 3
        cands.extend((t_sw - 1, t_sw, t_sw + 1))
    t_a = tm_hi + d_min
    cands.extend((t_a - 1, t_a, t_a + 1))
    if tot_hi is not None:
        t_b = (tot_hi + 3 * d_min) // 4
        cands.extend((t_b - 1, t_b, t_b + 1))
    if cap_sum_tr is not None:
        t_c = (cap_sum_tr + d_min) // 2
        cands.extend((t_c - 1, t_c, t_c + 1))

    seen: set[int] = set()
    for t_raw in cands:
        t_v = max(tw_lo, min(tw_hi, t_raw))
        if t_v in seen:
            continue
        seen.add(t_v)
        r_lo = tm_lo
        if tot_lo is not None:
            r_lo = max(r_lo, tot_lo - 3 * t_v)
        r_hi = min(tm_hi, t_v - d_min)
        if cap_sum_tr is not None:
            r_hi = min(r_hi, cap_sum_tr - t_v)
        if tot_hi is not None:
            r_hi = min(r_hi, (tot_hi - t_v) // 3)
        if r_lo <= r_hi:
            return True
    return False


def _has_common_table_extremes_tuple(
    n_2v2: int,
    u_v: int | None,
    w_v: int,
    s_v: int,
    tw_bounds: tuple[int, int] | None,
    tm_bounds: tuple[int, int] | None,
) -> bool:
    """m17-01 / M17-01 / M21-01: 对具体整数三元组 (u_v, w_v, s_v) 执行 O(1) 精确共同整数极值对 (SumT, SumR) 与多局 int32 逐局容量校验。"""
    if n_2v2 <= 0:
        return False
    tw_lo = tw_bounds[0] if tw_bounds is not None else (n_2v2 * _INT32_MIN)
    tw_hi = tw_bounds[1] if tw_bounds is not None else (n_2v2 * _INT32_MAX)
    tm_lo = tm_bounds[0] if tm_bounds is not None else (n_2v2 * _INT32_MIN)
    tm_hi = tm_bounds[1] if tm_bounds is not None else (n_2v2 * _INT32_MAX)
    tw_lo = max(tw_lo, (w_v + 1) // 2, (s_v + 1) // 2)
    tm_hi = min(tm_hi, w_v // 2, s_v // 2)
    min_tr_diff = (abs(w_v - s_v) + 1) // 2
    cap_sum_tr: int | None = None
    if u_v is not None:
        span_b = _INT32_MAX - _INT32_MIN
        c_w, c_s, f_w, f_s = _2v2_unit_range_capacities(u_v, u_v, n_2v2)
        max_ws = (n_2v2 + f_w) * span_b
        max_sw = (n_2v2 + f_s) * span_b
        if (w_v - s_v) > max_ws or (s_v - w_v) > max_sw:
            return False
        tw_hi = min(tw_hi, (s_v + max_ws) // 2, (w_v + max_sw) // 2)
        min_tr_diff = max(min_tr_diff, (w_v - s_v) - c_w * span_b, (s_v - w_v) - c_s * span_b)
        cap_w = w_v + c_s * span_b
        cap_s = s_v + c_w * span_b
        cap_sum_tr = min(cap_w, cap_s)
    tot = w_v + s_v
    if not _has_common_table_extremes_bounds(
        tw_lo, tw_hi, tm_lo, tm_hi,
        min_tr_diff=min_tr_diff,
        cap_sum_tr=cap_sum_tr,
        tot_lo=tot,
        tot_hi=tot,
    ):
        return False
    if n_2v2 >= 2:
        u_eff_pt = (u_v, u_v) if u_v is not None else (0, 12 * n_2v2)
        if not _has_realizable_2v2_multi_game_decomp(
            n_2v2, u_eff_pt, (w_v, w_v), (s_v, s_v), (tw_lo, tw_hi), (tm_lo, tm_hi),
        ):
            return False
    return True


def _solve_2v2_joint_constraints(
    doc: dict[str, Any],
    n_2v2: int | None,
    w_units: int | None,
    w_sum: int | None,
    s_sum: int | None,
    label: str,
    reasons: list[str],
    *,
    w_bounds: tuple[int, int] | None = None,
    s_bounds: tuple[int, int] | None = None,
    w_u_bounds: tuple[int, int] | None = None,
    include_margin: bool = True,
) -> dict[str, Any]:
    """M12-05 / M13-03 / M14-02 / m14-01 / M15-01 / m15-01 / m15-03 / M17-01 / M17-03:
    统一 2v2 整数联合约束求解器：
    - 校验并提取 table_avg / table_winner_avg / table_min_avg / win_vs_score_margin 的精确整数可行区间；
    - 即使 table_winner_avg 或 table_min_avg 省略，仍以物理 int32 全域初始化 tw_rng / tm_rng 参与双向反向收紧与每局必胜下界/共同极值对校验（M17-01）；
    - 当直接 W/S 均分/总分缺失时，对称从 (tot_rng + m_rng) / (对侧 + m_rng/tot_rng) / 显式桌面极值恢复精确区间（m15-03 / M17-03）；
    - 对 (w_rng, s_rng, tot_rng, tw_rng, tm_rng, m_rng, u_rng) 执行不动点联合收紧并做 O(1) 无截断共同 (SumT, SumR) 整数对存在性判定；
    - 单局 N=1 调用完整 5 档充要判定；
    - 返回收紧后的精确总分与可行区间，供适应度交叉核验与精确选优复用。
    """
    res: dict[str, Any] = {
        "w_bounds": (w_sum, w_sum) if w_sum is not None else w_bounds,
        "s_bounds": (s_sum, s_sum) if s_sum is not None else s_bounds,
        "w_sum": w_sum,
        "s_sum": s_sum,
        "m_bounds": None,
        "t_avg_bounds": None,
    }
    if n_2v2 is None or n_2v2 <= 0:
        return res
    w_rng = res["w_bounds"]
    s_rng = res["s_bounds"]
    u_rng = (w_units, w_units) if w_units is not None else w_u_bounds

    t_avg: float | None = None
    if isinstance(doc, dict) and "table_avg" in doc:
        t_avg = _strict_finite_float(doc["table_avg"])
        if t_avg is None:
            reasons.append(f"{label}_2v2_invalid_table_avg:{doc['table_avg']!r}")
    t_win: float | None = None
    if isinstance(doc, dict) and "table_winner_avg" in doc:
        t_win = _strict_finite_float(doc["table_winner_avg"])
        if t_win is None:
            reasons.append(f"{label}_2v2_invalid_table_winner_avg:{doc['table_winner_avg']!r}")
    t_min: float | None = None
    if isinstance(doc, dict) and "table_min_avg" in doc:
        t_min = _strict_finite_float(doc["table_min_avg"])
        if t_min is None:
            reasons.append(f"{label}_2v2_invalid_table_min_avg:{doc['table_min_avg']!r}")

    t_avg_rng: tuple[int, int] | None = None
    if t_avg is not None:
        t_avg_rng = _feasible_rounded_int_sum_interval(t_avg, 4 * n_2v2, 2)
        if t_avg_rng is None:
            reasons.append(f"{label}_2v2_table_avg_unrealizable:reported={t_avg},n={n_2v2}")
    res["t_avg_bounds"] = t_avg_rng

    has_explicit_tw = False
    tw_rng_opt: tuple[int, int] | None = None
    if t_win is not None:
        tw_rng_opt = _feasible_rounded_int_sum_interval(t_win, n_2v2, 2)
        if tw_rng_opt is None:
            if n_2v2 == 1:
                reasons.append(f"{label}_2v2_single_game_non_int32_table_winner:{t_win}")
            else:
                reasons.append(f"{label}_2v2_table_winner_avg_unrealizable:{t_win}")
        else:
            has_explicit_tw = True
    has_explicit_tm = False
    tm_rng_opt: tuple[int, int] | None = None
    if t_min is not None:
        tm_rng_opt = _feasible_rounded_int_sum_interval(t_min, n_2v2, 2)
        if tm_rng_opt is None:
            if n_2v2 == 1:
                reasons.append(f"{label}_2v2_single_game_non_int32_table_min:{t_min}")
            else:
                reasons.append(f"{label}_2v2_table_min_avg_unrealizable:{t_min}")
        else:
            has_explicit_tm = True

    if t_win is not None and t_min is not None and t_min > t_win:
        reasons.append(f"{label}_2v2_table_min_exceeds_winner:min={t_min},win={t_win}")
    if tw_rng_opt is not None and tm_rng_opt is not None and tm_rng_opt[0] > tw_rng_opt[1]:
        reasons.append(f"{label}_2v2_table_min_exceeds_winner:min_rng={tm_rng_opt},win_rng={tw_rng_opt}")

    # M17-01: 始终初始化物理合法极值区间 tw_rng / tm_rng，省略某一极值时反向收紧与每局必胜下界仍全程生效
    phys_ext_rng = (n_2v2 * _INT32_MIN, n_2v2 * _INT32_MAX)
    tw_rng: tuple[int, int] = tw_rng_opt if tw_rng_opt is not None else phys_ext_rng
    tm_rng: tuple[int, int] = tm_rng_opt if tm_rng_opt is not None else phys_ext_rng

    known_m_sum = (w_sum - s_sum) if (w_sum is not None and s_sum is not None) else None
    m_rng = _parse_margin_bounds(doc, n_2v2, label, reasons, known_margin_sum=known_m_sum) if (include_margin and isinstance(doc, dict)) else None
    if m_rng is not None and has_explicit_tw and has_explicit_tm:
        max_spread = 2 * max(0, tw_rng[1] - tm_rng[0])
        m_lo_c = max(m_rng[0], -max_spread)
        m_hi_c = min(m_rng[1], max_spread)
        if m_lo_c > m_hi_c:
            reasons.append(f"{label}_2v2_margin_exceeds_table_spread:m_rng={m_rng},max_spread={max_spread}")
            m_rng = None
        else:
            m_rng = (m_lo_c, m_hi_c)

    # m15-03 / M17-03: 当 W 或 S 侧直接均分/总分缺失时，对称从 (table_avg + margin) / (对侧 + margin/table_avg) / 显式桌面极值恢复精确区间
    if w_rng is None:
        rec_w_lo = 2 * n_2v2 * _INT32_MIN
        rec_w_hi = 2 * n_2v2 * _INT32_MAX
        rec_w = False
        if s_rng is not None and m_rng is not None:
            rec_w_lo = max(rec_w_lo, s_rng[0] + m_rng[0])
            rec_w_hi = min(rec_w_hi, s_rng[1] + m_rng[1])
            rec_w = True
        if s_rng is not None and t_avg_rng is not None:
            rec_w_lo = max(rec_w_lo, t_avg_rng[0] - s_rng[1])
            rec_w_hi = min(rec_w_hi, t_avg_rng[1] - s_rng[0])
            rec_w = True
        if t_avg_rng is not None and m_rng is not None:
            rec_w_lo = max(rec_w_lo, (t_avg_rng[0] + m_rng[0] + 1) // 2)
            rec_w_hi = min(rec_w_hi, (t_avg_rng[1] + m_rng[1]) // 2)
            rec_w = True
        if has_explicit_tw and has_explicit_tm:
            rec_w_lo = max(rec_w_lo, 2 * tm_rng[0])
            rec_w_hi = min(rec_w_hi, 2 * tw_rng[1])
            rec_w = True
        if rec_w:
            if rec_w_lo > rec_w_hi:
                reasons.append(f"{label}_2v2_inconsistent_recovered_w_bounds:lo={rec_w_lo},hi={rec_w_hi}")
            else:
                w_rng = (rec_w_lo, rec_w_hi)

    if s_rng is None:
        rec_lo = 2 * n_2v2 * _INT32_MIN
        rec_hi = 2 * n_2v2 * _INT32_MAX
        recovered = False
        if w_rng is not None and m_rng is not None:
            rec_lo = max(rec_lo, w_rng[0] - m_rng[1])
            rec_hi = min(rec_hi, w_rng[1] - m_rng[0])
            recovered = True
        if w_rng is not None and t_avg_rng is not None:
            rec_lo = max(rec_lo, t_avg_rng[0] - w_rng[1])
            rec_hi = min(rec_hi, t_avg_rng[1] - w_rng[0])
            recovered = True
        if t_avg_rng is not None and m_rng is not None:
            rec_lo = max(rec_lo, (t_avg_rng[0] - m_rng[1] + 1) // 2)
            rec_hi = min(rec_hi, (t_avg_rng[1] - m_rng[0]) // 2)
            recovered = True
        if has_explicit_tw and has_explicit_tm:
            rec_lo = max(rec_lo, 2 * tm_rng[0])
            rec_hi = min(rec_hi, 2 * tw_rng[1])
            recovered = True
        if recovered:
            if rec_lo > rec_hi:
                reasons.append(f"{label}_2v2_inconsistent_recovered_s_bounds:lo={rec_lo},hi={rec_hi}")
            else:
                s_rng = (rec_lo, rec_hi)

    # 构建四席总分约束区间 tot_rng = table_avg ∩ [SumT + 3*SumR, 3*SumT + SumR]
    tot_rng = t_avg_rng
    if has_explicit_tw and has_explicit_tm:
        ext_lo = tw_rng[0] + 3 * tm_rng[0]
        ext_hi = 3 * tw_rng[1] + tm_rng[1]
        if tot_rng is None:
            tot_rng = (ext_lo, ext_hi)
        else:
            n_lo = max(tot_rng[0], ext_lo)
            n_hi = min(tot_rng[1], ext_hi)
            if n_lo > n_hi:
                reasons.append(f"{label}_2v2_table_avg_out_of_min_max_bounds:t_rng={t_avg_rng},win_rng={tw_rng},min_rng={tm_rng}")
            else:
                tot_rng = (n_lo, n_hi)

    # M15-01 / M21-01: 精确 O(1) 提取每局必胜标志与多局 int32 逐局容量上界 (max_n12, max_n0, max_n12_minus_n4, max_n0_minus_n8)
    w_forces_all = (u_rng is not None) and _2v2_unit_range_forces_every_game_win(u_rng[0], u_rng[1], n_2v2)
    s_forces_all = (u_rng is not None) and _2v2_unit_range_forces_every_game_win(12 * n_2v2 - u_rng[1], 12 * n_2v2 - u_rng[0], n_2v2)
    span_b_2v2 = _INT32_MAX - _INT32_MIN
    if u_rng is not None:
        c_w_cap, c_s_cap, f_w_cap, f_s_cap = _2v2_unit_range_capacities(u_rng[0], u_rng[1], n_2v2)
    else:
        c_w_cap, c_s_cap, f_w_cap, f_s_cap = n_2v2, n_2v2, n_2v2, n_2v2
    max_ws_cap = (n_2v2 + f_w_cap) * span_b_2v2
    max_sw_cap = (n_2v2 + f_s_cap) * span_b_2v2
    u_exact_1g = u_rng[0] if (n_2v2 == 1 and u_rng is not None and u_rng[0] == u_rng[1]) else None

    # m15-01 / M16-01 / m16-03 / M17-01: 双向不动点联合收紧 (w_rng, s_rng, m_rng, tw_rng, tm_rng, tot_rng)
    joint_failed = False
    for _ in range(12):
        prev_state = (w_rng, s_rng, m_rng, tw_rng, tm_rng, tot_rng)

        tw_lo, tw_hi = tw_rng
        tm_lo, tm_hi = tm_rng
        tw_lo = max(tw_lo, tm_lo)
        tm_hi = min(tm_hi, tw_hi)
        if tw_lo > tw_hi or tm_lo > tm_hi:
            reasons.append(f"{label}_2v2_table_min_exceeds_winner:min_rng={(tm_lo, tm_hi)},win_rng={(tw_lo, tw_hi)}")
            joint_failed = True
            break
        tw_rng = (tw_lo, tw_hi)
        tm_rng = (tm_lo, tm_hi)
        ext_lo = tw_lo + 3 * tm_lo
        ext_hi = 3 * tw_hi + tm_hi
        if tot_rng is not None:
            n_lo = max(tot_rng[0], ext_lo)
            n_hi = min(tot_rng[1], ext_hi)
            if n_lo > n_hi:
                reasons.append(f"{label}_2v2_table_avg_out_of_min_max_bounds:tot_rng={tot_rng},win_rng={tw_rng},min_rng={tm_rng}")
                joint_failed = True
                break
            tot_rng = (n_lo, n_hi)
        if m_rng is not None:
            max_spread = 2 * max(0, tw_hi - tm_lo)
            m_lo_c = max(m_rng[0], -max_spread, -max_sw_cap, -(tw_hi - tm_lo + c_s_cap * span_b_2v2))
            m_hi_c = min(m_rng[1], max_spread, max_ws_cap, (tw_hi - tm_lo + c_w_cap * span_b_2v2))
            if m_lo_c > m_hi_c:
                reasons.append(f"{label}_2v2_margin_exceeds_table_spread:m_rng={m_rng},max_spread={max_spread},cap=[{-max_sw_cap},{max_ws_cap}]")
                joint_failed = True
                break
            m_rng = (m_lo_c, m_hi_c)

        if w_rng is not None:
            w_lo, w_hi = w_rng
            if w_lo > 2 * tw_rng[1]:
                reasons.append(f"{label}_2v2_w_avg_exceeds_table_winner:w_rng={w_rng},win_rng={tw_rng}")
                joint_failed = True
                break
            w_hi = min(w_hi, 2 * tw_rng[1])
            if 2 * tm_rng[0] > w_hi:
                reasons.append(f"{label}_2v2_table_min_exceeds_w_avg:min_rng={tm_rng},w_rng={w_rng}")
                joint_failed = True
                break
            w_lo = max(w_lo, 2 * tm_rng[0])
            if w_forces_all:
                min_req = tw_rng[0] + tm_rng[0]
                if w_hi < min_req:
                    reasons.append(f"{label}_2v2_w_always_wins_below_max_plus_min:w_rng={w_rng},u_rng={u_rng},min_req={min_req}")
                    joint_failed = True
                    break
                w_lo = max(w_lo, min_req)
            if w_lo > w_hi:
                reasons.append(f"{label}_2v2_w_bounds_inconsistent:w=[{w_lo},{w_hi}]")
                joint_failed = True
                break
            w_rng = (w_lo, w_hi)

        if s_rng is not None:
            s_lo, s_hi = s_rng
            if s_lo > 2 * tw_rng[1]:
                reasons.append(f"{label}_2v2_s_avg_exceeds_table_winner:s_rng={s_rng},win_rng={tw_rng}")
                joint_failed = True
                break
            s_hi = min(s_hi, 2 * tw_rng[1])
            if 2 * tm_rng[0] > s_hi:
                reasons.append(f"{label}_2v2_table_min_exceeds_s_avg:min_rng={tm_rng},s_rng={s_rng}")
                joint_failed = True
                break
            s_lo = max(s_lo, 2 * tm_rng[0])
            if s_forces_all:
                min_req = tw_rng[0] + tm_rng[0]
                if s_hi < min_req:
                    reasons.append(f"{label}_2v2_s_always_wins_below_max_plus_min:s_rng={s_rng},u_rng={u_rng},min_req={min_req}")
                    joint_failed = True
                    break
                s_lo = max(s_lo, min_req)
            if s_lo > s_hi:
                reasons.append(f"{label}_2v2_s_bounds_inconsistent:s=[{s_lo},{s_hi}]")
                joint_failed = True
                break
            s_rng = (s_lo, s_hi)

        # M20-01 / m20-01: 单局 U=4 (S=2T, W=T+R, W-S<=0) 与 U=8 (W=2T, S=T+R, W-S>=0) 无条件双向等式传播
        if n_2v2 == 1 and u_exact_1g == 4:
            if m_rng is not None:
                nm_hi = min(m_rng[1], 0)
                if m_rng[0] > nm_hi:
                    reasons.append(f"{label}_2v2_single_game_u4_positive_margin:m_rng={m_rng}")
                    joint_failed = True
                    break
                m_rng = (m_rng[0], nm_hi)
            s_from_tw = (2 * tw_rng[0], 2 * tw_rng[1])
            if s_rng is None:
                s_rng = s_from_tw
            else:
                ns_lo = max(s_rng[0], s_from_tw[0])
                ns_hi = min(s_rng[1], s_from_tw[1])
                ns_lo += ns_lo & 1
                ns_hi -= ns_hi & 1
                if ns_lo > ns_hi:
                    reasons.append(f"{label}_2v2_single_game_u4_s_tw_mismatch:s_rng={s_rng},tw_rng={tw_rng}")
                    joint_failed = True
                    break
                s_rng = (ns_lo, ns_hi)
            ntw_lo, ntw_hi = max(tw_rng[0], s_rng[0] // 2), min(tw_rng[1], s_rng[1] // 2)
            if ntw_lo > ntw_hi:
                reasons.append(f"{label}_2v2_single_game_u4_tw_mismatch:tw={[ntw_lo, ntw_hi]}")
                joint_failed = True
                break
            tw_rng = (ntw_lo, ntw_hi)
            if w_rng is not None:
                nw_lo = max(w_rng[0], tw_rng[0] + tm_rng[0])
                nw_hi = min(w_rng[1], tw_rng[1] + tm_rng[1])
                if nw_lo > nw_hi:
                    reasons.append(f"{label}_2v2_single_game_u4_w_tr_mismatch:w_rng={w_rng},tw={tw_rng},tm={tm_rng}")
                    joint_failed = True
                    break
                w_rng = (nw_lo, nw_hi)
        elif n_2v2 == 1 and u_exact_1g == 8:
            if m_rng is not None:
                nm_lo = max(m_rng[0], 0)
                if nm_lo > m_rng[1]:
                    reasons.append(f"{label}_2v2_single_game_u8_negative_margin:m_rng={m_rng}")
                    joint_failed = True
                    break
                m_rng = (nm_lo, m_rng[1])
            w_from_tw = (2 * tw_rng[0], 2 * tw_rng[1])
            if w_rng is None:
                w_rng = w_from_tw
            else:
                nw_lo = max(w_rng[0], w_from_tw[0])
                nw_hi = min(w_rng[1], w_from_tw[1])
                nw_lo += nw_lo & 1
                nw_hi -= nw_hi & 1
                if nw_lo > nw_hi:
                    reasons.append(f"{label}_2v2_single_game_u8_w_tw_mismatch:w_rng={w_rng},tw_rng={tw_rng}")
                    joint_failed = True
                    break
                w_rng = (nw_lo, nw_hi)
            ntw_lo, ntw_hi = max(tw_rng[0], w_rng[0] // 2), min(tw_rng[1], w_rng[1] // 2)
            if ntw_lo > ntw_hi:
                reasons.append(f"{label}_2v2_single_game_u8_tw_mismatch:tw={[ntw_lo, ntw_hi]}")
                joint_failed = True
                break
            tw_rng = (ntw_lo, ntw_hi)
            if s_rng is not None:
                ns_lo = max(s_rng[0], tw_rng[0] + tm_rng[0])
                ns_hi = min(s_rng[1], tw_rng[1] + tm_rng[1])
                if ns_lo > ns_hi:
                    reasons.append(f"{label}_2v2_single_game_u8_s_tr_mismatch:s_rng={s_rng},tw={tw_rng},tm={tm_rng}")
                    joint_failed = True
                    break
                s_rng = (ns_lo, ns_hi)

        # m16-03: 单局 5 档胜利单位在已知精确极值下直接收紧 W/S 可行总分区间（即使一侧为多解恢复区间）
        if n_2v2 == 1 and u_exact_1g is not None and tw_rng[0] == tw_rng[1] and tm_rng[0] == tm_rng[1]:
            t_1g = tw_rng[0]
            r_1g = tm_rng[0]
            if u_exact_1g == 4:
                req_w = t_1g + r_1g
                req_s = 2 * t_1g
                if w_rng is not None:
                    nw_lo, nw_hi = max(w_rng[0], req_w), min(w_rng[1], req_w)
                    if nw_lo > nw_hi:
                        reasons.append(f"{label}_2v2_single_game_u4_w_mismatch:w_rng={w_rng},expected={req_w}")
                        joint_failed = True
                        break
                    w_rng = (nw_lo, nw_hi)
                if s_rng is not None:
                    ns_lo, ns_hi = max(s_rng[0], req_s), min(s_rng[1], req_s)
                    if ns_lo > ns_hi:
                        reasons.append(f"{label}_2v2_single_game_u4_s_mismatch:s_rng={s_rng},expected={req_s}")
                        joint_failed = True
                        break
                    s_rng = (ns_lo, ns_hi)
                else:
                    s_rng = (req_s, req_s)
            elif u_exact_1g == 8:
                req_w = 2 * t_1g
                req_s = t_1g + r_1g
                if w_rng is not None:
                    nw_lo, nw_hi = max(w_rng[0], req_w), min(w_rng[1], req_w)
                    if nw_lo > nw_hi:
                        reasons.append(f"{label}_2v2_single_game_u8_w_mismatch:w_rng={w_rng},expected={req_w}")
                        joint_failed = True
                        break
                    w_rng = (nw_lo, nw_hi)
                if s_rng is not None:
                    ns_lo, ns_hi = max(s_rng[0], req_s), min(s_rng[1], req_s)
                    if ns_lo > ns_hi:
                        reasons.append(f"{label}_2v2_single_game_u8_s_mismatch:s_rng={s_rng},expected={req_s}")
                        joint_failed = True
                        break
                    s_rng = (ns_lo, ns_hi)
                else:
                    s_rng = (req_s, req_s)
            elif u_exact_1g == 6:
                req_tr = t_1g + r_1g
                if w_rng is not None and w_rng[0] > req_tr and t_1g > r_1g:
                    if s_rng is not None:
                        ns_lo, ns_hi = max(s_rng[0], req_tr), min(s_rng[1], req_tr)
                        if ns_lo > ns_hi:
                            reasons.append(f"{label}_2v2_single_game_u6_s_must_hold_min:s_rng={s_rng},expected={req_tr}")
                            joint_failed = True
                            break
                        s_rng = (ns_lo, ns_hi)
                    else:
                        s_rng = (req_tr, req_tr)
                if s_rng is not None and s_rng[0] > req_tr and t_1g > r_1g:
                    if w_rng is not None:
                        nw_lo, nw_hi = max(w_rng[0], req_tr), min(w_rng[1], req_tr)
                        if nw_lo > nw_hi:
                            reasons.append(f"{label}_2v2_single_game_u6_w_must_hold_min:w_rng={w_rng},expected={req_tr}")
                            joint_failed = True
                            break
                        w_rng = (nw_lo, nw_hi)
            elif u_exact_1g == 12:
                req_tr = t_1g + r_1g
                if w_rng is not None and w_rng[0] > req_tr and t_1g > r_1g and s_rng is not None:
                    ns_hi = min(s_rng[1], req_tr)
                    if s_rng[0] > ns_hi:
                        reasons.append(f"{label}_2v2_single_game_u12_s_must_hold_min:s_rng={s_rng},max_s={req_tr}")
                        joint_failed = True
                        break
                    s_rng = (s_rng[0], ns_hi)
            elif u_exact_1g == 0:
                req_tr = t_1g + r_1g
                if s_rng is not None and s_rng[0] > req_tr and t_1g > r_1g and w_rng is not None:
                    nw_hi = min(w_rng[1], req_tr)
                    if w_rng[0] > nw_hi:
                        reasons.append(f"{label}_2v2_single_game_u0_w_must_hold_min:w_rng={w_rng},max_w={req_tr}")
                        joint_failed = True
                        break
                    w_rng = (w_rng[0], nw_hi)

        if w_rng is not None and s_rng is not None:
            w_lo, w_hi = w_rng
            s_lo, s_hi = s_rng
            if tot_rng is not None:
                t_lo, t_hi = tot_rng
                if max(w_lo + s_lo, t_lo) > min(w_hi + s_hi, t_hi):
                    reasons.append(f"{label}_2v2_table_avg_mismatch:sum_rng=[{w_lo + s_lo},{w_hi + s_hi}],tot_rng={tot_rng}")
                    joint_failed = True
                    break
                w_lo = max(w_lo, t_lo - s_hi)
                w_hi = min(w_hi, t_hi - s_lo)
                s_lo = max(s_lo, t_lo - w_hi)
                s_hi = min(s_hi, t_hi - w_lo)
                tot_rng = (max(t_lo, w_lo + s_lo), min(t_hi, w_hi + s_hi))
            else:
                tot_rng = (w_lo + s_lo, w_hi + s_hi)
            if m_rng is not None:
                m_lo, m_hi = m_rng
                if max(m_lo, w_lo - s_hi) > min(m_hi, w_hi - s_lo):
                    reasons.append(f"{label}_margin_inconsistent")
                    joint_failed = True
                    break
                w_lo = max(w_lo, s_lo + m_lo)
                w_hi = min(w_hi, s_hi + m_hi)
                s_lo = max(s_lo, w_lo - m_hi)
                s_hi = min(s_hi, w_hi - m_lo)
                if tot_rng is not None:
                    t_lo, t_hi = tot_rng
                    w_lo = max(w_lo, (t_lo + m_lo + 1) // 2)
                    w_hi = min(w_hi, (t_hi + m_hi) // 2)
                    s_lo = max(s_lo, (t_lo - m_hi + 1) // 2)
                    s_hi = min(s_hi, (t_hi - m_lo) // 2)
                m_lo = max(m_lo, w_lo - s_hi)
                m_hi = min(m_hi, w_hi - s_lo)
                if m_lo > m_hi:
                    reasons.append(f"{label}_margin_table_avg_joint_inconsistent")
                    joint_failed = True
                    break
                m_rng = (m_lo, m_hi)
            else:
                m_rng = (w_lo - s_hi, w_hi - s_lo)
            if w_lo > w_hi or s_lo > s_hi:
                reasons.append(f"{label}_2v2_joint_bounds_inconsistent:w=[{w_lo},{w_hi}],s=[{s_lo},{s_hi}]")
                joint_failed = True
                break
            w_rng = (w_lo, w_hi)
            s_rng = (s_lo, s_hi)

        # M16-01 / M17-01 / M21-01: 无论是否显式提供 table_winner_avg / table_min_avg，始终结合多局容量约束反向收紧 tw_rng 与 tm_rng
        tw_lo, tw_hi = tw_rng
        if w_rng is not None:
            tw_lo = max(tw_lo, (w_rng[0] + 1) // 2)
            tw_hi = min(tw_hi, (w_rng[1] + max_sw_cap) // 2, w_rng[1] - tm_rng[0] + c_s_cap * span_b_2v2)
        if s_rng is not None:
            tw_lo = max(tw_lo, (s_rng[0] + 1) // 2)
            tw_hi = min(tw_hi, (s_rng[1] + max_ws_cap) // 2, s_rng[1] - tm_rng[0] + c_w_cap * span_b_2v2)
        if tot_rng is not None:
            tw_lo = max(tw_lo, (tot_rng[0] - tm_rng[1] + 2) // 3)
            tw_hi = min(tw_hi, tot_rng[1] - 3 * tm_rng[0])
        if m_rng is not None:
            min_abs_m = m_rng[0] if m_rng[0] > 0 else (-m_rng[1] if m_rng[1] < 0 else 0)
            req_d_m = max((min_abs_m + 1) // 2, m_rng[0] - c_w_cap * span_b_2v2, (-m_rng[1]) - c_s_cap * span_b_2v2)
            tw_lo = max(tw_lo, tm_rng[0] + req_d_m)
        if tw_lo > tw_hi:
            reasons.append(f"{label}_2v2_table_winner_bounds_inconsistent:tw=[{tw_lo},{tw_hi}]")
            joint_failed = True
            break
        tw_rng = (tw_lo, tw_hi)

        tm_lo, tm_hi = tm_rng
        if w_rng is not None:
            tm_hi = min(tm_hi, w_rng[1] // 2, w_rng[1] - tw_rng[0] + c_s_cap * span_b_2v2)
        if s_rng is not None:
            tm_hi = min(tm_hi, s_rng[1] // 2, s_rng[1] - tw_rng[0] + c_w_cap * span_b_2v2)
        if tot_rng is not None:
            tm_lo = max(tm_lo, tot_rng[0] - 3 * tw_rng[1])
            tm_hi = min(tm_hi, (tot_rng[1] - tw_rng[0]) // 3)
        if m_rng is not None:
            min_abs_m = m_rng[0] if m_rng[0] > 0 else (-m_rng[1] if m_rng[1] < 0 else 0)
            req_d_m = max((min_abs_m + 1) // 2, m_rng[0] - c_w_cap * span_b_2v2, (-m_rng[1]) - c_s_cap * span_b_2v2)
            tm_hi = min(tm_hi, tw_rng[1] - req_d_m)
        if tm_lo > tm_hi:
            reasons.append(f"{label}_2v2_table_min_bounds_inconsistent:tm=[{tm_lo},{tm_hi}]")
            joint_failed = True
            break
        tm_rng = (tm_lo, tm_hi)

        if (w_rng, s_rng, m_rng, tw_rng, tm_rng, tot_rng) == prev_state:
            break

    # M16-01 / M17-01 / M21-01: O(1) 无区间宽度截断核验至少存在一对共同整数 (SumT, SumR) 同时满足全部耦合与多局容量不等式
    if not joint_failed:
        min_abs_m = (m_rng[0] if m_rng[0] > 0 else (-m_rng[1] if m_rng[1] < 0 else 0)) if m_rng is not None else 0
        min_tr_diff = (min_abs_m + 1) // 2
        if m_rng is not None:
            min_tr_diff = max(min_tr_diff, m_rng[0] - c_w_cap * span_b_2v2, (-m_rng[1]) - c_s_cap * span_b_2v2)
        cap_sum_tr: int | None = None
        if w_rng is not None:
            cw_tr = w_rng[1] + c_s_cap * span_b_2v2
            cap_sum_tr = cw_tr if cap_sum_tr is None else min(cap_sum_tr, cw_tr)
        if s_rng is not None:
            cs_tr = s_rng[1] + c_w_cap * span_b_2v2
            cap_sum_tr = cs_tr if cap_sum_tr is None else min(cap_sum_tr, cs_tr)
        has_tr_pair = _has_common_table_extremes_bounds(
            tw_rng[0], tw_rng[1], tm_rng[0], tm_rng[1],
            min_tr_diff=min_tr_diff,
            cap_sum_tr=cap_sum_tr,
            tot_lo=tot_rng[0] if tot_rng is not None else None,
            tot_hi=tot_rng[1] if tot_rng is not None else None,
        )
        if not has_tr_pair:
            reasons.append(f"{label}_2v2_no_common_table_extremes_pair:tw={tw_rng},tm={tm_rng}")
            joint_failed = True
        elif n_2v2 >= 2:
            # M25-01: 即使缺省全部胜利单位字段，仍以完整合法域 [0, 12*N] 执行精确多局可实现性判定（含席位容量屏障）
            u_eff = u_rng if u_rng is not None else (0, 12 * n_2v2)
            if not _has_realizable_2v2_multi_game_decomp(
                n_2v2, u_eff, w_rng, s_rng, tw_rng, tm_rng,
            ):
                reasons.append(f"{label}_2v2_multi_game_decomp_infeasible:n={n_2v2},u={u_eff},tw={tw_rng},tm={tm_rng}")
                joint_failed = True

    w_exact = w_rng[0] if (w_rng is not None and w_rng[0] == w_rng[1]) else None
    s_exact = s_rng[0] if (s_rng is not None and s_rng[0] == s_rng[1]) else None
    res["w_bounds"] = w_rng
    res["s_bounds"] = s_rng
    res["w_sum"] = w_exact
    res["s_sum"] = s_exact
    res["m_bounds"] = m_rng
    res["tw_bounds"] = tw_rng
    res["tm_bounds"] = tm_rng
    res["tot_bounds"] = tot_rng
    res["w_forces_all"] = w_forces_all
    res["s_forces_all"] = s_forces_all

    if joint_failed or n_2v2 != 1:
        return res

    t_win_int = tw_rng[0] if (tw_rng[0] == tw_rng[1]) else None
    t_min_int = tm_rng[0] if (tm_rng[0] == tm_rng[1]) else None
    u_exact = u_rng[0] if (u_rng is not None and u_rng[0] == u_rng[1]) else None

    if u_exact is not None and w_exact is not None and s_exact is not None:
        if not _is_realizable_2v2_single_game(u_exact, w_exact, s_exact, t_win_int, t_min_int):
            reasons.append(
                f"{label}_2v2_single_game_joint_unrealizable:u={u_exact},w_sum={w_exact},s_sum={s_exact},win={t_win_int},min={t_min_int}"
            )
    elif u_exact == 8 and w_exact is not None:
        if w_exact % 2 != 0:
            reasons.append(f"{label}_2v2_single_game_u8_odd_w_sum:w_sum={w_exact}")
        else:
            t_e = w_exact // 2
            if t_e < _INT32_MIN or t_e > _INT32_MAX:
                reasons.append(f"{label}_2v2_single_game_u8_t_out_of_int32:t={t_e}")
            if t_win_int is not None and t_win_int != t_e:
                reasons.append(f"{label}_2v2_single_game_u8_table_winner_mismatch:reported={t_win_int},expected={t_e}")
    elif u_exact == 4 and s_exact is not None:
        if s_exact % 2 != 0:
            reasons.append(f"{label}_2v2_single_game_u4_odd_s_sum:s_sum={s_exact}")
        else:
            t_e = s_exact // 2
            if t_e < _INT32_MIN or t_e > _INT32_MAX:
                reasons.append(f"{label}_2v2_single_game_u4_t_out_of_int32:t={t_e}")
            if t_win_int is not None and t_win_int != t_e:
                reasons.append(f"{label}_2v2_single_game_u4_table_winner_mismatch:reported={t_win_int},expected={t_e}")
    elif u_exact == 12 and w_exact is not None and t_win_int is not None and t_min_int is not None:
        if w_exact < t_win_int + t_min_int:
            reasons.append(f"{label}_2v2_single_game_u12_w_below_max_plus_min:w_sum={w_exact},win={t_win_int},min={t_min_int}")
    elif u_exact == 0 and s_exact is not None and t_win_int is not None and t_min_int is not None:
        if s_exact < t_win_int + t_min_int:
            reasons.append(f"{label}_2v2_single_game_u0_s_below_max_plus_min:s_sum={s_exact},win={t_win_int},min={t_min_int}")

    # M19-02: 单局无论是否提供胜利单位（含全缺胜利字段与全缺 F_W），无条件核验至少存在一档 u ∈ {0,4,6,8,12} 具备真实四席整数成绩
    if not (u_exact is not None and w_exact is not None and s_exact is not None):
        u_cands_1g = [u for u in (0, 4, 6, 8, 12) if (u_rng is None or (u_rng[0] <= u <= u_rng[1]))]
        if not u_cands_1g:
            reasons.append(f"{label}_2v2_single_game_no_realizable_win_units:u_rng={u_rng}")
        elif s_exact is not None:
            w_lo_1g = w_rng[0] if w_rng is not None else (2 * _INT32_MIN)
            w_hi_1g = w_rng[1] if w_rng is not None else (2 * _INT32_MAX)
            if not any(
                _single_game_has_valid_w_for_s(u_c, s_exact, w_lo_1g, w_hi_1g, tw_rng, tm_rng, tot_rng, m_rng)
                for u_c in u_cands_1g
            ):
                reasons.append(
                    f"{label}_2v2_single_game_no_realizable_four_seat_scores:u_cands={u_cands_1g},w_rng={w_rng},s_sum={s_exact},tw={tw_rng},tm={tm_rng}"
                )
        elif w_exact is not None:
            s_lo_1g = s_rng[0] if s_rng is not None else (2 * _INT32_MIN)
            s_hi_1g = s_rng[1] if s_rng is not None else (2 * _INT32_MAX)
            neg_m_rng = (-m_rng[1], -m_rng[0]) if m_rng is not None else None
            if not any(
                _single_game_has_valid_w_for_s(12 - u_c, w_exact, s_lo_1g, s_hi_1g, tw_rng, tm_rng, tot_rng, neg_m_rng)
                for u_c in u_cands_1g
            ):
                reasons.append(
                    f"{label}_2v2_single_game_no_realizable_four_seat_scores:u_cands={u_cands_1g},w_sum={w_exact},s_rng={s_rng},tw={tw_rng},tm={tm_rng}"
                )
        else:
            # M20-01: 双方直接成绩与适应度均缺失时，仍按 O(1) 精确五档线性整数可行性核验全部已提供字段
            if not any(
                _single_game_exists_for_tier(u_c, w_rng, s_rng, tw_rng, tm_rng, tot_rng, m_rng)
                for u_c in u_cands_1g
            ):
                reasons.append(
                    f"{label}_2v2_single_game_no_realizable_four_seat_scores:u_cands={u_cands_1g},w_rng={w_rng},s_rng={s_rng},tw={tw_rng},tm={tm_rng},m={m_rng}"
                )
    return res


def _validate_2v2_joint_score_units(
    doc: dict[str, Any],
    n_2v2: int | None,
    w_units: int | None,
    w_sum: int | None,
    s_sum: int | None,
    label: str,
    reasons: list[str],
    *,
    w_bounds: tuple[int, int] | None = None,
    s_bounds: tuple[int, int] | None = None,
    w_u_bounds: tuple[int, int] | None = None,
) -> tuple[int, int] | None:
    solved = _solve_2v2_joint_constraints(
        doc, n_2v2, w_units, w_sum, s_sum, label, reasons,
        w_bounds=w_bounds, s_bounds=s_bounds, w_u_bounds=w_u_bounds, include_margin=True,
    )
    return solved["t_avg_bounds"]


def _resolve_2v2_win_unit_bounds(
    doc: dict[str, Any],
    n_2v2: int | None,
    label: str,
    reasons: list[str],
    *,
    require_raw: bool = False,
    require_units: bool = False,
    require_w_share: bool = True,
) -> tuple[float | None, int | None, tuple[int, int] | None]:
    """统一核验并恢复 2v2 双侧胜利单位（M10-01 / M10-02 / m11-01 / m12-02 / m13-03 / m14-02 / M18-02）：
    优先级：
    1. 双侧显式合法整数单位或原始精确份额；
    2. 单侧显式整数单位或单侧原始精确份额 + 守恒反推另一侧；
    3. 双侧或任一单侧展示值可行区间交集（支持仅提供 S 侧单位或仅提供 S 侧份额对称反推 W，绝不误拒）；
    4. 存在精确整数单位时强制锁定展示值等于 round(units / (12*N), 3)。
    返回 (w_share, w_units_exact_or_None, w_unit_bounds_or_None)。
    """
    w_share = _parse_metric_pair(
        doc, "win_bot_win_share_raw", "win_bot_win_share", label, reasons,
        unit_bound=True, disp_decimals=3, required=require_w_share, require_raw=require_raw,
    )
    s_share = _parse_metric_pair(
        doc, "score_bot_win_share_raw", "score_bot_win_share", label, reasons,
        unit_bound=True, disp_decimals=3, required=False,
    )
    if n_2v2 is None or n_2v2 <= 0:
        if require_units:
            if "win_bot_win_units_12" not in doc:
                reasons.append(f"{label}_missing_win_bot_win_units_12")
            if "score_bot_win_units_12" not in doc:
                reasons.append(f"{label}_missing_score_bot_win_units_12")
        return w_share, None, None

    denom = 12 * n_2v2
    has_w_units = "win_bot_win_units_12" in doc
    has_s_units = "score_bot_win_units_12" in doc
    has_w_raw = "win_bot_win_share_raw" in doc
    has_s_raw = "score_bot_win_share_raw" in doc

    if require_units:
        if not has_w_units:
            reasons.append(f"{label}_missing_win_bot_win_units_12")
        if not has_s_units:
            reasons.append(f"{label}_missing_score_bot_win_units_12")

    w_units_exact: int | None = None
    if (has_w_units or has_w_raw) and w_share is not None:
        w_units_exact = _validate_share_lattice_units(
            w_share, n_2v2, f"{label}_win_share", reasons,
            arena_kind="2v2",
            units_doc=doc, units_key="win_bot_win_units_12",
            require_units=require_units,
            from_rounded_display=(not has_w_raw), disp_decimals=3,
        )
    elif has_w_units:
        w_u = _strict_int32(doc["win_bot_win_units_12"], min_val=0, max_val=denom)
        if w_u is None:
            reasons.append(f"{label}_invalid_win_bot_win_units_12:{doc['win_bot_win_units_12']!r}")
        elif not _is_realizable_2v2_units_12(w_u, n_2v2):
            reasons.append(f"{label}_win_share_unrealizable_2v2_units:{w_u}/{denom}")
        else:
            w_units_exact = w_u

    s_units_exact: int | None = None
    if (has_s_units or has_s_raw) and s_share is not None:
        s_units_exact = _validate_share_lattice_units(
            s_share, n_2v2, f"{label}_score_share", reasons,
            arena_kind="2v2",
            units_doc=doc, units_key="score_bot_win_units_12",
            require_units=require_units,
            from_rounded_display=(not has_s_raw), disp_decimals=3,
        )
    elif has_s_units:
        s_u = _strict_int32(doc["score_bot_win_units_12"], min_val=0, max_val=denom)
        if s_u is None:
            reasons.append(f"{label}_invalid_score_bot_win_units_12:{doc['score_bot_win_units_12']!r}")
        elif not _is_realizable_2v2_units_12(s_u, n_2v2):
            reasons.append(f"{label}_score_share_unrealizable_2v2_units:{s_u}/{denom}")
        else:
            s_units_exact = s_u

    w_units: int | None = w_units_exact
    s_units: int | None = s_units_exact
    w_u_bounds: tuple[int, int] | None = None

    if w_units_exact is not None and s_units_exact is not None:
        if w_units_exact + s_units_exact != denom:
            reasons.append(f"{label}_win_share_conservation_violated:w_units={w_units_exact},s_units={s_units_exact},expected_sum={denom}")
        w_u_bounds = (w_units_exact, w_units_exact)
    elif w_units_exact is None and s_units_exact is not None:
        # m12-02 / m14-02: 对侧存在显式整数单位或精确原始份额时，由守恒唯一恢复 W = 12N - S
        inferred_w = denom - s_units_exact
        if not _is_realizable_2v2_units_12(inferred_w, n_2v2):
            reasons.append(f"{label}_win_share_unrealizable_2v2_units:{inferred_w}/{denom}")
        elif w_share is not None:
            expected_w_disp = round(inferred_w / float(denom), 3)
            if not _float_matches_rounded_display(w_share, expected_w_disp, 3):
                reasons.append(
                    f"{label}_win_share_conservation_violated:s_units={s_units_exact},w_disp={w_share},expected_w_disp={expected_w_disp}"
                )
            else:
                w_units = inferred_w
                w_u_bounds = (inferred_w, inferred_w)
        else:
            w_units = inferred_w
            w_u_bounds = (inferred_w, inferred_w)
    elif w_units_exact is not None and s_units_exact is None:
        inferred_s = denom - w_units_exact
        if not _is_realizable_2v2_units_12(inferred_s, n_2v2):
            reasons.append(f"{label}_score_share_unrealizable_2v2_units:{inferred_s}/{denom}")
        else:
            s_units = inferred_s
            if s_share is not None:
                expected_s_disp = round(inferred_s / float(denom), 3)
                if not _float_matches_rounded_display(s_share, expected_s_disp, 3):
                    reasons.append(
                        f"{label}_win_share_conservation_violated:w_units={w_units_exact},s_disp={s_share},expected_s_disp={expected_s_disp}"
                    )
        w_u_bounds = (w_units_exact, w_units_exact)
    elif (w_share is not None or s_share is not None) and not (has_w_units or has_w_raw or has_s_units or has_s_raw):
        # M18-02: 双侧或任一单侧展示份额对称恢复可行整数单位区间并交集守恒
        w_rng_2v2: tuple[int, int] | None = None
        if w_share is not None:
            raw_w_rng = _feasible_rounded_int_sum_interval(w_share, denom, 3, min_per_unit=0, max_per_unit=1)
            w_rng_2v2 = _tighten_realizable_2v2_unit_interval(raw_w_rng[0], raw_w_rng[1], n_2v2) if raw_w_rng is not None else None
            if w_rng_2v2 is None:
                reasons.append(f"{label}_win_share_unrealizable_2v2_display_share:{w_share}(n={n_2v2})")
        s_as_w_rng: tuple[int, int] | None = None
        if s_share is not None:
            raw_s_rng = _feasible_rounded_int_sum_interval(s_share, denom, 3, min_per_unit=0, max_per_unit=1)
            s_rng_2v2 = _tighten_realizable_2v2_unit_interval(raw_s_rng[0], raw_s_rng[1], n_2v2) if raw_s_rng is not None else None
            if s_rng_2v2 is None:
                reasons.append(f"{label}_score_share_unrealizable_2v2_display_share:{s_share}(n={n_2v2})")
            else:
                s_as_w_rng = _tighten_realizable_2v2_unit_interval(denom - s_rng_2v2[1], denom - s_rng_2v2[0], n_2v2)
                if s_as_w_rng is None:
                    reasons.append(f"{label}_win_share_conservation_violated:s={s_share},n={n_2v2}")
        final_w_rng: tuple[int, int] | None = None
        if w_rng_2v2 is not None and s_as_w_rng is not None:
            joint_lo = max(w_rng_2v2[0], s_as_w_rng[0])
            joint_hi = min(w_rng_2v2[1], s_as_w_rng[1])
            final_w_rng = _tighten_realizable_2v2_unit_interval(joint_lo, joint_hi, n_2v2)
            if final_w_rng is None:
                reasons.append(f"{label}_win_share_conservation_violated:w={w_share},s={s_share},n={n_2v2}")
        elif w_share is None and s_as_w_rng is not None:
            final_w_rng = s_as_w_rng
        elif s_share is None and w_rng_2v2 is not None:
            final_w_rng = w_rng_2v2
        if final_w_rng is not None:
            w_u_bounds = final_w_rng
            if final_w_rng[0] == final_w_rng[1]:
                w_units = final_w_rng[0]
                s_units = denom - w_units

    # m13-03 / M20-03: 存在精确整数胜利单位时，强制 2v2 展示份额直接对齐 round(units / (12*N), 3)，阻断原始浮点微扰翻转半舍入展示值
    if w_units is not None and "win_bot_win_share" in doc:
        w_disp_v = _strict_unit_float(doc["win_bot_win_share"])
        exp_w_disp = round(w_units / float(denom), 3)
        if w_disp_v is None or not _float_matches_rounded_display(w_disp_v, exp_w_disp, 3):
            reasons.append(f"{label}_win_share_display_units_mismatch:disp={doc['win_bot_win_share']!r},expected={exp_w_disp},units={w_units}/{denom}")
    if s_units is not None and "score_bot_win_share" in doc:
        s_disp_v = _strict_unit_float(doc["score_bot_win_share"])
        exp_s_disp = round(s_units / float(denom), 3)
        if s_disp_v is None or not _float_matches_rounded_display(s_disp_v, exp_s_disp, 3):
            reasons.append(f"{label}_score_share_display_units_mismatch:disp={doc['score_bot_win_share']!r},expected={exp_s_disp},units={s_units}/{denom}")
    return w_share, w_units, w_u_bounds


def _validate_2v2_win_shares(
    doc: dict[str, Any],
    n_2v2: int | None,
    label: str,
    reasons: list[str],
    *,
    require_raw: bool = False,
    require_units: bool = False,
) -> tuple[float | None, int | None]:
    w_share, w_units, _ = _resolve_2v2_win_unit_bounds(
        doc, n_2v2, label, reasons, require_raw=require_raw, require_units=require_units,
    )
    return w_share, w_units


def _solve_common_fitness_and_rank_keys(
    arena: str,
    n_4s: int | None,
    s4_bounds: tuple[int, int] | None,
    sf_val: float | None,
    n_2v2: int | None,
    w_u_bounds: tuple[int, int] | None,
    solved_2v2: dict[str, Any] | None,
    wf_val: float | None,
    reasons: list[str],
    *,
    label: str = "ckpt",
    step_budget: int = 60000,
) -> dict[str, Any]:
    """m16-01..03 / M17-03 / m17-01..03 / M18-01 / M18-03 / m20-01 / m20-03 / m20-04:
    共同整数来源适应度联合核验与统一有理数排名键求解器（严格三态 FEASIBLE / INFEASIBLE / INSUFFICIENT_EVIDENCE）：
    - 强制适应度为合法 3 位小数且满足 int32 物理边界（防 1-ULP 与 ±1e308 OverflowError）；
    - 缺失 s_bounds / w_bounds / w_u_bounds 时按物理合法全域初始化并启动精确适应度反演（含 m_bounds / tot_bounds 耦合收紧与单局 U=4/8 双向等式传播）；
    - 维护来自同一合法整数见证的最小字典序 Win 排名元组 (u, w, wf) 及独立 Score 最小排名见证，绝不拼接不同见证的分量；
    - 严格分离 exact_win_rank_proven / exact_score_rank_proven、已证精确排名键、理论下界（win_rank_lb / sf_lb）与可达见证键（witness_win_key / witness_sf_key）。
    """
    from fractions import Fraction
    out: dict[str, Any] = {
        "status": "INFEASIBLE",
        "exact_rank_proven": False,
        "exact_win_rank_proven": False,
        "exact_score_rank_proven": False,
        "sf_key": None,
        "sf_lb": None,
        "witness_sf_key": None,
        "score_rank_witness": None,
        "w_share_key": None,
        "w_avg_key": None,
        "wf_key": None,
        "win_rank_lb": None,
        "witness_win_key": None,
        "witness_wf_key": None,
        "win_rank_witness": None,
    }
    _SF_PHYS_LO = float(_INT32_MIN) - 1.0
    _SF_PHYS_HI = float(_INT32_MAX) + 1.0
    _WF_PHYS_LO = 0.50 * float(_INT32_MIN) - 0.10 * float(_INT32_MAX) - 1.0
    _WF_PHYS_HI = 12.0 + 0.50 * float(_INT32_MAX) - 0.10 * float(_INT32_MIN) + 1.0

    bad_fit = False
    if sf_val is not None:
        if not math.isfinite(sf_val) or sf_val < _SF_PHYS_LO or sf_val > _SF_PHYS_HI:
            reasons.append(f"{label}_score_bot_fitness_out_of_range:reported={sf_val!r}")
            bad_fit = True
        elif sf_val != round(sf_val, 3):
            reasons.append(f"{label}_score_bot_fitness_not_3dec:{sf_val!r}")
            bad_fit = True
    if wf_val is not None:
        if not math.isfinite(wf_val) or wf_val < _WF_PHYS_LO or wf_val > _WF_PHYS_HI:
            reasons.append(f"{label}_win_bot_fitness_out_of_range:reported={wf_val!r}")
            bad_fit = True
        elif wf_val != round(wf_val, 3):
            reasons.append(f"{label}_win_bot_fitness_not_3dec:{wf_val!r}")
            bad_fit = True
    if bad_fit:
        return out

    if solved_2v2 is None or n_2v2 is None or n_2v2 <= 0:
        out["status"] = "FEASIBLE"
        return out

    w_bounds: tuple[int, int] | None = solved_2v2.get("w_bounds")
    s_bounds: tuple[int, int] | None = solved_2v2.get("s_bounds")
    m_bounds: tuple[int, int] | None = solved_2v2.get("m_bounds")
    tot_bounds: tuple[int, int] | None = solved_2v2.get("tot_bounds")
    tw_bounds: tuple[int, int] = solved_2v2.get("tw_bounds") or (n_2v2 * _INT32_MIN, n_2v2 * _INT32_MAX)
    tm_bounds: tuple[int, int] = solved_2v2.get("tm_bounds") or (n_2v2 * _INT32_MIN, n_2v2 * _INT32_MAX)

    # M17-02 / M18-03: 缺省边界按物理合法全域初始化，使双侧适应度反演全程生效
    if s_bounds is None and (sf_val is not None or wf_val is not None):
        s_bounds = (2 * n_2v2 * _INT32_MIN, 2 * n_2v2 * _INT32_MAX)
    if w_bounds is None and wf_val is not None:
        w_bounds = (2 * n_2v2 * _INT32_MIN, 2 * n_2v2 * _INT32_MAX)
    eff_u_bounds = w_u_bounds
    if eff_u_bounds is None and wf_val is not None:
        eff_u_bounds = _tighten_realizable_2v2_unit_interval(0, 12 * n_2v2, n_2v2)

    eff_s4_bounds = s4_bounds
    has_sf_eq = (arena == "both" and sf_val is not None and n_4s is not None and n_4s > 0 and eff_s4_bounds is not None and s_bounds is not None)
    sf_lo_q: Fraction | None = None
    sf_hi_q: Fraction | None = None
    if has_sf_eq and sf_val is not None:
        sf_milli = int(round(sf_val * 1000))
        sf_lo_q = Fraction(2 * sf_milli - 1, 2000)
        sf_hi_q = Fraction(2 * sf_milli + 1, 2000)

    wf_num_lo: int | None = None
    wf_num_hi: int | None = None
    if wf_val is not None:
        wf_milli = int(round(wf_val * 1000))
        wf_lo_q = Fraction(2 * wf_milli - 1, 2000)
        wf_hi_q = Fraction(2 * wf_milli + 1, 2000)
        _max_abs_score = max(
            1.0, abs(wf_val),
            abs(w_bounds[0] / (2.0 * n_2v2)) if w_bounds is not None else 1.0,
            abs(w_bounds[1] / (2.0 * n_2v2)) if w_bounds is not None else 1.0,
            abs(s_bounds[0] / (2.0 * n_2v2)) if s_bounds is not None else 1.0,
            abs(s_bounds[1] / (2.0 * n_2v2)) if s_bounds is not None else 1.0,
        )
        _wf_ulp_pad = max(2, int(math.ceil(32.0 * math.ulp(_max_abs_score) * (20.0 * n_2v2))) + 2)
        wf_num_lo = math.floor(wf_lo_q * (20 * n_2v2)) - _wf_ulp_pad
        wf_num_hi = math.ceil(wf_hi_q * (20 * n_2v2)) + _wf_ulp_pad

    # M18-01 / M18-03 / m19-03: 迭代执行「与生产公式逐比特同构的单调二分反演 <-> 共同极值/总分/净差/每局必胜/单局五档传播」不动点收紧
    for _ in range(12):
        prev_b = (eff_s4_bounds, eff_u_bounds, w_bounds, s_bounds, tw_bounds, tm_bounds, tot_bounds, m_bounds)

        if has_sf_eq and sf_val is not None and n_4s is not None and eff_s4_bounds is not None and s_bounds is not None:
            # m19-03: 使用与生产浮点公式完全一致的单调二分收紧 eff_s4_bounds 与 s_bounds，彻底消除大数浮点舍入误拒
            s4_lo_b = _bisect_monotone_inc_ge(eff_s4_bounds[0], eff_s4_bounds[1], lambda t: _sf_prod_expr(t, s_bounds[1], n_4s, n_2v2), sf_val)
            s4_hi_b = _bisect_monotone_inc_le(eff_s4_bounds[0], eff_s4_bounds[1], lambda t: _sf_prod_expr(t, s_bounds[0], n_4s, n_2v2), sf_val)
            if s4_lo_b is None or s4_hi_b is None or s4_lo_b > s4_hi_b:
                reasons.append(f"{label}_score_bot_fitness_out_of_range:reported={sf_val}")
                return out
            eff_s4_bounds = (s4_lo_b, s4_hi_b)

            s_lo_b = _bisect_monotone_inc_ge(s_bounds[0], s_bounds[1], lambda sv: _sf_prod_expr(eff_s4_bounds[1], sv, n_4s, n_2v2), sf_val)
            s_hi_b = _bisect_monotone_inc_le(s_bounds[0], s_bounds[1], lambda sv: _sf_prod_expr(eff_s4_bounds[0], sv, n_4s, n_2v2), sf_val)
            if s_lo_b is None or s_hi_b is None or s_lo_b > s_hi_b:
                reasons.append(f"{label}_score_bot_fitness_out_of_range:reported={sf_val}")
                return out
            s_bounds = (s_lo_b, s_hi_b)

        if wf_num_lo is not None and wf_num_hi is not None and eff_u_bounds is not None and w_bounds is not None and s_bounds is not None:
            # m20-03: 结合 m_bounds / tot_bounds 线性等式（5w-s = 4w+m = 4s+5m = 6w-tot = 5tot-6s = 2tot+3m）收紧 u / w / s 边界
            ws5_lo = 5 * w_bounds[0] - s_bounds[1]
            ws5_hi = 5 * w_bounds[1] - s_bounds[0]
            if m_bounds is not None:
                ws5_lo = max(ws5_lo, 4 * w_bounds[0] + m_bounds[0], 4 * s_bounds[0] + 5 * m_bounds[0])
                ws5_hi = min(ws5_hi, 4 * w_bounds[1] + m_bounds[1], 4 * s_bounds[1] + 5 * m_bounds[1])
            if tot_bounds is not None:
                ws5_lo = max(ws5_lo, 6 * w_bounds[0] - tot_bounds[1], 5 * tot_bounds[0] - 6 * s_bounds[1])
                ws5_hi = min(ws5_hi, 6 * w_bounds[1] - tot_bounds[0], 5 * tot_bounds[1] - 6 * s_bounds[0])
            if m_bounds is not None and tot_bounds is not None:
                ws5_lo = max(ws5_lo, 2 * tot_bounds[0] + 3 * m_bounds[0])
                ws5_hi = min(ws5_hi, 2 * tot_bounds[1] + 3 * m_bounds[1])
            if ws5_lo > ws5_hi:
                reasons.append(f"{label}_win_bot_fitness_out_of_range:reported={wf_val}")
                return out
            u_lo_c = (wf_num_lo - ws5_hi + 19) // 20
            u_hi_c = (wf_num_hi - ws5_lo) // 20
            nu_lo = max(eff_u_bounds[0], u_lo_c, 0)
            nu_hi = min(eff_u_bounds[1], u_hi_c, 12 * n_2v2)
            tight_u = _tighten_realizable_2v2_unit_interval(nu_lo, nu_hi, n_2v2)
            if tight_u is None:
                reasons.append(f"{label}_win_bot_fitness_out_of_range:reported={wf_val}")
                return out
            eff_u_bounds = tight_u

            w_lo_c = (wf_num_lo - 20 * eff_u_bounds[1] + s_bounds[0] + 4) // 5
            w_hi_c = (wf_num_hi - 20 * eff_u_bounds[0] + s_bounds[1]) // 5
            if m_bounds is not None:
                w_lo_c = max(w_lo_c, (wf_num_lo - 20 * eff_u_bounds[1] - m_bounds[1] + 3) // 4)
                w_hi_c = min(w_hi_c, (wf_num_hi - 20 * eff_u_bounds[0] - m_bounds[0]) // 4)
            if tot_bounds is not None:
                w_lo_c = max(w_lo_c, (wf_num_lo - 20 * eff_u_bounds[1] + tot_bounds[0] + 5) // 6)
                w_hi_c = min(w_hi_c, (wf_num_hi - 20 * eff_u_bounds[0] + tot_bounds[1]) // 6)
            w_bounds = (max(w_bounds[0], w_lo_c), min(w_bounds[1], w_hi_c))
            if w_bounds[0] > w_bounds[1]:
                reasons.append(f"{label}_win_bot_fitness_out_of_range:reported={wf_val}")
                return out

            s_lo_c = 20 * eff_u_bounds[0] + 5 * w_bounds[0] - wf_num_hi
            s_hi_c = 20 * eff_u_bounds[1] + 5 * w_bounds[1] - wf_num_lo
            if m_bounds is not None:
                s_lo_c = max(s_lo_c, (wf_num_lo - 20 * eff_u_bounds[1] - 5 * m_bounds[1] + 3) // 4)
                s_hi_c = min(s_hi_c, (wf_num_hi - 20 * eff_u_bounds[0] - 5 * m_bounds[0]) // 4)
            if tot_bounds is not None:
                s_lo_c = max(s_lo_c, (5 * tot_bounds[0] - wf_num_hi + 20 * eff_u_bounds[0] + 5) // 6)
                s_hi_c = min(s_hi_c, (5 * tot_bounds[1] - wf_num_lo + 20 * eff_u_bounds[1]) // 6)
            s_bounds = (max(s_bounds[0], s_lo_c), min(s_bounds[1], s_hi_c))
            if s_bounds[0] > s_bounds[1]:
                reasons.append(f"{label}_win_bot_fitness_out_of_range:reported={wf_val}")
                return out

        # 重新传播共同极值、每局必胜下界、多局 int32 容量、总分与净差
        w_forces_all = (eff_u_bounds is not None) and _2v2_unit_range_forces_every_game_win(eff_u_bounds[0], eff_u_bounds[1], n_2v2)
        s_forces_all = (eff_u_bounds is not None) and _2v2_unit_range_forces_every_game_win(12 * n_2v2 - eff_u_bounds[1], 12 * n_2v2 - eff_u_bounds[0], n_2v2)
        span_b_f = _INT32_MAX - _INT32_MIN
        if eff_u_bounds is not None:
            c_w_f, c_s_f, f_w_f, f_s_f = _2v2_unit_range_capacities(eff_u_bounds[0], eff_u_bounds[1], n_2v2)
        else:
            c_w_f, c_s_f, f_w_f, f_s_f = n_2v2, n_2v2, n_2v2, n_2v2
        max_ws_f = (n_2v2 + f_w_f) * span_b_f
        max_sw_f = (n_2v2 + f_s_f) * span_b_f

        tw_lo, tw_hi = max(tw_bounds[0], tm_bounds[0]), tw_bounds[1]
        tm_lo, tm_hi = tm_bounds[0], min(tm_bounds[1], tw_hi)
        if w_bounds is not None:
            tw_lo = max(tw_lo, (w_bounds[0] + 1) // 2)
            tw_hi = min(tw_hi, (w_bounds[1] + max_sw_f) // 2, w_bounds[1] - tm_lo + c_s_f * span_b_f)
            tm_hi = min(tm_hi, w_bounds[1] // 2, w_bounds[1] - tw_lo + c_s_f * span_b_f)
        if s_bounds is not None:
            tw_lo = max(tw_lo, (s_bounds[0] + 1) // 2)
            tw_hi = min(tw_hi, (s_bounds[1] + max_ws_f) // 2, s_bounds[1] - tm_lo + c_w_f * span_b_f)
            tm_hi = min(tm_hi, s_bounds[1] // 2, s_bounds[1] - tw_lo + c_w_f * span_b_f)
        if tot_bounds is not None:
            tw_lo = max(tw_lo, (tot_bounds[0] - tm_hi + 2) // 3)
            tw_hi = min(tw_hi, tot_bounds[1] - 3 * tm_lo)
            tm_lo = max(tm_lo, tot_bounds[0] - 3 * tw_hi)
            tm_hi = min(tm_hi, (tot_bounds[1] - tw_lo) // 3)
        if m_bounds is not None:
            min_abs_m = m_bounds[0] if m_bounds[0] > 0 else (-m_bounds[1] if m_bounds[1] < 0 else 0)
            req_d_f = max((min_abs_m + 1) // 2, m_bounds[0] - c_w_f * span_b_f, (-m_bounds[1]) - c_s_f * span_b_f)
            tw_lo = max(tw_lo, tm_lo + req_d_f)
            tm_hi = min(tm_hi, tw_hi - req_d_f)
        if tw_lo > tw_hi or tm_lo > tm_hi:
            reasons.append(f"{label}_post_inversion_extremes_inconsistent:tw=[{tw_lo},{tw_hi}],tm=[{tm_lo},{tm_hi}]")
            return out
        tw_bounds = (tw_lo, tw_hi)
        tm_bounds = (tm_lo, tm_hi)

        if w_bounds is not None:
            w_lo, w_hi = max(w_bounds[0], 2 * tm_lo, 2 * tw_lo - max_sw_f, tw_lo + tm_lo - c_s_f * span_b_f), min(w_bounds[1], 2 * tw_hi)
            if w_lo > w_hi:
                reasons.append(f"{label}_post_inversion_w_bounds_inconsistent:w=[{w_lo},{w_hi}]")
                return out
            w_bounds = (w_lo, w_hi)
        if s_bounds is not None:
            s_lo, s_hi = max(s_bounds[0], 2 * tm_lo, 2 * tw_lo - max_ws_f, tw_lo + tm_lo - c_w_f * span_b_f), min(s_bounds[1], 2 * tw_hi)
            if s_lo > s_hi:
                reasons.append(f"{label}_post_inversion_s_bounds_inconsistent:s=[{s_lo},{s_hi}]")
                return out
            s_bounds = (s_lo, s_hi)

        if w_bounds is not None and s_bounds is not None:
            w_lo, w_hi = w_bounds
            s_lo, s_hi = s_bounds
            if tot_bounds is not None:
                t_lo = max(tot_bounds[0], w_lo + s_lo, tw_lo + 3 * tm_lo)
                t_hi = min(tot_bounds[1], w_hi + s_hi, 3 * tw_hi + tm_hi)
                if t_lo > t_hi:
                    reasons.append(f"{label}_no_common_integer_source_for_fitness:sf={sf_val},wf={wf_val}")
                    return out
                tot_bounds = (t_lo, t_hi)
                w_lo = max(w_lo, t_lo - s_hi)
                w_hi = min(w_hi, t_hi - s_lo)
                s_lo = max(s_lo, t_lo - w_hi)
                s_hi = min(s_hi, t_hi - w_lo)
            else:
                tot_bounds = (max(w_lo + s_lo, tw_lo + 3 * tm_lo), min(w_hi + s_hi, 3 * tw_hi + tm_hi))
                if tot_bounds[0] > tot_bounds[1]:
                    reasons.append(f"{label}_no_common_integer_source_for_fitness:sf={sf_val},wf={wf_val}")
                    return out
            max_spread = 2 * max(0, tw_hi - tm_lo)
            m_cap_lo = max(-max_spread, -max_sw_f, -(tw_hi - tm_lo + c_s_f * span_b_f))
            m_cap_hi = min(max_spread, max_ws_f, (tw_hi - tm_lo + c_w_f * span_b_f))
            if m_bounds is not None:
                m_lo = max(m_bounds[0], w_lo - s_hi, m_cap_lo)
                m_hi = min(m_bounds[1], w_hi - s_lo, m_cap_hi)
            else:
                m_lo = max(w_lo - s_hi, m_cap_lo)
                m_hi = min(w_hi - s_lo, m_cap_hi)
            if m_lo > m_hi:
                reasons.append(f"{label}_no_common_integer_source_for_fitness:sf={sf_val},wf={wf_val}")
                return out
            m_bounds = (m_lo, m_hi)
            w_lo = max(w_lo, s_lo + m_lo, (tot_bounds[0] + m_lo + 1) // 2)
            w_hi = min(w_hi, s_hi + m_hi, (tot_bounds[1] + m_hi) // 2)
            s_lo = max(s_lo, w_lo - m_hi, (tot_bounds[0] - m_hi + 1) // 2)
            s_hi = min(s_hi, w_hi - m_lo, (tot_bounds[1] - m_lo) // 2)
            if w_lo > w_hi or s_lo > s_hi:
                reasons.append(f"{label}_no_common_integer_source_for_fitness:sf={sf_val},wf={wf_val}")
                return out
            w_bounds = (w_lo, w_hi)
            s_bounds = (s_lo, s_hi)

        # M18-03 / M18-01 / m20-01: 单局 U=4 (K_S=2T 偶, W=T+R, M<=0) 与 U=8 (K_W=2T 偶, S=T+R, M>=0) 双向等式强传播
        if n_2v2 == 1 and eff_u_bounds is not None and eff_u_bounds[0] == eff_u_bounds[1]:
            u_1g = eff_u_bounds[0]
            if u_1g == 4:
                if m_bounds is not None:
                    nm_hi = min(m_bounds[1], 0)
                    if m_bounds[0] > nm_hi:
                        reasons.append(f"{label}_single_game_u4_positive_margin:m_bounds={m_bounds}")
                        return out
                    m_bounds = (m_bounds[0], nm_hi)
                if s_bounds is not None:
                    s_lo_e = max(s_bounds[0], 2 * tw_bounds[0])
                    s_hi_e = min(s_bounds[1], 2 * tw_bounds[1])
                    s_lo_e += s_lo_e & 1
                    s_hi_e -= s_hi_e & 1
                    if s_lo_e > s_hi_e:
                        reasons.append(f"{label}_single_game_u4_s_parity_impossible:s_bounds={s_bounds},tw={tw_bounds}")
                        return out
                    s_bounds = (s_lo_e, s_hi_e)
                    ntw_lo, ntw_hi = max(tw_bounds[0], s_lo_e // 2), min(tw_bounds[1], s_hi_e // 2)
                    if ntw_lo > ntw_hi:
                        reasons.append(f"{label}_single_game_u4_tw_mismatch:tw={[ntw_lo, ntw_hi]}")
                        return out
                    tw_bounds = (ntw_lo, ntw_hi)
                if w_bounds is not None:
                    nw_lo, nw_hi = max(w_bounds[0], tw_bounds[0] + tm_bounds[0]), min(w_bounds[1], tw_bounds[1] + tm_bounds[1])
                    if nw_lo > nw_hi:
                        reasons.append(f"{label}_single_game_u4_w_tr_mismatch:w_bounds={w_bounds},tw={tw_bounds},tm={tm_bounds}")
                        return out
                    w_bounds = (nw_lo, nw_hi)
                if wf_num_lo is not None and wf_num_hi is not None:
                    # U=4 => 20*4 + 5*(T+R) - 2*T = 80 + 3*T + 5*R
                    ntw_lo = max(tw_bounds[0], (wf_num_lo - 80 - 5 * tm_bounds[1] + 2) // 3)
                    ntw_hi = min(tw_bounds[1], (wf_num_hi - 80 - 5 * tm_bounds[0]) // 3)
                    ntm_lo = max(tm_bounds[0], (wf_num_lo - 80 - 3 * ntw_hi + 4) // 5)
                    ntm_hi = min(tm_bounds[1], (wf_num_hi - 80 - 3 * ntw_lo) // 5, ntw_hi)
                    if ntw_lo > ntw_hi or ntm_lo > ntm_hi:
                        reasons.append(f"{label}_single_game_u4_wf_tr_impossible:tw={[ntw_lo, ntw_hi]},tm={[ntm_lo, ntm_hi]}")
                        return out
                    tw_bounds = (ntw_lo, ntw_hi)
                    tm_bounds = (ntm_lo, ntm_hi)
            elif u_1g == 8:
                if m_bounds is not None:
                    nm_lo = max(m_bounds[0], 0)
                    if nm_lo > m_bounds[1]:
                        reasons.append(f"{label}_single_game_u8_negative_margin:m_bounds={m_bounds}")
                        return out
                    m_bounds = (nm_lo, m_bounds[1])
                if w_bounds is not None:
                    w_lo_e = max(w_bounds[0], 2 * tw_bounds[0])
                    w_hi_e = min(w_bounds[1], 2 * tw_bounds[1])
                    w_lo_e += w_lo_e & 1
                    w_hi_e -= w_hi_e & 1
                    if w_lo_e > w_hi_e:
                        reasons.append(f"{label}_single_game_u8_w_parity_impossible:w_bounds={w_bounds},tw={tw_bounds}")
                        return out
                    w_bounds = (w_lo_e, w_hi_e)
                    ntw_lo, ntw_hi = max(tw_bounds[0], w_lo_e // 2), min(tw_bounds[1], w_hi_e // 2)
                    if ntw_lo > ntw_hi:
                        reasons.append(f"{label}_single_game_u8_tw_mismatch:tw={[ntw_lo, ntw_hi]}")
                        return out
                    tw_bounds = (ntw_lo, ntw_hi)
                if s_bounds is not None:
                    ns_lo, ns_hi = max(s_bounds[0], tw_bounds[0] + tm_bounds[0]), min(s_bounds[1], tw_bounds[1] + tm_bounds[1])
                    if ns_lo > ns_hi:
                        reasons.append(f"{label}_single_game_u8_s_tr_mismatch:s_bounds={s_bounds},tw={tw_bounds},tm={tm_bounds}")
                        return out
                    s_bounds = (ns_lo, ns_hi)
                if wf_num_lo is not None and wf_num_hi is not None:
                    # U=8 => 20*8 + 5*(2*T) - (T+R) = 160 + 9*T - R
                    ntw_lo = max(tw_bounds[0], (wf_num_lo - 160 + tm_bounds[0] + 8) // 9)
                    ntw_hi = min(tw_bounds[1], (wf_num_hi - 160 + tm_bounds[1]) // 9)
                    ntm_lo = max(tm_bounds[0], 160 + 9 * ntw_lo - wf_num_hi)
                    ntm_hi = min(tm_bounds[1], 160 + 9 * ntw_hi - wf_num_lo, ntw_hi)
                    if ntw_lo > ntw_hi or ntm_lo > ntm_hi:
                        reasons.append(f"{label}_single_game_u8_wf_tr_impossible:tw={[ntw_lo, ntw_hi]},tm={[ntm_lo, ntm_hi]}")
                        return out
                    tw_bounds = (ntw_lo, ntw_hi)
                    tm_bounds = (ntm_lo, ntm_hi)

        if (eff_s4_bounds, eff_u_bounds, w_bounds, s_bounds, tw_bounds, tm_bounds, tot_bounds, m_bounds) == prev_b:
            break

    # 反演后做一次全局 O(1) 共同整数极值对与多局容量判定
    w_forces_all_f = (eff_u_bounds is not None) and _2v2_unit_range_forces_every_game_win(eff_u_bounds[0], eff_u_bounds[1], n_2v2)
    s_forces_all_f = (eff_u_bounds is not None) and _2v2_unit_range_forces_every_game_win(12 * n_2v2 - eff_u_bounds[1], 12 * n_2v2 - eff_u_bounds[0], n_2v2)
    span_b_post = _INT32_MAX - _INT32_MIN
    if eff_u_bounds is not None:
        c_w_post, c_s_post, f_w_post, f_s_post = _2v2_unit_range_capacities(eff_u_bounds[0], eff_u_bounds[1], n_2v2)
    else:
        c_w_post, c_s_post, f_w_post, f_s_post = n_2v2, n_2v2, n_2v2, n_2v2
    min_abs_m_f = (m_bounds[0] if m_bounds[0] > 0 else (-m_bounds[1] if m_bounds[1] < 0 else 0)) if m_bounds is not None else 0
    min_tr_diff_post = (min_abs_m_f + 1) // 2
    if m_bounds is not None:
        if m_bounds[0] > (n_2v2 + f_w_post) * span_b_post or (-m_bounds[1]) > (n_2v2 + f_s_post) * span_b_post:
            reasons.append(f"{label}_post_inversion_margin_exceeds_multi_game_capacity:m={m_bounds}")
            return out
        min_tr_diff_post = max(min_tr_diff_post, m_bounds[0] - c_w_post * span_b_post, (-m_bounds[1]) - c_s_post * span_b_post)
    cap_sum_f: int | None = None
    if w_bounds is not None:
        cw_p = w_bounds[1] + c_s_post * span_b_post
        cap_sum_f = cw_p if cap_sum_f is None else min(cap_sum_f, cw_p)
    if s_bounds is not None:
        cs_p = s_bounds[1] + c_w_post * span_b_post
        cap_sum_f = cs_p if cap_sum_f is None else min(cap_sum_f, cs_p)
    if not _has_common_table_extremes_bounds(
        tw_bounds[0], tw_bounds[1], tm_bounds[0], tm_bounds[1],
        min_tr_diff=min_tr_diff_post,
        cap_sum_tr=cap_sum_f,
        tot_lo=tot_bounds[0] if tot_bounds is not None else None,
        tot_hi=tot_bounds[1] if tot_bounds is not None else None,
    ):
        reasons.append(f"{label}_post_inversion_no_common_table_extremes_pair:tw={tw_bounds},tm={tm_bounds}")
        return out

    t_win_1g = tw_bounds[0] if (n_2v2 == 1 and tw_bounds[0] == tw_bounds[1]) else None
    t_min_1g = tm_bounds[0] if (n_2v2 == 1 and tm_bounds[0] == tm_bounds[1]) else None

    s4_min_cache: dict[int, int | None] = {}
    def _get_min_s4(s_v: int) -> int | None:
        if s_v not in s4_min_cache:
            assert n_4s is not None and eff_s4_bounds is not None and sf_val is not None and sf_lo_q is not None and sf_hi_q is not None
            s4_min_cache[s_v] = _find_min_valid_s4_for_s(s_v, n_2v2, n_4s, eff_s4_bounds, sf_val, sf_lo_q, sf_hi_q)
        return s4_min_cache[s_v]

    # 精确单点快速路径（O(1) s4 闭式求解，不再要求 eff_s4_bounds 为单点！）
    is_2v2_exact = (
        eff_u_bounds is not None and eff_u_bounds[0] == eff_u_bounds[1]
        and w_bounds is not None and w_bounds[0] == w_bounds[1]
        and s_bounds is not None and s_bounds[0] == s_bounds[1]
    )
    if is_2v2_exact:
        assert eff_u_bounds is not None and w_bounds is not None and s_bounds is not None
        u_e, w_e, s_e = eff_u_bounds[0], w_bounds[0], s_bounds[0]
        if (
            not _is_realizable_2v2_units_12(u_e, n_2v2)
            or (tot_bounds is not None and not (tot_bounds[0] <= (w_e + s_e) <= tot_bounds[1]))
            or (m_bounds is not None and not (m_bounds[0] <= (w_e - s_e) <= m_bounds[1]))
            or not _has_common_table_extremes_tuple(n_2v2, u_e, w_e, s_e, tw_bounds, tm_bounds)
            or (n_2v2 == 1 and not _is_realizable_2v2_single_game(u_e, w_e, s_e, t_win_1g, t_min_1g))
        ):
            reasons.append(f"{label}_no_common_integer_source_for_fitness:sf={sf_val},wf={wf_val}")
            return out
        if wf_val is not None:
            exp_wf = round(12.0 * (u_e / (12.0 * n_2v2)) + 0.50 * ((w_e - s_e) / (2.0 * n_2v2)) + 0.40 * (s_e / (2.0 * n_2v2)), 3)
            if wf_val != exp_wf:
                reasons.append(f"{label}_win_bot_fitness_mismatch:reported={wf_val},expected={exp_wf}")
                return out
        s4_w: int | None = None
        if has_sf_eq and n_4s is not None and eff_s4_bounds is not None:
            s4_min = _get_min_s4(s_e)
            if s4_min is None:
                if eff_s4_bounds[0] == eff_s4_bounds[1]:
                    exp_sf = round(0.65 * (eff_s4_bounds[0] / (4.0 * n_4s)) + 0.35 * (s_e / (2.0 * n_2v2)), 3)
                    reasons.append(f"{label}_score_bot_fitness_mismatch:reported={sf_val},expected={exp_sf}")
                else:
                    reasons.append(f"{label}_score_bot_fitness_unrealizable:reported={sf_val}")
                return out
            s4_w = s4_min
            sf_exact = Fraction(13 * s4_min, 80 * n_4s) + Fraction(7 * s_e, 40 * n_2v2)
            out["sf_key"] = sf_exact
            out["sf_lb"] = sf_exact
            out["witness_sf_key"] = sf_exact
            out["score_rank_witness"] = {"u": u_e, "w": w_e, "s": s_e, "s4": s4_min}
        win_exact = (
            Fraction(u_e, 12 * n_2v2),
            Fraction(w_e, 2 * n_2v2),
            Fraction(20 * u_e + 5 * w_e - s_e, 20 * n_2v2),
        )
        out["w_share_key"] = win_exact[0]
        out["w_avg_key"] = win_exact[1]
        out["wf_key"] = win_exact[2]
        out["win_rank_lb"] = win_exact
        out["witness_win_key"] = win_exact
        out["witness_wf_key"] = win_exact[2]
        out["win_rank_witness"] = {"u": u_e, "w": w_e, "s": s_e, "s4": s4_w}
        out["status"] = "FEASIBLE"
        out["exact_win_rank_proven"] = True
        out["exact_score_rank_proven"] = True
        out["exact_rank_proven"] = True
        return out

    # 分支 A（m20-03 / m20-04）：完整 2v2 (+ 可选 4S) 联合整数来源证明
    # - 维护来自同一整数见证的最小字典序 Win 排名元组 (u, w, wf) 与完整见证 win_rank_witness；
    # - 逐 u_cur 按线性约束收紧 s 子区间，首个可行 u_cur 完整扫毕即可证明 exact_win_rank_proven=True；
    # - 独立按 s_v 升序剪枝验证 Score 最小排名，证明 exact_score_rank_proven=True；
    # - 预算耗尽时绝不将未证明可达的下界冒充为精确排名键。
    if eff_u_bounds is not None and w_bounds is not None and s_bounds is not None and wf_val is not None:
        assert wf_num_lo is not None and wf_num_hi is not None
        need_s4 = (has_sf_eq and eff_s4_bounds is not None and n_4s is not None and sf_val is not None)
        u_span = (eff_u_bounds[1] - eff_u_bounds[0]) // 2 + 1
        s_span = s_bounds[1] - s_bounds[0] + 1

        def _w_subrange_for_us(u_v: int, s_v: int) -> tuple[int, int]:
            wl = max(w_bounds[0], (wf_num_lo - 20 * u_v + s_v + 4) // 5)
            wh = min(w_bounds[1], (wf_num_hi - 20 * u_v + s_v) // 5)
            if tot_bounds is not None:
                wl = max(wl, tot_bounds[0] - s_v)
                wh = min(wh, tot_bounds[1] - s_v)
            if m_bounds is not None:
                wl = max(wl, s_v + m_bounds[0])
                wh = min(wh, s_v + m_bounds[1])
            if wl > wh:
                return wl, wh
            wl_e = _bisect_monotone_inc_ge(wl, wh, lambda wv: _wf_prod_expr(u_v, wv, s_v, n_2v2), wf_val)
            wh_e = _bisect_monotone_inc_le(wl, wh, lambda wv: _wf_prod_expr(u_v, wv, s_v, n_2v2), wf_val)
            if wl_e is None or wh_e is None or wl_e > wh_e:
                return 1, 0
            return wl_e, wh_e

        def _check_tuple(u_v: int, w_v: int, s_v: int) -> int | None:
            """若 (u_v, w_v, s_v) 满足全部约束与双适应度，返回最小 s4_v（不需要 4S 时返回 0），否则返回 None。"""
            if not _has_common_table_extremes_tuple(n_2v2, u_v, w_v, s_v, tw_bounds, tm_bounds):
                return None
            if n_2v2 == 1 and not _is_realizable_2v2_single_game(u_v, w_v, s_v, t_win_1g, t_min_1g):
                return None
            if _wf_prod_expr(u_v, w_v, s_v, n_2v2) != wf_val:
                return None
            if need_s4:
                return _get_min_s4(s_v)
            return 0

        best_win_key: tuple[Fraction, Fraction, Fraction] | None = None
        best_win_witness: dict[str, int | None] | None = None
        best_sf_key: Fraction | None = None
        best_sf_witness: dict[str, int | None] | None = None
        found_any = False

        def _record_witness(u_v: int, w_v: int, s_v: int, s4_ok: int) -> None:
            nonlocal best_win_key, best_win_witness, best_sf_key, best_sf_witness, found_any
            found_any = True
            cand_win = (
                Fraction(u_v, 12 * n_2v2),
                Fraction(w_v, 2 * n_2v2),
                Fraction(20 * u_v + 5 * w_v - s_v, 20 * n_2v2),
            )
            if best_win_key is None or cand_win < best_win_key:
                best_win_key = cand_win
                best_win_witness = {"u": u_v, "w": w_v, "s": s_v, "s4": s4_ok if need_s4 else None}
            if need_s4 and n_4s is not None:
                cand_sf = Fraction(13 * s4_ok, 80 * n_4s) + Fraction(7 * s_v, 40 * n_2v2)
                if best_sf_key is None or cand_sf < best_sf_key:
                    best_sf_key = cand_sf
                    best_sf_witness = {"u": u_v, "w": w_v, "s": s_v, "s4": s4_ok}

        STEP_BUDGET = max(1, int(step_budget))

        # m19-01: 预探测中对每个 u_v 独立遍历去重后的 s_probes（绝不跨 u_v 跳过合法中点见证）
        if u_span * s_span > 2000:
            s_probes_raw = [(s_bounds[0] + s_bounds[1]) // 2, s_bounds[0], s_bounds[1]]
            for k in range(1, 32):
                s_probes_raw.append(s_bounds[0] + (s_span - 1) * k // 32)
            s_probes = list(dict.fromkeys(s_probes_raw))
            u_mid = ((eff_u_bounds[0] + eff_u_bounds[1]) // 4) * 2
            u_probes_raw = [u_mid, eff_u_bounds[0], eff_u_bounds[1]]
            for du in (-2, 2, -4, 4, -6, 6):
                uc = u_mid + du
                if eff_u_bounds[0] <= uc <= eff_u_bounds[1]:
                    u_probes_raw.append(uc)
            for k in range(1, 16):
                uc = ((eff_u_bounds[0] + (eff_u_bounds[1] - eff_u_bounds[0]) * k // 16) // 2) * 2
                if eff_u_bounds[0] <= uc <= eff_u_bounds[1]:
                    u_probes_raw.append(uc)
            u_probes = [u for u in dict.fromkeys(u_probes_raw) if _is_realizable_2v2_units_12(u, n_2v2)]
            for u_v in u_probes:
                for s_v in s_probes:
                    if need_s4 and _get_min_s4(s_v) is None:
                        continue
                    wl, wh = _w_subrange_for_us(u_v, s_v)
                    if wl > wh:
                        continue
                    for w_v in dict.fromkeys((wl, (wl + wh) // 2, wh)):
                        s4_ok = _check_tuple(u_v, w_v, s_v)
                        if s4_ok is not None:
                            _record_witness(u_v, w_v, s_v, s4_ok)
                            break
                    if found_any:
                        break
                if found_any:
                    break

        # m19-02 / m20-03 / m20-04: 精确最小字典序 Win 排名求解——
        # 逐 u_cur 升序收紧 s 子区间 [s_lo_u, s_hi_u]，首个可行 u_cur 完整扫毕即严格证得全局最小字典序 Win 排名！
        win_steps = 0
        win_budget_exhausted = False
        exact_win_proven = False
        u_lb_proven = eff_u_bounds[0]
        u_cur = eff_u_bounds[0]
        while u_cur <= eff_u_bounds[1]:
            if _is_realizable_2v2_units_12(u_cur, n_2v2):
                c_lo = wf_num_lo - 20 * u_cur
                c_hi = wf_num_hi - 20 * u_cur
                s_lo_u = max(s_bounds[0], 5 * w_bounds[0] - c_hi)
                s_hi_u = min(s_bounds[1], 5 * w_bounds[1] - c_lo)
                if m_bounds is not None:
                    s_lo_u = max(s_lo_u, (c_lo - 5 * m_bounds[1] + 3) // 4)
                    s_hi_u = min(s_hi_u, (c_hi - 5 * m_bounds[0]) // 4)
                if tot_bounds is not None:
                    s_lo_u = max(s_lo_u, (5 * tot_bounds[0] - c_hi + 5) // 6)
                    s_hi_u = min(s_hi_u, (5 * tot_bounds[1] - c_lo) // 6)
                if s_lo_u > s_hi_u:
                    win_steps += 1
                    u_lb_proven = u_cur + 2
                    if win_steps >= STEP_BUDGET:
                        win_budget_exhausted = True
                        break
                    u_cur += 2
                    continue
                found_at_this_u = False
                for s_v in range(s_lo_u, s_hi_u + 1):
                    if win_steps >= STEP_BUDGET:
                        win_budget_exhausted = True
                        break
                    if need_s4 and _get_min_s4(s_v) is None:
                        win_steps += 1
                        continue
                    wl, wh = _w_subrange_for_us(u_cur, s_v)
                    if wl > wh:
                        win_steps += 1
                        continue
                    for w_v in range(wl, wh + 1):
                        win_steps += 1
                        s4_ok = _check_tuple(u_cur, w_v, s_v)
                        if s4_ok is not None:
                            found_at_this_u = True
                            _record_witness(u_cur, w_v, s_v, s4_ok)
                            break
                        if win_steps >= STEP_BUDGET:
                            win_budget_exhausted = True
                            break
                    if win_budget_exhausted:
                        break
                if win_budget_exhausted:
                    break
                if found_at_this_u:
                    exact_win_proven = True
                    u_lb_proven = u_cur
                    break
                u_lb_proven = u_cur + 2
            u_cur += 2

        if not found_any:
            if win_budget_exhausted:
                out["status"] = "INSUFFICIENT_EVIDENCE"
                reasons.append(f"{label}_insufficient_evidence_unproven_common_source:sf={sf_val},wf={wf_val}")
            else:
                out["status"] = "INFEASIBLE"
                reasons.append(f"{label}_no_common_integer_source_for_fitness:sf={sf_val},wf={wf_val}")
            return out

        # 独立证明 ScoreBot 最小排名（不依赖遍历全部 u_cur；m21-01: 当 s4_span 较小时按 s4 二分精确最小 s_v 显著加速）：
        exact_score_proven = not need_s4
        if need_s4 and n_4s is not None and eff_s4_bounds is not None:
            s4_fixed = (eff_s4_bounds[0] == eff_s4_bounds[1])
            s4_span_a = eff_s4_bounds[1] - eff_s4_bounds[0] + 1
            sf_steps = 0
            sf_budget_exhausted = False

            def _try_prove_s_feasible(s_v: int, s4_forced: int | None = None) -> bool:
                nonlocal sf_steps, sf_budget_exhausted
                w_lo_s = max(w_bounds[0], 2 * tm_bounds[0])
                w_hi_s = min(w_bounds[1], 2 * tw_bounds[1])
                if tot_bounds is not None:
                    w_lo_s = max(w_lo_s, tot_bounds[0] - s_v)
                    w_hi_s = min(w_hi_s, tot_bounds[1] - s_v)
                if m_bounds is not None:
                    w_lo_s = max(w_lo_s, s_v + m_bounds[0])
                    w_hi_s = min(w_hi_s, s_v + m_bounds[1])
                if w_lo_s > w_hi_s:
                    sf_steps += 1
                    return False
                u_lo_s = max(eff_u_bounds[0], (wf_num_lo - 5 * w_hi_s + s_v + 19) // 20)
                u_hi_s = min(eff_u_bounds[1], (wf_num_hi - 5 * w_lo_s + s_v) // 20)
                u_rng_s = _tighten_realizable_2v2_unit_interval(u_lo_s, u_hi_s, n_2v2)
                if u_rng_s is None:
                    sf_steps += 1
                    return False
                u_mid_s = ((u_rng_s[0] + u_rng_s[1]) // 4) * 2
                quick_us = [u for u in dict.fromkeys((u_mid_s, u_rng_s[0], u_rng_s[1])) if u_rng_s[0] <= u <= u_rng_s[1] and _is_realizable_2v2_units_12(u, n_2v2)]
                for u_p in quick_us:
                    sf_steps += 1
                    wl, wh = _w_subrange_for_us(u_p, s_v)
                    if wl <= wh:
                        for w_p in dict.fromkeys((wl, (wl + wh) // 2, wh)):
                            s4_chk = _check_tuple(u_p, w_p, s_v)
                            if s4_chk is not None:
                                _record_witness(u_p, w_p, s_v, s4_chk)
                                if s4_forced is not None and s4_forced != s4_chk and _sf_prod_expr(s4_forced, s_v, n_4s, n_2v2) == sf_val:
                                    _record_witness(u_p, w_p, s_v, s4_forced)
                                return True
                for u_p in range(u_rng_s[0], u_rng_s[1] + 1, 2):
                    if sf_steps >= STEP_BUDGET:
                        sf_budget_exhausted = True
                        return False
                    if not _is_realizable_2v2_units_12(u_p, n_2v2):
                        continue
                    wl, wh = _w_subrange_for_us(u_p, s_v)
                    if wl > wh:
                        sf_steps += 1
                        continue
                    for w_p in range(wl, wh + 1):
                        sf_steps += 1
                        s4_chk = _check_tuple(u_p, w_p, s_v)
                        if s4_chk is not None:
                            _record_witness(u_p, w_p, s_v, s4_chk)
                            if s4_forced is not None and s4_forced != s4_chk and _sf_prod_expr(s4_forced, s_v, n_4s, n_2v2) == sf_val:
                                _record_witness(u_p, w_p, s_v, s4_forced)
                            return True
                        if sf_steps >= STEP_BUDGET:
                            sf_budget_exhausted = True
                            return False
                return False

            if s4_span_a <= 256:
                for s4_v in range(eff_s4_bounds[0], eff_s4_bounds[1] + 1):
                    if sf_steps >= STEP_BUDGET:
                        sf_budget_exhausted = True
                        break
                    s_lo_4 = _bisect_monotone_inc_ge(s_bounds[0], s_bounds[1], lambda sv: _sf_prod_expr(s4_v, sv, n_4s, n_2v2), sf_val)
                    s_hi_4 = _bisect_monotone_inc_le(s_bounds[0], s_bounds[1], lambda sv: _sf_prod_expr(s4_v, sv, n_4s, n_2v2), sf_val)
                    if s_lo_4 is None or s_hi_4 is None or s_lo_4 > s_hi_4:
                        sf_steps += 1
                        continue
                    for s_v in range(s_lo_4, s_hi_4 + 1):
                        if sf_steps >= STEP_BUDGET:
                            sf_budget_exhausted = True
                            break
                        cand_sf_4 = Fraction(13 * s4_v, 80 * n_4s) + Fraction(7 * s_v, 40 * n_2v2)
                        if best_sf_key is not None and cand_sf_4 >= best_sf_key:
                            break
                        if _try_prove_s_feasible(s_v, s4_forced=s4_v):
                            break
                    if sf_budget_exhausted:
                        break
            else:
                for s_v in range(s_bounds[0], s_bounds[1] + 1):
                    if sf_steps >= STEP_BUDGET:
                        sf_budget_exhausted = True
                        break
                    s4_ok_s = _get_min_s4(s_v)
                    if s4_ok_s is None:
                        sf_steps += 1
                        continue
                    cand_sf_s = Fraction(13 * s4_ok_s, 80 * n_4s) + Fraction(7 * s_v, 40 * n_2v2)
                    if best_sf_key is not None and cand_sf_s >= best_sf_key:
                        if s4_fixed:
                            break
                        sf_steps += 1
                        continue
                    hit_s = _try_prove_s_feasible(s_v)
                    if sf_budget_exhausted:
                        break
                    if hit_s and s4_fixed:
                        break
            exact_score_proven = not sf_budget_exhausted

        assert best_win_key is not None and best_win_witness is not None
        joint_proven = (exact_win_proven and exact_score_proven)
        out["status"] = "FEASIBLE"
        out["exact_win_rank_proven"] = exact_win_proven
        out["exact_score_rank_proven"] = exact_score_proven
        out["exact_rank_proven"] = joint_proven
        out["witness_win_key"] = best_win_key
        out["witness_wf_key"] = best_win_key[2]
        out["win_rank_witness"] = best_win_witness
        if exact_win_proven:
            out["win_rank_lb"] = best_win_key
        else:
            # m21-01: 严格采用纯整数定义域下界，禁止用精确十进制半步长覆盖二进制浮点舍入导致的真实可达值
            u_lb_clamped = min(u_lb_proven, int(best_win_witness["u"]))  # type: ignore[arg-type]
            lb_wf = Fraction(20 * u_lb_clamped + 5 * w_bounds[0] - s_bounds[1], 20 * n_2v2)
            lb_win = (
                Fraction(u_lb_clamped, 12 * n_2v2),
                Fraction(w_bounds[0], 2 * n_2v2),
                min(lb_wf, best_win_key[2]),
            )
            out["win_rank_lb"] = min(lb_win, best_win_key)
        if need_s4 and n_4s is not None and eff_s4_bounds is not None and sf_val is not None:
            out["witness_sf_key"] = best_sf_key
            out["score_rank_witness"] = best_sf_witness
            if exact_score_proven:
                out["sf_lb"] = best_sf_key
            else:
                # m21-01: 纯整数定义域下界确保 ∀w∈W(E), LB(E) <= K(w) 恒成立
                lb_sf = Fraction(13 * eff_s4_bounds[0], 80 * n_4s) + Fraction(7 * s_bounds[0], 40 * n_2v2)
                out["sf_lb"] = min(lb_sf, best_sf_key) if best_sf_key is not None else lb_sf
        # m21-04: 统一联合证明暴露契约——仅当 exact_rank_proven=True 时暴露顶层精确排名键，否则全部置 None
        if joint_proven:
            out["w_share_key"] = best_win_key[0]
            out["w_avg_key"] = best_win_key[1]
            out["wf_key"] = best_win_key[2]
            if need_s4 and best_sf_key is not None:
                out["sf_key"] = best_sf_key
        return out

    # 分支 B（M17-03 / M18-03 / M19-02 / m20-03）：单侧 ScoreBot 适应度精确整数格点 + 无条件单局五档 & 共同极值验证
    if has_sf_eq and sf_val is not None and n_4s is not None and eff_s4_bounds is not None and s_bounds is not None:
        u_vals_1g: list[int] | None = None
        if n_2v2 == 1:
            if eff_u_bounds is not None:
                u_vals_1g = [u for u in (0, 4, 6, 8, 12) if eff_u_bounds[0] <= u <= eff_u_bounds[1]]
            else:
                u_vals_1g = [0, 4, 6, 8, 12]
            if not u_vals_1g:
                reasons.append(f"{label}_single_game_no_realizable_win_units:u_bounds={eff_u_bounds}")
                return out

        min_sf_b: Fraction | None = None
        min_sf_b_witness: dict[str, int | None] | None = None
        found_b = False
        budget_exhausted_b = False
        STEP_BUDGET_B = max(1, int(step_budget))
        steps_b = 0
        s4_fixed_b = (eff_s4_bounds[0] == eff_s4_bounds[1])

        def _check_s_only(s_v: int) -> int | None:
            s4_ok = _get_min_s4(s_v)
            if s4_ok is None:
                return None
            w_lo_s = w_bounds[0] if w_bounds is not None else (2 * n_2v2 * _INT32_MIN)
            w_hi_s = w_bounds[1] if w_bounds is not None else (2 * n_2v2 * _INT32_MAX)
            w_lo_s = max(w_lo_s, 2 * tm_bounds[0])
            w_hi_s = min(w_hi_s, 2 * tw_bounds[1])
            if tot_bounds is not None:
                w_lo_s = max(w_lo_s, tot_bounds[0] - s_v)
                w_hi_s = min(w_hi_s, tot_bounds[1] - s_v)
            if m_bounds is not None:
                w_lo_s = max(w_lo_s, s_v + m_bounds[0])
                w_hi_s = min(w_hi_s, s_v + m_bounds[1])
            if w_lo_s > w_hi_s:
                return None
            if n_2v2 == 1 and u_vals_1g is not None:
                if not any(
                    _single_game_has_valid_w_for_s(u_v, s_v, w_lo_s, w_hi_s, tw_bounds, tm_bounds, tot_bounds, m_bounds)
                    for u_v in u_vals_1g
                ):
                    return None
                return s4_ok
            tw_lo_s = max(tw_bounds[0], (s_v + 1) // 2, (w_lo_s + 1) // 2)
            tm_hi_s = min(tm_bounds[1], s_v // 2, w_hi_s // 2)
            cap_s: int | None = None
            if w_forces_all_f:
                cap_s = w_hi_s if cap_s is None else min(cap_s, w_hi_s)
            if s_forces_all_f:
                cap_s = s_v if cap_s is None else min(cap_s, s_v)
            m_lo_s = max(m_bounds[0], w_lo_s - s_v) if m_bounds is not None else (w_lo_s - s_v)
            m_hi_s = min(m_bounds[1], w_hi_s - s_v) if m_bounds is not None else (w_hi_s - s_v)
            min_abs_ms = m_lo_s if m_lo_s > 0 else (-m_hi_s if m_hi_s < 0 else 0)
            tot_lo_s = max(tot_bounds[0], w_lo_s + s_v) if tot_bounds is not None else (w_lo_s + s_v)
            tot_hi_s = min(tot_bounds[1], w_hi_s + s_v) if tot_bounds is not None else (w_hi_s + s_v)
            if not _has_common_table_extremes_bounds(
                tw_lo_s, tw_bounds[1], tm_bounds[0], tm_hi_s,
                min_tr_diff=(min_abs_ms + 1) // 2,
                cap_sum_tr=cap_s,
                tot_lo=tot_lo_s,
                tot_hi=tot_hi_s,
            ):
                return None
            return s4_ok

        s_span_b = s_bounds[1] - s_bounds[0] + 1
        if s_span_b > STEP_BUDGET_B:
            for k in range(0, 129):
                s_p = s_bounds[0] + (s_span_b - 1) * k // 128
                s4_ok = _check_s_only(s_p)
                if s4_ok is not None:
                    found_b = True
                    sf_f = Fraction(13 * s4_ok, 80 * n_4s) + Fraction(7 * s_p, 40 * n_2v2)
                    if min_sf_b is None or sf_f < min_sf_b:
                        min_sf_b = sf_f
                        min_sf_b_witness = {"u": None, "w": None, "s": s_p, "s4": s4_ok}
                    break
        for s_v in range(s_bounds[0], s_bounds[1] + 1):
            if steps_b >= STEP_BUDGET_B:
                budget_exhausted_b = True
                break
            steps_b += 1
            s4_ok = _check_s_only(s_v)
            if s4_ok is not None:
                found_b = True
                sf_f = Fraction(13 * s4_ok, 80 * n_4s) + Fraction(7 * s_v, 40 * n_2v2)
                if min_sf_b is None or sf_f < min_sf_b:
                    min_sf_b = sf_f
                    min_sf_b_witness = {"u": None, "w": None, "s": s_v, "s4": s4_ok}
                if s4_fixed_b:
                    break

        if not found_b:
            if budget_exhausted_b:
                out["status"] = "INSUFFICIENT_EVIDENCE"
                reasons.append(f"{label}_insufficient_evidence_unproven_score_fitness:reported={sf_val}")
            else:
                out["status"] = "INFEASIBLE"
                reasons.append(f"{label}_score_bot_fitness_unrealizable:reported={sf_val}")
            return out

        out["status"] = "FEASIBLE"
        out["exact_score_rank_proven"] = not budget_exhausted_b
        out["exact_win_rank_proven"] = True
        out["exact_rank_proven"] = not budget_exhausted_b
        out["witness_sf_key"] = min_sf_b
        out["score_rank_witness"] = min_sf_b_witness
        if not budget_exhausted_b:
            out["sf_key"] = min_sf_b
            out["sf_lb"] = min_sf_b
        else:
            lb_sf = Fraction(13 * eff_s4_bounds[0], 80 * n_4s) + Fraction(7 * s_bounds[0], 40 * n_2v2)
            out["sf_lb"] = min(lb_sf, min_sf_b) if min_sf_b is not None else lb_sf
        return out

    out["status"] = "FEASIBLE"
    out["exact_win_rank_proven"] = True
    out["exact_score_rank_proven"] = True
    out["exact_rank_proven"] = True
    return out


def is_valid_checkpoint(ck: dict[str, Any], arena: str = "both") -> bool:
    """统一判定双赛场检查点是否完整有效、全部并存计数/份额守恒/离散单位/整数均分/联合约束/共同来源适应度公式/辅助指标合法且有限，禁止矛盾或残缺检查点进入选优、精英池或挑战者跃迁。"""
    reasons: list[str] = []
    counts = _check_checkpoint_integrity(ck, "ckpt", arena, reasons)
    if reasons:
        return False
    n_4s: int | None = None
    s4_bounds: tuple[int, int] | None = None
    sf_val: float | None = None
    if arena in ("4s", "both"):
        n_4s = counts.get("4s")
        _, _, s4_bounds = _validate_avg_score_integer_bounds(
            ck, "arena_4s_avg_raw", "arena_4s_avg", "arena_4s_total_score_sum",
            (4 * n_4s) if n_4s is not None else None,
            "ckpt", reasons, disp_decimals=2, required=True, require_raw=False, require_sum=False,
        )
        sf_val = _strict_finite_float(ck.get("score_bot_fitness"))
        if sf_val is None:
            reasons.append("ckpt_invalid_score_bot_fitness")

    n_2v2: int | None = None
    w_u_bounds: tuple[int, int] | None = None
    solved_2v2: dict[str, Any] | None = None
    wf_val: float | None = None
    if arena in ("2v2", "both"):
        n_2v2 = counts.get("2v2")
        _, w_units, w_u_bounds = _resolve_2v2_win_unit_bounds(ck, n_2v2, "ckpt", reasons, require_raw=False)
        _, w_sum_raw, w_bounds_raw = _validate_avg_score_integer_bounds(
            ck, "win_bot_avg_raw", "win_bot_avg", "win_bot_total_score_sum",
            (2 * n_2v2) if n_2v2 is not None else None,
            "ckpt", reasons, disp_decimals=2, required=True, require_raw=False, require_sum=False,
        )
        _, s_sum_raw, s_bounds_raw = _validate_avg_score_integer_bounds(
            ck, "score_bot_avg_raw", "score_bot_avg", "score_bot_total_score_sum",
            (2 * n_2v2) if n_2v2 is not None else None,
            "ckpt", reasons, disp_decimals=2, required=False, require_raw=False, require_sum=False,
        )
        solved_2v2 = _solve_2v2_joint_constraints(
            ck, n_2v2, w_units, w_sum_raw, s_sum_raw, "ckpt", reasons,
            w_bounds=w_bounds_raw, s_bounds=s_bounds_raw, w_u_bounds=w_u_bounds, include_margin=True,
        )
        wf_val = _strict_finite_float(ck.get("win_bot_fitness"))
        if wf_val is None:
            reasons.append("ckpt_invalid_win_bot_fitness")

    if not reasons and arena in ("2v2", "both"):
        _solve_common_fitness_and_rank_keys(
            arena, n_4s, s4_bounds, sf_val, n_2v2, w_u_bounds, solved_2v2, wf_val, reasons,
        )
    elif not reasons and arena == "4s" and sf_val is not None:
        if sf_val < float(_INT32_MIN) - 1.0 or sf_val > float(_INT32_MAX) + 1.0:
            reasons.append(f"ckpt_score_bot_fitness_out_of_range:reported={sf_val!r}")
        elif sf_val != round(sf_val, 3):
            reasons.append(f"ckpt_score_bot_fitness_not_3dec:{sf_val!r}")
        elif n_4s is not None and n_4s > 0 and s4_bounds is not None:
            a4_lo = s4_bounds[0] / (4.0 * n_4s)
            a4_hi = s4_bounds[1] / (4.0 * n_4s)
            sf_cond_lo = round(0.65 * a4_lo + 0.35 * float(_INT32_MIN), 3)
            sf_cond_hi = round(0.65 * a4_hi + 0.35 * float(_INT32_MAX), 3)
            if sf_val < sf_cond_lo or sf_val > sf_cond_hi:
                reasons.append(
                    f"ckpt_score_bot_fitness_out_of_conditional_4s_range:reported={sf_val!r},range=[{sf_cond_lo},{sf_cond_hi}]"
                )

    return len(reasons) == 0


def select_best_checkpoints_including_gen0(
    ckpts: list[tuple[dict[str, Any], list[float], list[float]]],
) -> tuple[tuple[dict[str, Any], list[float], list[float]], tuple[dict[str, Any], list[float], list[float]]]:
    """候选选优必须包含第 0 代（ckpts[0]）基线并要求两赛场均完整有效；若全部检查点（含 gen000）均无效则显式报错，绝不返回失败检查点。"""
    from fractions import Fraction
    if not ckpts:
        raise ValueError("ckpts must not be empty")
    valid_pool = [item for item in ckpts if is_valid_checkpoint(item[0], "both")]
    if not valid_pool:
        raise ValueError("no_valid_checkpoint_available")

    def _compute_unified_rank_keys(ck: dict[str, Any]) -> dict[str, Any]:
        ok_4s, _, err_4s = _extract_arena_counts(ck, "4s")
        ok_2v2, _, err_2v2 = _extract_arena_counts(ck, "2v2")
        if err_4s is not None or err_2v2 is not None or ok_4s is None or ok_2v2 is None:
            return {}
        tmp_r: list[str] = []
        _, _, s4_bounds = _validate_avg_score_integer_bounds(
            ck, "arena_4s_avg_raw", "arena_4s_avg", "arena_4s_total_score_sum",
            4 * ok_4s, "rank", tmp_r, disp_decimals=2, required=True, require_raw=False, require_sum=False,
        )
        _, w_u, w_u_rng = _resolve_2v2_win_unit_bounds(ck, ok_2v2, "rank", tmp_r, require_raw=False, require_units=False)
        _, w_sum_raw, w_rng_raw = _validate_avg_score_integer_bounds(
            ck, "win_bot_avg_raw", "win_bot_avg", "win_bot_total_score_sum",
            2 * ok_2v2, "rank", tmp_r, disp_decimals=2, required=True, require_raw=False, require_sum=False,
        )
        _, s_sum_raw, s_rng_raw = _validate_avg_score_integer_bounds(
            ck, "score_bot_avg_raw", "score_bot_avg", "score_bot_total_score_sum",
            2 * ok_2v2, "rank", tmp_r, disp_decimals=2, required=False, require_raw=False, require_sum=False,
        )
        solved = _solve_2v2_joint_constraints(
            ck, ok_2v2, w_u, w_sum_raw, s_sum_raw, "rank", tmp_r,
            w_bounds=w_rng_raw, s_bounds=s_rng_raw, w_u_bounds=w_u_rng, include_margin=True,
        )
        sf_val = _strict_finite_float(ck.get("score_bot_fitness"))
        wf_val = _strict_finite_float(ck.get("win_bot_fitness"))
        rk = _solve_common_fitness_and_rank_keys(
            "both", ok_4s, s4_bounds, sf_val, ok_2v2, w_u_rng, solved, wf_val, tmp_r,
        )
        if tmp_r:
            return {}
        rk["w_u_rng"] = w_u_rng
        rk["w_bounds"] = solved.get("w_bounds")
        rk["ok_2v2"] = ok_2v2
        return rk

    rk_cache: list[dict[str, Any]] = [_compute_unified_rank_keys(item[0]) for item in valid_pool]

    def _score_rank_interval(idx: int) -> tuple[bool, Any, Any]:
        rk = rk_cache[idx]
        ck = valid_pool[idx][0]
        if rk:
            if rk.get("exact_score_rank_proven") and rk.get("witness_sf_key") is not None:
                k = rk["witness_sf_key"]
                return True, k, k
            if rk.get("sf_lb") is not None and rk.get("witness_sf_key") is not None:
                return False, rk["sf_lb"], rk["witness_sf_key"]
        fb = _finite_or_neginf(ck.get("score_bot_fitness"))
        return True, fb, fb

    def _win_rank_interval(idx: int) -> tuple[bool, Any, Any]:
        rk = rk_cache[idx]
        ck = valid_pool[idx][0]
        if rk:
            if rk.get("exact_win_rank_proven") and rk.get("witness_win_key") is not None:
                k = rk["witness_win_key"]
                return True, k, k
            if rk.get("win_rank_lb") is not None and rk.get("witness_win_key") is not None:
                return False, rk["win_rank_lb"], rk["witness_win_key"]
        fb = (
            Fraction(-1, 1),
            _finite_or_neginf(_get_metric_raw_or_rounded(ck, "win_bot_avg_raw", "win_bot_avg")),
            _finite_or_neginf(ck.get("win_bot_fitness")),
        )
        return True, fb, fb

    def _pick_best_with_proven_bounds(
        extract_interval: Any,
        kind: str,
    ) -> tuple[dict[str, Any], list[float], list[float]]:
        """m20-03 / R20-14: 严格检查 exact_rank_proven；未证明最优性的下界绝不冒充精确排名键。
        - 全部候选均已证明精确最优时按常规字典序 max 选优；
        - 存在未证明最优性的候选时，仅当存在可数学证明严格支配其余全部候选的唯一胜者（或已证完全持平）时返回；
          若未证明区间与最优竞争者重叠，显式抛出 ValueError（不确定状态），绝不靠不可达下界翻转选优。
        """
        entries = [extract_interval(i) for i in range(len(valid_pool))]
        if all(prov for prov, _, _ in entries):
            best_idx = max(range(len(valid_pool)), key=lambda i: entries[i][1])
            return valid_pool[best_idx]
        for i, (prov_i, lb_i, ub_i) in enumerate(entries):
            dominates_all = True
            for j, (prov_j, lb_j, ub_j) in enumerate(entries):
                if i == j:
                    continue
                if lb_i > ub_j:
                    continue
                if prov_i and prov_j and lb_i == lb_j:
                    continue
                dominates_all = False
                break
            if dominates_all:
                return valid_pool[i]
        raise ValueError(f"ambiguous_unproven_{kind}_rank")

    best_s = _pick_best_with_proven_bounds(_score_rank_interval, "score")
    best_w = _pick_best_with_proven_bounds(_win_rank_interval, "win")
    return best_s, best_w


def _validate_manifest_report(
    manifest_report: dict[str, Any] | None,
    reasons_s: list[str],
    reasons_w: list[str],
    require_valid: bool,
) -> None:
    """M9-03 / M10-03 / M11-01: 核验 C# 唯一参数清单对齐结果，缺失必需标志/字段、导出失败、总数矛盾、重复键、缺失/非法边界或合法域违例时禁止新包晋级。"""
    if manifest_report is None:
        if require_valid:
            reasons_s.append("manifest_report_missing")
            reasons_w.append("manifest_report_missing")
        return
    m_errs: list[str] = []
    if not isinstance(manifest_report, dict):
        m_errs.append("manifest_report_invalid_dict")
    else:
        if manifest_report.get("export_succeeded") is not True:
            m_errs.append("manifest_export_failed")
        if manifest_report.get("passed") is not True:
            m_errs.append("manifest_validation_failed")
        total_specs = _strict_int32(manifest_report.get("total_specs"), min_val=1)
        mapped_cnt = _strict_int32(manifest_report.get("mapped_count"), min_val=0)
        manifest_tot = _strict_int32(manifest_report.get("manifest_total"), min_val=1)
        if total_specs is None or mapped_cnt is None or mapped_cnt != total_specs:
            m_errs.append(f"manifest_mapping_incomplete:{mapped_cnt}/{total_specs}")
        if manifest_tot is None or (mapped_cnt is not None and manifest_tot < mapped_cnt):
            m_errs.append(f"manifest_total_invalid:{manifest_tot}<{mapped_cnt}")
        unmapped = manifest_report.get("unmapped_keys")
        if not isinstance(unmapped, list):
            m_errs.append("manifest_invalid_unmapped_keys")
        elif len(unmapped) > 0:
            m_errs.append(f"manifest_unmapped_keys:{len(unmapped)}({','.join(str(x) for x in unmapped[:5])})")
        if "legal_bound_violations" not in manifest_report or not isinstance(manifest_report["legal_bound_violations"], list):
            m_errs.append("manifest_invalid_legal_bound_violations")
        elif len(manifest_report["legal_bound_violations"]) > 0:
            m_errs.append(f"manifest_legal_bound_violations:{len(manifest_report['legal_bound_violations'])}")
        if "duplicate_keys" not in manifest_report or not isinstance(manifest_report["duplicate_keys"], list):
            m_errs.append("manifest_invalid_duplicate_keys")
        elif len(manifest_report["duplicate_keys"]) > 0:
            m_errs.append(f"manifest_duplicate_keys:{manifest_report['duplicate_keys']!r}")
        if "invalid_entries" not in manifest_report or not isinstance(manifest_report["invalid_entries"], list):
            m_errs.append("manifest_invalid_invalid_entries")
        elif len(manifest_report["invalid_entries"]) > 0:
            m_errs.append(f"manifest_invalid_entries:{len(manifest_report['invalid_entries'])}")
    for err in m_errs:
        reasons_s.append(err)
        reasons_w.append(err)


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
    require_fixed_rotation: bool = False,
    manifest_report: dict[str, Any] | None = None,
    require_manifest_valid: bool = False,
    expected_blind_4s_games: int | None = None,
    expected_blind_2v2_games: int | None = None,
    expected_rotation_seeds: int | None = None,
    drawn_blind_4s_seeds: int | None = None,
    drawn_blind_2v2_seeds: int | None = None,
    drawn_rotation_seeds: int | None = None,
    holdout_4s_reused_seeds: int = 0,
    holdout_2v2_reused_seeds: int = 0,
    holdout_rot_reused_seeds: int = 0,
) -> dict[str, Any]:
    """将候选选优与正式晋级分离：
    - 胜率型严格以 12-单位精确整数胜利份额（含双侧守恒 W+S=1 与 1/(12*N) 离散格校验）为首要裁定指标，
      固定对手轮换期望胜率基线严格锁定为精确 0.25（3/12 单位）；
    - 2v2 盲测强制具备高精度 *_raw 均分，按复算净差（w_avg - s_avg）决策，绝不允许缺失 _raw 降级掩盖退步；
    - 参数清单导出失败或存在未映射搜索键/合法域违例时禁止晋级；
    - 任一门禁不通过时保留 gen000 基线并记录全部拒晋原因。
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
    _validate_manifest_report(manifest_report, reasons_s, reasons_w, require_manifest_valid)

    def _compute_and_verify_margin(
        doc: dict[str, Any],
        w_sum: int | None,
        s_sum: int | None,
        n_2v2: int | None,
        label: str,
        reasons: list[str],
    ) -> tuple[float | None, int | None]:
        """强制具备双方整数总分，按精确整数分子差计算净差并严格验证生产端 2 位小数舍入一致性。"""
        if not isinstance(doc, dict) or w_sum is None or s_sum is None or n_2v2 is None or n_2v2 <= 0:
            return None, None
        margin_sum = w_sum - s_sum
        computed = margin_sum / (2.0 * n_2v2)
        if not math.isfinite(computed):
            reasons.append(f"{label}_non_finite_computed_margin")
            return None, None
        if "win_vs_score_margin_raw" in doc:
            m_raw = _strict_finite_float(doc["win_vs_score_margin_raw"])
            if m_raw is None:
                reasons.append(f"{label}_invalid_win_vs_score_margin_raw:{doc['win_vs_score_margin_raw']!r}")
                return None, None
            if not _float_matches_exact_ratio(m_raw, margin_sum, 2 * n_2v2):
                reasons.append(f"{label}_margin_raw_inconsistent:reported={m_raw},expected={computed}")
                return None, None
        if "win_vs_score_margin" in doc:
            m_disp = _strict_finite_float(doc["win_vs_score_margin"])
            if m_disp is None:
                reasons.append(f"{label}_invalid_win_vs_score_margin:{doc['win_vs_score_margin']!r}")
                return None, None
            expected_disp = round(computed, 2)
            if not _float_matches_rounded_display(m_disp, expected_disp, 2):
                reasons.append(f"{label}_margin_display_inconsistent:reported={m_disp},expected={expected_disp}")
                return None, None
        return computed, margin_sum

    def _validate_reused_seed_count(val: Any, reason_prefix: str, reasons: list[str]) -> bool:
        """m25-02: 严格要求历史/跨组重用计数为非 bool 整数且等于 0（拒绝负数、浮点、布尔及非法类型）。"""
        if isinstance(val, bool) or not isinstance(val, int) or val != 0:
            reasons.append(f"{reason_prefix}:{val!r}")
            return False
        return True

    def _validate_drawn_seed_count(
        drawn_val: Any,
        planned_val: int | None,
        observed_counts: list[tuple[str, int | None]],
        reason_prefix: str,
        reasons: list[str],
    ) -> bool:
        """m25-02: 一旦传入实际抽取种子数，即使省略外部计划也独立核验其合法性及与已观测样本数的一致性。"""
        if drawn_val is None:
            return True
        d_int = _strict_int32(drawn_val, min_val=1)
        if d_int is None:
            reasons.append(f"{reason_prefix}_invalid:{drawn_val!r}")
            return False
        ok = True
        if planned_val is not None and d_int != planned_val:
            reasons.append(f"{reason_prefix}_plan_mismatch:drawn={d_int},planned={planned_val}")
            ok = False
        for obs_lbl, obs_cnt in observed_counts:
            if obs_cnt is not None and d_int != obs_cnt:
                reasons.append(f"{reason_prefix}_observed_mismatch:{obs_lbl}={obs_cnt},drawn={d_int}")
                ok = False
        return ok

    if cand_s_tag == gen0_tag:
        reasons_s.append("no_trained_candidate_beat_gen0_on_ckpt")
    else:
        cand_4s_counts = _check_checkpoint_integrity(blind_cand, "blind_cand", "4s", reasons_s)
        base_4s_counts = _check_checkpoint_integrity(blind_gen0, "blind_gen0", "4s", reasons_s)
        n_4s_cand = cand_4s_counts.get("4s")
        n_4s_base = base_4s_counts.get("4s")
        exp_4s_plan_v: int | None = None
        if expected_blind_4s_games is not None:
            exp_4s_plan_v = _strict_int32(expected_blind_4s_games, min_val=1)
            if exp_4s_plan_v is None:
                reasons_s.append(f"invalid_expected_blind_4s_plan:{expected_blind_4s_games!r}")
            else:
                if n_4s_cand is None or n_4s_cand != exp_4s_plan_v:
                    reasons_s.append(f"blind_4s_cand_plan_mismatch:actual={n_4s_cand},planned={exp_4s_plan_v}")
                if n_4s_base is None or n_4s_base != exp_4s_plan_v:
                    reasons_s.append(f"blind_4s_gen0_plan_mismatch:actual={n_4s_base},planned={exp_4s_plan_v}")
        _validate_drawn_seed_count(
            drawn_blind_4s_seeds, exp_4s_plan_v, [("cand", n_4s_cand), ("gen0", n_4s_base)],
            "blind_4s_drawn_seeds", reasons_s,
        )
        _validate_reused_seed_count(holdout_4s_reused_seeds, "blind_4s_holdout_seed_reuse", reasons_s)
        if n_4s_cand is not None and n_4s_base is not None and n_4s_cand != n_4s_base:
            reasons_s.append(f"blind_4s_sample_size_mismatch:{n_4s_cand}!={n_4s_base}")
        cand_4s, cand_4s_sum = _validate_avg_score_integer_sum(
            blind_cand, "arena_4s_avg_raw", "arena_4s_avg", "arena_4s_total_score_sum",
            (4 * n_4s_cand) if n_4s_cand is not None else None,
            "blind_cand", reasons_s, disp_decimals=2, required=True, require_raw=True, require_sum=True,
        )
        base_4s, base_4s_sum = _validate_avg_score_integer_sum(
            blind_gen0, "arena_4s_avg_raw", "arena_4s_avg", "arena_4s_total_score_sum",
            (4 * n_4s_base) if n_4s_base is not None else None,
            "blind_gen0", reasons_s, disp_decimals=2, required=True, require_raw=True, require_sum=True,
        )
        if cand_4s is None or base_4s is None or cand_4s_sum is None or base_4s_sum is None or n_4s_cand is None or n_4s_base is None:
            reasons_s.append("blind_4s_non_finite_metric")
        else:
            # M19-01 / M19-02 / M19-03: 拆分为两阶段独立核验——
            # 阶段 1：凡出现任何 2v2 计数（含字符串 ok_2v2）或 2v2 证据字段，无论是否携带 score_bot_fitness，均无条件验证计数/单位/份额/成绩/桌面极值/单局四席可实现性；
            # 阶段 2：对实际携带的 score_bot_fitness / win_bot_fitness 执行精确整数来源与共同来源适应度验证。
            _2V2_DIRECT_S_KEYS = ("score_bot_total_score_sum", "score_bot_avg_raw", "score_bot_avg")
            _2V2_DIRECT_W_KEYS = ("win_bot_total_score_sum", "win_bot_avg_raw", "win_bot_avg")
            _2V2_WIN_UNIT_KEYS = (
                "win_bot_win_units_12", "win_bot_win_share_raw", "win_bot_win_share",
                "score_bot_win_units_12", "score_bot_win_share_raw", "score_bot_win_share",
            )
            _2V2_TBL_MARGIN_KEYS = ("win_vs_score_margin_raw", "win_vs_score_margin", "table_avg", "table_winner_avg", "table_min_avg")
            _2V2_COUNT_KEYS = ("expected_2v2_games", "ok_2v2_count", "ok_2v2")

            for _lbl, _doc, _n4, _s4s in (
                ("blind_cand", blind_cand, n_4s_cand, cand_4s_sum),
                ("blind_gen0", blind_gen0, n_4s_base, base_4s_sum),
            ):
                if not isinstance(_doc, dict):
                    continue
                _sf_rep: float | None = None
                _has_sf = "score_bot_fitness" in _doc
                if _has_sf:
                    _sf_rep = _strict_finite_float(_doc["score_bot_fitness"])
                    if _sf_rep is None or _sf_rep < float(_INT32_MIN) - 1.0 or _sf_rep > float(_INT32_MAX) + 1.0 or _sf_rep != round(_sf_rep, 3):
                        reasons_s.append(f"{_lbl}_invalid_score_bot_fitness:{_doc['score_bot_fitness']!r}")
                        continue
                    # M20-02: 即使 2v2 证据全部缺失，仍按已知精确 4S 均分校验 int32 物理条件上下界
                    _a4_exact = _s4s / (4.0 * _n4)
                    _sf_cond_lo = round(0.65 * _a4_exact + 0.35 * float(_INT32_MIN), 3)
                    _sf_cond_hi = round(0.65 * _a4_exact + 0.35 * float(_INT32_MAX), 3)
                    if _sf_rep < _sf_cond_lo or _sf_rep > _sf_cond_hi:
                        reasons_s.append(
                            f"{_lbl}_score_bot_fitness_out_of_conditional_4s_range:reported={_sf_rep},range=[{_sf_cond_lo},{_sf_cond_hi}]"
                        )
                        continue
                _wf_rep_opt: float | None = None
                _has_wf = "win_bot_fitness" in _doc
                if _has_wf:
                    _wf_rep_opt = _strict_finite_float(_doc["win_bot_fitness"])
                    if _wf_rep_opt is None or _wf_rep_opt != round(_wf_rep_opt, 3):
                        reasons_s.append(f"{_lbl}_score_fit_invalid_win_bot_fitness:{_doc['win_bot_fitness']!r}")
                        continue

                _has_direct_s = any(k in _doc for k in _2V2_DIRECT_S_KEYS)
                _has_w_side = any(k in _doc for k in _2V2_DIRECT_W_KEYS)
                _has_w_units = any(k in _doc for k in _2V2_WIN_UNIT_KEYS)
                _has_tbl_or_m = any(k in _doc for k in _2V2_TBL_MARGIN_KEYS)
                _has_2v2_counts = any(k in _doc for k in _2V2_COUNT_KEYS)
                _has_any_2v2 = (_has_direct_s or _has_w_side or _has_w_units or _has_tbl_or_m or _has_2v2_counts or _has_wf)
                if not _has_any_2v2:
                    continue

                _ok_2v2_s, _exp_2v2_s, _err_2v2_s = _extract_arena_counts(_doc, "2v2")
                if _err_2v2_s is not None or _ok_2v2_s is None or _exp_2v2_s is None or _ok_2v2_s != _exp_2v2_s or _ok_2v2_s <= 0:
                    reasons_s.append(f"{_lbl}_score_fit_2v2_count_invalid:{_err_2v2_s or f'{_ok_2v2_s}/{_exp_2v2_s}'}")
                    continue
                _exp_2v2_plan_s: int | None = None
                if expected_blind_2v2_games is not None:
                    _exp_2v2_plan_s = _strict_int32(expected_blind_2v2_games, min_val=1)
                    if _exp_2v2_plan_s is None:
                        reasons_s.append(f"invalid_expected_blind_2v2_plan:{expected_blind_2v2_games!r}")
                        continue
                    if _ok_2v2_s != _exp_2v2_plan_s:
                        reasons_s.append(f"{_lbl}_score_fit_2v2_plan_mismatch:actual={_ok_2v2_s},planned={_exp_2v2_plan_s}")
                        continue
                if not _validate_drawn_seed_count(
                    drawn_blind_2v2_seeds, _exp_2v2_plan_s, [(_lbl, _ok_2v2_s)],
                    f"{_lbl}_score_fit_2v2_drawn_seeds", reasons_s,
                ):
                    continue
                if not _validate_reused_seed_count(
                    holdout_2v2_reused_seeds, f"{_lbl}_score_fit_2v2_holdout_seed_reuse", reasons_s,
                ):
                    continue

                _sf_errs: list[str] = []
                _w2_u_exact: int | None = None
                _w2_u_bounds: tuple[int, int] | None = None
                if _has_w_units:
                    _, _w2_u_exact, _w2_u_bounds = _resolve_2v2_win_unit_bounds(
                        _doc, _ok_2v2_s, f"{_lbl}_score_fit", _sf_errs,
                        require_raw=False, require_units=False, require_w_share=False,
                    )
                _s2_sum_raw: int | None = None
                _s2_b_raw: tuple[int, int] | None = None
                if _has_direct_s:
                    _, _s2_sum_raw, _s2_b_raw = _validate_avg_score_integer_bounds(
                        _doc, "score_bot_avg_raw", "score_bot_avg", "score_bot_total_score_sum",
                        2 * _ok_2v2_s, f"{_lbl}_score_fit", _sf_errs,
                        disp_decimals=2, required=True, require_raw=False, require_sum=False, allow_sum_only=True,
                    )
                _w2_sum_raw: int | None = None
                _w2_b_raw: tuple[int, int] | None = None
                if _has_w_side:
                    _, _w2_sum_raw, _w2_b_raw = _validate_avg_score_integer_bounds(
                        _doc, "win_bot_avg_raw", "win_bot_avg", "win_bot_total_score_sum",
                        2 * _ok_2v2_s, f"{_lbl}_score_fit", _sf_errs,
                        disp_decimals=2, required=True, require_raw=False, require_sum=False, allow_sum_only=True,
                    )
                _solved_s = _solve_2v2_joint_constraints(
                    _doc, _ok_2v2_s, _w2_u_exact, _w2_sum_raw, _s2_sum_raw, f"{_lbl}_score_fit", _sf_errs,
                    w_bounds=_w2_b_raw, s_bounds=_s2_b_raw, w_u_bounds=_w2_u_bounds, include_margin=True,
                )
                if not _sf_errs and (_has_sf or _has_wf):
                    _solve_common_fitness_and_rank_keys(
                        "both", _n4, (_s4s, _s4s), _sf_rep,
                        _ok_2v2_s, _w2_u_bounds, _solved_s, _wf_rep_opt, _sf_errs,
                        label=f"{_lbl}_score_fit",
                    )
                if _sf_errs:
                    reasons_s.extend(_sf_errs)
            if cand_4s_sum * n_4s_base <= base_4s_sum * n_4s_cand:
                reasons_s.append(f"blind_4s_regressed:{cand_4s:.4f}<={base_4s:.4f}(sum={cand_4s_sum}vs{base_4s_sum})")

    if cand_w_tag == gen0_tag:
        reasons_w.append("no_trained_candidate_beat_gen0_on_ckpt")
    else:
        cand_2v2_counts = _check_checkpoint_integrity(blind_cand, "blind_cand", "2v2", reasons_w)
        base_2v2_counts = _check_checkpoint_integrity(blind_gen0, "blind_gen0", "2v2", reasons_w)
        n_2v2_cand = cand_2v2_counts.get("2v2")
        n_2v2_base = base_2v2_counts.get("2v2")
        exp_2v2_plan_v: int | None = None
        if expected_blind_2v2_games is not None:
            exp_2v2_plan_v = _strict_int32(expected_blind_2v2_games, min_val=1)
            if exp_2v2_plan_v is None:
                reasons_w.append(f"invalid_expected_blind_2v2_plan:{expected_blind_2v2_games!r}")
            else:
                if n_2v2_cand is None or n_2v2_cand != exp_2v2_plan_v:
                    reasons_w.append(f"blind_2v2_cand_plan_mismatch:actual={n_2v2_cand},planned={exp_2v2_plan_v}")
                if n_2v2_base is None or n_2v2_base != exp_2v2_plan_v:
                    reasons_w.append(f"blind_2v2_gen0_plan_mismatch:actual={n_2v2_base},planned={exp_2v2_plan_v}")
        _validate_drawn_seed_count(
            drawn_blind_2v2_seeds, exp_2v2_plan_v, [("cand", n_2v2_cand), ("gen0", n_2v2_base)],
            "blind_2v2_drawn_seeds", reasons_w,
        )
        _validate_reused_seed_count(holdout_2v2_reused_seeds, "blind_2v2_holdout_seed_reuse", reasons_w)
        if n_2v2_cand is not None and n_2v2_base is not None and n_2v2_cand != n_2v2_base:
            reasons_w.append(f"blind_2v2_sample_size_mismatch:{n_2v2_cand}!={n_2v2_base}")
        cand_w_share, cand_w_units = _validate_2v2_win_shares(blind_cand, n_2v2_cand, "blind_cand", reasons_w, require_raw=True, require_units=True)
        base_w_share, base_w_units = _validate_2v2_win_shares(blind_gen0, n_2v2_base, "blind_gen0", reasons_w, require_raw=True, require_units=True)
        cand_w_avg, cand_w_sum = _validate_avg_score_integer_sum(
            blind_cand, "win_bot_avg_raw", "win_bot_avg", "win_bot_total_score_sum",
            (2 * n_2v2_cand) if n_2v2_cand is not None else None,
            "blind_cand", reasons_w, disp_decimals=2, required=True, require_raw=True, require_sum=True,
        )
        base_w_avg, base_w_sum = _validate_avg_score_integer_sum(
            blind_gen0, "win_bot_avg_raw", "win_bot_avg", "win_bot_total_score_sum",
            (2 * n_2v2_base) if n_2v2_base is not None else None,
            "blind_gen0", reasons_w, disp_decimals=2, required=True, require_raw=True, require_sum=True,
        )
        cand_s_avg, cand_s_sum = _validate_avg_score_integer_sum(
            blind_cand, "score_bot_avg_raw", "score_bot_avg", "score_bot_total_score_sum",
            (2 * n_2v2_cand) if n_2v2_cand is not None else None,
            "blind_cand", reasons_w, disp_decimals=2, required=True, require_raw=True, require_sum=True,
        )
        base_s_avg, base_s_sum = _validate_avg_score_integer_sum(
            blind_gen0, "score_bot_avg_raw", "score_bot_avg", "score_bot_total_score_sum",
            (2 * n_2v2_base) if n_2v2_base is not None else None,
            "blind_gen0", reasons_w, disp_decimals=2, required=True, require_raw=True, require_sum=True,
        )
        cand_w_margin, cand_margin_sum = _compute_and_verify_margin(blind_cand, cand_w_sum, cand_s_sum, n_2v2_cand, "blind_cand", reasons_w)
        base_w_margin, base_margin_sum = _compute_and_verify_margin(blind_gen0, base_w_sum, base_s_sum, n_2v2_base, "blind_gen0", reasons_w)
        _validate_2v2_joint_score_units(blind_cand, n_2v2_cand, cand_w_units, cand_w_sum, cand_s_sum, "blind_cand", reasons_w)
        _validate_2v2_joint_score_units(blind_gen0, n_2v2_base, base_w_units, base_w_sum, base_s_sum, "blind_gen0", reasons_w)
        # m14-03: 正式盲测若携带 win_bot_fitness，交叉核验其与精确整数来源推导的生产公式一致
        for _lbl, _doc, _n2, _wu, _ws, _ss in (
            ("blind_cand", blind_cand, n_2v2_cand, cand_w_units, cand_w_sum, cand_s_sum),
            ("blind_gen0", blind_gen0, n_2v2_base, base_w_units, base_w_sum, base_s_sum),
        ):
            if isinstance(_doc, dict) and "win_bot_fitness" in _doc and _n2 is not None and _wu is not None and _ws is not None and _ss is not None:
                _wf_rep = _strict_finite_float(_doc["win_bot_fitness"])
                _exp_wf = round(12.0 * (_wu / (12.0 * _n2)) + 0.50 * ((_ws - _ss) / (2.0 * _n2)) + 0.40 * (_ss / (2.0 * _n2)), 3)
                if _wf_rep is None or _wf_rep != _exp_wf:
                    reasons_w.append(f"{_lbl}_win_bot_fitness_mismatch:reported={_doc['win_bot_fitness']!r},expected={_exp_wf}")

        if any(v is None for v in (
            cand_w_share, base_w_share, cand_w_units, base_w_units,
            cand_w_avg, base_w_avg, cand_w_sum, base_w_sum,
            cand_s_avg, base_s_avg, cand_s_sum, base_s_sum,
            cand_w_margin, base_w_margin, cand_margin_sum, base_margin_sum,
            n_2v2_cand, n_2v2_base,
        )):
            reasons_w.append("blind_2v2_non_finite_metric")
        elif cand_w_units * n_2v2_base < base_w_units * n_2v2_cand:
            reasons_w.append(f"blind_win_share_regressed:{cand_w_share:.4f}<{base_w_share:.4f}")
        elif cand_w_units * n_2v2_base == base_w_units * n_2v2_cand:
            # M11-03: 首要胜利份额（精确 12-单位整数）持平时，以精确整数总分与整数净差交叉比较杜绝虚假微增益
            if cand_w_sum * n_2v2_base <= base_w_sum * n_2v2_cand or cand_margin_sum * n_2v2_base < base_margin_sum * n_2v2_cand:
                reasons_w.append(
                    f"blind_win_share_tied_without_secondary_gain:share={cand_w_share:.4f},avg={cand_w_avg:.4f}vs{base_w_avg:.4f},margin={cand_w_margin:+.4f}vs{base_w_margin:+.4f}"
                )
        else:
            # 首要胜利份额提升时，仍防止均分严重崩盘（w_cand / (2*Nc) < w_base / (2*Nb) - 0.50 等价于 w_cand*Nb < (w_base - Nb)*Nc）
            if cand_w_sum * n_2v2_base < (base_w_sum - n_2v2_base) * n_2v2_cand:
                reasons_w.append(f"blind_win_avg_collapsed:{cand_w_avg:.4f}<{base_w_avg - 0.50:.4f}")

        if fixed_opp_win_eval is None:
            if require_fixed_rotation:
                reasons_w.append("fixed_rot_missing_required_eval")
        else:
            if not isinstance(fixed_opp_win_eval, dict):
                reasons_w.append("fixed_rot_invalid_dict")
            else:
                rot_total = _strict_int32(fixed_opp_win_eval.get("games_total"), min_val=1)
                rot_ok = _strict_int32(fixed_opp_win_eval.get("games_succeeded"), min_val=0)
                rot_seeds = _strict_int32(fixed_opp_win_eval.get("seed_count"), min_val=1)
                rot_complete = _strict_int32(fixed_opp_win_eval.get("complete_seed_clusters"), min_val=0)
                rot_incomplete = _strict_int32(fixed_opp_win_eval.get("incomplete_seed_clusters"), min_val=0)
                rot_failures = fixed_opp_win_eval.get("failures")
                rot_comp = _parse_metric_pair(fixed_opp_win_eval, "completion_rate_raw", "completion_rate", "fixed_rot", reasons_w, unit_bound=True, disp_decimals=4, required=True, require_raw=True)
                rot_share = _parse_metric_pair(fixed_opp_win_eval, "personal_win_share_raw", "personal_win_share", "fixed_rot", reasons_w, unit_bound=True, disp_decimals=4, required=True, require_raw=True)
                rot_delta = _parse_metric_pair(fixed_opp_win_eval, "score_delta_mean_raw", "score_delta_mean", "fixed_rot", reasons_w, disp_decimals=3, required=True, require_raw=True)
                # m10-01 / m11-03: leader_margin 字段若出现任意一项则要求成对完整且严格对齐 round(raw, 3) 及整数总和
                has_lm_sum = "leader_margin_sum" in fixed_opp_win_eval
                has_lm_raw = "leader_margin_mean_raw" in fixed_opp_win_eval
                has_lm_disp = "leader_margin_mean" in fixed_opp_win_eval
                lm_raw_v: float | None = None
                if has_lm_sum or has_lm_raw or has_lm_disp:
                    if not (has_lm_raw and has_lm_disp):
                        reasons_w.append("fixed_rot_leader_margin_incomplete_pair")
                    else:
                        lm_raw_v = _parse_metric_pair(fixed_opp_win_eval, "leader_margin_mean_raw", "leader_margin_mean", "fixed_rot", reasons_w, disp_decimals=3, required=True, require_raw=True)
                raw_delta_num = _strict_int(fixed_opp_win_eval.get("score_delta_num_sum"))
                rot_delta_num_sum = (
                    raw_delta_num
                    if (raw_delta_num is not None and _INT64_MIN <= raw_delta_num <= _INT64_MAX)
                    else None
                )

                if "baseline_expected_win_share" in fixed_opp_win_eval:
                    reported_base = _strict_unit_float(fixed_opp_win_eval["baseline_expected_win_share"])
                    if reported_base is None or reported_base != _FIXED_4P_BASELINE_WIN_SHARE:
                        reasons_w.append(
                            f"fixed_rot_baseline_tampered:{fixed_opp_win_eval['baseline_expected_win_share']!r}!={_FIXED_4P_BASELINE_WIN_SHARE}"
                        )
                rot_base = _FIXED_4P_BASELINE_WIN_SHARE

                if rot_total is None or rot_seeds is None:
                    reasons_w.append(f"fixed_rot_empty:games={fixed_opp_win_eval.get('games_total')!r},seeds={fixed_opp_win_eval.get('seed_count')!r}")
                elif rot_total != 4 * rot_seeds:
                    reasons_w.append(f"fixed_rot_games_seeds_mismatch:games={rot_total},expected={4 * rot_seeds}")
                exp_rot_plan_v: int | None = None
                if expected_rotation_seeds is not None:
                    exp_rot_plan_v = _strict_int32(expected_rotation_seeds, min_val=1)
                    if exp_rot_plan_v is None:
                        reasons_w.append(f"invalid_expected_rotation_seeds_plan:{expected_rotation_seeds!r}")
                    else:
                        if rot_seeds is None or rot_seeds != exp_rot_plan_v:
                            reasons_w.append(f"fixed_rot_seed_plan_mismatch:actual={rot_seeds},planned={exp_rot_plan_v}")
                        if rot_total is None or rot_total != 4 * exp_rot_plan_v:
                            reasons_w.append(f"fixed_rot_games_plan_mismatch:actual={rot_total},planned={4 * exp_rot_plan_v}")
                        if rot_ok is None or rot_ok != 4 * exp_rot_plan_v:
                            reasons_w.append(f"fixed_rot_ok_plan_mismatch:actual={rot_ok},planned={4 * exp_rot_plan_v}")
                _validate_drawn_seed_count(
                    drawn_rotation_seeds, exp_rot_plan_v, [("rot_seeds", rot_seeds)],
                    "fixed_rot_drawn_seeds", reasons_w,
                )
                _validate_reused_seed_count(holdout_rot_reused_seeds, "fixed_rot_holdout_seed_reuse", reasons_w)
                # m10-01: 全成功时强制要求 completion_rate_raw 与展示 completion_rate 均存在且严格等于 1.0
                disp_comp_exact_ok = (
                    "completion_rate" in fixed_opp_win_eval
                    and _strict_unit_float(fixed_opp_win_eval["completion_rate"]) == 1.0
                )
                if rot_ok is None or rot_total is None or rot_ok != rot_total or rot_comp is None or rot_comp != 1.0 or not disp_comp_exact_ok:
                    reasons_w.append(f"fixed_rot_incomplete:{rot_ok}/{rot_total}(rate={rot_comp},disp={fixed_opp_win_eval.get('completion_rate')!r})")
                if rot_complete is None or rot_seeds is None or rot_incomplete is None or rot_complete != rot_seeds or rot_incomplete != 0:
                    reasons_w.append(f"fixed_rot_clusters_incomplete:{rot_complete}/{rot_seeds}(incomplete={rot_incomplete})")
                if not isinstance(rot_failures, list):
                    reasons_w.append("fixed_rot_invalid_failures_field")
                elif len(rot_failures) > 0:
                    reasons_w.append(f"fixed_rot_has_failures:{len(rot_failures)}")
                if rot_delta_num_sum is None:
                    reasons_w.append(f"fixed_rot_invalid_delta_numerator:{fixed_opp_win_eval.get('score_delta_num_sum')!r}")
                rot_win_units: int | None = None
                if rot_share is not None and rot_ok is not None and rot_ok > 0:
                    rot_win_units = _validate_share_lattice_units(
                        rot_share, rot_ok, "fixed_rot_win_share", reasons_w,
                        arena_kind="personal",
                        units_doc=fixed_opp_win_eval, units_key="personal_win_units_12_sum",
                        require_units=True,
                        from_rounded_display=False, disp_decimals=4,
                    )
                # M11-04: 强制校验固定轮换双方整数总分（candidate_score_sum / opponent_score_sum）、双方展示均分与 D = 3*C - O 恒等式
                rot_cand_sum: int | None = None
                rot_opp_sum: int | None = None
                if rot_ok is not None and rot_ok > 0:
                    _, rot_cand_sum = _validate_avg_score_integer_sum(
                        fixed_opp_win_eval, "candidate_avg_score_raw", "candidate_avg_score", "candidate_score_sum",
                        rot_ok, "fixed_rot_cand", reasons_w, disp_decimals=3, required=True, require_raw=False, require_sum=True,
                    )
                    _, rot_opp_sum = _validate_avg_score_integer_sum(
                        fixed_opp_win_eval, "opponent_avg_score_raw", "opponent_avg_score", "opponent_score_sum",
                        3 * rot_ok, "fixed_rot_opp", reasons_w, disp_decimals=3, required=True, require_raw=False, require_sum=True,
                    )
                    if "candidate_avg_score" not in fixed_opp_win_eval:
                        reasons_w.append("fixed_rot_missing_candidate_avg_score")
                    if "opponent_avg_score" not in fixed_opp_win_eval:
                        reasons_w.append("fixed_rot_missing_opponent_avg_score")
                    if rot_cand_sum is not None and rot_opp_sum is not None and rot_delta_num_sum is not None:
                        expected_d = 3 * rot_cand_sum - rot_opp_sum
                        if rot_delta_num_sum != expected_d:
                            reasons_w.append(
                                f"fixed_rot_score_sum_delta_mismatch:3*{rot_cand_sum}-{rot_opp_sum}={expected_d}!=delta_num={rot_delta_num_sum}"
                            )
                    rot_lm_sum: int | None = None
                    rot_lm_bounds: tuple[int, int] | None = None
                    if has_lm_sum:
                        lm_min = (_INT32_MIN - _INT32_MAX) * rot_ok
                        lm_max = (_INT32_MAX - _INT32_MIN) * rot_ok
                        lm_s = _strict_int(fixed_opp_win_eval.get("leader_margin_sum"))
                        if lm_s is None or lm_s < lm_min or lm_s > lm_max:
                            reasons_w.append(f"fixed_rot_invalid_leader_margin_sum:{fixed_opp_win_eval.get('leader_margin_sum')!r}")
                        else:
                            rot_lm_sum = lm_s
                            rot_lm_bounds = (lm_s, lm_s)
                            exp_lm = lm_s / float(rot_ok)
                            if lm_raw_v is not None and not _float_matches_exact_ratio(lm_raw_v, lm_s, rot_ok):
                                reasons_w.append(f"fixed_rot_leader_margin_sum_mismatch:raw={lm_raw_v},expected={exp_lm}")
                            # m12-04 / M20-03: 存在整数总和时，展示值严格对齐整数来源 round(lm_s / N, 3)
                            if has_lm_disp:
                                lm_disp_v = _strict_finite_float(fixed_opp_win_eval.get("leader_margin_mean"))
                                exp_lm_disp = round(exp_lm, 3)
                                if lm_disp_v is None or not _float_matches_rounded_display(lm_disp_v, exp_lm_disp, 3):
                                    reasons_w.append(
                                        f"fixed_rot_leader_margin_display_mismatch:disp={fixed_opp_win_eval.get('leader_margin_mean')!r},expected={exp_lm_disp}"
                                    )
                    elif lm_raw_v is not None:
                        # m12-05 / m21-02: 使用精确有理数反演完整整数区间，杜绝大局数 >2^53 精度截断
                        lm_min = (_INT32_MIN - _INT32_MAX) * rot_ok
                        lm_max = (_INT32_MAX - _INT32_MIN) * rot_ok
                        max_abs_lm = float(_INT32_MAX - _INT32_MIN) + 1.0
                        if abs(lm_raw_v) > max_abs_lm:
                            reasons_w.append(f"fixed_rot_leader_margin_out_of_range:{lm_raw_v}")
                        else:
                            lm_rng = _feasible_raw_ratio_int_interval(lm_raw_v, rot_ok, min_sum=lm_min, max_sum=lm_max)
                            if lm_rng is None:
                                reasons_w.append(f"fixed_rot_leader_margin_unrealizable:raw={lm_raw_v},games={rot_ok}")
                            else:
                                rot_lm_bounds = lm_rng
                                if lm_rng[0] == lm_rng[1]:
                                    rot_lm_sum = lm_rng[0]
                                if has_lm_disp:
                                    lm_disp_v = _strict_finite_float(fixed_opp_win_eval.get("leader_margin_mean"))
                                    exp_lo = round(lm_rng[0] / float(rot_ok), 3)
                                    exp_hi = round(lm_rng[1] / float(rot_ok), 3)
                                    if lm_disp_v is None or (
                                        not _float_matches_rounded_display(lm_disp_v, exp_lo, 3)
                                        and not _float_matches_rounded_display(lm_disp_v, exp_hi, 3)
                                    ):
                                        reasons_w.append(
                                            f"fixed_rot_leader_margin_display_mismatch:disp={fixed_opp_win_eval.get('leader_margin_mean')!r},expected={exp_lo}"
                                        )
                    # M12-04 / M21-02: 固定轮换领先分与候选/对手累计总分共同物理边界 max(G*L, ceil(O/3)) <= P = C - L <= min(G*H, O - 2*G*L)
                    if rot_lm_bounds is not None and rot_cand_sum is not None and rot_opp_sum is not None:
                        p_req_lo = max(rot_ok * _INT32_MIN, (rot_opp_sum + 2) // 3)
                        p_req_hi = min(rot_ok * _INT32_MAX, rot_opp_sum - 2 * rot_ok * _INT32_MIN)
                        p_from_lm_lo = rot_cand_sum - rot_lm_bounds[1]
                        p_from_lm_hi = rot_cand_sum - rot_lm_bounds[0]
                        if max(p_req_lo, p_from_lm_lo) > min(p_req_hi, p_from_lm_hi):
                            reasons_w.append(
                                f"fixed_rot_leader_margin_opponent_max_bounds_violated:P=[{p_from_lm_lo},{p_from_lm_hi}],req=[{p_req_lo},{p_req_hi}]"
                            )
                    if rot_lm_bounds is not None and rot_delta_num_sum is not None and (3 * rot_lm_bounds[0] > rot_delta_num_sum):
                        reasons_w.append(
                            f"fixed_rot_leader_margin_exceeds_delta_bound:3*{rot_lm_bounds[0]}>{rot_delta_num_sum}"
                        )
                    if rot_win_units is not None:
                        span_b_rot = _INT32_MAX - _INT32_MIN
                        # M21-02: 逐局个人胜利单位容量上界（最大独胜局数 / 最大落败局数约束 L 与 D）
                        max_sole_w = 0
                        k_sw_start = min(rot_ok, rot_win_units // 12)
                        for k_sw in range(k_sw_start, -1, -1):
                            rem_g = rot_ok - k_sw
                            rem_u = rot_win_units - 12 * k_sw
                            if (rem_g == 0 and rem_u == 0) or (rem_g > 0 and _is_realizable_personal_units_12(rem_u, rem_g)):
                                max_sole_w = k_sw
                                break
                        max_losses_w = 0
                        min_win_games = (rot_win_units + 11) // 12
                        for k_ls in range(rot_ok - min_win_games, -1, -1):
                            rem_g = rot_ok - k_ls
                            if (rem_g == 0 and rot_win_units == 0) or (rem_g > 0 and _is_realizable_personal_units_12(rot_win_units, rem_g)):
                                max_losses_w = k_ls
                                break
                        if rot_lm_bounds is not None:
                            if rot_lm_bounds[0] > max_sole_w * span_b_rot:
                                reasons_w.append(
                                    f"fixed_rot_leader_margin_exceeds_sole_win_capacity:lm={rot_lm_bounds[0]},max={max_sole_w * span_b_rot}"
                                )
                            if rot_lm_bounds[1] < -max_losses_w * span_b_rot:
                                reasons_w.append(
                                    f"fixed_rot_leader_margin_below_loss_capacity:lm={rot_lm_bounds[1]},min={-max_losses_w * span_b_rot}"
                                )
                        if rot_delta_num_sum is not None:
                            if rot_delta_num_sum > (2 * rot_ok + max_sole_w) * span_b_rot:
                                reasons_w.append(
                                    f"fixed_rot_delta_exceeds_sole_win_capacity:d={rot_delta_num_sum},max={(2 * rot_ok + max_sole_w) * span_b_rot}"
                                )
                            if rot_delta_num_sum < -3 * max_losses_w * span_b_rot:
                                reasons_w.append(
                                    f"fixed_rot_delta_below_loss_capacity:d={rot_delta_num_sum},min={-3 * max_losses_w * span_b_rot}"
                                )
                        if rot_win_units > 12 * (rot_ok - 1):
                            # 任意 U > 12*(N-1) 蕴含候选在全部 N 局均获胜或并列第一 -> 每局 L_i >= 0, D_i >= 0
                            if rot_delta_num_sum is not None and rot_delta_num_sum < 0:
                                reasons_w.append(f"fixed_rot_all_win_negative_delta:u={rot_win_units},d={rot_delta_num_sum}")
                            if rot_lm_bounds is not None and rot_lm_bounds[1] < 0:
                                reasons_w.append(f"fixed_rot_all_win_negative_leader_margin:u={rot_win_units},lm={rot_lm_bounds}")
                        if rot_win_units == 0 and rot_lm_bounds is not None and rot_lm_bounds[0] > 0:
                            reasons_w.append(f"fixed_rot_zero_win_positive_leader_margin:lm={rot_lm_bounds}")
                        # M13-02: L > 0 必存在至少一局独胜（u_i = 12），故 U - 12 必属于 R_{N-1}
                        if rot_lm_bounds is not None and rot_lm_bounds[0] > 0:
                            rem_u = rot_win_units - 12
                            sole_win_feasible = (rem_u == 0) if rot_ok == 1 else _is_realizable_personal_units_12(rem_u, rot_ok - 1)
                            if not sole_win_feasible:
                                reasons_w.append(
                                    f"fixed_rot_positive_leader_margin_without_possible_sole_win:u={rot_win_units},lm={rot_lm_bounds},games={rot_ok}"
                                )
                        # 对偶必要条件：L < 0 或 D < 0 必存在至少一局落败（u_i = 0），故 U 必属于 R_{N-1}
                        if (rot_lm_bounds is not None and rot_lm_bounds[1] < 0) or (rot_delta_num_sum is not None and rot_delta_num_sum < 0):
                            loss_feasible = (rot_win_units == 0) if rot_ok == 1 else _is_realizable_personal_units_12(rot_win_units, rot_ok - 1)
                            if not loss_feasible:
                                reasons_w.append(
                                    f"fixed_rot_negative_margin_without_possible_loss:u={rot_win_units},lm={rot_lm_bounds},d={rot_delta_num_sum},games={rot_ok}"
                                )
                        if rot_ok == 1 and rot_win_units in (3, 4, 6):
                            if rot_delta_num_sum is not None and rot_delta_num_sum < 0:
                                reasons_w.append(f"fixed_rot_single_tie_negative_delta:u={rot_win_units},d={rot_delta_num_sum}")
                            if rot_lm_bounds is not None and not (rot_lm_bounds[0] <= 0 <= rot_lm_bounds[1]):
                                reasons_w.append(f"fixed_rot_single_tie_nonzero_leader_margin:u={rot_win_units},lm={rot_lm_bounds}")
                        # M22-02: 固定轮换个人胜利单位与对手最高分人数/对手总分/领先分联合充要可实现性检验
                        if rot_cand_sum is not None and rot_opp_sum is not None:
                            if not _is_realizable_fixed_rot_bounds_O1(rot_ok, rot_cand_sum, rot_opp_sum, rot_lm_bounds, rot_win_units):
                                reasons_w.append(
                                    f"fixed_rot_win_units_opponent_dist_infeasible:g={rot_ok},u={rot_win_units},c={rot_cand_sum},o={rot_opp_sum},lm={rot_lm_bounds}"
                                )
                if rot_share is None or rot_delta is None or rot_win_units is None or rot_ok is None or rot_ok <= 0 or rot_cand_sum is None or rot_opp_sum is None:
                    reasons_w.append("fixed_rot_non_finite_metric")
                else:
                    if rot_delta_num_sum is not None:
                        try:
                            expected_delta = rot_delta_num_sum / (3.0 * rot_ok)
                        except OverflowError:
                            expected_delta = float("nan")
                        if not math.isfinite(expected_delta) or not _float_matches_exact_ratio(rot_delta, rot_delta_num_sum, 3 * rot_ok):
                            reasons_w.append(
                                f"fixed_rot_delta_numerator_mismatch:delta={rot_delta:.6f},expected={expected_delta:.6f}(num={rot_delta_num_sum},games={rot_ok})"
                            )
                        elif "score_delta_mean" in fixed_opp_win_eval:
                            sd_disp_v = _strict_finite_float(fixed_opp_win_eval.get("score_delta_mean"))
                            exp_sd_disp = round(expected_delta, 3)
                            if sd_disp_v is None or not _float_matches_rounded_display(sd_disp_v, exp_sd_disp, 3):
                                reasons_w.append(
                                    f"fixed_rot_score_delta_display_mismatch:disp={fixed_opp_win_eval.get('score_delta_mean')!r},expected={exp_sd_disp}"
                                )
                    if "personal_win_share" in fixed_opp_win_eval:
                        pw_disp_v = _strict_unit_float(fixed_opp_win_eval.get("personal_win_share"))
                        exp_pw_disp = round(rot_win_units / (12.0 * rot_ok), 4)
                        if pw_disp_v is None or not _float_matches_rounded_display(pw_disp_v, exp_pw_disp, 4):
                            reasons_w.append(
                                f"fixed_rot_personal_win_share_display_mismatch:disp={fixed_opp_win_eval.get('personal_win_share')!r},expected={exp_pw_disp}"
                            )
                    # 四人局基线期望胜率 0.25 = 3/12 单位，直接以精确整数比较杜绝微小浮漂伪增益
                    base_win_units = 3 * rot_ok
                    if rot_win_units < base_win_units:
                        reasons_w.append(f"fixed_rot_win_share_below_baseline:{rot_share:.4f}<{rot_base:.4f}")
                    elif rot_win_units == base_win_units:
                        # 零收益判断必须同时核验严格整数分子 > 0 且均差 > 0，不允许 None/NaN 或微小漂移绕过
                        has_strict_score_gain = (rot_delta_num_sum is not None and rot_delta_num_sum > 0 and rot_delta > 0.0)
                        if not has_strict_score_gain:
                            reasons_w.append(
                                f"fixed_rot_tied_without_score_gain:share={rot_share:.4f},delta={rot_delta:+.4f},num={rot_delta_num_sum}"
                            )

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


def run_3v1_win_training(
    args: argparse.Namespace,
    mode: str,
    specs: list[tuple[str, float, float, float, float]],
    blocks: dict[str, list[int]],
    curve_groups: list[list[int]],
    curve_dims: int,
    non_curve_dims: int,
    cond_dims: int,
    sim_cmd: list[str],
    env: dict[str, str],
    out_dir: Path,
    err_dir: Path,
    governor: BuildQueueAwareCpuGovernor,
    rng: random.Random,
    seed_gen: FreshSeedGen,
    hard_errors: list[dict[str, Any]],
    train_start_ts: float,
    deadline_ts: float | None,
    manifest_report: dict[str, Any],
    u_s: list[float],
    u_w: list[float],
    gen0_baseline_s_vec: dict[str, float],
    gen0_baseline_w_vec: dict[str, float],
) -> None:
    """3S vs 1W（同种子同席位 [3S, W+] vs [3S, W-]）专训胜率型人机模式：
    - 每方向仅需 2 局（同种子、同 W 席位、同 3 席强 ScoreBot 对手），100% 抵消座位与牌序方差；
    - 检查点与最终留出盲测均直接采用完整 4 席位轮换（1W vs 3S），训练目标、选模口径与晋级门禁完全同分布。
    """
    dim = len(specs)
    m_w, v_w = [0.0] * dim, [0.0] * dim
    k_dirs = args.pairs_per_gen
    cycle_len = max(4, args.cycle_gens)
    ckpt_rot_seeds = max(2, int(args.ckpt_games) // 4)
    chal_rot_seeds = max(2, int(args.ckpt_games) // 4)

    def _eval_3v1_ckpt(tag_name: str, cand_w_vec: dict[str, float], opp_s_vec: dict[str, float], n_seeds: int) -> dict[str, Any]:
        c_seeds = list(seed_gen.draw(n_seeds))
        rot = evaluate_fixed_opponent_seat_rotation(
            tag_name, mode, cand_w_vec, opp_s_vec, c_seeds,
            out_dir, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
        )
        ws = float(rot.get("personal_win_share_raw") or 0.0)
        dl = float(rot.get("score_delta_mean_raw") or 0.0)
        ca = float(rot.get("candidate_avg_score_raw") or 0.0)
        oa = float(rot.get("opponent_avg_score_raw") or 0.0)
        lm = float(rot.get("leader_margin_mean_raw") or 0.0)
        fit = round(24.0 * ws + 0.65 * dl + 0.35 * ca, 3)
        rot["win_arena"] = "3v1"
        rot["win_bot_fitness"] = fit
        rot["valid_3v1"] = (
            rot.get("games_total") == 4 * n_seeds
            and rot.get("games_succeeded") == 4 * n_seeds
            and rot.get("complete_seed_clusters") == n_seeds
            and rot.get("incomplete_seed_clusters") == 0
            and len(rot.get("failures") or []) == 0
        )
        ci = rot.get("personal_win_share_cluster_ci95")
        ci_str = f"[{ci[0]*100:.1f}%,{ci[1]*100:.1f}%]" if isinstance(ci, list) and len(ci) == 2 else "n/a"
        print(
            f"  => [CKPT-3v1 {tag_name:10s}] 1W={ca:.2f} vs 3S={oa:.2f} (delta={dl:+.2f}, margin={lm:+.2f}) | "
            f"win_share={ws*100:.1f}% (base=25.0%, CI95={ci_str}, u12={rot.get('personal_win_units_12_sum')}/{3*(rot.get('games_succeeded') or 0)}) | "
            f"fit={fit:.3f} valid={rot['valid_3v1']}",
            flush=True,
        )
        return rot

    def _select_best_3v1(pool: list[tuple[dict[str, Any], list[float]]]) -> tuple[dict[str, Any], list[float]]:
        valid = [x for x in pool if x[0].get("valid_3v1")]
        if not valid:
            return pool[0]
        return max(
            valid,
            key=lambda x: (
                float(x[0].get("personal_win_share_raw") or 0.0),
                float(x[0].get("score_delta_mean_raw") or -999.0),
                float(x[0].get("candidate_avg_score_raw") or -999.0),
            ),
        )

    anchor_s_vec = dict(gen0_baseline_s_vec)
    history: list[dict[str, Any]] = []
    ckpts: list[tuple[dict[str, Any], list[float]]] = []
    hof_win: list[tuple[float, list[float], str]] = []

    ck0 = _eval_3v1_ckpt("gen000", gen0_baseline_w_vec, anchor_s_vec, ckpt_rot_seeds)
    ckpts.append((ck0, list(u_w)))
    if ck0.get("valid_3v1"):
        hof_win.append((ck0["win_bot_fitness"], list(u_w), "gen000"))

    gen = 0
    while True:
        if deadline_ts is not None:
            if time.time() >= deadline_ts:
                print(f"[TIME-BUDGET] Reached target {args.duration_hours:.2f} hours after {gen} generations (3v1).", flush=True)
                break
        else:
            if gen >= args.gens:
                break

        gen += 1
        step_in_cycle = ((gen - 1) % cycle_len) + 1
        cycle_idx = ((gen - 1) // cycle_len) + 1

        if step_in_cycle == 1 and gen > 1:
            m_w, v_w = [0.0] * dim, [0.0] * dim
            if hof_win:
                best_u_w_hof = hof_win[0][1]
                u_w = clamp_u([0.65 * b + 0.35 * c for b, c in zip(best_u_w_hof, u_w)], specs)

        cos_t = 0.5 * (1.0 + math.cos(math.pi * (step_in_cycle - 1) / max(1, cycle_len - 1)))
        sigma = args.sigma_end + (args.sigma0 - args.sigma_end) * cos_t
        lr = args.lr_end + (args.lr0 - args.lr_end) * cos_t

        gdir = out_dir / f"gen_{gen:04d}"
        gdir.mkdir(parents=True, exist_ok=True)
        cfg_s_opp = gdir / "opp_score.json"
        cfg_s_opp.write_text(json.dumps(build_highdim_bundle(mode, anchor_s_vec, f"g{gen}oppS"), ensure_ascii=False), encoding="utf-8")

        eps_w_list = sample_bold_hybrid_directions(k_dirs, specs, blocks, rng, args.block_jump_mult, args.spotlight_mult)
        eff_eps_w_list: list[list[float]] = []
        jobs: list[dict[str, Any]] = []

        for k_idx in range(k_dirs):
            ew = eps_w_list[k_idx]
            uw_p = clamp_u([u_w[i] + sigma * ew[i] for i in range(dim)], specs)
            uw_m = clamp_u([u_w[i] - sigma * ew[i] for i in range(dim)], specs)
            eff_eps_w_list.append([(uw_p[i] - uw_m[i]) / max(1e-9, 2.0 * sigma) for i in range(dim)])

            cfg_wp = gdir / f"wp_{k_idx:02d}.json"
            cfg_wm = gdir / f"wm_{k_idx:02d}.json"
            cfg_wp.write_text(json.dumps(build_highdim_bundle(mode, u_to_vec(uw_p, specs), f"g{gen}wp{k_idx}"), ensure_ascii=False), encoding="utf-8")
            cfg_wm.write_text(json.dumps(build_highdim_bundle(mode, u_to_vec(uw_m, specs), f"g{gen}wm{k_idx}"), ensure_ascii=False), encoding="utf-8")

            seed_3v1 = seed_gen.draw(1)[0]
            w_seat = (k_idx % 4) + 1
            jobs.append({
                "arena": "3v1",
                "k_idx": k_idx,
                "mirror": "A",
                "tag": f"g{gen:03d}_3v1_k{k_idx:02d}A",
                "seed": seed_3v1,
                "w_seat": w_seat,
                "seat_configs": [str(cfg_wp) if p == w_seat else str(cfg_s_opp) for p in (1, 2, 3, 4)],
                "out_json": gdir / f"3v1_{k_idx:02d}A_{seed_3v1}.json",
            })
            jobs.append({
                "arena": "3v1",
                "k_idx": k_idx,
                "mirror": "B",
                "tag": f"g{gen:03d}_3v1_k{k_idx:02d}B",
                "seed": seed_3v1,
                "w_seat": w_seat,
                "seat_configs": [str(cfg_wm) if p == w_seat else str(cfg_s_opp) for p in (1, 2, 3, 4)],
                "out_json": gdir / f"3v1_{k_idx:02d}B_{seed_3v1}.json",
            })

        elapsed_h = (time.time() - train_start_ts) / 3600.0
        rem_str = f"{max(0.0, args.duration_hours - elapsed_h):.2f}h left" if deadline_ts else f"target {args.gens}g"
        print(
            f"[Gen {gen:03d} | 3S-vs-1W Cyc {cycle_idx}.{step_in_cycle:02d} | {elapsed_h:.2f}h ({rem_str})] "
            f"{k_dirs} paired dirs x 2 = {len(jobs)} games | dims={dim}, sigma={sigma:.3f}, lr={lr:.3f}",
            flush=True,
        )
        rows = run_batch_jobs(sim_cmd, f"gen{gen:03d}", mode, jobs, env, args.cwd, governor, err_dir, hard_errors)
        shutil.rmtree(gdir, ignore_errors=True)

        by_pair: dict[int, dict[str, dict[str, Any]]] = {}
        for r in rows:
            if r.get("ok") is True:
                by_pair.setdefault(int(r["k_idx"]), {})[str(r["mirror"])] = r

        valid_w_diffs: list[tuple[int, float]] = []
        w_tots, s_tots, w_wins = [], [], []
        for k_idx in range(k_dirs):
            pr = by_pair.get(k_idx, {})
            if "A" not in pr or "B" not in pr:
                continue
            ra, rb = pr["A"], pr["B"]
            _, fw_a, det_a = compute_seat_objectives(ra, args.win_share_weight, args.leader_margin_weight)
            _, fw_b, det_b = compute_seat_objectives(rb, args.win_share_weight, args.leader_margin_weight)
            ws_seat = int(ra["w_seat"])
            if len(fw_a) == 4 and len(fw_b) == 4:
                valid_w_diffs.append((k_idx, fw_a[ws_seat] - fw_b[ws_seat]))
                for detx in (det_a, det_b):
                    w_tots.append(detx[ws_seat]["total"])
                    w_wins.append(detx[ws_seat]["win_share"])
                    for p in (1, 2, 3, 4):
                        if p != ws_seat:
                            s_tots.append(detx[p]["total"])

        if not valid_w_diffs:
            print(f"  [WARN Gen {gen:03d}] No valid paired 3v1 diffs; skipping update.", flush=True)
            continue

        u_w, step_w, _, _ = adamw_step_population(
            u_w, m_w, v_w, valid_w_diffs, eff_eps_w_list, specs, curve_groups,
            step_in_cycle, lr, args.weight_decay, args.curve_smooth,
        )
        div_sw = math.sqrt(sum((a - b) ** 2 for a, b in zip(u_s, u_w)) / dim)
        avg_w = sum(w_tots) / len(w_tots) if w_tots else 0.0
        avg_s = sum(s_tots) / len(s_tots) if s_tots else 0.0
        win_rate_w = (sum(w_wins) / len(w_wins)) if w_wins else 0.25
        print(
            f"  [Gen {gen:03d}] 3v1: 1W={avg_w:.2f} vs 3S={avg_s:.2f} (delta={avg_w - avg_s:+.2f}, W_win={win_rate_w*100:.1f}%) "
            f"| step_W={step_w:.4f} div_from_S={div_sw:.4f}",
            flush=True,
        )
        history.append({
            "gen": gen,
            "cycle": cycle_idx,
            "step_in_cycle": step_in_cycle,
            "elapsed_hours": round((time.time() - train_start_ts) / 3600.0, 3),
            "sigma": round(sigma, 4),
            "lr": round(lr, 4),
            "valid_w_dirs": len(valid_w_diffs),
            "w_avg": round(avg_w, 2),
            "s_avg": round(avg_s, 2),
            "w_win_share": round(win_rate_w, 4),
            "step_w": round(step_w, 4),
            "div_sw": round(div_sw, 4),
        })

        need_eval = (gen % args.eval_every == 0) or (deadline_ts is None and gen == args.gens)
        if need_eval:
            ck = _eval_3v1_ckpt(f"gen{gen:03d}", u_to_vec(u_w, specs), anchor_s_vec, ckpt_rot_seeds)
            if ck.get("valid_3v1"):
                ckpts.append((ck, list(u_w)))
                hof_win.append((ck["win_bot_fitness"], list(u_w), ck["tag"]))
                hof_win.sort(key=lambda x: x[0], reverse=True)
                del hof_win[6:]

                if args.challenger_every > 0 and gen % args.challenger_every == 0 and len(hof_win) >= 2:
                    chal_w = synthesize_bold_challenger([x[1] for x in hof_win], u_w, specs, blocks, rng)
                    ck_chal = _eval_3v1_ckpt(f"chal{gen:03d}", u_to_vec(chal_w, specs), anchor_s_vec, chal_rot_seeds)
                    if (
                        ck_chal.get("valid_3v1")
                        and ck_chal["win_bot_fitness"] > ck["win_bot_fitness"] + 0.35
                        and float(ck_chal.get("personal_win_share_raw") or 0.0) >= float(ck.get("personal_win_share_raw") or 0.0)
                    ):
                        u_w = list(chal_w)
                        m_w, v_w = [0.0] * dim, [0.0] * dim
                        hof_win.append((ck_chal["win_bot_fitness"], list(chal_w), ck_chal["tag"]))
                        hof_win.sort(key=lambda x: x[0], reverse=True)
                        del hof_win[6:]
                        ckpts.append((ck_chal, list(chal_w)))
                        print(f"  *** [BOLD LEAP 3v1 ACCEPTED @ Gen {gen:03d}] WinBot->{ck_chal['win_bot_fitness']:.2f} (win={ck_chal['personal_win_share']*100:.1f}%) ***", flush=True)

            live_w_ck, live_u_w = _select_best_3v1(ckpts)
            live_w_tag = live_w_ck["tag"]
            live_w_vec = dict(gen0_baseline_w_vec) if live_w_tag == "gen000" else u_to_vec(live_u_w, specs)
            atomic_write_json(out_dir / "live_score_bundle.json", build_highdim_bundle(mode, anchor_s_vec, "score_anchor"))
            atomic_write_json(out_dir / "live_win_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_3v1_live"))
            atomic_write_json(out_dir / "live_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_3v1_live"))
            atomic_write_json(out_dir / "summary_live.json", {
                "task": "highdim_bold_3v1_win_es_live",
                "mode": mode,
                "win_arena": "3v1",
                "freeze_score": bool(args.freeze_score),
                "total_dims": dim,
                "latest_gen": gen,
                "elapsed_hours": round((time.time() - train_start_ts) / 3600.0, 3),
                "target_duration_hours": args.duration_hours,
                "total_unique_seeds": len(seed_gen.used),
                "best_win_ckpt_tag": live_w_tag,
                "gen0_eval": ckpts[0][0],
                "best_win_ckpt_eval": live_w_ck,
                "checkpoints": [c[0] for c in ckpts],
                "history_tail": history[-60:],
                "best_score_vec": anchor_s_vec,
                "best_win_vec": live_w_vec,
                "best_vec": live_w_vec,
                "hard_error_count": len(hard_errors),
            })

    # 最终大样本 4 席位全轮换独立盲测与晋级门禁（1W vs 3S）
    best_w_ck, best_u_w = _select_best_3v1(ckpts)
    cand_w_tag = best_w_ck["tag"]
    cand_win_vec = dict(gen0_baseline_w_vec) if cand_w_tag == "gen000" else u_to_vec(best_u_w, specs)
    cand_win_cfg = out_dir / "candidate_win_bundle.json"
    atomic_write_json(cand_win_cfg, build_highdim_bundle(mode, cand_win_vec, f"cand_3v1_{cand_w_tag}"))
    quiz_w = run_quiz_gate(sim_cmd, cand_win_cfg, env, args.cwd)
    print(f"[QUIZ {mode} 3v1] WinBot({cand_w_tag})={quiz_w[1]}/{quiz_w[2]}", flush=True)

    planned_rot_seeds = max(4, int(args.blind_games) // 4)
    holdout_seeds = list(seed_gen.draw(planned_rot_seeds))
    fixed_opp_win_eval = evaluate_fixed_opponent_seat_rotation(
        "final_3v1_vs_anchorS", mode, cand_win_vec, anchor_s_vec, holdout_seeds,
        out_dir, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
    )

    reasons_w: list[str] = []
    if len(hard_errors) > 0:
        reasons_w.append(f"hard_errors={len(hard_errors)}")
    if not quiz_w[0]:
        reasons_w.append(f"quiz_failed={quiz_w[1]}/{quiz_w[2]}")
    if not manifest_report.get("passed"):
        reasons_w.append("manifest_invalid")
    if cand_w_tag == "gen000":
        reasons_w.append("no_trained_candidate_beat_gen0_on_ckpt")
    rot_ok = int(fixed_opp_win_eval.get("games_succeeded") or 0)
    rot_tot = int(fixed_opp_win_eval.get("games_total") or 0)
    rot_comp = int(fixed_opp_win_eval.get("complete_seed_clusters") or 0)
    rot_u12 = int(fixed_opp_win_eval.get("personal_win_units_12_sum") or 0)
    rot_base_u12 = 3 * rot_ok
    rot_delta_num = int(fixed_opp_win_eval.get("score_delta_num_sum") or 0)
    rot_delta_mean = float(fixed_opp_win_eval.get("score_delta_mean_raw") or 0.0)
    rot_share = float(fixed_opp_win_eval.get("personal_win_share_raw") or 0.0)
    if rot_tot != 4 * planned_rot_seeds or rot_ok != rot_tot or rot_comp != planned_rot_seeds or len(fixed_opp_win_eval.get("failures") or []) > 0:
        reasons_w.append(f"fixed_rot_incomplete:{rot_ok}/{rot_tot}(clusters={rot_comp}/{planned_rot_seeds})")
    else:
        if rot_u12 < rot_base_u12:
            reasons_w.append(f"fixed_rot_win_share_below_baseline:{rot_share:.4f}<0.2500(u12={rot_u12}<{rot_base_u12})")
        elif rot_u12 == rot_base_u12 and rot_delta_num <= 0:
            reasons_w.append(f"fixed_rot_win_share_tied_without_delta_gain:{rot_share:.4f}(delta={rot_delta_mean:+.3f})")
        if rot_delta_mean < -0.50:
            reasons_w.append(f"fixed_rot_score_delta_collapsed:{rot_delta_mean:+.3f}<-0.500")

    promoted_win = len(reasons_w) == 0
    promoted_w_tag = cand_w_tag if promoted_win else "gen000"
    final_win_vec = cand_win_vec if promoted_win else dict(gen0_baseline_w_vec)

    promotion_gate = {
        "win_arena": "3v1",
        "promoted_score": False,
        "promoted_win": promoted_win,
        "score_rejection_reasons": ["freeze_score_enabled"] if args.freeze_score else [],
        "win_rejection_reasons": reasons_w,
        "candidate_score_tag": "gen000",
        "candidate_win_tag": cand_w_tag,
        "retained_baseline_tag": "gen000",
        "primary_win_criterion": "personal_win_share_3v1",
    }

    atomic_write_json(out_dir / "best_score_bundle.json", build_highdim_bundle(mode, anchor_s_vec, "anchor_score"))
    atomic_write_json(out_dir / "best_win_bundle.json", build_highdim_bundle(mode, final_win_vec, f"promoted_3v1_{promoted_w_tag}"))
    atomic_write_json(out_dir / "best_bundle.json", build_highdim_bundle(mode, final_win_vec, f"promoted_3v1_{promoted_w_tag}"))
    if not promoted_win:
        atomic_write_json(out_dir / "rejected_candidate_win_bundle.json", build_highdim_bundle(mode, cand_win_vec, f"rejected_3v1_{cand_w_tag}"))

    elapsed_total_h = round((time.time() - train_start_ts) / 3600.0, 3)
    summary = {
        "task": "highdim_bold_3v1_win_es",
        "mode": mode,
        "win_arena": "3v1",
        "freeze_score": bool(args.freeze_score),
        "init_w_from_score": bool(args.init_w_from_score),
        "total_dims": dim,
        "completed_gens": gen,
        "elapsed_hours": elapsed_total_h,
        "best_score_ckpt_tag": "gen000",
        "best_win_ckpt_tag": promoted_w_tag,
        "candidate_win_ckpt_tag": cand_w_tag,
        "manifest_report": manifest_report,
        "fixed_opponent_win_rotation_eval": fixed_opp_win_eval,
        "promotion_gate": promotion_gate,
        "gen0_eval": ckpts[0][0],
        "candidate_win_ckpt_eval": best_w_ck,
        "quiz_win_bot": {"passed": quiz_w[0], "score": quiz_w[1], "total": quiz_w[2]},
        "history": history,
        "checkpoints": [c[0] for c in ckpts],
        "best_score_vec": anchor_s_vec,
        "best_win_vec": final_win_vec,
        "best_vec": final_win_vec,
        "total_unique_seeds": len(seed_gen.used),
        "hard_error_count": len(hard_errors),
        "hard_errors": hard_errors,
    }
    atomic_write_json(out_dir / "summary.json", summary)

    ci_ws = fixed_opp_win_eval.get("personal_win_share_cluster_ci95")
    ci_dl = fixed_opp_win_eval.get("score_delta_cluster_ci95")
    report_lines = [
        f"# 高维（`{dim}` 维）`3S vs 1W` 胜率专项 ES 训练报告（模式：`{mode}`）",
        "",
        f"- 累计演进：**`{gen}` 代**（耗时 `{elapsed_total_h:.2f}` 小时，独立种子 `{len(seed_gen.used)}` 局，硬报错 **`{len(hard_errors)}`**）",
        f"- 候选检查点：**`{cand_w_tag}`** | **正式晋级结果**：Win=`{promoted_win}`（生效 `{promoted_w_tag}`，拒晋原因 `{reasons_w}`）",
        f"- Quiz 门禁：`{quiz_w[1]}/{quiz_w[2]}`",
        f"- **最终独立 `1W vs 3S` 四席位全轮换盲测（{rot_ok}/{rot_tot} 局，{rot_comp}/{planned_rot_seeds} 完整种子簇）**：",
        f"  - 个人夺冠份额：**`{rot_share*100:.2f}%`**（基准 `25.00%`，12-单位 `{rot_u12}/{rot_base_u12}`，95% CI `{ci_ws}`）",
        f"  - 候选均分：**`{fixed_opp_win_eval.get('candidate_avg_score')}`** vs 3S 对手均分 **`{fixed_opp_win_eval.get('opponent_avg_score')}`**（净分差 **`{rot_delta_mean:+.3f}`**，95% CI `{ci_dl}`，领跑差 `{fixed_opp_win_eval.get('leader_margin_mean')}`）",
    ]
    (out_dir / "report.md").write_text("\n".join(report_lines) + "\n", encoding="utf-8")
    print(
        f"[DONE 3S-vs-1W-ES mode={mode}] cand={cand_w_tag} promoted={promoted_win} | "
        f"1W={fixed_opp_win_eval.get('candidate_avg_score')} vs 3S={fixed_opp_win_eval.get('opponent_avg_score')} "
        f"(delta={rot_delta_mean:+.3f}, win_share={rot_share*100:.2f}%, u12={rot_u12}/{rot_base_u12}) | hard_errors={len(hard_errors)}",
        flush=True,
    )


def run_dual_4s_3v1_training(
    args: argparse.Namespace,
    mode: str,
    specs: list[tuple[str, float, float, float, float]],
    blocks: dict[str, list[int]],
    curve_groups: list[list[int]],
    curve_dims: int,
    non_curve_dims: int,
    cond_dims: int,
    sim_cmd: list[str],
    env: dict[str, str],
    out_dir: Path,
    err_dir: Path,
    governor: BuildQueueAwareCpuGovernor,
    rng: random.Random,
    seed_gen: FreshSeedGen,
    hard_errors: list[dict[str, Any]],
    train_start_ts: float,
    deadline_ts: float | None,
    manifest_report: dict[str, Any],
    u_s: list[float],
    u_w: list[float],
    gen0_baseline_s_vec: dict[str, float],
    gen0_baseline_w_vec: dict[str, float],
) -> None:
    """双赛场 4S 纯分数引擎 + 3v1(3S vs 1W) 胜率对抗同步共演化 ES 训练：
    - 赛场 A（4S）：每方向 2 局同种子镜像（[S+, S-, S-, S+] vs [S-, S+, S+, S-]），纯分数引擎梯度更新 ScoreBot (u_s)；
    - 赛场 B（3v1）：每方向 2 局同种子同 W 席位镜像（[3x S_cur, W+] vs [3x S_cur, W-]），100% 抵消座位与牌序方差更新 WinBot (u_w)；
    - 检查点单批并发执行 4S(n_4s) + 3v1 全 4 席位轮换(n_rot_seeds * 4)，实时落盘 live_score/live_win/summary_live.json；
    - 最终留出集执行 4S 同种子配对盲测 + 3v1 全 4 席位轮换盲测（对最终 ScoreBot 与对 gen000 基线），零硬报错严格晋级。
    """
    dim = len(specs)
    m_s, v_s = [0.0] * dim, [0.0] * dim
    m_w, v_w = [0.0] * dim, [0.0] * dim
    adam_step_s = 0
    adam_step_w = 0
    k_dirs = args.pairs_per_gen
    cycle_len = max(4, args.cycle_gens)
    ckpt_4s_n = max(4, int(args.ckpt_4s_games))
    ckpt_3v1_seeds_n = max(2, int(args.ckpt_games) // 4)

    lower_tail_w = max(0.0, float(getattr(args, "lower_tail_weight", 0.0) or 0.0))
    resilience_2v2_w = max(0.0, float(getattr(args, "resilience_2v2_weight", 0.0) or 0.0))

    # 解析可选多风格固定锚点池（格式：name1=path1,name2=path2,...）
    fixed_anchors: list[tuple[str, Path]] = []
    raw_anchors = str(getattr(args, "anchor_bundles", "") or "").strip()
    if raw_anchors:
        for tok in raw_anchors.split(","):
            tok = tok.strip()
            if not tok:
                continue
            if "=" not in tok:
                raise ValueError(f"--anchor-bundles entry must be name=path, got {tok!r}")
            aname, apath_str = tok.split("=", 1)
            apath = Path(apath_str.strip())
            if not apath.is_file():
                raise FileNotFoundError(f"Anchor bundle not found: {apath}")
            fixed_anchors.append((aname.strip(), apath))

    # 识别强干扰锚点（供 2v2 抗干扰韧性赛场使用）
    disrupt_anchor: tuple[str, Path] | None = None
    for aname, apath in fixed_anchors:
        if "disrupt" in aname.lower() or "vindictive" in aname.lower():
            disrupt_anchor = (aname, apath)
            break
    if disrupt_anchor is None and fixed_anchors and resilience_2v2_w > 0.0:
        disrupt_anchor = fixed_anchors[-1]

    if fixed_anchors:
        print(
            f"[MULTI-ANCHOR 4S+3v1] Enabled {len(fixed_anchors)} fixed anchors={[a[0] for a in fixed_anchors]} | "
            f"lower_tail_w={lower_tail_w:.2f} | resilience_2v2_w={resilience_2v2_w:.2f} "
            f"(2v2_opp={disrupt_anchor[0] if disrupt_anchor else 'none'})",
            flush=True,
        )

    # 固定共享检查点种子与稳定锚点对手，消除检查点之间的随机种子波动与“移动靶”偏差
    fixed_ckpt_4s_seeds = list(seed_gen.draw(ckpt_4s_n))
    ckpt_anchor_seeds_n = max(2, ckpt_3v1_seeds_n // max(1, len(fixed_anchors))) if fixed_anchors else ckpt_3v1_seeds_n
    fixed_ckpt_3v1_seeds = list(seed_gen.draw(ckpt_anchor_seeds_n))
    fixed_ckpt_2v2_seeds = list(seed_gen.draw(4)) if (resilience_2v2_w > 0.0 and disrupt_anchor is not None) else []

    def _pct(sorted_vals: list[float], pct: float) -> float:
        if not sorted_vals:
            return 0.0
        if len(sorted_vals) == 1:
            return float(sorted_vals[0])
        pos = (len(sorted_vals) - 1) * max(0.0, min(1.0, pct))
        lo = int(math.floor(pos))
        hi = int(math.ceil(pos))
        return float(sorted_vals[lo] * (1.0 - (pos - lo)) + sorted_vals[hi] * (pos - lo)) if lo != hi else float(sorted_vals[lo])

    def _compute_win_fitness(ws_raw: float, lm_raw: float) -> float:
        return round(float(args.win_share_weight) * ws_raw + float(args.leader_margin_weight) * lm_raw, 4)

    def _eval_4s_only(tag_name: str, cand_s_vec: dict[str, float], seeds_4s: list[int]) -> dict[str, Any]:
        cdir = out_dir / f"ckpt_{tag_name}"
        cdir.mkdir(parents=True, exist_ok=True)
        cfg_s = cdir / "center_score.json"
        cfg_s.write_text(json.dumps(build_highdim_bundle(mode, cand_s_vec, f"{tag_name}_score"), ensure_ascii=False), encoding="utf-8")
        jobs = [
            {
                "arena": "4s",
                "tag": f"{tag_name}_4s_{i}",
                "seed": s,
                "cfg_path": cfg_s,
                "out_json": cdir / f"4s_{i}_{s}.json",
            }
            for i, s in enumerate(seeds_4s)
        ]
        rows = run_batch_jobs(sim_cmd, f"ckpt_{tag_name}", mode, jobs, env, args.cwd, governor, err_dir, hard_errors)
        shutil.rmtree(cdir, ignore_errors=True)
        ok_4s = 0
        s4_sum = 0
        s4_rt_sum = 0
        all_seat_scores: list[int] = []
        winner_scores: list[int] = []
        lowest_scores: list[int] = []
        seat_scores_map: dict[int, list[int]] = {1: [], 2: [], 3: [], 4: []}
        facs, stys, golds, pures, built = [], [], [], [], []
        fails: list[dict[str, Any]] = []
        for r in (rows or []):
            if not isinstance(r, dict) or r.get("ok") is not True:
                fails.append({"tag": tag_name, "seed": r.get("seed") if isinstance(r, dict) else None, "error": str((r or {}).get("error") or "4s_failed")})
                continue
            try:
                scores_by_seat, _, det = _parse_strict_4p_game_row(r)
            except Exception as exc:
                fails.append({"tag": tag_name, "seed": r.get("seed"), "error": f"invalid_row:{exc}"})
                continue
            ok_4s += 1
            g_sc = [scores_by_seat[p] for p in (1, 2, 3, 4)]
            all_seat_scores.extend(g_sc)
            winner_scores.append(max(g_sc))
            lowest_scores.append(min(g_sc))
            for pid, dv in det.items():
                seat_scores_map[pid].append(int(dv["total_int"]))
                s4_sum += int(dv["total_int"])
                s4_rt_sum += int(dv["realtime"])
                facs.append(dv["fac_vp"])
                stys.append(dv["sty_vp"])
                golds.append(dv["gold"])
                pures.append(int(dv["pure_int"]))
                built.append(dv["fac_cnt"])
        avg_4s = (s4_sum / (4.0 * ok_4s)) if ok_4s > 0 else 0.0
        rt_4s = (s4_rt_sum / (4.0 * ok_4s)) if ok_4s > 0 else 0.0
        sorted_sc = sorted(float(x) for x in all_seat_scores)
        n_seats = len(all_seat_scores)
        seat_avgs = [sum(v) / len(v) for v in seat_scores_map.values() if v]
        return {
            "tag": tag_name,
            "expected_4s_games": len(seeds_4s),
            "ok_4s_count": ok_4s,
            "ok_4s": f"{ok_4s}/{len(seeds_4s)}",
            "arena_4s_total_score_sum": s4_sum,
            "arena_4s_avg": round(avg_4s, 2),
            "arena_4s_avg_raw": avg_4s,
            "arena_4s_realtime": round(rt_4s, 2),
            "arena_4s_winner_avg": round(sum(winner_scores) / len(winner_scores), 2) if winner_scores else 0.0,
            "arena_4s_lowest_seat_avg": round(sum(lowest_scores) / len(lowest_scores), 2) if lowest_scores else 0.0,
            "arena_4s_p10": round(_pct(sorted_sc, 0.10), 2),
            "arena_4s_ge40_rate": round(sum(1 for x in all_seat_scores if x >= 40) / n_seats, 4) if n_seats else 0.0,
            "arena_4s_pure_zero_rate": round(sum(1 for x in pures if x == 0) / n_seats, 4) if n_seats else 0.0,
            "arena_4s_seat_spread": round(max(seat_avgs) - min(seat_avgs), 2) if len(seat_avgs) == 4 else 0.0,
            "arena_4s_fac_vp": round(sum(facs) / len(facs), 2) if facs else 0.0,
            "arena_4s_sty_vp": round(sum(stys) / len(stys), 2) if stys else 0.0,
            "arena_4s_built_fac": round(sum(built) / len(built), 2) if built else 0.0,
            "arena_4s_leftover_gold": round(sum(golds) / len(golds), 2) if golds else 0.0,
            "failures": fails,
            "valid_4s": ok_4s == len(seeds_4s) and len(fails) == 0,
        }

    def _eval_4s_3v1_ckpt(
        tag_name: str,
        cand_s_vec: dict[str, float],
        cand_w_vec: dict[str, float],
        seeds_4s: list[int],
        seeds_3v1: list[int],
        anchor_s_vec: dict[str, float],
    ) -> dict[str, Any]:
        cdir = out_dir / f"ckpt_{tag_name}"
        cdir.mkdir(parents=True, exist_ok=True)
        cfg_s = cdir / "center_score.json"
        cfg_s_anchor = cdir / "anchor_score.json"
        cfg_w = cdir / "center_win.json"
        cfg_s.write_text(json.dumps(build_highdim_bundle(mode, cand_s_vec, f"{tag_name}_score"), ensure_ascii=False), encoding="utf-8")
        cfg_s_anchor.write_text(json.dumps(build_highdim_bundle(mode, anchor_s_vec, f"{tag_name}_anchor_s"), ensure_ascii=False), encoding="utf-8")
        cfg_w.write_text(json.dumps(build_highdim_bundle(mode, cand_w_vec, f"{tag_name}_win"), ensure_ascii=False), encoding="utf-8")

        eval_anchors: list[tuple[str, Path]] = list(fixed_anchors) if fixed_anchors else [("gen000", cfg_s_anchor)]

        jobs: list[dict[str, Any]] = []
        for i, s in enumerate(seeds_4s):
            jobs.append({
                "arena": "4s",
                "tag": f"{tag_name}_4s_{i}",
                "seed": s,
                "cfg_path": cfg_s,
                "out_json": cdir / f"4s_{i}_{s}.json",
            })
        for aname, apath in eval_anchors:
            for si, s in enumerate(seeds_3v1):
                for w_seat in (1, 2, 3, 4):
                    jobs.append({
                        "arena": "3v1",
                        "anchor_name": aname,
                        "tag": f"{tag_name}_3v1_{aname}_s{si}_p{w_seat}",
                        "seed": s,
                        "w_seat": w_seat,
                        "seat_configs": [str(cfg_w) if p == w_seat else str(apath) for p in (1, 2, 3, 4)],
                        "out_json": cdir / f"3v1_{aname}_{si}_p{w_seat}_{s}.json",
                    })
        if fixed_ckpt_2v2_seeds and disrupt_anchor is not None:
            d_name, d_path = disrupt_anchor
            for i, s in enumerate(fixed_ckpt_2v2_seeds):
                for mir, s_seats in (("A", (1, 4)), ("B", (2, 3))):
                    jobs.append({
                        "arena": "2v2_res",
                        "anchor_name": d_name,
                        "tag": f"{tag_name}_2v2_{i}_{mir}",
                        "seed": s,
                        "s_seats": s_seats,
                        "seat_configs": [str(cfg_s) if p in s_seats else str(d_path) for p in (1, 2, 3, 4)],
                        "out_json": cdir / f"2v2_{i}_{mir}_{s}.json",
                    })

        rows = run_batch_jobs(sim_cmd, f"ckpt_{tag_name}", mode, jobs, env, args.cwd, governor, err_dir, hard_errors)
        shutil.rmtree(cdir, ignore_errors=True)

        ok_4s = 0
        s4_sum = 0
        s4_rt_sum = 0
        s4_all_scores: list[int] = []
        s4_winners: list[int] = []
        s4_lowests: list[int] = []
        s4_seat_map: dict[int, list[int]] = {1: [], 2: [], 3: [], 4: []}
        s4_facs, s4_stys, s4_golds, s4_pures, s4_built = [], [], [], [], []

        ok_3v1 = 0
        w_sum = 0
        opp_sum = 0
        w_u12_sum = 0
        delta_num_sum = 0
        lead_margins: list[float] = []
        anchor_buckets: dict[str, dict[str, Any]] = {
            aname: {
                "ok": 0, "w_sum": 0, "opp_sum": 0, "u12": 0, "dnum": 0, "lms": [],
                "rot_seats": {s: set() for s in seeds_3v1},
            }
            for aname, _ in eval_anchors
        }

        ok_2v2 = 0
        s2v2_scores: list[int] = []
        d2v2_scores: list[int] = []
        s2v2_team_ws: list[float] = []

        fails: list[dict[str, Any]] = []

        for r in (rows or []):
            if not isinstance(r, dict):
                fails.append({"tag": tag_name, "error": "invalid_row_type"})
                continue
            r_arena = str(r.get("arena") or "")
            if r.get("ok") is not True:
                fails.append({"tag": r.get("tag"), "seed": r.get("seed"), "arena": r_arena, "error": str(r.get("error") or "failed")})
                continue
            try:
                scores_by_seat, _, det = _parse_strict_4p_game_row(r)
            except Exception as exc:
                fails.append({"tag": r.get("tag"), "seed": r.get("seed"), "arena": r_arena, "error": f"invalid_row:{exc}"})
                continue
            if r_arena == "4s":
                ok_4s += 1
                g_sc = [scores_by_seat[p] for p in (1, 2, 3, 4)]
                s4_all_scores.extend(g_sc)
                s4_winners.append(max(g_sc))
                s4_lowests.append(min(g_sc))
                for pid, dv in det.items():
                    s4_seat_map[pid].append(int(dv["total_int"]))
                    s4_sum += int(dv["total_int"])
                    s4_rt_sum += int(dv["realtime"])
                    s4_facs.append(dv["fac_vp"])
                    s4_stys.append(dv["sty_vp"])
                    s4_golds.append(dv["gold"])
                    s4_pures.append(int(dv["pure_int"]))
                    s4_built.append(dv["fac_cnt"])
            elif r_arena == "2v2_res":
                ok_2v2 += 1
                s_seats = tuple(r["s_seats"])
                o_seats = tuple(p for p in (1, 2, 3, 4) if p not in s_seats)
                s2v2_scores.extend(scores_by_seat[p] for p in s_seats)
                d2v2_scores.extend(scores_by_seat[p] for p in o_seats)
                s2v2_team_ws.append(sum(float(det[p]["win_share"]) for p in s_seats))
            else:
                ws_seat = int(r["w_seat"])
                s_val = int(r["seed"])
                aname = str(r.get("anchor_name") or eval_anchors[0][0])
                bkt = anchor_buckets[aname]
                if s_val in bkt["rot_seats"]:
                    bkt["rot_seats"][s_val].add(ws_seat)
                ok_3v1 += 1
                w_tot = int(det[ws_seat]["total_int"])
                o_tots = [int(det[p]["total_int"]) for p in (1, 2, 3, 4) if p != ws_seat]
                u12_v = int(det[ws_seat]["win_share_units"])
                dnum_v = (3 * w_tot - sum(o_tots))
                lm_v = float(w_tot - max(o_tots))
                w_sum += w_tot
                opp_sum += sum(o_tots)
                w_u12_sum += u12_v
                delta_num_sum += dnum_v
                lead_margins.append(lm_v)
                bkt["ok"] += 1
                bkt["w_sum"] += w_tot
                bkt["opp_sum"] += sum(o_tots)
                bkt["u12"] += u12_v
                bkt["dnum"] += dnum_v
                bkt["lms"].append(lm_v)

        expected_3v1 = 4 * len(seeds_3v1) * len(eval_anchors)
        expected_2v2 = 2 * len(fixed_ckpt_2v2_seeds)
        complete_clusters = sum(
            sum(1 for st in bkt["rot_seats"].values() if st == {1, 2, 3, 4})
            for bkt in anchor_buckets.values()
        )
        expected_clusters = len(seeds_3v1) * len(eval_anchors)

        s4_avg = (s4_sum / (4.0 * ok_4s)) if ok_4s > 0 else 0.0
        s4_rt = (s4_rt_sum / (4.0 * ok_4s)) if ok_4s > 0 else 0.0
        s4_win_avg = (sum(s4_winners) / len(s4_winners)) if s4_winners else 0.0
        s4_low_avg = (sum(s4_lowests) / len(s4_lowests)) if s4_lowests else 0.0
        s4_sorted = sorted(float(x) for x in s4_all_scores)
        s4_p10 = _pct(s4_sorted, 0.10)
        s4_n_seats = len(s4_all_scores)
        s4_ge40 = (sum(1 for x in s4_all_scores if x >= 40) / s4_n_seats) if s4_n_seats else 0.0
        s4_pure0 = (sum(1 for x in s4_pures if x == 0) / s4_n_seats) if s4_n_seats else 0.0
        s4_seat_avgs = [sum(v) / len(v) for v in s4_seat_map.values() if v]
        s4_seat_spread = (max(s4_seat_avgs) - min(s4_seat_avgs)) if len(s4_seat_avgs) == 4 else 0.0

        s2v2_avg = (sum(s2v2_scores) / len(s2v2_scores)) if s2v2_scores else 0.0
        d2v2_avg = (sum(d2v2_scores) / len(d2v2_scores)) if d2v2_scores else 0.0
        s2v2_win = (sum(s2v2_team_ws) / len(s2v2_team_ws)) if s2v2_team_ws else 0.5
        drop_2v2_vs_4s = (s2v2_avg - s4_avg) if ok_2v2 > 0 else 0.0

        # ScoreBot 综合适应度：4S 均分 + 下限分护底 - 过度脆皮掉分罚项
        drop_penalty = (resilience_2v2_w * max(0.0, -2.0 - drop_2v2_vs_4s)) if (ok_2v2 > 0 and resilience_2v2_w > 0.0) else 0.0
        low_bonus = lower_tail_w * (s4_low_avg - 28.0) if lower_tail_w > 0.0 else 0.0
        s_fit = round(s4_avg + low_bonus - drop_penalty, 3)

        w_avg = (w_sum / float(ok_3v1)) if ok_3v1 > 0 else 0.0
        o_avg = (opp_sum / (3.0 * ok_3v1)) if ok_3v1 > 0 else 0.0
        ws_raw = (w_u12_sum / (12.0 * ok_3v1)) if ok_3v1 > 0 else 0.25
        dl_raw = (delta_num_sum / (3.0 * ok_3v1)) if ok_3v1 > 0 else 0.0
        lm_raw = (sum(lead_margins) / len(lead_margins)) if lead_margins else 0.0

        by_anchor_summary: dict[str, Any] = {}
        weak_anchor_penalty = 0.0
        for aname, bkt in anchor_buckets.items():
            a_ok = bkt["ok"]
            a_ws = (bkt["u12"] / (12.0 * a_ok)) if a_ok > 0 else 0.0
            a_dl = (bkt["dnum"] / (3.0 * a_ok)) if a_ok > 0 else 0.0
            a_lm = (sum(bkt["lms"]) / len(bkt["lms"])) if bkt["lms"] else 0.0
            a_w = (bkt["w_sum"] / float(a_ok)) if a_ok > 0 else 0.0
            a_o = (bkt["opp_sum"] / (3.0 * a_ok)) if a_ok > 0 else 0.0
            by_anchor_summary[aname] = {
                "ok": a_ok,
                "win_share": round(a_ws, 4),
                "delta": round(a_dl, 2),
                "leader_margin": round(a_lm, 2),
                "cand_avg": round(a_w, 2),
                "opp_avg": round(a_o, 2),
            }
            if len(eval_anchors) > 1 and a_ok > 0:
                if a_ws < 0.20:
                    weak_anchor_penalty += (0.20 - a_ws) * 18.0
                if a_dl < -1.0:
                    weak_anchor_penalty += (-1.0 - a_dl) * 0.8

        w_fit = round(_compute_win_fitness(ws_raw, lm_raw) - weak_anchor_penalty, 4)
        valid_4s = (ok_4s == len(seeds_4s)) and (ok_2v2 == expected_2v2) and not any(f.get("arena") in ("4s", "2v2_res") for f in fails)
        valid_3v1 = (ok_3v1 == expected_3v1) and (complete_clusters == expected_clusters) and not any(f.get("arena") == "3v1" for f in fails)
        valid_both = valid_4s and valid_3v1 and len(fails) == 0

        ck = {
            "tag": tag_name,
            "win_arena": "3v1",
            "expected_4s_games": len(seeds_4s),
            "ok_4s_count": ok_4s,
            "ok_4s": f"{ok_4s}/{len(seeds_4s)}",
            "expected_3v1_games": expected_3v1,
            "ok_3v1_count": ok_3v1,
            "ok_3v1": f"{ok_3v1}/{expected_3v1}",
            "expected_2v2_games": expected_2v2,
            "ok_2v2_count": ok_2v2,
            "complete_seed_clusters": complete_clusters,
            "seed_count_3v1": expected_clusters,
            "arena_4s_total_score_sum": s4_sum,
            "arena_4s_avg": round(s4_avg, 2),
            "arena_4s_avg_raw": s4_avg,
            "arena_4s_realtime": round(s4_rt, 2),
            "arena_4s_winner_avg": round(s4_win_avg, 2),
            "arena_4s_lowest_seat_avg": round(s4_low_avg, 2),
            "arena_4s_p10": round(s4_p10, 2),
            "arena_4s_ge40_rate": round(s4_ge40, 4),
            "arena_4s_pure_zero_rate": round(s4_pure0, 4),
            "arena_4s_seat_spread": round(s4_seat_spread, 2),
            "arena_4s_fac_vp": round(sum(s4_facs) / len(s4_facs), 2) if s4_facs else 0.0,
            "arena_4s_sty_vp": round(sum(s4_stys) / len(s4_stys), 2) if s4_stys else 0.0,
            "arena_4s_built_fac": round(sum(s4_built) / len(s4_built), 2) if s4_built else 0.0,
            "arena_4s_leftover_gold": round(sum(s4_golds) / len(s4_golds), 2) if s4_golds else 0.0,
            "resilience_2v2_s_avg": round(s2v2_avg, 2) if ok_2v2 > 0 else None,
            "resilience_2v2_opp_avg": round(d2v2_avg, 2) if ok_2v2 > 0 else None,
            "resilience_2v2_s_win": round(s2v2_win, 4) if ok_2v2 > 0 else None,
            "resilience_drop_vs_4s": round(drop_2v2_vs_4s, 2) if ok_2v2 > 0 else None,
            "score_bot_fitness": s_fit,
            "candidate_avg_score": round(w_avg, 2),
            "candidate_avg_score_raw": w_avg,
            "opponent_avg_score": round(o_avg, 2),
            "opponent_avg_score_raw": o_avg,
            "score_delta_mean": round(dl_raw, 2),
            "score_delta_mean_raw": dl_raw,
            "leader_margin_mean": round(lm_raw, 2),
            "leader_margin_mean_raw": lm_raw,
            "personal_win_share": round(ws_raw, 4),
            "personal_win_share_raw": ws_raw,
            "personal_win_units_12_sum": w_u12_sum,
            "by_anchor": by_anchor_summary,
            "win_bot_fitness": w_fit,
            "failures": fails,
            "valid_4s": valid_4s,
            "valid_3v1": valid_3v1,
            "valid_both": valid_both,
        }
        anchor_desc = " ".join(f"{k[:6]}:{v['win_share']*100:.0f}%({v['delta']:+.1f})" for k, v in by_anchor_summary.items())
        res_str = f" | 2v2={s2v2_avg:.2f}(drop={drop_2v2_vs_4s:+.2f},win={s2v2_win*100:.0f}%)" if ok_2v2 > 0 else ""
        print(
            f"  => [CKPT-4S+3v1 {tag_name:10s}] 4S={s4_avg:.2f}(Win={s4_win_avg:.1f},Low={s4_low_avg:.1f},P10={s4_p10:.1f},>=40={s4_ge40*100:.0f}%,Pure0={s4_pure0*100:.0f}%,G={ck['arena_4s_leftover_gold']:.1f})"
            f"{res_str} | 3v1: 1W={w_avg:.2f} vs 3A={o_avg:.2f} (d={dl_raw:+.2f}, win={ws_raw*100:.1f}% [{anchor_desc}]) | "
            f"fitS={s_fit:.2f} fitW={w_fit:.2f} valid={valid_both}",
            flush=True,
        )
        return ck

    def _select_best_score_ckpt(
        pool_s: list[tuple[dict[str, Any], list[float]]]
    ) -> tuple[dict[str, Any], list[float]]:
        valid_s = [x for x in pool_s if x[0].get("valid_4s")]
        if not valid_s:
            return pool_s[0]
        if lower_tail_w > 0.0 or resilience_2v2_w > 0.0:
            return max(
                valid_s,
                key=lambda x: (
                    float(x[0].get("score_bot_fitness") or -999.0),
                    float(x[0].get("arena_4s_avg_raw") or -999.0),
                ),
            )
        return max(
            valid_s,
            key=lambda x: (float(x[0].get("arena_4s_avg_raw") or -999.0), float(x[0].get("arena_4s_realtime") or -999.0)),
        )

    def _select_best_win_ckpt(
        pool_w: list[tuple[dict[str, Any], list[float]]]
    ) -> tuple[dict[str, Any], list[float]]:
        valid_w = [x for x in pool_w if x[0].get("valid_3v1")]
        return max(
            valid_w,
            key=lambda x: (
                float(x[0].get("win_bot_fitness") or -999.0),
                float(x[0].get("personal_win_share_raw") or 0.0),
                float(x[0].get("leader_margin_mean_raw") or -999.0),
            ),
        ) if valid_w else pool_w[0]

    history: list[dict[str, Any]] = []
    ckpt_logs: list[dict[str, Any]] = []
    ckpts_score: list[tuple[dict[str, Any], list[float]]] = []
    ckpts_win: list[tuple[dict[str, Any], list[float]]] = []
    hof_score: list[tuple[float, list[float], str]] = []
    hof_win: list[tuple[float, list[float], str]] = []

    ck0 = _eval_4s_3v1_ckpt(
        "gen000", gen0_baseline_s_vec, gen0_baseline_w_vec,
        fixed_ckpt_4s_seeds, fixed_ckpt_3v1_seeds, gen0_baseline_s_vec,
    )
    ckpt_logs.append(ck0)
    ckpts_score.append((ck0, list(u_s)))
    ckpts_win.append((ck0, list(u_w)))
    if ck0.get("valid_4s"):
        hof_score.append((ck0["score_bot_fitness"], list(u_s), "gen000"))
    if ck0.get("valid_3v1"):
        hof_win.append((ck0["win_bot_fitness"], list(u_w), "gen000"))

    gen = 0
    last_eval_gen = 0
    while True:
        if deadline_ts is not None:
            if time.time() >= deadline_ts:
                print(f"[TIME-BUDGET] Reached target {args.duration_hours:.2f} hours after {gen} generations (4S+3v1).", flush=True)
                break
        else:
            if gen >= args.gens:
                break

        gen += 1
        step_in_cycle = ((gen - 1) % cycle_len) + 1
        cycle_idx = ((gen - 1) // cycle_len) + 1

        if step_in_cycle == 1 and gen > 1:
            m_s, v_s = [0.0] * dim, [0.0] * dim
            m_w, v_w = [0.0] * dim, [0.0] * dim
            adam_step_s = 0
            adam_step_w = 0
            if hof_score:
                u_s = clamp_u([0.65 * b + 0.35 * c for b, c in zip(hof_score[0][1], u_s)], specs)
            if hof_win:
                u_w = clamp_u([0.65 * b + 0.35 * c for b, c in zip(hof_win[0][1], u_w)], specs)
            print(f"[CYCLE {cycle_idx} RESTART @ Gen {gen:03d} (4S+3v1)] Reset Adam moments & re-anchored to HoF elites for sigma={args.sigma0:.2f}!", flush=True)

        frac = (step_in_cycle - 1) / max(1, cycle_len - 1)
        cos_w = 0.5 * (1.0 + math.cos(math.pi * frac))
        sigma = args.sigma_end + (args.sigma0 - args.sigma_end) * cos_w
        lr = args.lr_end + (args.lr0 - args.lr_end) * cos_w

        gdir = out_dir / f"gen_{gen:04d}"
        gdir.mkdir(parents=True, exist_ok=True)
        cfg_s_cur = gdir / "center_s.json"
        cfg_s_anchor = gdir / "anchor_s.json"
        cfg_s_cur.write_text(json.dumps(build_highdim_bundle(mode, u_to_vec(u_s, specs), f"g{gen}scur"), ensure_ascii=False), encoding="utf-8")
        cfg_s_anchor.write_text(json.dumps(build_highdim_bundle(mode, gen0_baseline_s_vec, f"g{gen}sanc"), ensure_ascii=False), encoding="utf-8")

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

            # 赛场 1：ScoreBot 引擎赛场（默认全 4S 镜像；启用抗干扰韧性时后 25% 方向在 2v2 对强干扰锚点同种子镜像对打）
            seed_4s = seed_gen.draw(1)[0]
            use_2v2_res_dir = (
                resilience_2v2_w > 0.0
                and disrupt_anchor is not None
                and k_idx >= max(1, int(round(k_dirs * 0.75)))
            )
            if use_2v2_res_dir and disrupt_anchor is not None:
                d_cfg = str(disrupt_anchor[1])
                s_pair = (1, 4) if ((gen + k_idx) % 2 == 0) else (2, 3)
                o_pair = (2, 3) if s_pair == (1, 4) else (1, 4)
                map_sa = {s_pair[0]: str(cfg_sp), s_pair[1]: str(cfg_sm), o_pair[0]: d_cfg, o_pair[1]: d_cfg}
                map_sb = {s_pair[0]: str(cfg_sm), s_pair[1]: str(cfg_sp), o_pair[0]: d_cfg, o_pair[1]: d_cfg}
                jobs.append({
                    "arena": "4s",
                    "sub_arena": "2v2_res",
                    "k_idx": k_idx,
                    "mirror": "A",
                    "tag": f"g{gen:03d}_2v2r_k{k_idx:02d}A",
                    "seed": seed_4s,
                    "sp_seats": (s_pair[0],),
                    "sm_seats": (s_pair[1],),
                    "seat_configs": [map_sa[1], map_sa[2], map_sa[3], map_sa[4]],
                    "out_json": gdir / f"4s_{k_idx:02d}A_{seed_4s}.json",
                })
                jobs.append({
                    "arena": "4s",
                    "sub_arena": "2v2_res",
                    "k_idx": k_idx,
                    "mirror": "B",
                    "tag": f"g{gen:03d}_2v2r_k{k_idx:02d}B",
                    "seed": seed_4s,
                    "sp_seats": (s_pair[1],),
                    "sm_seats": (s_pair[0],),
                    "seat_configs": [map_sb[1], map_sb[2], map_sb[3], map_sb[4]],
                    "out_json": gdir / f"4s_{k_idx:02d}B_{seed_4s}.json",
                })
            else:
                jobs.append({
                    "arena": "4s",
                    "sub_arena": "4s",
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
                    "sub_arena": "4s",
                    "k_idx": k_idx,
                    "mirror": "B",
                    "tag": f"g{gen:03d}_4s_k{k_idx:02d}B",
                    "seed": seed_4s,
                    "sp_seats": (2, 3),
                    "sm_seats": (1, 4),
                    "seat_configs": [str(cfg_sm), str(cfg_sp), str(cfg_sp), str(cfg_sm)],
                    "out_json": gdir / f"4s_{k_idx:02d}B_{seed_4s}.json",
                })

            # 赛场 2：3v1 共演化对抗（若启用多锚点池，则均匀轮换 [S_cur, *fixed_anchors]；否则保持原 [S_cur, gen000]）
            seed_3v1 = seed_gen.draw(1)[0]
            w_seat = ((gen - 1 + k_idx) % 4) + 1
            if fixed_anchors:
                opp_pool = [str(cfg_s_cur)] + [str(ap) for _, ap in fixed_anchors]
                opp_s_cfg = opp_pool[k_idx % len(opp_pool)]
            else:
                opp_s_cfg = str(cfg_s_cur) if (k_idx % 2 == 0) else str(cfg_s_anchor)
            jobs.append({
                "arena": "3v1",
                "k_idx": k_idx,
                "mirror": "A",
                "tag": f"g{gen:03d}_3v1_k{k_idx:02d}A",
                "seed": seed_3v1,
                "w_seat": w_seat,
                "seat_configs": [str(cfg_wp) if p == w_seat else opp_s_cfg for p in (1, 2, 3, 4)],
                "out_json": gdir / f"3v1_{k_idx:02d}A_{seed_3v1}.json",
            })
            jobs.append({
                "arena": "3v1",
                "k_idx": k_idx,
                "mirror": "B",
                "tag": f"g{gen:03d}_3v1_k{k_idx:02d}B",
                "seed": seed_3v1,
                "w_seat": w_seat,
                "seat_configs": [str(cfg_wm) if p == w_seat else opp_s_cfg for p in (1, 2, 3, 4)],
                "out_json": gdir / f"3v1_{k_idx:02d}B_{seed_3v1}.json",
            })

        elapsed_h = (time.time() - train_start_ts) / 3600.0
        rem_str = f"{max(0.0, args.duration_hours - elapsed_h):.2f}h left" if deadline_ts else f"target {args.gens}g"
        print(
            f"[Gen {gen:03d} | 4S+3v1 Cyc {cycle_idx}.{step_in_cycle:02d} | {elapsed_h:.2f}h ({rem_str})] "
            f"{k_dirs} bold dirs x (2x4S + 2x3v1) = {len(jobs)} games | dims={dim}, sigma={sigma:.3f}, lr={lr:.3f}",
            flush=True,
        )
        rows = run_batch_jobs(sim_cmd, f"gen{gen:03d}", mode, jobs, env, args.cwd, governor, err_dir, hard_errors)
        shutil.rmtree(gdir, ignore_errors=True)

        by_4s: dict[int, dict[str, dict[str, Any]]] = {}
        by_3v1: dict[int, dict[str, dict[str, Any]]] = {}
        for r in rows:
            if r.get("ok") is not True:
                continue
            if r.get("arena") == "4s":
                by_4s.setdefault(int(r["k_idx"]), {})[str(r["mirror"])] = r
            else:
                by_3v1.setdefault(int(r["k_idx"]), {})[str(r["mirror"])] = r

        valid_s_diffs: list[tuple[int, float]] = []
        valid_w_diffs: list[tuple[int, float]] = []
        b4_tots, b4_rts = [], []
        b3_w_tots, b3_s_tots, b3_w_wins = [], [], []

        for k_idx in range(k_dirs):
            p4 = by_4s.get(k_idx, {})
            if "A" in p4 and "B" in p4:
                ra4, rb4 = p4["A"], p4["B"]
                fs_a4, _, det_a4 = compute_seat_objectives(ra4)
                fs_b4, _, det_b4 = compute_seat_objectives(rb4)
                if len(fs_a4) == 4 and len(fs_b4) == 4:
                    def _shape_score(sc_val: float) -> float:
                        if lower_tail_w <= 0.0:
                            return sc_val
                        return sc_val - lower_tail_w * max(0.0, 30.0 - sc_val)

                    sp_seats_a = ra4["sp_seats"]
                    sm_seats_a = ra4["sm_seats"]
                    sp_seats_b = rb4["sp_seats"]
                    sm_seats_b = rb4["sm_seats"]
                    n_per_side = max(1, len(sp_seats_a) + len(sp_seats_b))
                    sp_sum = sum(_shape_score(fs_a4[p]) for p in sp_seats_a) + sum(_shape_score(fs_b4[p]) for p in sp_seats_b)
                    sm_sum = sum(_shape_score(fs_a4[p]) for p in sm_seats_a) + sum(_shape_score(fs_b4[p]) for p in sm_seats_b)
                    valid_s_diffs.append((k_idx, (sp_sum - sm_sum) / float(n_per_side)))
                    if ra4.get("sub_arena", "4s") == "4s":
                        for detx in (det_a4, det_b4):
                            for dv in detx.values():
                                b4_tots.append(dv["total"])
                                b4_rts.append(dv["realtime"])

            p3 = by_3v1.get(k_idx, {})
            if "A" in p3 and "B" in p3:
                ra3, rb3 = p3["A"], p3["B"]
                _, fw_a3, det_a3 = compute_seat_objectives(ra3, args.win_share_weight, args.leader_margin_weight)
                _, fw_b3, det_b3 = compute_seat_objectives(rb3, args.win_share_weight, args.leader_margin_weight)
                ws_seat = int(ra3["w_seat"])
                if len(fw_a3) == 4 and len(fw_b3) == 4:
                    valid_w_diffs.append((k_idx, fw_a3[ws_seat] - fw_b3[ws_seat]))
                    for detx in (det_a3, det_b3):
                        b3_w_tots.append(detx[ws_seat]["total"])
                        b3_w_wins.append(detx[ws_seat]["win_share"])
                        for p in (1, 2, 3, 4):
                            if p != ws_seat:
                                b3_s_tots.append(detx[p]["total"])

        if not valid_s_diffs and not valid_w_diffs:
            print(f"  [WARN Gen {gen:03d}] No valid paired 4S/3v1 diffs; skipping update.", flush=True)
            continue

        step_s = 0.0
        step_w = 0.0
        std_s = 0.0
        std_w = 0.0
        if valid_s_diffs:
            adam_step_s += 1
            u_s, std_s, step_s, _ = adamw_step_population(
                u_s, m_s, v_s, valid_s_diffs, eff_eps_s_list, specs, curve_groups,
                adam_step_s, lr, args.weight_decay, args.curve_smooth,
            )
        if valid_w_diffs:
            adam_step_w += 1
            u_w, std_w, step_w, _ = adamw_step_population(
                u_w, m_w, v_w, valid_w_diffs, eff_eps_w_list, specs, curve_groups,
                adam_step_w, lr, args.weight_decay, args.curve_smooth,
            )

        s4_g_avg = sum(b4_tots) / max(1, len(b4_tots))
        s4_g_rt = sum(b4_rts) / max(1, len(b4_rts))
        w3_g_avg = sum(b3_w_tots) / max(1, len(b3_w_tots))
        s3_g_avg = sum(b3_s_tots) / max(1, len(b3_s_tots))
        w3_g_win = sum(b3_w_wins) / max(1, len(b3_w_wins)) if b3_w_wins else 0.25
        l2_sw = math.sqrt(sum((a - b) ** 2 for a, b in zip(u_s, u_w)) / dim)

        history.append({
            "gen": gen,
            "cycle": cycle_idx,
            "elapsed_hours": round((time.time() - train_start_ts) / 3600.0, 3),
            "sigma": round(sigma, 4),
            "lr": round(lr, 4),
            "valid_s_dirs": len(valid_s_diffs),
            "valid_w_dirs": len(valid_w_diffs),
            "gen_4s_avg": round(s4_g_avg, 2),
            "gen_4s_rt": round(s4_g_rt, 2),
            "gen_3v1_w_avg": round(w3_g_avg, 2),
            "gen_3v1_s_avg": round(s3_g_avg, 2),
            "gen_3v1_w_win_share": round(w3_g_win, 4),
            "std_s": round(std_s, 2),
            "std_w": round(std_w, 2),
            "step_rms_s": round(step_s, 4),
            "step_rms_w": round(step_w, 4),
            "pop_divergence_rms": round(l2_sw, 4),
        })
        print(
            f"  [Gen {gen:03d}] 4S: avg={s4_g_avg:.2f} RT={s4_g_rt:.2f} | "
            f"3v1: 1W={w3_g_avg:.2f} vs 3S={s3_g_avg:.2f} (delta={w3_g_avg - s3_g_avg:+.2f}, W_win={w3_g_win*100:.1f}%) | "
            f"step_S={step_s:.4f} step_W={step_w:.4f} div={l2_sw:.4f}",
            flush=True,
        )

        need_eval = (gen % args.eval_every == 0) or (deadline_ts is None and gen == args.gens)
        if need_eval:
            last_eval_gen = gen
            ck = _eval_4s_3v1_ckpt(
                f"gen{gen:03d}", u_to_vec(u_s, specs), u_to_vec(u_w, specs),
                fixed_ckpt_4s_seeds, fixed_ckpt_3v1_seeds, gen0_baseline_s_vec,
            )
            ckpt_logs.append(ck)
            if ck.get("valid_4s"):
                ckpts_score.append((ck, list(u_s)))
                hof_score.append((ck["score_bot_fitness"], list(u_s), ck["tag"]))
                hof_score.sort(key=lambda x: x[0], reverse=True)
                del hof_score[6:]
            if ck.get("valid_3v1"):
                ckpts_win.append((ck, list(u_w)))
                hof_win.append((ck["win_bot_fitness"], list(u_w), ck["tag"]))
                hof_win.sort(key=lambda x: x[0], reverse=True)
                del hof_win[6:]

            if ck.get("valid_both") and args.challenger_every > 0 and gen % args.challenger_every == 0 and len(hof_score) >= 2 and len(hof_win) >= 2:
                chal_s = synthesize_bold_challenger([x[1] for x in hof_score], u_s, specs, blocks, rng)
                chal_w = synthesize_bold_challenger([x[1] for x in hof_win], u_w, specs, blocks, rng)
                # 挑战者与常规检查点使用完全相同的局数与种子，消除小样本偶然高分劫持
                ck_chal = _eval_4s_3v1_ckpt(
                    f"chal{gen:03d}", u_to_vec(chal_s, specs), u_to_vec(chal_w, specs),
                    fixed_ckpt_4s_seeds, fixed_ckpt_3v1_seeds, gen0_baseline_s_vec,
                )
                ckpt_logs.append(ck_chal)
                jumped = []
                if ck_chal.get("valid_4s") and ck_chal["score_bot_fitness"] > ck["score_bot_fitness"] + 0.25:
                    u_s = list(chal_s)
                    m_s, v_s = [0.0] * dim, [0.0] * dim
                    adam_step_s = 0
                    ckpts_score.append((ck_chal, list(chal_s)))
                    hof_score.append((ck_chal["score_bot_fitness"], list(chal_s), ck_chal["tag"]))
                    hof_score.sort(key=lambda x: x[0], reverse=True)
                    del hof_score[6:]
                    jumped.append(f"ScoreBot->{ck_chal['score_bot_fitness']:.2f}")
                if ck_chal.get("valid_3v1") and ck_chal["win_bot_fitness"] > ck["win_bot_fitness"] + 0.35:
                    u_w = list(chal_w)
                    m_w, v_w = [0.0] * dim, [0.0] * dim
                    adam_step_w = 0
                    ckpts_win.append((ck_chal, list(chal_w)))
                    hof_win.append((ck_chal["win_bot_fitness"], list(chal_w), ck_chal["tag"]))
                    hof_win.sort(key=lambda x: x[0], reverse=True)
                    del hof_win[6:]
                    jumped.append(f"WinBot->{ck_chal['win_bot_fitness']:.2f}")
                if jumped:
                    print(f"  *** [BOLD LEAP 4S+3v1 ACCEPTED @ Gen {gen:03d}] {', '.join(jumped)} ***", flush=True)

            live_s_ck, live_u_s = _select_best_score_ckpt(ckpts_score)
            live_w_ck, live_u_w = _select_best_win_ckpt(ckpts_win)
            live_s_tag = live_s_ck["tag"]
            live_w_tag = live_w_ck["tag"]
            live_s_vec = dict(gen0_baseline_s_vec) if live_s_tag == "gen000" else u_to_vec(live_u_s, specs)
            live_w_vec = dict(gen0_baseline_w_vec) if live_w_tag == "gen000" else u_to_vec(live_u_w, specs)
            atomic_write_json(out_dir / "live_score_bundle.json", build_highdim_bundle(mode, live_s_vec, "score_live"))
            atomic_write_json(out_dir / "live_win_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_3v1_live"))
            atomic_write_json(out_dir / "live_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_3v1_live"))
            atomic_write_json(out_dir / "summary_live.json", {
                "task": "highdim_bold_dual_4s_3v1_coevo_es_live",
                "mode": mode,
                "win_arena": "3v1",
                "freeze_score": False,
                "total_dims": dim,
                "curve_dims": curve_dims,
                "cond_dims": cond_dims,
                "latest_gen": gen,
                "elapsed_hours": round((time.time() - train_start_ts) / 3600.0, 3),
                "target_duration_hours": args.duration_hours,
                "total_unique_seeds": len(seed_gen.used),
                "best_score_ckpt_tag": live_s_tag,
                "best_win_ckpt_tag": live_w_tag,
                "gen0_eval": ck0,
                "best_score_ckpt_eval": live_s_ck,
                "best_win_ckpt_eval": live_w_ck,
                "checkpoints": ckpt_logs,
                "history_tail": history[-60:],
                "best_score_vec": live_s_vec,
                "best_win_vec": live_w_vec,
                "best_vec": live_w_vec,
                "hard_error_count": len(hard_errors),
            })

    # 若按时间预算提前结束且最后一代尚未验收，补验最终中心以免遗漏
    if gen > last_eval_gen:
        ck_last = _eval_4s_3v1_ckpt(
            f"gen{gen:03d}_final", u_to_vec(u_s, specs), u_to_vec(u_w, specs),
            fixed_ckpt_4s_seeds, fixed_ckpt_3v1_seeds, gen0_baseline_s_vec,
        )
        ckpt_logs.append(ck_last)
        if ck_last.get("valid_4s"):
            ckpts_score.append((ck_last, list(u_s)))
        if ck_last.get("valid_3v1"):
            ckpts_win.append((ck_last, list(u_w)))

    # 最终候选与独立留出集盲测（先跑完全部 4S + 3v1 盲测，再统一按全局零硬报错严格裁定晋级）
    best_s_ck, best_u_s = _select_best_score_ckpt(ckpts_score)
    best_w_ck, best_u_w = _select_best_win_ckpt(ckpts_win)
    cand_s_tag = best_s_ck["tag"]
    cand_w_tag = best_w_ck["tag"]
    cand_score_vec = dict(gen0_baseline_s_vec) if cand_s_tag == "gen000" else u_to_vec(best_u_s, specs)
    cand_win_vec = dict(gen0_baseline_w_vec) if cand_w_tag == "gen000" else u_to_vec(best_u_w, specs)

    cand_score_cfg = out_dir / "candidate_score_bundle.json"
    cand_win_cfg = out_dir / "candidate_win_bundle.json"
    atomic_write_json(cand_score_cfg, build_highdim_bundle(mode, cand_score_vec, f"cand_4s_{cand_s_tag}"))
    atomic_write_json(cand_win_cfg, build_highdim_bundle(mode, cand_win_vec, f"cand_3v1_{cand_w_tag}"))
    quiz_s = run_quiz_gate(sim_cmd, cand_score_cfg, env, args.cwd)
    quiz_w = run_quiz_gate(sim_cmd, cand_win_cfg, env, args.cwd)
    print(f"[QUIZ {mode} 4S+3v1] ScoreBot({cand_s_tag})={quiz_s[1]}/{quiz_s[2]} | WinBot({cand_w_tag})={quiz_w[1]}/{quiz_w[2]}", flush=True)

    planned_blind_4s = max(8, int(args.blind_games))
    planned_rot_seeds = max(4, int(args.blind_games) // 4)
    blind_seeds_4s = list(seed_gen.draw(planned_blind_4s))
    blind_4s_cand = _eval_4s_only("final_blind_4s_cand", cand_score_vec, blind_seeds_4s)
    blind_4s_gen0 = _eval_4s_only("final_blind_4s_gen0", gen0_baseline_s_vec, blind_seeds_4s)

    score_pre_ok = (
        quiz_s[0]
        and bool(manifest_report.get("passed"))
        and cand_s_tag != "gen000"
        and bool(blind_4s_cand.get("valid_4s"))
        and bool(blind_4s_gen0.get("valid_4s"))
        and int(blind_4s_cand["arena_4s_total_score_sum"]) > int(blind_4s_gen0["arena_4s_total_score_sum"])
    )
    provisional_score_vec = cand_score_vec if score_pre_ok else dict(gen0_baseline_s_vec)

    holdout_vs_s_seeds = list(seed_gen.draw(planned_rot_seeds))
    holdout_vs_g0_seeds = list(seed_gen.draw(planned_rot_seeds))
    rot_vs_best_s = evaluate_fixed_opponent_seat_rotation(
        "final_3v1_vs_bestS", mode, cand_win_vec, provisional_score_vec, holdout_vs_s_seeds,
        out_dir, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
    )
    rot_vs_gen0 = evaluate_fixed_opponent_seat_rotation(
        "final_3v1_vs_gen0", mode, cand_win_vec, gen0_baseline_w_vec, holdout_vs_g0_seeds,
        out_dir, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
    )
    rot_vs_anchors: dict[str, dict[str, Any]] = {}
    for aname, apath in fixed_anchors:
        a_seeds = list(seed_gen.draw(planned_rot_seeds))
        rot_vs_anchors[aname] = evaluate_fixed_opponent_seat_rotation(
            f"final_3v1_vs_{aname}", mode, cand_win_vec, None, a_seeds,
            out_dir, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
            fixed_opp_cfg_path=apath,
        )

    # 所有留出集与测试全部跑完后再统一做零硬错误裁定（P1-11 修复）
    reasons_s: list[str] = []
    if len(hard_errors) > 0:
        reasons_s.append(f"hard_errors={len(hard_errors)}")
    if not quiz_s[0]:
        reasons_s.append(f"quiz_failed={quiz_s[1]}/{quiz_s[2]}")
    if not manifest_report.get("passed"):
        reasons_s.append("manifest_invalid")
    if cand_s_tag == "gen000":
        reasons_s.append("no_trained_candidate_beat_gen0_on_ckpt")
    if not blind_4s_cand.get("valid_4s") or not blind_4s_gen0.get("valid_4s"):
        reasons_s.append(f"blind_4s_incomplete:cand={blind_4s_cand.get('ok_4s')},gen0={blind_4s_gen0.get('ok_4s')}")
    elif int(blind_4s_cand["arena_4s_total_score_sum"]) <= int(blind_4s_gen0["arena_4s_total_score_sum"]):
        reasons_s.append(f"blind_4s_no_gain:{blind_4s_cand['arena_4s_avg_raw']:.3f}<={blind_4s_gen0['arena_4s_avg_raw']:.3f}")

    promoted_score = len(reasons_s) == 0
    promoted_s_tag = cand_s_tag if promoted_score else "gen000"
    final_score_vec = cand_score_vec if promoted_score else dict(gen0_baseline_s_vec)

    reasons_w: list[str] = []
    if len(hard_errors) > 0:
        reasons_w.append(f"hard_errors={len(hard_errors)}")
    if not quiz_w[0]:
        reasons_w.append(f"quiz_failed={quiz_w[1]}/{quiz_w[2]}")
    if not manifest_report.get("passed"):
        reasons_w.append("manifest_invalid")
    if cand_w_tag == "gen000":
        reasons_w.append("no_trained_candidate_beat_gen0_on_ckpt")

    if fixed_anchors:
        # 多锚点晋级门禁：vs_bestS 达标 + 多锚点池均值达标 + 无任一固定锚点严重崩盘
        rot_checks: list[tuple[str, dict[str, Any], bool]] = [("vs_bestS", rot_vs_best_s, True)]
        for aname, adoc in rot_vs_anchors.items():
            rot_checks.append((f"vs_{aname}", adoc, False))
        pool_u12 = 0
        pool_base = 0
        pool_dnum = 0
        pool_games = 0
        for rot_lbl, rot_doc, is_strict_single in rot_checks:
            r_ok = int(rot_doc.get("games_succeeded") or 0)
            r_tot = int(rot_doc.get("games_total") or 0)
            r_comp = int(rot_doc.get("complete_seed_clusters") or 0)
            r_u12 = int(rot_doc.get("personal_win_units_12_sum") or 0)
            r_base = 3 * r_ok
            r_dnum = int(rot_doc.get("score_delta_num_sum") or 0)
            r_dmean = float(rot_doc.get("score_delta_mean_raw") or 0.0)
            r_share = float(rot_doc.get("personal_win_share_raw") or 0.0)
            if r_tot != 4 * planned_rot_seeds or r_ok != r_tot or r_comp != planned_rot_seeds or len(rot_doc.get("failures") or []) > 0:
                reasons_w.append(f"rot_{rot_lbl}_incomplete:{r_ok}/{r_tot}(clusters={r_comp}/{planned_rot_seeds})")
            else:
                if not is_strict_single:
                    pool_u12 += r_u12
                    pool_base += r_base
                    pool_dnum += r_dnum
                    pool_games += r_ok
                    if r_share < 0.1875:
                        reasons_w.append(f"rot_{rot_lbl}_anchor_collapsed:{r_share:.4f}<0.1875")
                    if r_dmean < -1.00:
                        reasons_w.append(f"rot_{rot_lbl}_delta_collapsed:{r_dmean:+.3f}<-1.000")
                else:
                    if r_u12 < r_base:
                        reasons_w.append(f"rot_{rot_lbl}_win_share_below_baseline:{r_share:.4f}<0.2500(u12={r_u12}<{r_base})")
                    elif r_u12 == r_base and r_dnum <= 0:
                        reasons_w.append(f"rot_{rot_lbl}_tied_without_delta:{r_share:.4f}(delta={r_dmean:+.3f})")
                    if r_dmean < -0.50:
                        reasons_w.append(f"rot_{rot_lbl}_delta_collapsed:{r_dmean:+.3f}<-0.500")
        if pool_games > 0:
            pool_share = pool_u12 / (12.0 * pool_games)
            pool_delta = pool_dnum / (3.0 * pool_games)
            if pool_u12 < pool_base:
                reasons_w.append(f"rot_anchor_pool_below_baseline:{pool_share:.4f}<0.2500(u12={pool_u12}<{pool_base})")
            elif pool_u12 == pool_base and pool_dnum <= 0:
                reasons_w.append(f"rot_anchor_pool_tied_without_delta:{pool_share:.4f}(delta={pool_delta:+.3f})")
    else:
        for rot_lbl, rot_doc in (("vs_bestS", rot_vs_best_s), ("vs_gen0", rot_vs_gen0)):
            r_ok = int(rot_doc.get("games_succeeded") or 0)
            r_tot = int(rot_doc.get("games_total") or 0)
            r_comp = int(rot_doc.get("complete_seed_clusters") or 0)
            r_u12 = int(rot_doc.get("personal_win_units_12_sum") or 0)
            r_base = 3 * r_ok
            r_dnum = int(rot_doc.get("score_delta_num_sum") or 0)
            r_dmean = float(rot_doc.get("score_delta_mean_raw") or 0.0)
            r_share = float(rot_doc.get("personal_win_share_raw") or 0.0)
            if r_tot != 4 * planned_rot_seeds or r_ok != r_tot or r_comp != planned_rot_seeds or len(rot_doc.get("failures") or []) > 0:
                reasons_w.append(f"rot_{rot_lbl}_incomplete:{r_ok}/{r_tot}(clusters={r_comp}/{planned_rot_seeds})")
            else:
                if r_u12 < r_base:
                    reasons_w.append(f"rot_{rot_lbl}_win_share_below_baseline:{r_share:.4f}<0.2500(u12={r_u12}<{r_base})")
                elif r_u12 == r_base and r_dnum <= 0:
                    reasons_w.append(f"rot_{rot_lbl}_tied_without_delta:{r_share:.4f}(delta={r_dmean:+.3f})")
                if r_dmean < -0.50:
                    reasons_w.append(f"rot_{rot_lbl}_delta_collapsed:{r_dmean:+.3f}<-0.500")

    promoted_win = len(reasons_w) == 0
    promoted_w_tag = cand_w_tag if promoted_win else "gen000"
    final_win_vec = cand_win_vec if promoted_win else dict(gen0_baseline_w_vec)

    promotion_gate = {
        "win_arena": "3v1",
        "dual_arena": "4s+3v1",
        "promoted_score": promoted_score,
        "promoted_win": promoted_win,
        "score_rejection_reasons": reasons_s,
        "win_rejection_reasons": reasons_w,
        "candidate_score_tag": cand_s_tag,
        "candidate_win_tag": cand_w_tag,
        "retained_baseline_tag": "gen000",
    }

    atomic_write_json(out_dir / "best_score_bundle.json", build_highdim_bundle(mode, final_score_vec, f"promoted_4s_{promoted_s_tag}"))
    atomic_write_json(out_dir / "best_win_bundle.json", build_highdim_bundle(mode, final_win_vec, f"promoted_3v1_{promoted_w_tag}"))
    atomic_write_json(out_dir / "best_bundle.json", build_highdim_bundle(mode, final_win_vec, f"promoted_3v1_{promoted_w_tag}"))
    if not promoted_score:
        atomic_write_json(out_dir / "rejected_candidate_score_bundle.json", build_highdim_bundle(mode, cand_score_vec, f"rejected_4s_{cand_s_tag}"))
    if not promoted_win:
        atomic_write_json(out_dir / "rejected_candidate_win_bundle.json", build_highdim_bundle(mode, cand_win_vec, f"rejected_3v1_{cand_w_tag}"))

    elapsed_total_h = round((time.time() - train_start_ts) / 3600.0, 3)
    summary = {
        "task": "highdim_bold_dual_4s_3v1_coevo_es",
        "mode": mode,
        "win_arena": "3v1",
        "freeze_score": False,
        "init": args.init,
        "total_dims": dim,
        "curve_dims": curve_dims,
        "non_curve_dims": non_curve_dims,
        "ent_style_cond_dims": cond_dims,
        "completed_gens": gen,
        "elapsed_hours": elapsed_total_h,
        "best_score_ckpt_tag": promoted_s_tag,
        "best_win_ckpt_tag": promoted_w_tag,
        "candidate_score_ckpt_tag": cand_s_tag,
        "candidate_win_ckpt_tag": cand_w_tag,
        "manifest_report": manifest_report,
        "blind_4s_cand_eval": blind_4s_cand,
        "blind_4s_gen0_eval": blind_4s_gen0,
        "fixed_opponent_win_rotation_vs_bestS": rot_vs_best_s,
        "fixed_opponent_win_rotation_vs_gen0": rot_vs_gen0,
        "fixed_opponent_win_rotation_vs_anchors": rot_vs_anchors,
        "promotion_gate": promotion_gate,
        "gen0_eval": ck0,
        "candidate_score_ckpt_eval": best_s_ck,
        "candidate_win_ckpt_eval": best_w_ck,
        "quiz_score_bot": {"passed": quiz_s[0], "score": quiz_s[1], "total": quiz_s[2]},
        "quiz_win_bot": {"passed": quiz_w[0], "score": quiz_w[1], "total": quiz_w[2]},
        "history": history,
        "checkpoints": ckpt_logs,
        "best_score_vec": final_score_vec,
        "best_win_vec": final_win_vec,
        "best_vec": final_win_vec,
        "total_unique_seeds": len(seed_gen.used),
        "hard_error_count": len(hard_errors),
        "hard_errors": hard_errors,
    }
    atomic_write_json(out_dir / "summary.json", summary)

    report_lines = [
        f"# 高维（`{dim}` 维）`4S 纯引擎 + 3v1(3S vs 1W)` 双赛场共演化训练报告（模式：`{mode}`）",
        "",
        f"- 累计演进：**`{gen}` 代**（耗时 `{elapsed_total_h:.2f}` 小时，独立种子 `{len(seed_gen.used)}` 局，硬报错 **`{len(hard_errors)}`**）",
        f"- 候选检查点：Score=`{cand_s_tag}` | Win=`{cand_w_tag}`；**正式晋级结果**：Score=`{promoted_score}`（生效 `{promoted_s_tag}`，拒晋原因 `{reasons_s}`） | Win=`{promoted_win}`（生效 `{promoted_w_tag}`，拒晋原因 `{reasons_w}`）",
        f"- Quiz 门禁：ScoreBot `{quiz_s[1]}/{quiz_s[2]}` | WinBot `{quiz_w[1]}/{quiz_w[2]}`",
        f"- **最终 4S 同种子配对盲测（{blind_4s_cand['ok_4s']} 局）**：候选均分 **`{blind_4s_cand['arena_4s_avg']:.2f}`** vs gen000 **`{blind_4s_gen0['arena_4s_avg']:.2f}`**（差值 `{blind_4s_cand['arena_4s_avg_raw'] - blind_4s_gen0['arena_4s_avg_raw']:+.2f}`）",
        f"- **最终 3v1 vs 最终 ScoreBot 四席位轮换（{rot_vs_best_s.get('games_succeeded')}/{rot_vs_best_s.get('games_total')} 局）**：1W=`{rot_vs_best_s.get('candidate_avg_score')}` vs 3S=`{rot_vs_best_s.get('opponent_avg_score')}`（delta `{float(rot_vs_best_s.get('score_delta_mean_raw') or 0.0):+.2f}`，win_share `{float(rot_vs_best_s.get('personal_win_share_raw') or 0.0)*100:.2f}%`）",
        f"- **最终 3v1 vs gen000 四席位轮换（{rot_vs_gen0.get('games_succeeded')}/{rot_vs_gen0.get('games_total')} 局）**：1W=`{rot_vs_gen0.get('candidate_avg_score')}` vs 3S=`{rot_vs_gen0.get('opponent_avg_score')}`（delta `{float(rot_vs_gen0.get('score_delta_mean_raw') or 0.0):+.2f}`，win_share `{float(rot_vs_gen0.get('personal_win_share_raw') or 0.0)*100:.2f}%`）",
    ]
    for aname, adoc in rot_vs_anchors.items():
        report_lines.append(
            f"- **最终 3v1 vs 锚点 `{aname}` 四席位轮换（{adoc.get('games_succeeded')}/{adoc.get('games_total')} 局）**："
            f"1W=`{adoc.get('candidate_avg_score')}` vs 3A=`{adoc.get('opponent_avg_score')}`"
            f"（delta `{float(adoc.get('score_delta_mean_raw') or 0.0):+.2f}`，win_share `{float(adoc.get('personal_win_share_raw') or 0.0)*100:.2f}%`）"
        )
    (out_dir / "report.md").write_text("\n".join(report_lines) + "\n", encoding="utf-8")
    print(
        f"[DONE Dual-4S+3v1-ES mode={mode}] 4S={blind_4s_cand['arena_4s_avg']:.2f} vs gen0={blind_4s_gen0['arena_4s_avg']:.2f} | "
        f"3v1(vsS)={float(rot_vs_best_s.get('personal_win_share_raw') or 0.0)*100:.1f}% "
        f"3v1(vsG0)={float(rot_vs_gen0.get('personal_win_share_raw') or 0.0)*100:.1f}% | "
        f"promoted(S={promoted_score},W={promoted_win}) hard_errors={len(hard_errors)}",
        flush=True,
    )

    if getattr(args, "post_comprehensive_eval", False):
        eval_script = Path(__file__).resolve().parent / "eval_enterprise_comprehensive.py"
        if eval_script.is_file():
            comp_out = out_dir / "comprehensive_final"
            cand_args = [
                f"ScoreBot_{promoted_s_tag}={out_dir / 'best_score_bundle.json'}",
                f"WinBot_{promoted_w_tag}={out_dir / 'best_win_bundle.json'}",
            ]
            if not promoted_win and (out_dir / "rejected_candidate_win_bundle.json").is_file():
                cand_args.append(f"RejWin_{cand_w_tag}={out_dir / 'rejected_candidate_win_bundle.json'}")
            anchors_dir = fixed_anchors[0][1].parent if fixed_anchors else (out_dir / "anchors")
            cmd_eval = [
                sys.executable, str(eval_script),
                "--mode", mode,
                "--sim-exe", args.sim_exe,
                "--dotnet-exe", args.dotnet_exe,
                "--cwd", args.cwd,
                "--out-dir", str(comp_out),
                "--anchors-dir", str(anchors_dir),
                "--games-4s", "24",
                "--seeds-1v3", "6",
                "--seeds-2v2", "8",
                "--games-audit", "8",
                "--idle-max-cores", str(args.idle_max_cores),
                "--build-max-cores", str(args.build_max_cores),
                "--title", f"企业扩 {dim} 维综合训练终评 5 维报告（{out_dir.name}）",
                "--candidates", *cand_args,
            ]
            print(f"[POST-EVAL] Launching 5-dimension comprehensive evaluation -> {comp_out}", flush=True)
            subprocess.run(cmd_eval, cwd=args.cwd, env=env, check=False)


def main() -> None:
    p = argparse.ArgumentParser(description="高维全模式 4S纯引擎 + 3v1/2v2对抗双赛场大胆共演化 ES 训练器")
    p.add_argument("--mode", required=True, help="core | enterprise | infected | entrepreneur")
    p.add_argument("--init", choices=["factory", "neutral", "random"], default="factory")
    p.add_argument("--init-summary", default="", help="可选：从既有 summary.json / summary_live.json 热启动")
    p.add_argument("--init-w-from-score", action="store_true", help="热启动时将 WinBot 也从 init-summary 的 best_score_vec 初始化")
    p.add_argument("--win-arena", choices=["2v2", "3v1"], default="2v2", help="胜率种群训练/验收赛场：2v2（默认）或 3v1（3S vs 1W 同种子同席位）")
    p.add_argument("--freeze-score", action="store_true", help="在 3v1 模式下冻结 ScoreBot 作为 3S 固定陪练，集中全部算力训练 WinBot")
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
    p.add_argument("--build-cpu-cap-pct", type=float, default=71.0, help="增量编译队列运行期间整机总 CPU 百分比红线（必须 < load_guard 80%%）")
    p.add_argument("--min-mem-gib", type=float, default=24.0, help="低于该可用内存 GiB 时暂停派生（高于 load_guard 20 GiB）")
    p.add_argument("--job-timeout-sec", type=float, default=0.0, help="单局活跃超时秒数（<=0 时按模式自动选择：core=360s / enterprise=600s / infected,entrepreneur=900s）")
    p.add_argument("--seed", type=int, default=20261212)
    p.add_argument("--anchor-bundles", default="", help="可选：逗号分隔的多风格固定锚点池 name=path,...（启用 1v3 多锚点抗压与 2v2 抗干扰训练/验收）")
    p.add_argument("--lower-tail-weight", type=float, default=0.0, help="可选：4S 席位下限分护底权重（防止每桌必崩 1-2 家，推荐 0.15）")
    p.add_argument("--resilience-2v2-weight", type=float, default=0.0, help="可选：2v2 对抗强干扰锚点掉分差护栏权重（防和平共谋脆皮，推荐 0.20）")
    p.add_argument("--post-comprehensive-eval", action="store_true", help="训练结束后自动调用 eval_enterprise_comprehensive.py 产出全 5 维终评报告")
    p.add_argument("--dry-run", action="store_true")
    args = p.parse_args()

    # 参数合法性前置校验（P2-14：在创建输出目录或启动子进程前即刻拒绝非法参数）
    valid_modes = {"core", "enterprise", "infected", "standard", "enterprise_infected", "entrepreneur"}
    if args.mode not in valid_modes:
        p.error(f"--mode must be one of {sorted(valid_modes)}, got {args.mode!r}")
    if args.eval_every <= 0:
        p.error(f"--eval-every must be > 0, got {args.eval_every}")
    if args.pairs_per_gen <= 0:
        p.error(f"--pairs-per-gen must be > 0, got {args.pairs_per_gen}")
    if args.cycle_gens <= 0:
        p.error(f"--cycle-gens must be > 0, got {args.cycle_gens}")
    if args.duration_hours < 0.0:
        p.error(f"--duration-hours must be >= 0, got {args.duration_hours}")
    if args.duration_hours <= 0.0 and args.gens <= 0:
        p.error(f"--gens must be > 0 when --duration-hours <= 0, got {args.gens}")
    if args.sigma0 <= 0.0 or args.sigma_end < 0.0:
        p.error(f"--sigma0 must be > 0 and --sigma-end >= 0, got ({args.sigma0}, {args.sigma_end})")
    if args.lr0 <= 0.0 or args.lr_end < 0.0:
        p.error(f"--lr0 must be > 0 and --lr-end >= 0, got ({args.lr0}, {args.lr_end})")
    if args.ckpt_4s_games < 4 or args.ckpt_games < 4 or args.blind_games < 4:
        p.error(f"--ckpt-4s-games, --ckpt-games, --blind-games must all be >= 4")

    global _CLI_JOB_TIMEOUT_OVERRIDE_SEC
    _CLI_JOB_TIMEOUT_OVERRIDE_SEC = float(args.job_timeout_sec) if args.job_timeout_sec and args.job_timeout_sec > 0.0 else 0.0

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
        if args.win_arena == "3v1" and args.freeze_score:
            arena_desc = "3S-vs-1W Dedicated (Frozen ScoreBot)"
        elif args.win_arena == "3v1":
            arena_desc = "Dual-Arena (4S Engine + 3v1 CoEvo)"
        else:
            arena_desc = "Dual-Arena (4S Engine + 2v2 CoEvo)"
        games_per_gen = (2 * args.pairs_per_gen) if (args.win_arena == "3v1" and args.freeze_score) else (4 * args.pairs_per_gen)
        print(
            f"[DRY-RUN Bold-DualArena-ES mode={mode}] {arena_desc} | "
            f"total_dims={dim} (curve_dims={curve_dims}, non_curve_dims={non_curve_dims}, ent_style_cond_dims={cond_dims}) | "
            f"blocks={ {bk: len(v) for bk, v in blocks.items()} } | "
            f"dirs_per_gen={args.pairs_per_gen} ({games_per_gen} CRN games/gen) | "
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
        init_w = dict(init_s) if args.init_w_from_score else {**fac_vec, **(prev_sum.get("best_win_vec") or prev_sum["best_vec"])}
        u_s = clamp_u(vec_to_u(init_s, specs), specs)
        u_w = clamp_u(vec_to_u(init_w, specs), specs)
        # 规范化热启动基线与初始优化中心严格对齐（避免旧模式残留键或越界历史值与优化中心分叉）
        gen0_baseline_s_vec = u_to_vec(u_s, specs)
        gen0_baseline_w_vec = u_to_vec(u_w, specs)
        print(
            f"[INIT] Warm-started S & W from {args.init_summary} (init_w_from_score={args.init_w_from_score}) "
            f"+ new {cond_dims} conditional dims ({dim} total dims)",
            flush=True,
        )
    elif args.init == "factory":
        u_s = clamp_u(vec_to_u(fac_vec, specs), specs)
        u_w = clamp_u(vec_to_u(fac_vec, specs), specs)
        # M11-01: 保留未裁切的原始工厂向量作为 gen000 与拒晋留任基线，绝不因失败清单或窄搜索域静默改写合法工厂基线
        gen0_baseline_s_vec = dict(fac_vec)
        gen0_baseline_w_vec = dict(fac_vec)
        print(f"[INIT] Warm-started S & W from live C# ValueProfileFactory ({mode}, {dim} dims, cond_dims={cond_dims})", flush=True)
    elif args.init == "random":
        u_s = clamp_u(vec_to_u({k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}, specs), specs)
        u_w = clamp_u(vec_to_u({k: rng.uniform(lo, hi) for k, _, lo, hi, _ in specs}, specs), specs)
        gen0_baseline_s_vec = u_to_vec(u_s, specs)
        gen0_baseline_w_vec = u_to_vec(u_w, specs)
        print(f"[INIT] Bold uniform random start across {dim} dims", flush=True)
    else:
        u_s = [0.0] * dim
        u_w = [0.0] * dim
        gen0_baseline_s_vec = u_to_vec(u_s, specs)
        gen0_baseline_w_vec = u_to_vec(u_w, specs)
        print(f"[INIT] Neutral start across {dim} dims", flush=True)

    if args.win_arena == "3v1" and args.freeze_score:
        run_3v1_win_training(
            args=args,
            mode=mode,
            specs=specs,
            blocks=blocks,
            curve_groups=curve_groups,
            curve_dims=curve_dims,
            non_curve_dims=non_curve_dims,
            cond_dims=cond_dims,
            sim_cmd=sim_cmd,
            env=env,
            out_dir=out_dir,
            err_dir=err_dir,
            governor=governor,
            rng=rng,
            seed_gen=seed_gen,
            hard_errors=hard_errors,
            train_start_ts=train_start_ts,
            deadline_ts=deadline_ts,
            manifest_report=manifest_report,
            u_s=u_s,
            u_w=u_w,
            gen0_baseline_s_vec=gen0_baseline_s_vec,
            gen0_baseline_w_vec=gen0_baseline_w_vec,
        )
        return

    if args.win_arena == "3v1":
        run_dual_4s_3v1_training(
            args=args,
            mode=mode,
            specs=specs,
            blocks=blocks,
            curve_groups=curve_groups,
            curve_dims=curve_dims,
            non_curve_dims=non_curve_dims,
            cond_dims=cond_dims,
            sim_cmd=sim_cmd,
            env=env,
            out_dir=out_dir,
            err_dir=err_dir,
            governor=governor,
            rng=rng,
            seed_gen=seed_gen,
            hard_errors=hard_errors,
            train_start_ts=train_start_ts,
            deadline_ts=deadline_ts,
            manifest_report=manifest_report,
            u_s=u_s,
            u_w=u_w,
            gen0_baseline_s_vec=gen0_baseline_s_vec,
            gen0_baseline_w_vec=gen0_baseline_w_vec,
        )
        return

    m_s, v_s = [0.0] * dim, [0.0] * dim
    m_w, v_w = [0.0] * dim, [0.0] * dim

    history: list[dict[str, Any]] = []
    ckpts: list[tuple[dict[str, Any], list[float], list[float]]] = []
    hof_score: list[tuple[float, list[float], str]] = []
    hof_win: list[tuple[float, list[float], str]] = []

    ck0 = evaluate_dual_arena_checkpoint(
        "gen000", mode, gen0_baseline_s_vec, gen0_baseline_w_vec,
        args.ckpt_4s_games, args.ckpt_games, out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
    )
    ckpts.append((ck0, list(u_s), list(u_w)))
    if is_valid_checkpoint(ck0, "both"):
        hof_score.append((ck0["score_bot_fitness"], list(u_s), "gen000"))
        hof_win.append((ck0["win_bot_fitness"], list(u_w), "gen000"))
    else:
        print(f"  [WARN Gen 000] Baseline checkpoint gen000 incomplete/invalid ({len(ck0.get('failures') or [])} failures); withheld from HoF.", flush=True)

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
            if r.get("ok") is not True:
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
            ck_valid_both = is_valid_checkpoint(ck, "both")
            if ck_valid_both:
                ckpts.append((ck, list(u_s), list(u_w)))
                hof_score.append((ck["score_bot_fitness"], list(u_s), ck["tag"]))
                hof_score.sort(key=lambda x: x[0], reverse=True)
                del hof_score[6:]

                hof_win.append((ck["win_bot_fitness"], list(u_w), ck["tag"]))
                hof_win.sort(key=lambda x: x[0], reverse=True)
                del hof_win[6:]
            else:
                print(f"  [WARN Gen {gen:03d}] Checkpoint {ck['tag']} incomplete/invalid ({len(ck.get('failures') or [])} failures); excluded from selection & HoF.", flush=True)

            # 大胆挑战者跃迁赛（Elite Block-Crossover + Cauchy Heavy-Tail Leap）
            if args.challenger_every > 0 and gen % args.challenger_every == 0 and len(hof_score) >= 2 and ck_valid_both:
                chal_s = synthesize_bold_challenger([x[1] for x in hof_score], u_s, specs, blocks, rng)
                chal_w = synthesize_bold_challenger([x[1] for x in hof_win], u_w, specs, blocks, rng)
                ck_chal = evaluate_dual_arena_checkpoint(
                    f"chal{gen:03d}", mode, u_to_vec(chal_s, specs), u_to_vec(chal_w, specs),
                    max(8, args.ckpt_4s_games // 2), max(8, args.ckpt_games // 2),
                    out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
                )
                jumped = []
                if is_valid_checkpoint(ck_chal, "both"):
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
                        # 严格保存实际接受评测的 (chal_s, chal_w) 向量对，防止仅单侧跃迁时与评分失配
                        ckpts.append((ck_chal, list(chal_s), list(chal_w)))
                        print(f"  *** [BOLD LEAP ACCEPTED @ Gen {gen:03d}] {', '.join(jumped)} ***", flush=True)
                else:
                    print(f"  [WARN Gen {gen:03d}] Challenger checkpoint {ck_chal['tag']} incomplete/invalid; leap skipped.", flush=True)

            has_valid_live_ckpt = any(is_valid_checkpoint(c[0], "both") for c in ckpts)
            if has_valid_live_ckpt:
                (live_s_ck, live_u_s, _), (live_w_ck, _, live_u_w) = select_best_checkpoints_including_gen0(ckpts)
                live_s_tag = live_s_ck["tag"]
                live_w_tag = live_w_ck["tag"]
            else:
                live_s_ck, live_w_ck = None, None
                live_u_s, live_u_w = ckpts[0][1], ckpts[0][2]
                live_s_tag, live_w_tag = "none_valid", "none_valid"
            # M12-02: 实时预览在 gen000 获胜或全部检查点无效时统一复用未裁切原始基线向量，确保实时摘要、实时包与 --init-summary 续训完全一致
            gen0_tag_live = ckpts[0][0]["tag"]
            live_s_vec = dict(gen0_baseline_s_vec) if live_s_tag in (gen0_tag_live, "none_valid") else u_to_vec(live_u_s, specs)
            live_w_vec = dict(gen0_baseline_w_vec) if live_w_tag in (gen0_tag_live, "none_valid") else u_to_vec(live_u_w, specs)
            # m9-03: 实时预览包写入独立 live_*_bundle.json，绝不占用正式晋级后的 best_*_bundle.json 路径
            atomic_write_json(out_dir / "live_score_bundle.json", build_highdim_bundle(mode, live_s_vec, "score_live"))
            atomic_write_json(out_dir / "live_win_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_live"))
            atomic_write_json(out_dir / "live_bundle.json", build_highdim_bundle(mode, live_w_vec, "win_live"))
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
                "has_valid_checkpoint": has_valid_live_ckpt,
                "best_score_ckpt_tag": live_s_tag,
                "best_win_ckpt_tag": live_w_tag,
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

    # 1) 候选选优必须包含 gen000 基线；若包括 gen000 在内均无有效检查点，显式回退原始基线且不晋级
    gen0_ck, gen0_u_s, gen0_u_w = ckpts[0]
    gen0_score_vec = dict(gen0_baseline_s_vec)
    gen0_win_vec = dict(gen0_baseline_w_vec)

    has_valid_final_ckpt = any(is_valid_checkpoint(c[0], "both") for c in ckpts)
    if has_valid_final_ckpt:
        (best_s_ck, best_u_s, _), (best_w_ck, _, best_u_w) = select_best_checkpoints_including_gen0(ckpts)
    else:
        print(f"  [WARN {mode}] No valid checkpoint available (including gen000); retaining raw baseline without promotion.", flush=True)
        best_s_ck = {"tag": gen0_ck["tag"]}
        best_w_ck = {"tag": gen0_ck["tag"]}
        best_u_s, best_u_w = gen0_u_s, gen0_u_w
    cand_score_vec = dict(gen0_score_vec) if best_s_ck["tag"] == gen0_ck["tag"] else u_to_vec(best_u_s, specs)
    cand_win_vec = dict(gen0_win_vec) if best_w_ck["tag"] == gen0_ck["tag"] else u_to_vec(best_u_w, specs)

    cand_score_cfg = out_dir / "candidate_score_bundle.json"
    cand_win_cfg = out_dir / "candidate_win_bundle.json"
    atomic_write_json(cand_score_cfg, build_highdim_bundle(mode, cand_score_vec, f"cand_{best_s_ck['tag']}"))
    atomic_write_json(cand_win_cfg, build_highdim_bundle(mode, cand_win_vec, f"cand_{best_w_ck['tag']}"))

    quiz_s = run_quiz_gate(sim_cmd, cand_score_cfg, env, args.cwd)
    quiz_w = run_quiz_gate(sim_cmd, cand_win_cfg, env, args.cwd)
    print(f"[QUIZ {mode}] ScoreBot({best_s_ck['tag']})={quiz_s[1]}/{quiz_s[2]} | WinBot({best_w_ck['tag']})={quiz_w[1]}/{quiz_w[2]}", flush=True)

    # 2) 独立留出集同种子配对盲测 + 固定对手(gen000)全 4 席位轮换晋级评估（M22-03 / M23-03 / M24-03: 先冻结 CLI 计划与历史已用种子集合，再核验唯一性、不相交性与完成数）
    planned_blind_4s_games = int(args.blind_games)
    planned_blind_2v2_games = int(args.blind_games)
    planned_rotation_seeds = max(2, planned_blind_2v2_games // 4)
    eval_plan = {
        "expected_blind_4s_games": planned_blind_4s_games,
        "expected_blind_2v2_games": planned_blind_2v2_games,
        "expected_rotation_seeds": planned_rotation_seeds,
        "expected_rotation_games": 4 * planned_rotation_seeds,
    }
    history_seeds_before_holdout = frozenset(seed_gen.used)
    blind_seeds_4s = list(seed_gen.draw(planned_blind_4s_games))
    blind_seeds_2v2 = list(seed_gen.draw(planned_blind_2v2_games))
    fixed_rot_seeds = list(seed_gen.draw(planned_rotation_seeds))
    set_4s_h = set(blind_seeds_4s)
    set_2v2_h = set(blind_seeds_2v2)
    set_rot_h = set(fixed_rot_seeds)
    reused_4s_hist = len(set_4s_h & history_seeds_before_holdout)
    reused_2v2_hist = len(set_2v2_h & history_seeds_before_holdout)
    reused_rot_hist = len(set_rot_h & history_seeds_before_holdout)
    overlap_4s_2v2 = len(set_4s_h & set_2v2_h)
    overlap_4s_rot = len(set_4s_h & set_rot_h)
    overlap_2v2_rot = len(set_2v2_h & set_rot_h)
    eval_drawn = {
        "history_seed_count_before_holdout": len(history_seeds_before_holdout),
        "drawn_blind_4s_seeds": len(blind_seeds_4s),
        "drawn_unique_blind_4s_seeds": len(set_4s_h),
        "drawn_blind_2v2_seeds": len(blind_seeds_2v2),
        "drawn_unique_blind_2v2_seeds": len(set_2v2_h),
        "drawn_rotation_seeds": len(fixed_rot_seeds),
        "drawn_unique_rotation_seeds": len(set_rot_h),
        "reused_blind_4s_history_seeds": reused_4s_hist,
        "reused_blind_2v2_history_seeds": reused_2v2_hist,
        "reused_rotation_history_seeds": reused_rot_hist,
        "overlap_blind_4s_2v2_seeds": overlap_4s_2v2,
        "overlap_blind_4s_rotation_seeds": overlap_4s_rot,
        "overlap_blind_2v2_rotation_seeds": overlap_2v2_rot,
    }
    final_eval = evaluate_dual_arena_checkpoint(
        "final_blind_cand", mode, cand_score_vec, cand_win_vec,
        planned_blind_4s_games, planned_blind_2v2_games, out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
        fixed_seeds_4s=blind_seeds_4s, fixed_seeds_2v2=blind_seeds_2v2,
    )
    gen0_blind_eval = evaluate_dual_arena_checkpoint(
        "final_blind_gen0", mode, gen0_score_vec, gen0_win_vec,
        planned_blind_4s_games, planned_blind_2v2_games, out_dir, seed_gen, sim_cmd, env, args.cwd, governor, err_dir, hard_errors,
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
        require_fixed_rotation=True,
        manifest_report=manifest_report,
        require_manifest_valid=True,
        expected_blind_4s_games=eval_plan["expected_blind_4s_games"],
        expected_blind_2v2_games=eval_plan["expected_blind_2v2_games"],
        expected_rotation_seeds=eval_plan["expected_rotation_seeds"],
        drawn_blind_4s_seeds=eval_drawn["drawn_unique_blind_4s_seeds"] if eval_drawn["drawn_blind_4s_seeds"] == eval_drawn["drawn_unique_blind_4s_seeds"] else -1,
        drawn_blind_2v2_seeds=eval_drawn["drawn_unique_blind_2v2_seeds"] if eval_drawn["drawn_blind_2v2_seeds"] == eval_drawn["drawn_unique_blind_2v2_seeds"] else -1,
        drawn_rotation_seeds=eval_drawn["drawn_unique_rotation_seeds"] if eval_drawn["drawn_rotation_seeds"] == eval_drawn["drawn_unique_rotation_seeds"] else -1,
        holdout_4s_reused_seeds=reused_4s_hist + overlap_4s_2v2 + overlap_4s_rot,
        holdout_2v2_reused_seeds=reused_2v2_hist + overlap_4s_2v2 + overlap_2v2_rot,
        holdout_rot_reused_seeds=reused_rot_hist + overlap_4s_rot + overlap_2v2_rot,
    )

    best_score_vec = cand_score_vec if promotion_gate["promoted_score"] else gen0_score_vec
    best_win_vec = cand_win_vec if promotion_gate["promoted_win"] else gen0_win_vec
    promoted_s_tag = best_s_ck["tag"] if promotion_gate["promoted_score"] else gen0_ck["tag"]
    promoted_w_tag = best_w_ck["tag"] if promotion_gate["promoted_win"] else gen0_ck["tag"]

    score_cfg = out_dir / "best_score_bundle.json"
    win_cfg = out_dir / "best_win_bundle.json"
    best_cfg = out_dir / "best_bundle.json"

    # m18-01: 在写出任何正式参数包前先构造并验证全部汇总、参数包与 Markdown 报告（对可缺省展示字段安全降级，绝不半途抛 KeyError）
    def _opt_metric_num(doc: dict[str, Any] | None, *keys: str) -> float | None:
        if not isinstance(doc, dict):
            return None
        for k in keys:
            v = _strict_finite_float(doc.get(k))
            if v is not None:
                return v
        return None

    def _fmt_opt(val: float | None, fmt: str = ".2f", scale: float = 1.0, suffix: str = "") -> str:
        if val is None or not math.isfinite(val):
            return "N/A(缺失)"
        return f"{val * scale:{fmt}}{suffix}"

    f_4s = _opt_metric_num(final_eval, "arena_4s_avg", "arena_4s_avg_raw")
    g0_4s = _opt_metric_num(gen0_blind_eval, "arena_4s_avg", "arena_4s_avg_raw")
    f_4s_diff = (f_4s - g0_4s) if (f_4s is not None and g0_4s is not None) else None
    f_4s_rt = _opt_metric_num(final_eval, "arena_4s_realtime")
    f_fac_vp = _opt_metric_num(final_eval, "arena_4s_fac_vp")
    f_built_fac = _opt_metric_num(final_eval, "arena_4s_built_fac")
    f_sty_vp = _opt_metric_num(final_eval, "arena_4s_sty_vp")
    f_gold = _opt_metric_num(final_eval, "arena_4s_leftover_gold")
    f_s_avg = _opt_metric_num(final_eval, "score_bot_avg", "score_bot_avg_raw")
    f_s_rt = _opt_metric_num(final_eval, "score_bot_realtime")
    f_w_avg = _opt_metric_num(final_eval, "win_bot_avg", "win_bot_avg_raw")
    g0_w_avg = _opt_metric_num(gen0_blind_eval, "win_bot_avg", "win_bot_avg_raw")
    f_w_share = _opt_metric_num(final_eval, "win_bot_win_share", "win_bot_win_share_raw")
    f_margin = _opt_metric_num(final_eval, "win_vs_score_margin", "win_vs_score_margin_raw")
    if f_margin is None and f_w_avg is not None and f_s_avg is not None:
        f_margin = f_w_avg - f_s_avg

    gen0_ck_valid = gen0_ck if is_valid_checkpoint(gen0_ck, "both") else None
    effective_s_ck = (best_s_ck if promotion_gate["promoted_score"] else gen0_ck_valid) if has_valid_final_ckpt else None
    effective_w_ck = (best_w_ck if promotion_gate["promoted_win"] else gen0_ck_valid) if has_valid_final_ckpt else None

    score_bundle_payload = build_highdim_bundle(mode, best_score_vec, f"promoted_{promoted_s_tag}")
    win_bundle_payload = build_highdim_bundle(mode, best_win_vec, f"promoted_{promoted_w_tag}")
    rej_score_payload = None if promotion_gate["promoted_score"] else build_highdim_bundle(mode, cand_score_vec, f"rejected_{best_s_ck['tag']}")
    rej_win_payload = None if promotion_gate["promoted_win"] else build_highdim_bundle(mode, cand_win_vec, f"rejected_{best_w_ck['tag']}")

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
        "has_valid_checkpoint": has_valid_final_ckpt,
        "best_score_ckpt_tag": promoted_s_tag,
        "best_win_ckpt_tag": promoted_w_tag,
        "candidate_score_ckpt_tag": best_s_ck["tag"],
        "candidate_win_ckpt_tag": best_w_ck["tag"],
        "manifest_report": manifest_report,
        "evaluation_plan": eval_plan,
        "evaluation_drawn": eval_drawn,
        "fixed_opponent_win_rotation_eval": fixed_opp_win_eval,
        "promotion_gate": promotion_gate,
        "gen0_eval": ckpts[0][0],
        "gen0_blind_eval": gen0_blind_eval,
        "best_score_ckpt_eval": effective_s_ck,
        "best_win_ckpt_eval": effective_w_ck,
        "candidate_score_ckpt_eval": best_s_ck if has_valid_final_ckpt else None,
        "candidate_win_ckpt_eval": best_w_ck if has_valid_final_ckpt else None,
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

    def _fmt_actual_arena(doc: dict[str, Any] | None, arena_k: str) -> str:
        if not isinstance(doc, dict):
            return "N/A"
        ok_n, exp_n, _ = _extract_arena_counts(doc, arena_k)
        if ok_n is not None and exp_n is not None:
            return f"{ok_n}/{exp_n}"
        raw_s = doc.get(f"ok_{arena_k}")
        return str(raw_s) if raw_s is not None else "N/A"

    cand_4s_act = _fmt_actual_arena(final_eval, "4s")
    gen0_4s_act = _fmt_actual_arena(gen0_blind_eval, "4s")
    cand_2v2_act = _fmt_actual_arena(final_eval, "2v2")
    gen0_2v2_act = _fmt_actual_arena(gen0_blind_eval, "2v2")
    rot_ok_act = fixed_opp_win_eval.get("games_succeeded") if isinstance(fixed_opp_win_eval, dict) else None
    rot_tot_act = fixed_opp_win_eval.get("games_total") if isinstance(fixed_opp_win_eval, dict) else None
    rot_seeds_act = fixed_opp_win_eval.get("seed_count") if isinstance(fixed_opp_win_eval, dict) else None
    rot_act_str = f"{rot_ok_act}/{rot_tot_act} 局（{rot_seeds_act} 种子）" if (rot_ok_act is not None and rot_tot_act is not None and rot_seeds_act is not None) else "N/A"

    lines = [
        f"# 高维（`{dim}` 维）4S纯引擎 + 2v2对抗双赛场大胆共演化训练报告（模式：`{mode}`）",
        "",
        f"- 参数总维度：**`{dim}` 维**（8 回合曲线 `{curve_dims}` 维 + 全局公式/姿态 `{non_curve_dims - cond_dims}` 维 + **企业/双企协同/城市样式专属策略 `{cond_dims}` 维**）",
        f"- 累计演进：**`{gen}` 代**（耗时 `{summary['elapsed_hours']:.2f}` 小时，独立种子 `{len(seed_gen.used)}` 局，硬报错 **`{len(hard_errors)}`**）",
        f"- 候选检查点：纯分数 **`{best_s_ck['tag']}`** | 胜率 **`{best_w_ck['tag']}`**；**正式晋级结果**：Score=`{promotion_gate['promoted_score']}`（生效 `{promoted_s_tag}`，拒晋原因 `{promotion_gate['score_rejection_reasons']}`） | Win=`{promotion_gate['promoted_win']}`（生效 `{promoted_w_tag}`，拒晋原因 `{promotion_gate['win_rejection_reasons']}`）",
        f"- Quiz 门禁：纯分数种群 `{quiz_s[1]}/{quiz_s[2]}` | 胜率种群 `{quiz_w[1]}/{quiz_w[2]}`",
        f"- **最终独立同种子盲测 — 4S 纯分数引擎桌（计划 {eval_plan['expected_blind_4s_games']} 局，实际完成 候选={cand_4s_act} / 基线={gen0_4s_act}，实际生成 {eval_drawn['drawn_blind_4s_seeds']} 种子）**：",
        f"  - 候选全桌均分：**`{_fmt_opt(f_4s)}`** vs gen000 基线 **`{_fmt_opt(g0_4s)}`**（差值 `{_fmt_opt(f_4s_diff, '+.2f')}`） | 实时分均分 `{_fmt_opt(f_4s_rt)}`",
        f"  - 面板拆解：设施直分 `{_fmt_opt(f_fac_vp)}`（建房 `{_fmt_opt(f_built_fac)}` 座），样式直分 `{_fmt_opt(f_sty_vp)}`，终局余金 `{_fmt_opt(f_gold)}`",
        f"- **最终独立同种子盲测 — 2v2 混合对抗桌（计划 {eval_plan['expected_blind_2v2_games']} 局，实际完成 候选={cand_2v2_act} / 基线={gen0_2v2_act}，实际生成 {eval_drawn['drawn_blind_2v2_seeds']} 种子）**：",
        f"  - 候选分数人机（S）：均分 **`{_fmt_opt(f_s_avg)}`**（实时分 `{_fmt_opt(f_s_rt)}`）",
        f"  - 候选胜率人机（W）：均分 **`{_fmt_opt(f_w_avg)}`** vs gen000 **`{_fmt_opt(g0_w_avg)}`**（夺冠份额 `{_fmt_opt(f_w_share, '.1f', 100.0, '%')}`，对 S 净差 `{_fmt_opt(f_margin, '+.2f')}` VP）",
        f"- **固定对手全 4 席位轮换（计划 {eval_plan['expected_rotation_games']} 局 / {eval_plan['expected_rotation_seeds']} 种子，实际完成 {rot_act_str}，实际生成 {eval_drawn['drawn_rotation_seeds']} 种子）**",
    ]
    report_text = "\n".join(lines) + "\n"

    # m19-04: 正式参数包落盘前，先在内存中对全部待发布 JSON（含 summary.json 与拒晋包）及 report.md 执行严格序列化与编码预检
    staged_bytes: list[tuple[Path, bytes]] = [
        (score_cfg, json.dumps(score_bundle_payload, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8")),
        (win_cfg, json.dumps(win_bundle_payload, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8")),
        (best_cfg, json.dumps(win_bundle_payload, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8")),
    ]
    if rej_score_payload is not None:
        staged_bytes.append(
            (out_dir / "rejected_candidate_score_bundle.json", json.dumps(rej_score_payload, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8"))
        )
    if rej_win_payload is not None:
        staged_bytes.append(
            (out_dir / "rejected_candidate_win_bundle.json", json.dumps(rej_win_payload, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8"))
        )
    staged_bytes.append((out_dir / "summary.json", json.dumps(summary, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8")))
    staged_bytes.append((out_dir / "report.md", report_text.encode("utf-8")))

    # 全部预检通过后统一原子落盘（杜绝 summary 序列化失败导致正式参数包提前落盘）
    for target_path, raw_bytes in staged_bytes:
        tmp_path = target_path.parent / (target_path.name + ".tmp")
        tmp_path.write_bytes(raw_bytes)
        os.replace(str(tmp_path), str(target_path))
    print(
        f"[DONE Bold-DualArena-ES mode={mode}] 4S={_fmt_opt(f_4s)}(RT={_fmt_opt(f_4s_rt)}) | "
        f"2v2: S={_fmt_opt(f_s_avg)} vs W={_fmt_opt(f_w_avg)}(win={_fmt_opt(f_w_share, '.1f', 100.0, '%')}) | "
        f"hard_errors={len(hard_errors)}",
        flush=True,
    )


if __name__ == "__main__":
    main()
