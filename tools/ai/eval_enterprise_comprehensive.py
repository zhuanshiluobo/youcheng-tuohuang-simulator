#!/usr/bin/env python3
"""企业扩 5 维综合评估工具（面向训练前基线体检、训练后全量验收与多候选对比）：

五大评估维度：
1. 绝对引擎实力（4S 镜像桌）：
   全桌均分、实时分、WinnerAvg、最低席均分 LowestSeatAvg / P10、>=40 分席位占比、分项拆解
2. 多锚点抗压胜率（1v3 四席位全轮换）：
   对阵固定多风格锚点池（出厂基线 + 历史高分种田锚点 + 强干扰锚点）的 Win Share（基准 25%）
   + 95% CI（同种子簇 bootstrap & Wilson）+ 净分差 Delta + 领跑差 LeaderMargin
3. 抗干扰韧性（2v2 混合桌 + 掉分差）：
   2v2 混合桌均分/胜率、对抗掉分（2v2 均分 - 4S 均分、1v3 强干扰均分 - 4S 均分）
4. 经济与机制健康度（4S 全量面板 + audit-actions 多局体检）：
   终局烂手余金、零至纯席位率（Pure=0%）、高阶企业特效选用率（老妈/富森/海德等 L4）、
   样式特殊行动触发率（大型企业园、复合动力系统等）、FallbackRate、RejectedCommands
5. 场景与顺位鲁棒性：
   1-4 号顺位胜率/均分均衡度、分公开企业子集均分（8 家官方企业各自出现对局均值）、Quiz 32/32
"""
from __future__ import annotations

import argparse
import copy
import json
import math
import os
import shutil
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path
from typing import Any

SCRIPT_DIR = Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import train_highdim_es as trainer


ENTERPRISE_LABELS: dict[str, str] = {
    "enterprise.mama_johns": "约翰老妈",
    "enterprise.fussen_bank": "富森银行",
    "enterprise.hyde_brothers": "海德兄弟",
    "enterprise.raythean": "雷神工业",
    "enterprise.rhine_lab": "莱茵生命",
    "enterprise.blacksteel": "黑钢国际",
    "enterprise.rim_billiton": "雷姆必拓",
    "enterprise.rhodes_island": "罗德岛",
}

STYLE_LABELS: dict[str, str] = {
    "city_style_large_enterprise_park": "大型企业园",
    "city_style_composite_power_system": "复合动力系统",
    "city_style_pioneer_command_hub": "拓荒指挥中枢",
    "city_style_core_commercial_area": "核心商业区",
    "city_style_efficient_mobile_management_system": "高效移动管理系统",
    "city_style_material_relay_station": "物资中转站",
    "city_style_military_industrial_area": "军事工业区",
    "city_style_mobilization_support_system": "机动支援系统",
    "city_style_pioneer_outpost": "开拓前哨",
    "city_style_security_district": "安保特区",
    "city_style_source_stone_industrial_hub": "源石工业枢纽",
    "city_style_city_construction_frontier": "城建前沿",
}


def _percentile(sorted_vals: list[float], pct: float) -> float:
    if not sorted_vals:
        return 0.0
    if len(sorted_vals) == 1:
        return float(sorted_vals[0])
    pos = (len(sorted_vals) - 1) * max(0.0, min(1.0, pct))
    lo = int(math.floor(pos))
    hi = int(math.ceil(pos))
    if lo == hi:
        return float(sorted_vals[lo])
    frac = pos - lo
    return float(sorted_vals[lo] * (1.0 - frac) + sorted_vals[hi] * frac)


def _make_env() -> dict[str, str]:
    env = dict(os.environ)
    if "DOTNET_ROOT" not in env:
        hd = Path.home() / ".dotnet"
        if hd.exists():
            env["DOTNET_ROOT"] = str(hd)
            env["PATH"] = f"{hd}:{env.get('PATH', '')}"
    return env


def ensure_default_anchors(
    anchors_dir: Path,
    sim_cmd: list[str],
    env: dict[str, str],
    cwd: str,
    mode: str = "enterprise",
    hist_farm_src: Path | None = None,
) -> dict[str, Path]:
    """构建并固化企业扩三风格锚点池：
    1) factory: 当前最新 C# ValueProfileFactory 出厂基线（Balanced, RelationStyleScale=1.0）
    2) hist_farm_gen069: 历史高分种田锚点（若提供来源路径）
    3) disrupt_vindictive: 强干扰锚点（Vindictive, RelationStyleScale=2.0 + 拆子/封路干扰增强）
    """
    anchors_dir.mkdir(parents=True, exist_ok=True)
    specs = trainer.active_specs_for_mode(mode)
    specs, _ = trainer.sync_specs_with_param_manifest(sim_cmd, specs, env, cwd, tmp_dir=anchors_dir)

    exp_path = anchors_dir / "_factory_export_tmp.json"
    subprocess.run([*sim_cmd, "export-profiles", "--out", str(exp_path)], cwd=cwd, env=env, check=True, capture_output=True)
    prof_doc = json.loads(exp_path.read_text(encoding="utf-8"))
    exp_path.unlink(missing_ok=True)
    env_prof = (prof_doc.get("EnvironmentProfiles") or {}).get(mode) or prof_doc
    fac_vec = trainer.parse_env_profile_to_vec(env_prof, specs)

    anchors: dict[str, Path] = {}

    # 1. 出厂基线锚点
    factory_bundle = trainer.build_highdim_bundle(mode, fac_vec, "anchor_factory_769d")
    factory_path = anchors_dir / "anchor_factory.json"
    trainer.atomic_write_json(factory_path, factory_bundle)
    anchors["factory"] = factory_path

    # 2. 历史高分种田锚点（显式传入时复制；未传入但 anchors_dir 已固化存在时自动复用）
    hist_dst = anchors_dir / "anchor_hist_farm_gen069.json"
    if hist_farm_src is not None and hist_farm_src.is_file():
        if hist_farm_src.resolve() != hist_dst.resolve():
            shutil.copy2(hist_farm_src, hist_dst)
        anchors["hist_farm_gen069"] = hist_dst
    elif hist_dst.is_file():
        anchors["hist_farm_gen069"] = hist_dst

    # 3. 强干扰锚点（基于最新出厂基线构造，保持 32/32 Quiz 合法与高对抗强度）
    disrupt_bundle = copy.deepcopy(factory_bundle)
    disrupt_bundle["DifficultyId"] = f"hard_anchor_disrupt_vindictive_{mode}"
    disrupt_bundle["StyleId"] = "vindictive"
    sc_opts = disrupt_bundle.setdefault("ScoringOptions", {})
    sc_opts["EnableRelationBonus"] = True
    sc_opts["RelationStyleScale"] = 2.0

    def _apply_disrupt_profile(vp: dict[str, Any]) -> None:
        if not isinstance(vp, dict):
            return
        vp["OpponentHarmWeight"] = max(float(vp.get("OpponentHarmWeight", 0.25)), 0.38)
        ft = vp.setdefault("FormulaTuning", {})
        if isinstance(ft, dict):
            ft["StrongholdOppDenialBase"] = max(float(ft.get("StrongholdOppDenialBase", 0.40)), 0.80)
            ft["StrongholdOppDenialHarmSlope"] = max(float(ft.get("StrongholdOppDenialHarmSlope", 0.50)), 1.05)
            ft["StrongholdOppDenialTollWeight"] = max(float(ft.get("StrongholdOppDenialTollWeight", 0.65)), 1.15)
            ft["RouteDenyOppTollFactor"] = max(float(ft.get("RouteDenyOppTollFactor", 0.50)), 1.15)
            ft["RemoveOppCityFootScale"] = max(float(ft.get("RemoveOppCityFootScale", 0.55)), 0.85)
            ft["RelationLambda"] = max(float(ft.get("RelationLambda", 0.30)), 0.45)

    vp_root = disrupt_bundle.get("ValueProfile", {})
    _apply_disrupt_profile(vp_root)
    env_profiles = vp_root.get("EnvironmentProfiles", {})
    if isinstance(env_profiles, dict) and mode in env_profiles:
        _apply_disrupt_profile(env_profiles[mode])

    disrupt_path = anchors_dir / "anchor_disrupt_vindictive.json"
    trainer.atomic_write_json(disrupt_path, disrupt_bundle)
    anchors["disrupt_vindictive"] = disrupt_path

    return anchors


def _run_benchmark_batch(
    sim_cmd: list[str],
    label: str,
    mode: str,
    jobs: list[dict[str, Any]],
    env: dict[str, str],
    cwd: str,
    governor: trainer.BuildQueueAwareCpuGovernor,
    err_dir: Path,
    hard_errors: list[dict[str, Any]],
) -> list[dict[str, Any]]:
    """复用训练器的 BuildQueueAwareCpuGovernor + run_batch_jobs，同时透传原始 JSON 以便提取 Fallback/Commands/PublicEnterprises。"""
    rows = trainer.run_batch_jobs(sim_cmd, label, mode, jobs, env, cwd, governor, err_dir, hard_errors)
    # 补充读取每个成功对局的 FallbackCount / TotalCommands / FullValuations
    for r in rows:
        if r.get("ok") is not True:
            continue
        oj = r.get("out_json")
        if oj and Path(oj).is_file():
            try:
                doc = json.loads(Path(oj).read_text(encoding="utf-8"))
                gds = doc.get("GamesDetail") or []
                if len(gds) == 1 and isinstance(gds[0], dict):
                    gd = gds[0]
                    r["total_commands"] = int(gd.get("TotalCommands") or 0)
                    r["fallback_count"] = int(gd.get("FallbackCount") or 0)
                    r["full_valuations"] = int(gd.get("FullValuations") or 0)
                    r["partial_valuations"] = int(gd.get("PartialValuations") or 0)
                    r["uncovered_valuations"] = int(gd.get("UncoveredValuations") or 0)
            except Exception:
                pass
    return rows


def _summarize_4s_rows(tag: str, rows: list[dict[str, Any]], expected_games: int) -> dict[str, Any]:
    all_scores: list[int] = []
    winner_scores: list[int] = []
    lowest_scores: list[int] = []
    rt_scores: list[float] = []
    fac_vps: list[float] = []
    sty_vps: list[float] = []
    reg_vps: list[float] = []
    res_vps: list[float] = []
    golds: list[int] = []
    pures: list[int] = []
    built_facs: list[float] = []
    decl_stys: list[float] = []

    seat_scores: dict[int, list[int]] = {1: [], 2: [], 3: [], 4: []}
    seat_wins: dict[int, list[float]] = {1: [], 2: [], 3: [], 4: []}

    ent_subset_games: dict[str, list[dict[str, Any]]] = {eid: [] for eid in ENTERPRISE_LABELS}
    ent_holder_scores: dict[str, list[int]] = {eid: [] for eid in ENTERPRISE_LABELS}

    total_cmds = 0
    total_fallbacks = 0
    total_full_vals = 0
    total_all_vals = 0
    ok_games = 0
    failures: list[dict[str, Any]] = []

    for r in rows:
        if r.get("ok") is not True:
            failures.append({"seed": r.get("seed"), "error": r.get("error")})
            continue
        try:
            scores_by_seat, winners, det = trainer._parse_strict_4p_game_row(r)
        except Exception as exc:
            failures.append({"seed": r.get("seed"), "error": f"parse_error:{exc}"})
            continue

        ok_games += 1
        g_scores = [scores_by_seat[p] for p in (1, 2, 3, 4)]
        all_scores.extend(g_scores)
        winner_scores.append(max(g_scores))
        lowest_scores.append(min(g_scores))

        total_cmds += int(r.get("total_commands") or 0)
        total_fallbacks += int(r.get("fallback_count") or 0)
        fv = int(r.get("full_valuations") or 0)
        pv = int(r.get("partial_valuations") or 0)
        uv = int(r.get("uncovered_valuations") or 0)
        total_full_vals += fv
        total_all_vals += (fv + pv + uv)

        for p in (1, 2, 3, 4):
            dv = det[p]
            seat_scores[p].append(int(dv["total_int"]))
            seat_wins[p].append(float(dv["win_share"]))
            rt_scores.append(float(dv["realtime"]))
            fac_vps.append(float(dv["fac_vp"]))
            sty_vps.append(float(dv["sty_vp"]))
            reg_vps.append(float(dv["reg_vp"]))
            res_vps.append(float(dv["res_vp"]))
            golds.append(int(dv["gold_int"]))
            pures.append(int(dv["pure_int"]))
            built_facs.append(float(dv["fac_cnt"]))
            decl_stys.append(float(dv["sty_cnt"]))
            for e_str in dv.get("enterprises") or []:
                parts = str(e_str).split(":")
                eid = parts[0]
                elv = int(parts[1]) if len(parts) > 1 and parts[1].lstrip("-").isdigit() else 0
                if eid in ent_holder_scores and elv > 0:
                    ent_holder_scores[eid].append(int(dv["total_int"]))

        pub_ents = set(r.get("public_enterprises") or [])
        g_avg = sum(g_scores) / 4.0
        g_win = max(g_scores)
        g_low = min(g_scores)
        for eid in pub_ents:
            if eid in ent_subset_games:
                ent_subset_games[eid].append({"avg": g_avg, "winner": g_win, "lowest": g_low})

    sorted_scores = sorted(float(x) for x in all_scores)
    sorted_golds = sorted(float(x) for x in golds)
    n_seats = len(all_scores)
    avg_all = (sum(all_scores) / n_seats) if n_seats else 0.0
    ge40_rate = (sum(1 for x in all_scores if x >= 40) / n_seats) if n_seats else 0.0
    ge35_rate = (sum(1 for x in all_scores if x >= 35) / n_seats) if n_seats else 0.0
    lt25_rate = (sum(1 for x in all_scores if x < 25) / n_seats) if n_seats else 0.0
    pure0_rate = (sum(1 for x in pures if x == 0) / n_seats) if n_seats else 0.0

    seat_balance: dict[str, Any] = {}
    seat_avgs_list: list[float] = []
    seat_wins_list: list[float] = []
    for p in (1, 2, 3, 4):
        s_avg = (sum(seat_scores[p]) / len(seat_scores[p])) if seat_scores[p] else 0.0
        w_avg = (sum(seat_wins[p]) / len(seat_wins[p])) if seat_wins[p] else 0.0
        seat_avgs_list.append(s_avg)
        seat_wins_list.append(w_avg)
        seat_balance[f"P{p}"] = {
            "avg_score": round(s_avg, 2),
            "win_share": round(w_avg, 4),
            "games": len(seat_scores[p]),
        }
    seat_balance["score_spread"] = round(max(seat_avgs_list) - min(seat_avgs_list), 2) if seat_avgs_list else 0.0
    seat_balance["win_share_spread"] = round(max(seat_wins_list) - min(seat_wins_list), 4) if seat_wins_list else 0.0

    ent_subsets: dict[str, Any] = {}
    for eid, cname in ENTERPRISE_LABELS.items():
        gs = ent_subset_games[eid]
        hs = ent_holder_scores[eid]
        ent_subsets[eid] = {
            "name": cname,
            "public_games": len(gs),
            "table_avg": round(sum(x["avg"] for x in gs) / len(gs), 2) if gs else None,
            "winner_avg": round(sum(x["winner"] for x in gs) / len(gs), 2) if gs else None,
            "lowest_avg": round(sum(x["lowest"] for x in gs) / len(gs), 2) if gs else None,
            "holder_seats": len(hs),
            "holder_avg": round(sum(hs) / len(hs), 2) if hs else None,
        }

    return {
        "tag": tag,
        "games_expected": expected_games,
        "games_ok": ok_games,
        "failures": failures,
        "all_seat_avg": round(avg_all, 2),
        "all_seat_avg_raw": avg_all,
        "realtime_avg": round(sum(rt_scores) / len(rt_scores), 2) if rt_scores else 0.0,
        "winner_avg": round(sum(winner_scores) / len(winner_scores), 2) if winner_scores else 0.0,
        "lowest_seat_avg": round(sum(lowest_scores) / len(lowest_scores), 2) if lowest_scores else 0.0,
        "p10_score": round(_percentile(sorted_scores, 0.10), 2),
        "p25_score": round(_percentile(sorted_scores, 0.25), 2),
        "median_score": round(_percentile(sorted_scores, 0.50), 2),
        "min_score": int(min(all_scores)) if all_scores else 0,
        "max_score": int(max(all_scores)) if all_scores else 0,
        "ge40_seat_rate": round(ge40_rate, 4),
        "ge35_seat_rate": round(ge35_rate, 4),
        "lt25_seat_rate": round(lt25_rate, 4),
        "breakdown_avg": {
            "facility_vp": round(sum(fac_vps) / len(fac_vps), 2) if fac_vps else 0.0,
            "city_style_vp": round(sum(sty_vps) / len(sty_vps), 2) if sty_vps else 0.0,
            "region_vp": round(sum(reg_vps) / len(reg_vps), 2) if reg_vps else 0.0,
            "resource_vp": round(sum(res_vps) / len(res_vps), 2) if res_vps else 0.0,
            "facilities_built": round(sum(built_facs) / len(built_facs), 2) if built_facs else 0.0,
            "declared_styles": round(sum(decl_stys) / len(decl_stys), 2) if decl_stys else 0.0,
        },
        "economy_from_4s": {
            "leftover_gold_avg": round(sum(golds) / len(golds), 2) if golds else 0.0,
            "leftover_gold_p90": round(_percentile(sorted_golds, 0.90), 2),
            "pure_originium_avg": round(sum(pures) / len(pures), 2) if pures else 0.0,
            "pure_zero_seat_rate": round(pure0_rate, 4),
            "fallback_rate": round(total_fallbacks / total_cmds, 5) if total_cmds > 0 else 0.0,
            "total_fallbacks": total_fallbacks,
            "total_commands": total_cmds,
            "valuation_full_ratio": round(total_full_vals / total_all_vals, 4) if total_all_vals > 0 else 0.0,
        },
        "seat_order_balance": seat_balance,
        "public_enterprise_subsets": ent_subsets,
    }


def _summarize_1v3_rows(anchor_name: str, rows: list[dict[str, Any]], seeds: list[int]) -> dict[str, Any]:
    by_seed: dict[int, dict[int, dict[str, float]]] = {}
    seat_ws: dict[int, list[float]] = {1: [], 2: [], 3: [], 4: []}
    seat_scores: dict[int, list[float]] = {1: [], 2: [], 3: [], 4: []}
    all_ws: list[float] = []
    all_cand: list[float] = []
    all_opp: list[float] = []
    all_delta: list[float] = []
    all_lm: list[float] = []
    u12_sum = 0
    failures: list[dict[str, Any]] = []

    for r in rows:
        if r.get("ok") is not True:
            failures.append({"seed": r.get("seed"), "seat": r.get("cand_seat"), "error": r.get("error")})
            continue
        try:
            scores_by_seat, _, det = trainer._parse_strict_4p_game_row(r)
        except Exception as exc:
            failures.append({"seed": r.get("seed"), "seat": r.get("cand_seat"), "error": f"parse_error:{exc}"})
            continue
        s = int(r["seed"])
        seat = int(r["cand_seat"])
        ws = float(det[seat]["win_share"])
        u12 = int(det[seat]["win_share_units"])
        cm = float(scores_by_seat[seat])
        opps = [float(scores_by_seat[p]) for p in (1, 2, 3, 4) if p != seat]
        om = sum(opps) / 3.0
        dl = cm - om
        lm = cm - max(opps)

        all_ws.append(ws)
        all_cand.append(cm)
        all_opp.append(om)
        all_delta.append(dl)
        all_lm.append(lm)
        u12_sum += u12
        seat_ws[seat].append(ws)
        seat_scores[seat].append(cm)
        by_seed.setdefault(s, {})[seat] = {"ws": ws, "delta": dl, "lm": lm, "cand": cm, "opp": om}

    complete_clusters = [by_seed[s] for s in seeds if s in by_seed and len(by_seed[s]) == 4]
    cluster_ws = [sum(c[p]["ws"] for p in (1, 2, 3, 4)) / 4.0 for c in complete_clusters]
    cluster_dl = [sum(c[p]["delta"] for p in (1, 2, 3, 4)) / 4.0 for c in complete_clusters]
    cluster_lm = [sum(c[p]["lm"] for p in (1, 2, 3, 4)) / 4.0 for c in complete_clusters]

    n_ok = len(all_ws)
    ws_mean = (u12_sum / (12.0 * n_ok)) if n_ok > 0 else 0.0
    cand_mean = (sum(all_cand) / n_ok) if n_ok > 0 else 0.0
    opp_mean = (sum(all_opp) / n_ok) if n_ok > 0 else 0.0
    dl_mean = (sum(all_delta) / n_ok) if n_ok > 0 else 0.0
    lm_mean = (sum(all_lm) / n_ok) if n_ok > 0 else 0.0

    wilson_lo, wilson_hi = trainer._wilson_ci_95(sum(all_ws), n_ok)
    boot_ws = trainer._paired_cluster_bootstrap_ci95(cluster_ws, seed=20261224) if len(cluster_ws) >= 2 else (ws_mean, ws_mean)
    boot_dl = trainer._paired_cluster_bootstrap_ci95(cluster_dl, seed=20261225) if len(cluster_dl) >= 2 else (dl_mean, dl_mean)
    boot_lm = trainer._paired_cluster_bootstrap_ci95(cluster_lm, seed=20261226) if len(cluster_lm) >= 2 else (lm_mean, lm_mean)

    by_seat_out = {
        f"P{p}": {
            "avg_score": round(sum(seat_scores[p]) / len(seat_scores[p]), 2) if seat_scores[p] else 0.0,
            "win_share": round(sum(seat_ws[p]) / len(seat_ws[p]), 4) if seat_ws[p] else 0.0,
        }
        for p in (1, 2, 3, 4)
    }

    return {
        "anchor": anchor_name,
        "games_expected": 4 * len(seeds),
        "games_ok": n_ok,
        "complete_seed_clusters": len(complete_clusters),
        "seed_count": len(seeds),
        "win_share": round(ws_mean, 4),
        "win_share_raw": ws_mean,
        "win_units_12_sum": u12_sum,
        "win_share_wilson_ci95": [round(wilson_lo, 4), round(wilson_hi, 4)],
        "win_share_cluster_ci95": [round(boot_ws[0], 4), round(boot_ws[1], 4)],
        "candidate_avg": round(cand_mean, 2),
        "candidate_avg_raw": cand_mean,
        "opponent_avg": round(opp_mean, 2),
        "delta": round(dl_mean, 2),
        "delta_cluster_ci95": [round(boot_dl[0], 2), round(boot_dl[1], 2)],
        "leader_margin": round(lm_mean, 2),
        "leader_margin_cluster_ci95": [round(boot_lm[0], 2), round(boot_lm[1], 2)],
        "by_seat": by_seat_out,
        "failures": failures,
    }


def _summarize_2v2_rows(opp_name: str, rows: list[dict[str, Any]], expected_games: int, baseline_4s_avg: float) -> dict[str, Any]:
    cand_scores: list[int] = []
    opp_scores: list[int] = []
    cand_team_ws: list[float] = []
    cand_lowest: list[int] = []
    failures: list[dict[str, Any]] = []

    for r in rows:
        if r.get("ok") is not True:
            failures.append({"seed": r.get("seed"), "error": r.get("error")})
            continue
        try:
            scores_by_seat, _, det = trainer._parse_strict_4p_game_row(r)
        except Exception as exc:
            failures.append({"seed": r.get("seed"), "error": f"parse_error:{exc}"})
            continue
        c_seats = tuple(r["c_seats"])
        o_seats = tuple(p for p in (1, 2, 3, 4) if p not in c_seats)
        cs = [scores_by_seat[p] for p in c_seats]
        os_ = [scores_by_seat[p] for p in o_seats]
        cand_scores.extend(cs)
        opp_scores.extend(os_)
        cand_lowest.append(min(cs))
        cand_team_ws.append(sum(float(det[p]["win_share"]) for p in c_seats))

    ok_games = len(cand_team_ws)
    c_avg = (sum(cand_scores) / len(cand_scores)) if cand_scores else 0.0
    o_avg = (sum(opp_scores) / len(opp_scores)) if opp_scores else 0.0
    t_ws = (sum(cand_team_ws) / len(cand_team_ws)) if cand_team_ws else 0.0
    drop_vs_4s = c_avg - baseline_4s_avg

    return {
        "opponent": opp_name,
        "games_expected": expected_games,
        "games_ok": ok_games,
        "candidate_avg": round(c_avg, 2),
        "candidate_avg_raw": c_avg,
        "opponent_avg": round(o_avg, 2),
        "delta": round(c_avg - o_avg, 2),
        "candidate_team_win_share": round(t_ws, 4),
        "candidate_pair_lowest_avg": round(sum(cand_lowest) / len(cand_lowest), 2) if cand_lowest else 0.0,
        "drop_vs_4s": round(drop_vs_4s, 2),
        "failures": failures,
    }


def evaluate_audit_actions(
    tag: str,
    mode: str,
    cfg_path: Path,
    seeds: list[int],
    sim_cmd: list[str],
    env: dict[str, str],
    cwd: str,
    max_workers: int = 8,
) -> dict[str, Any]:
    """维度 4：并发运行多局 audit-actions 经济与机制深度体检。"""
    def _run_one(seed: int) -> tuple[int, dict[str, Any] | None, str]:
        cmd = [
            *sim_cmd,
            "audit-actions",
            "--mode", mode,
            "--policy-config", str(cfg_path),
            "--seed", str(seed),
        ]
        # 礼貌低优先级运行，与训练保持一致
        if shutil.which("nice"):
            cmd = ["nice", "-n", "19", *cmd]
        proc = subprocess.run(cmd, cwd=cwd, env=env, capture_output=True, text=True, timeout=600)
        if proc.returncode != 0:
            return seed, None, (proc.stderr or proc.stdout or f"rc={proc.returncode}")[-400:]
        try:
            txt = proc.stdout
            idx = txt.find("{")
            doc = json.loads(txt[idx:] if idx >= 0 else txt)
            return seed, doc, ""
        except Exception as exc:
            return seed, None, f"json_error:{exc}"

    results: list[dict[str, Any]] = []
    failures: list[dict[str, Any]] = []
    with ThreadPoolExecutor(max_workers=min(max_workers, max(1, len(seeds)))) as ex:
        futs = {ex.submit(_run_one, s): s for s in seeds}
        for fut in as_completed(futs):
            s, doc, err = fut.result()
            if doc is not None and doc.get("Succeeded") is True:
                results.append(doc)
            else:
                failures.append({"seed": s, "error": err or str((doc or {}).get("FailureReason") or "failed")})

    # 聚合经济、高阶企业特效选用、样式特殊行动触发、拒绝与 Fallback
    seat_golds: list[int] = []
    seat_pures: list[int] = []
    total_submitted = 0
    total_rejected = 0
    total_fallbacks = 0
    ended_sett_with_opts = 0

    spec_level_dist: dict[str, int] = {}
    spec_max_avail_dist: dict[str, int] = {}
    spec_by_id: dict[str, int] = {}
    final_lv_dist: dict[str, int] = {}
    picked_max_total = 0
    picked_lower_total = 0

    style_actions: dict[str, dict[str, int]] = {}
    all_special_actions: dict[str, dict[str, int]] = {}

    for doc in results:
        ended_sett_with_opts += int(doc.get("EndedSettlementWithOptionsCount") or 0)
        for s in doc.get("Seats") or []:
            seat_golds.append(int(s.get("GoldVoucher") or 0))
            seat_pures.append(int(s.get("PureOriginium") or 0))
            total_submitted += int(s.get("SubmittedCommands") or 0)
            total_rejected += int(s.get("RejectedCommands") or 0)
            total_fallbacks += int(s.get("FallbackCount") or 0)

        eu = doc.get("EnterpriseUtilization") or {}
        for k, v in (eu.get("FinalLevelDist") or {}).items():
            final_lv_dist[k] = final_lv_dist.get(k, 0) + int(v)
        for k, v in (eu.get("SpecialChosenLevelDist") or {}).items():
            spec_level_dist[k] = spec_level_dist.get(k, 0) + int(v)
        for k, v in (eu.get("SpecialMaxAvailLevelDist") or {}).items():
            spec_max_avail_dist[k] = spec_max_avail_dist.get(k, 0) + int(v)
        for k, v in (eu.get("SpecialChosenById") or {}).items():
            spec_by_id[k] = spec_by_id.get(k, 0) + int(v)
        picked_max_total += int(eu.get("SpecialPickedMaxCount") or 0)
        picked_lower_total += int(eu.get("SpecialPickedLowerThanMaxCount") or 0)

        for ab in doc.get("AbilityActions") or []:
            def_id = str(ab.get("DefinitionId") or "")
            act_id = str(ab.get("ActionId") or "")
            entry_kind = str(ab.get("EntryKind") or "")
            en = int(ab.get("EnabledCount") or 0)
            enum_c = int(ab.get("EnumeratedCount") or 0)
            sel = int(ab.get("SelectedCount") or 0)
            com = int(ab.get("CommittedCount") or 0)
            if def_id.startswith("city_style_") or def_id.startswith("infected.city_style."):
                rec = style_actions.setdefault(def_id, {"enabled": 0, "enumerated": 0, "selected": 0, "committed": 0})
                rec["enabled"] += en
                rec["enumerated"] += enum_c
                rec["selected"] += sel
                rec["committed"] += com
            if entry_kind == "special":
                key = f"{def_id}|{act_id}"
                rec = all_special_actions.setdefault(key, {"enabled": 0, "enumerated": 0, "selected": 0, "committed": 0})
                rec["enabled"] += en
                rec["enumerated"] += enum_c
                rec["selected"] += sel
                rec["committed"] += com

    # 按企业整理 L1–L5 选用情况
    import re
    focus_ents = ("mama_johns", "fussen_bank", "hyde_brothers", "raythean", "rhine_lab", "blacksteel", "rim_billiton", "rhodes_island")
    ent_spec_summary: dict[str, dict[str, int]] = {}
    for sid, cnt in spec_by_id.items():
        low_sid = sid.lower()
        for fe in focus_ents:
            if fe in low_sid:
                d = ent_spec_summary.setdefault(fe, {"total": 0, "L1": 0, "L2": 0, "L3": 0, "L4": 0, "L5": 0})
                d["total"] += cnt
                m_lv = re.search(r"(?:level|lv|l)[._-]?([1-5])", low_sid)
                if m_lv:
                    d[f"L{m_lv.group(1)}"] += cnt
                break

    style_summary: dict[str, Any] = {}
    tot_style_en = 0
    tot_style_sel = 0
    for sid, rec in sorted(style_actions.items()):
        en = rec["enabled"]
        sel = rec["selected"]
        tot_style_en += en
        tot_style_sel += sel
        style_summary[sid] = {
            "name": STYLE_LABELS.get(sid, sid),
            **rec,
            "trigger_rate": round(sel / en, 4) if en > 0 else 0.0,
        }

    spec_total = picked_max_total + picked_lower_total
    n_seats = len(seat_golds)
    return {
        "tag": tag,
        "games_expected": len(seeds),
        "games_ok": len(results),
        "failures": failures,
        "leftover_gold_avg": round(sum(seat_golds) / n_seats, 2) if n_seats else 0.0,
        "pure_zero_seat_rate": round(sum(1 for x in seat_pures if x == 0) / n_seats, 4) if n_seats else 0.0,
        "fallback_rate": round(total_fallbacks / total_submitted, 5) if total_submitted else 0.0,
        "rejected_commands": total_rejected,
        "submitted_commands": total_submitted,
        "ended_settlement_with_options": ended_sett_with_opts,
        "enterprise_final_level_dist": final_lv_dist,
        "enterprise_special_chosen_level_dist": spec_level_dist,
        "enterprise_special_max_avail_level_dist": spec_max_avail_dist,
        "enterprise_special_picked_max_rate": round(picked_max_total / spec_total, 4) if spec_total else 0.0,
        "enterprise_special_by_enterprise": ent_spec_summary,
        "enterprise_special_by_id": dict(sorted(spec_by_id.items(), key=lambda kv: -kv[1])[:25]),
        "city_style_special_total_enabled": tot_style_en,
        "city_style_special_total_selected": tot_style_sel,
        "city_style_special_trigger_rate": round(tot_style_sel / tot_style_en, 4) if tot_style_en else 0.0,
        "city_style_special_details": style_summary,
    }


def evaluate_candidate_full(
    name: str,
    cfg_path: Path,
    anchors: dict[str, Path],
    mode: str,
    sim_cmd: list[str],
    env: dict[str, str],
    cwd: str,
    out_dir: Path,
    governor: trainer.BuildQueueAwareCpuGovernor,
    seeds_4s: list[int],
    seeds_1v3: list[int],
    seeds_2v2: list[int],
    seeds_audit: list[int],
    audit_workers: int = 8,
) -> dict[str, Any]:
    """对单个候选包执行完整 5 维综合评估（单批满核并发跑完 4S + 全锚点 1v3 + 2v2）。"""
    t0 = time.time()
    err_dir = out_dir / "errors"
    hard_errors: list[dict[str, Any]] = []
    work_dir = out_dir / f"work_{name}"
    work_dir.mkdir(parents=True, exist_ok=True)

    # 维度 5(门禁): Quiz 32/32
    quiz_ok, quiz_p, quiz_t = trainer.run_quiz_gate(sim_cmd, cfg_path, env, cwd)
    print(f"[EVAL {name}] Quiz = {quiz_p}/{quiz_t} (passed={quiz_ok})", flush=True)

    # 单批满核并发打包：维度 1(4S) + 维度 2(全部锚点 1v3 四席位轮换) + 维度 3(2v2 抗干扰镜像)
    res_opps = [k for k in ("disrupt_vindictive", "factory") if k in anchors]
    if not res_opps and anchors:
        res_opps = [next(iter(anchors.keys()))]

    jobs: list[dict[str, Any]] = []
    for i, s in enumerate(seeds_4s):
        jobs.append({
            "arena": "4s",
            "tag": f"{name}_4s_{i}",
            "seed": s,
            "cfg_path": cfg_path,
            "out_json": work_dir / f"4s_{i}_{s}.json",
        })
    for aname, apath in anchors.items():
        for s in seeds_1v3:
            for seat in (1, 2, 3, 4):
                jobs.append({
                    "arena": "1v3_rot",
                    "anchor_name": aname,
                    "tag": f"{name}_1v3_{aname}_s{s}_p{seat}",
                    "seed": s,
                    "cand_seat": seat,
                    "seat_configs": [str(cfg_path) if p == seat else str(apath) for p in (1, 2, 3, 4)],
                    "out_json": work_dir / f"1v3_{aname}_{s}_p{seat}.json",
                })
    for oname in res_opps:
        opath = anchors[oname]
        for i, s in enumerate(seeds_2v2):
            for mirror, c_seats in (("A", (1, 4)), ("B", (2, 3))):
                jobs.append({
                    "arena": "2v2_res",
                    "opp_name": oname,
                    "tag": f"{name}_2v2_{oname}_{i}_{mirror}",
                    "seed": s,
                    "c_seats": c_seats,
                    "seat_configs": [str(cfg_path) if p in c_seats else str(opath) for p in (1, 2, 3, 4)],
                    "out_json": work_dir / f"2v2_{oname}_{i}_{mirror}_{s}.json",
                })

    print(f"[EVAL {name}] Dispatching combined batch of {len(jobs)} games (4S={len(seeds_4s)}, 1v3={len(anchors)*4*len(seeds_1v3)}, 2v2={len(res_opps)*2*len(seeds_2v2)})...", flush=True)
    all_rows = _run_benchmark_batch(sim_cmd, f"comp_{name}", mode, jobs, env, cwd, governor, err_dir, hard_errors)

    rows_4s = [r for r in all_rows if r.get("arena") == "4s"]
    dim1 = _summarize_4s_rows(name, rows_4s, len(seeds_4s))
    print(
        f"[EVAL {name}] Dim1 4S ({dim1['games_ok']}/{dim1['games_expected']}): "
        f"Avg={dim1['all_seat_avg']:.2f}, Win={dim1['winner_avg']:.2f}, "
        f"Low={dim1['lowest_seat_avg']:.2f}, P10={dim1['p10_score']:.1f}, "
        f">=40={dim1['ge40_seat_rate']*100:.1f}%, Pure=0={dim1['economy_from_4s']['pure_zero_seat_rate']*100:.1f}%, "
        f"Gold={dim1['economy_from_4s']['leftover_gold_avg']:.1f}",
        flush=True,
    )

    dim2_by_anchor: dict[str, Any] = {}
    for aname in anchors.keys():
        arows = [r for r in all_rows if r.get("arena") == "1v3_rot" and r.get("anchor_name") == aname]
        res_a = _summarize_1v3_rows(aname, arows, seeds_1v3)
        dim2_by_anchor[aname] = res_a
        print(
            f"[EVAL {name}] Dim2 1v3 vs {aname:18s}: "
            f"Win={res_a['win_share']*100:5.1f}% CI95=[{res_a['win_share_cluster_ci95'][0]*100:.1f}%,{res_a['win_share_cluster_ci95'][1]*100:.1f}%] | "
            f"Cand={res_a['candidate_avg']:.2f} vs Opp={res_a['opponent_avg']:.2f} | "
            f"Delta={res_a['delta']:+.2f}, LM={res_a['leader_margin']:+.2f}",
            flush=True,
        )

    anchor_list = list(dim2_by_anchor.values())
    pool_ws = sum(x["win_share_raw"] for x in anchor_list) / max(1, len(anchor_list))
    pool_delta = sum(x["delta"] for x in anchor_list) / max(1, len(anchor_list))
    pool_lm = sum(x["leader_margin"] for x in anchor_list) / max(1, len(anchor_list))
    pool_cand = sum(x["candidate_avg_raw"] for x in anchor_list) / max(1, len(anchor_list))
    min_anchor_ws = min((x["win_share_raw"] for x in anchor_list), default=0.0)
    min_anchor_delta = min((x["delta"] for x in anchor_list), default=0.0)

    dim3_matches: dict[str, Any] = {}
    for oname in res_opps:
        orows = [r for r in all_rows if r.get("arena") == "2v2_res" and r.get("opp_name") == oname]
        res_2v2 = _summarize_2v2_rows(oname, orows, 2 * len(seeds_2v2), dim1["all_seat_avg_raw"])
        dim3_matches[oname] = res_2v2
        print(
            f"[EVAL {name}] Dim3 2v2 vs {oname:18s}: "
            f"Cand={res_2v2['candidate_avg']:.2f} vs Opp={res_2v2['opponent_avg']:.2f} | "
            f"TeamWin={res_2v2['candidate_team_win_share']*100:.1f}% | DropVs4S={res_2v2['drop_vs_4s']:+.2f}",
            flush=True,
        )

    drop_1v3_pool = round(pool_cand - dim1["all_seat_avg_raw"], 2)
    drop_1v3_disrupt = (
        round(dim2_by_anchor["disrupt_vindictive"]["candidate_avg_raw"] - dim1["all_seat_avg_raw"], 2)
        if "disrupt_vindictive" in dim2_by_anchor
        else None
    )

    # 维度 4: audit-actions 经济与机制深度体检
    dim4_audit = evaluate_audit_actions(name, mode, cfg_path, seeds_audit, sim_cmd, env, cwd, max_workers=audit_workers)
    print(
        f"[EVAL {name}] Dim4 Audit ({dim4_audit['games_ok']}/{dim4_audit['games_expected']}): "
        f"Gold={dim4_audit['leftover_gold_avg']:.1f}, Pure=0={dim4_audit['pure_zero_seat_rate']*100:.1f}%, "
        f"PickedMaxEntSpec={dim4_audit['enterprise_special_picked_max_rate']*100:.1f}%, "
        f"StyleActTrigger={dim4_audit['city_style_special_trigger_rate']*100:.1f}%, "
        f"Fallback={dim4_audit['fallback_rate']*100:.3f}%, Rej={dim4_audit['rejected_commands']}",
        flush=True,
    )

    shutil.rmtree(work_dir, ignore_errors=True)

    return {
        "name": name,
        "config_path": str(cfg_path),
        "elapsed_seconds": round(time.time() - t0, 1),
        "hard_error_count": len(hard_errors),
        "dim1_4s_engine": dim1,
        "dim2_multi_anchor_1v3": {
            "pool_win_share": round(pool_ws, 4),
            "pool_delta": round(pool_delta, 2),
            "pool_leader_margin": round(pool_lm, 2),
            "pool_candidate_avg": round(pool_cand, 2),
            "min_anchor_win_share": round(min_anchor_ws, 4),
            "min_anchor_delta": round(min_anchor_delta, 2),
            "by_anchor": dim2_by_anchor,
        },
        "dim3_resilience_2v2": {
            "by_opponent": dim3_matches,
            "drop_1v3_pool_vs_4s": drop_1v3_pool,
            "drop_1v3_disrupt_vs_4s": drop_1v3_disrupt,
        },
        "dim4_economy_and_mechanics": {
            "from_4s": dim1["economy_from_4s"],
            "from_audit_actions": dim4_audit,
        },
        "dim5_robustness": {
            "quiz": {"passed": quiz_ok, "score": quiz_p, "total": quiz_t},
            "seat_order_balance_4s": dim1["seat_order_balance"],
            "public_enterprise_subsets_4s": dim1["public_enterprise_subsets"],
        },
    }


def render_markdown_report(title: str, results: list[dict[str, Any]], meta: dict[str, Any]) -> str:
    lines: list[str] = [
        f"# {title}",
        "",
        f"- 模式：`{meta.get('mode')}` | 锚点池：`{', '.join(meta.get('anchors', []))}` | 4S=`{meta.get('games_4s')}` 局 | 1v3=`{meta.get('seeds_1v3')}` 种子×4 席/锚点 | 2v2=`{meta.get('seeds_2v2')}` 种子×2 镜像 | Audit=`{meta.get('games_audit')}` 局",
        "",
        "## 总览对比（5 大维度核心指标）",
        "",
        "| 候选 | Quiz | 4S 均分 | WinnerAvg | LowestSeat / P10 | ≥40分占比 | 1v3 池胜率 / Delta | 最弱锚点胜率 | 2v2(对干扰) 均分 / 胜率 / 掉分差 | 余金 / Pure=0% | 企特最高级率 / 样式特动率 | 顺位极差 | 硬错 |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for r in results:
        d1 = r["dim1_4s_engine"]
        d2 = r["dim2_multi_anchor_1v3"]
        d3 = r["dim3_resilience_2v2"]
        d4a = r["dim4_economy_and_mechanics"]["from_audit_actions"]
        d4s = r["dim4_economy_and_mechanics"]["from_4s"]
        d5 = r["dim5_robustness"]
        q = d5["quiz"]
        m2v2 = d3["by_opponent"].get("disrupt_vindictive") or next(iter(d3["by_opponent"].values()), None)
        s2v2 = (
            f"{m2v2['candidate_avg']:.2f} / {m2v2['candidate_team_win_share']*100:.1f}% / {m2v2['drop_vs_4s']:+.2f}"
            if m2v2 else "N/A"
        )
        lines.append(
            f"| **{r['name']}** | {q['score']}/{q['total']} | **{d1['all_seat_avg']:.2f}** | {d1['winner_avg']:.2f} | "
            f"{d1['lowest_seat_avg']:.2f} / {d1['p10_score']:.1f} | {d1['ge40_seat_rate']*100:.1f}% | "
            f"**{d2['pool_win_share']*100:.1f}%** ({d2['pool_delta']:+.2f}) | {d2['min_anchor_win_share']*100:.1f}% | "
            f"{s2v2} | {d4s['leftover_gold_avg']:.1f} / {d4s['pure_zero_seat_rate']*100:.1f}% | "
            f"{d4a['enterprise_special_picked_max_rate']*100:.1f}% / {d4a['city_style_special_trigger_rate']*100:.1f}% | "
            f"{d5['seat_order_balance_4s']['score_spread']:.2f} | {r['hard_error_count']} |"
        )

    for r in results:
        d1 = r["dim1_4s_engine"]
        d2 = r["dim2_multi_anchor_1v3"]
        d3 = r["dim3_resilience_2v2"]
        d4a = r["dim4_economy_and_mechanics"]["from_audit_actions"]
        d4s = r["dim4_economy_and_mechanics"]["from_4s"]
        d5 = r["dim5_robustness"]
        lines.extend([
            "",
            f"---",
            f"## 详表：{r['name']}",
            "",
            "### 1. 绝对引擎实力（4S 镜像桌）",
            f"- 完赛 `{d1['games_ok']}/{d1['games_expected']}`：全桌均分 **`{d1['all_seat_avg']:.2f}`**（实时分 `{d1['realtime_avg']:.2f}`），WinnerAvg `{d1['winner_avg']:.2f}`，LowestSeatAvg **`{d1['lowest_seat_avg']:.2f}`**，P10 **`{d1['p10_score']:.1f}`**，Median `{d1['median_score']:.1f}`，范围 `[{d1['min_score']}, {d1['max_score']}]`",
            f"- 席位分布：≥40 分 **`{d1['ge40_seat_rate']*100:.1f}%`** | ≥35 分 `{d1['ge35_seat_rate']*100:.1f}%` | <25 分 `{d1['lt25_seat_rate']*100:.1f}%`",
            f"- 分项均值：设施分 `{d1['breakdown_avg']['facility_vp']:.2f}`（建房 `{d1['breakdown_avg']['facilities_built']:.2f}`），样式分 `{d1['breakdown_avg']['city_style_vp']:.2f}`（宣告 `{d1['breakdown_avg']['declared_styles']:.2f}`），区域分 `{d1['breakdown_avg']['region_vp']:.2f}`，资源分 `{d1['breakdown_avg']['resource_vp']:.2f}`",
            "",
            "### 2. 多锚点抗压胜率（1v3 四席位全轮换）",
            "",
            "| 对手锚点 | 局数 | Win Share (基准25%) | 簇 95% CI | Wilson 95% CI | 候选均分 vs 对手均分 | Delta | LeaderMargin |",
            "|---|---:|---:|---:|---:|---:|---:|---:|",
        ])
        for aname, a in d2["by_anchor"].items():
            lines.append(
                f"| `{aname}` | {a['games_ok']}/{a['games_expected']} | **{a['win_share']*100:.1f}%** | "
                f"[{a['win_share_cluster_ci95'][0]*100:.1f}%, {a['win_share_cluster_ci95'][1]*100:.1f}%] | "
                f"[{a['win_share_wilson_ci95'][0]*100:.1f}%, {a['win_share_wilson_ci95'][1]*100:.1f}%] | "
                f"{a['candidate_avg']:.2f} vs {a['opponent_avg']:.2f} | {a['delta']:+.2f} | {a['leader_margin']:+.2f} |"
            )

        lines.extend([
            "",
            "### 3. 抗干扰韧性（2v2 + 掉分差）",
            f"- 1v3 池均分相对 4S 掉分差：`{d3['drop_1v3_pool_vs_4s']:+.2f}` | 对强干扰 1v3 掉分差：`{d3['drop_1v3_disrupt_vs_4s']}`",
        ])
        for oname, m in d3["by_opponent"].items():
            lines.append(
                f"- 2v2 vs `{oname}`（{m['games_ok']}/{m['games_expected']}）：候选均分 `{m['candidate_avg']:.2f}` vs 对手 `{m['opponent_avg']:.2f}`（Delta `{m['delta']:+.2f}`），2v2 胜率 **`{m['candidate_team_win_share']*100:.1f}%`**，**对抗掉分差 `{m['drop_vs_4s']:+.2f}`**"
            )

        lines.extend([
            "",
            "### 4. 经济与机制健康度（4S 全量 + `audit-actions`）",
            f"- 4S 经济与稳定性：终局余金均值 `{d4s['leftover_gold_avg']:.2f}`（P90 `{d4s['leftover_gold_p90']:.1f}`），**零至纯席位率 `Pure=0%` = `{d4s['pure_zero_seat_rate']*100:.1f}%`**，FallbackRate `{d4s['fallback_rate']*100:.4f}%`（{d4s['total_fallbacks']}/{d4s['total_commands']}），FullValuation `{d4s['valuation_full_ratio']*100:.2f}%`",
            f"- `audit-actions`（{d4a['games_ok']}/{d4a['games_expected']} 局）：终局企业等级分布 `{d4a['enterprise_final_level_dist']}` | 企业特效选择等级分布 `{d4a['enterprise_special_chosen_level_dist']}` | 选最高可用级比例 **`{d4a['enterprise_special_picked_max_rate']*100:.1f}%`** | 拒绝指令 `{d4a['rejected_commands']}` | 残留必结收尾 `{d4a['ended_settlement_with_options']}`",
            "- 重点企业高阶特效选用（按企业分 L1–L4）：",
        ])
        for fe, stat in sorted(d4a["enterprise_special_by_enterprise"].items()):
            lines.append(
                f"  - `{fe}`：总计 `{stat['total']}`（L1={stat.get('L1',0)}, L2={stat.get('L2',0)}, L3={stat.get('L3',0)}, **L4={stat.get('L4',0)}**, L5={stat.get('L5',0)}）"
            )
        lines.append(f"- 城市样式特殊行动总触发率：**`{d4a['city_style_special_trigger_rate']*100:.1f}%`**（{d4a['city_style_special_total_selected']}/{d4a['city_style_special_total_enabled']}）：")
        for sid, st in sorted(d4a["city_style_special_details"].items(), key=lambda kv: -kv[1]["enabled"]):
            lines.append(
                f"  - `{st['name']}` (`{sid}`)：enabled={st['enabled']}, selected={st['selected']}, committed={st['committed']}, **触发率={st['trigger_rate']*100:.1f}%**"
            )

        lines.extend([
            "",
            "### 5. 场景与顺位鲁棒性",
            f"- Quiz 门禁：**`{d5['quiz']['score']}/{d5['quiz']['total']}`**（passed=`{d5['quiz']['passed']}`）",
            f"- 4S 顺位均衡度（极差 `{d5['seat_order_balance_4s']['score_spread']:.2f}` 分 / 胜率极差 `{d5['seat_order_balance_4s']['win_share_spread']*100:.1f}%`）："
            + " | ".join(
                f"P{p}={d5['seat_order_balance_4s'][f'P{p}']['avg_score']:.2f}({d5['seat_order_balance_4s'][f'P{p}']['win_share']*100:.1f}%)"
                for p in (1, 2, 3, 4)
            ),
            "- 分公开企业子集均值（4S）：",
            "",
            "| 公开企业 | 出现局数 | 全桌均分 | WinnerAvg | LowestSeat | 持有该企业席位均分 |",
            "|---|---:|---:|---:|---:|---:|",
        ])
        for eid, sub in d5["public_enterprise_subsets_4s"].items():
            if sub["public_games"] == 0:
                continue
            lines.append(
                f"| {sub['name']} (`{eid}`) | {sub['public_games']} | {sub['table_avg']:.2f} | "
                f"{sub['winner_avg']:.2f} | {sub['lowest_avg']:.2f} | "
                f"{sub['holder_avg']:.2f} ({sub['holder_seats']}席) |" if sub["holder_avg"] is not None else
                f"| {sub['name']} (`{eid}`) | {sub['public_games']} | {sub['table_avg']:.2f} | {sub['winner_avg']:.2f} | {sub['lowest_avg']:.2f} | N/A |"
            )

    return "\n".join(lines) + "\n"


def main() -> None:
    p = argparse.ArgumentParser(description="企业扩 5 维综合评估工具")
    p.add_argument("--mode", default="enterprise")
    p.add_argument("--sim-exe", required=True)
    p.add_argument("--dotnet-exe", default="dotnet")
    p.add_argument("--cwd", default="/ext/wang_zilong/NoMadCity")
    p.add_argument("--out-dir", required=True)
    p.add_argument("--anchors-dir", default="", help="锚点包保存/读取目录（默认 <out-dir>/anchors）")
    p.add_argument("--hist-farm-anchor", default="", help="历史高分种田锚点 JSON 路径")
    p.add_argument("--candidates", nargs="+", default=[], help="待评估候选列表，格式 name=path（留空则评估锚点池中的 factory 与 hist_farm）")
    p.add_argument("--prepare-anchors-only", action="store_true", help="仅生成并 Quiz 校验固定三风格锚点池后退出")
    p.add_argument("--games-4s", type=int, default=24)
    p.add_argument("--seeds-1v3", type=int, default=6, help="每个锚点的 1v3 四席位轮换种子数（总计 seeds*4 局/锚点）")
    p.add_argument("--seeds-2v2", type=int, default=8, help="2v2 混合桌种子数（每种子 A/B 镜像共 seeds*2 局）")
    p.add_argument("--games-audit", type=int, default=8, help="audit-actions 深度体检局数")
    p.add_argument("--base-seed", type=int, default=77202601)
    p.add_argument("--idle-max-cores", type=int, default=46)
    p.add_argument("--build-max-cores", type=int, default=20)
    p.add_argument("--title", default="企业扩 5 维综合评估报告")
    args = p.parse_args()

    env = _make_env()
    sim_cmd = trainer.resolve_sim_cmd(args.sim_exe, args.dotnet_exe)
    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    anchors_dir = Path(args.anchors_dir) if args.anchors_dir else (out_dir / "anchors")
    hist_src = Path(args.hist_farm_anchor) if args.hist_farm_anchor else None

    anchors = ensure_default_anchors(anchors_dir, sim_cmd, env, args.cwd, mode=args.mode, hist_farm_src=hist_src)
    print(f"[ANCHORS] Prepared {len(anchors)} anchors:", {k: str(v) for k, v in anchors.items()}, flush=True)

    # 先校验全部锚点的 Quiz 32/32
    for aname, apath in anchors.items():
        qok, qp, qt = trainer.run_quiz_gate(sim_cmd, apath, env, args.cwd)
        print(f"[ANCHOR QUIZ] {aname:18s}: {qp}/{qt} (passed={qok})", flush=True)
        if not qok:
            raise RuntimeError(f"Anchor {aname} failed Quiz gate: {qp}/{qt}")

    if args.prepare_anchors_only:
        meta_path = anchors_dir / "anchors_manifest.json"
        trainer.atomic_write_json(meta_path, {k: str(v) for k, v in anchors.items()})
        print(f"[ANCHORS] Manifest saved to {meta_path}", flush=True)
        return

    cand_pairs: list[tuple[str, Path]] = []
    if args.candidates:
        for item in args.candidates:
            if "=" not in item:
                raise ValueError(f"Candidate must be name=path, got {item!r}")
            cname, cpath = item.split("=", 1)
            cp = Path(cpath)
            if not cp.is_file():
                raise FileNotFoundError(f"Candidate bundle not found: {cp}")
            cand_pairs.append((cname.strip(), cp))
    else:
        for aname in ("factory", "hist_farm_gen069"):
            if aname in anchors:
                cand_pairs.append((aname, anchors[aname]))

    # 固定可复现种子集（四赛场种子互不相交）
    bs = int(args.base_seed)
    seeds_4s = [bs + i * 97 for i in range(args.games_4s)]
    seeds_1v3 = [bs + 100000 + i * 131 for i in range(args.seeds_1v3)]
    seeds_2v2 = [bs + 200000 + i * 157 for i in range(args.seeds_2v2)]
    seeds_audit = [bs + 300000 + i * 193 for i in range(args.games_audit)]

    governor = trainer.BuildQueueAwareCpuGovernor(
        idle_max_cores=args.idle_max_cores,
        build_max_cores=args.build_max_cores,
        build_total_cpu_cap_pct=71.0,
        min_mem_gib=24.0,
        status_path=out_dir / "eval_cpu_governor_live.json",
    )

    all_results: list[dict[str, Any]] = []
    for cname, cpath in cand_pairs:
        res = evaluate_candidate_full(
            cname, cpath, anchors, args.mode, sim_cmd, env, args.cwd, out_dir, governor,
            seeds_4s, seeds_1v3, seeds_2v2, seeds_audit,
            audit_workers=min(12, max(4, args.games_audit)),
        )
        all_results.append(res)

    meta = {
        "mode": args.mode,
        "anchors": list(anchors.keys()),
        "games_4s": args.games_4s,
        "seeds_1v3": args.seeds_1v3,
        "seeds_2v2": args.seeds_2v2,
        "games_audit": args.games_audit,
        "base_seed": args.base_seed,
    }
    payload = {"meta": meta, "anchors": {k: str(v) for k, v in anchors.items()}, "results": all_results}
    trainer.atomic_write_json(out_dir / "comprehensive_eval.json", payload)
    md = render_markdown_report(args.title, all_results, meta)
    (out_dir / "comprehensive_report.md").write_text(md, encoding="utf-8")
    print(f"[DONE] Saved comprehensive report to {out_dir / 'comprehensive_report.md'}", flush=True)


if __name__ == "__main__":
    main()
