#!/usr/bin/env python3
"""Track B：AI 实力进化训练器（冻结第一层基础价值表，仅优化第二/三层战术与动态路线姿态参数）。

设计原则：
1. 严格设置 InheritCurrentBaseProfile=true，绝不篡改 ReferencePrices / RoundConversionCurves / EffectReferenceValues；
2. 仅优化第二/三层策略参数（OpponentHarmWeight、区控阈值，以及第三层 RedZone / Camp 动态路线叠加参数）；
3. 四模式（core / enterprise / enterprise_infected / entrepreneur）四席位轮换对战当前最强基线 hard_auto；
4. 训练集种子与独立盲测留出种子严格隔离，避免过拟合单局或单模式。
"""
from __future__ import annotations

import argparse
import concurrent.futures
import copy
import json
import math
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
    ("rz_approach", 11.0, 4.0, 20.0, 2.5),
    ("rz_entry", 14.0, 5.0, 24.0, 3.0),
    ("rz_move_base", 9.0, 0.0, 16.0, 2.5),
    ("rz_unrev_scale", 1.35, 0.75, 2.00, 0.20),
    ("rz_harvest_scale", 0.80, 0.45, 1.35, 0.15),
    ("rz_region_scale", 0.95, 0.50, 1.60, 0.18),
    ("rz_style_gap", 1.25, 0.75, 2.00, 0.20),
    ("rz_build_prog", 5.5, 1.0, 12.0, 2.0),
    ("rz_special_scale", 1.05, 0.75, 1.40, 0.10),
    # Camp 姿态叠加
    ("cp_opp_cost", 1.40, 0.80, 2.00, 0.18),
    ("cp_approach", 3.5, 0.0, 9.0, 1.5),
    ("cp_entry", 2.0, 0.0, 9.0, 1.8),
    ("cp_move_base", 0.0, 0.0, 8.0, 1.5),
    ("cp_unrev_scale", 0.90, 0.50, 1.50, 0.18),
    ("cp_harvest_scale", 0.65, 0.40, 1.25, 0.15),
    ("cp_region_scale", 0.85, 0.45, 1.50, 0.18),
    ("cp_style_gap", 1.42, 0.85, 2.20, 0.22),
    ("cp_build_prog", 8.5, 2.0, 16.0, 2.2),
    ("cp_special_scale", 1.00, 0.75, 1.35, 0.10),
]


def default_vec() -> dict[str, float]:
    return {k: d for k, d, _, _, _ in PARAM_SPECS}


def build_bundle(vec: dict[str, float], version_tag: str = "track_b") -> dict[str, Any]:
    return {
        "BundleVersion": f"yc.bot_bundle.hard_auto.{version_tag}",
        "DifficultyId": f"hard_auto_{version_tag}",
        "StyleId": "balanced",
        "RouteStrategyId": "auto",
        "InheritCurrentBaseProfile": True,
        "ValueProfile": {
            "ProfileVersion": f"yc.value_profile.hard_auto.{version_tag}",
            "OpponentHarmWeight": round(vec["opp_harm"], 4),
            "RegionEarlyWeight": round(vec["region_early"], 4),
            "RegionAbandonDeficit": round(vec["region_abandon"], 4),
            "RegionSafeLead": round(vec["region_safe"], 4),
        },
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
    # 保持物理语义：RedZone 姿态的进红区权应不低于 Camp 姿态
    if out["rz_entry"] < out["cp_entry"] + 1.0:
        out["rz_entry"] = min(24.0, out["cp_entry"] + 1.0)
    if out["rz_approach"] < out["cp_approach"] + 1.0:
        out["rz_approach"] = min(20.0, out["cp_approach"] + 1.0)
    return out


def run_single_mode_duel(
    sim_exe: str,
    cfg_path: Path,
    baseline: str,
    mode: str,
    seeds: list[int],
    rotations: int,
    per_mode_parallel: int,
) -> tuple[str, dict[str, Any]]:
    cmd = [
        sim_exe,
        "duel",
        "--candidate-config", str(cfg_path),
        "--baseline", baseline,
        "--mode", mode,
        "--seeds", ",".join(str(s) for s in seeds),
        "--rotations", str(rotations),
        "--parallel", str(max(1, per_mode_parallel)),
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    try:
        data = json.loads(proc.stdout)
    except Exception:
        data = {
            "SucceededMatches": 0,
            "TotalMatches": len(seeds) * rotations,
            "CandidateWinRate": 0.0,
            "CandidateAvgRankScore": 0.0,
            "CandidateAvgScoreMargin": 0.0,
            "Error": proc.stderr[-300:] if proc.stderr else f"exit={proc.returncode}",
        }
    return mode, data


def evaluate_4modes(
    sim_exe: str,
    cfg_path: Path,
    baseline: str,
    mode_seeds: dict[str, list[int]],
    rotations: int,
    total_cores: int,
) -> dict[str, Any]:
    modes = list(mode_seeds.keys())
    per_mode_par = max(1, total_cores // max(1, len(modes)))
    by_mode: dict[str, Any] = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(modes)) as ex:
        futs = [
            ex.submit(run_single_mode_duel, sim_exe, cfg_path, baseline, m, mode_seeds[m], rotations, per_mode_par)
            for m in modes
        ]
        for fut in concurrent.futures.as_completed(futs):
            m, d = fut.result()
            by_mode[m] = d

    # 综合目标：四模式等权（名次分优势 + 胜率 + 分差），零过拟合单一模式
    win_rates = []
    rank_pts = []
    margins = []
    ok_matches = 0
    tot_matches = 0
    for m in modes:
        d = by_mode[m]
        ok = int(d.get("SucceededMatches", 0))
        tot = int(d.get("TotalMatches", 0))
        ok_matches += ok
        tot_matches += tot
        if ok > 0:
            win_rates.append(float(d.get("CandidateWinRate", 0.0)))
            rank_pts.append(float(d.get("CandidateAvgRankScore", 1.5)))
            margins.append(float(d.get("CandidateAvgScoreMargin", 0.0)))
    avg_win = sum(win_rates) / max(1, len(win_rates))
    avg_rank = sum(rank_pts) / max(1, len(rank_pts))
    avg_margin = sum(margins) / max(1, len(margins))
    # 标量适应度：名次分 (基准 1.50) + 0.12 * 分差 + 0.5 * (胜率 - 0.25)
    fitness = avg_rank + 0.12 * avg_margin + 0.50 * (avg_win - 0.25)
    return {
        "fitness": round(fitness, 4),
        "avg_win_rate": round(avg_win, 4),
        "avg_rank_points": round(avg_rank, 4),
        "avg_margin": round(avg_margin, 3),
        "ok_matches": ok_matches,
        "total_matches": tot_matches,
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


def main() -> None:
    parser = argparse.ArgumentParser(description="Track B：冻结第一层基础表，进化优化第二/三层 AI 实力")
    parser.add_argument("--sim-exe", required=True)
    parser.add_argument("--baseline", default="hard_auto")
    parser.add_argument("--cores", type=int, default=20)
    parser.add_argument("--iters", type=int, default=6)
    parser.add_argument("--rotations", type=int, default=4)
    parser.add_argument("--seeds-per-mode", type=int, default=1, help="每轮每模式训练种子数（1=4模式×4轮换=16局正好1波次约12分钟）")
    parser.add_argument("--blind-seeds-per-mode", type=int, default=2, help="盲测每模式种子数（2=4模式×8局=32局）")
    parser.add_argument("--skip-iter0", action="store_true", help="跳过对称自对弈 iter0，直接按理论基线 1.50 起跑")
    parser.add_argument("--out-dir", required=True)
    parser.add_argument("--seed", type=int, default=20261205)
    args = parser.parse_args()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    rng = random.Random(args.seed)

    # 训练集与独立盲测集严格隔离
    all_train_seeds = {
        "core": [810101, 810203, 810307],
        "enterprise": [820101, 820203, 820307],
        "enterprise_infected": [830101, 830203, 830307],
        "entrepreneur": [840101, 840203, 840307],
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
    best_cfg_path.write_text(json.dumps(build_bundle(best_vec, "iter0"), ensure_ascii=False, indent=2), encoding="utf-8")

    if args.skip_iter0:
        best_eval = {
            "fitness": 1.5000,
            "avg_win_rate": 0.2500,
            "avg_rank_points": 1.5000,
            "avg_margin": 0.0,
            "ok_matches": 0,
            "total_matches": 0,
            "by_mode": {},
        }
        history = [{"iter": 0, "accepted": True, "elapsed_s": 0.0, "eval": best_eval, "vec": best_vec}]
        print("[TrackB iter 0 BASE] skipped symmetric self-play -> theoretical baseline fitness=1.5000 win=0.250 rank=1.500 margin=+0.00", flush=True)
    else:
        t0 = time.time()
        best_eval = evaluate_4modes(args.sim_exe, best_cfg_path, args.baseline, train_seeds, args.rotations, args.cores)
        history = [{"iter": 0, "accepted": True, "elapsed_s": round(time.time() - t0, 1), "eval": best_eval, "vec": best_vec}]
        print(f"[TrackB iter 0 BASE] fitness={best_eval['fitness']:.4f} win={best_eval['avg_win_rate']:.3f} rank={best_eval['avg_rank_points']:.3f} margin={best_eval['avg_margin']:+.2f} ok={best_eval['ok_matches']}/{best_eval['total_matches']}", flush=True)

    for it in range(1, args.iters + 1):
        scale = 1.0 if it <= max(2, args.iters // 2) else 0.55
        k_dims = 6 if it <= max(2, args.iters // 2) else 4
        cand_vec = mutate_vec(best_vec, rng, scale=scale, k_dims=k_dims)
        cand_path = out_dir / f"cand_iter{it}.json"
        cand_path.write_text(json.dumps(build_bundle(cand_vec, f"iter{it}"), ensure_ascii=False, indent=2), encoding="utf-8")

        ti = time.time()
        ev = evaluate_4modes(args.sim_exe, cand_path, args.baseline, train_seeds, args.rotations, args.cores)
        accepted = ev["ok_matches"] >= int(ev["total_matches"] * 0.85) and ev["fitness"] > best_eval["fitness"] + 0.015
        if accepted:
            best_vec = cand_vec
            best_eval = ev
            best_cfg_path.write_text(json.dumps(build_bundle(best_vec, f"best_iter{it}"), ensure_ascii=False, indent=2), encoding="utf-8")
        history.append({"iter": it, "accepted": accepted, "elapsed_s": round(time.time() - ti, 1), "eval": ev, "vec": cand_vec})
        tag = "ACCEPT" if accepted else "reject"
        print(f"[TrackB iter {it:2d} {tag}] fitness={ev['fitness']:.4f} (best={best_eval['fitness']:.4f}) win={ev['avg_win_rate']:.3f} rank={ev['avg_rank_points']:.3f} margin={ev['avg_margin']:+.2f} ok={ev['ok_matches']}/{ev['total_matches']} ({round(time.time()-ti,1)}s)", flush=True)
        (out_dir / "train_history.json").write_text(json.dumps(history, ensure_ascii=False, indent=2), encoding="utf-8")

    # 独立盲测留出集验证（64 局，4 模式 × 4 新种子 × 4 席位轮换）
    print("[TrackB] Running strict blind holdout validation (64 matches across 4 modes)...", flush=True)
    tb = time.time()
    blind_eval = evaluate_4modes(args.sim_exe, best_cfg_path, args.baseline, blind_seeds, args.rotations, args.cores)
    print(f"[TrackB BLIND] fitness={blind_eval['fitness']:.4f} win={blind_eval['avg_win_rate']:.3f} rank={blind_eval['avg_rank_points']:.3f} margin={blind_eval['avg_margin']:+.2f} ok={blind_eval['ok_matches']}/{blind_eval['total_matches']} ({round(time.time()-tb,1)}s)", flush=True)

    summary = {
        "baseline": args.baseline,
        "best_train": best_eval,
        "blind_holdout": blind_eval,
        "best_vec": best_vec,
        "default_vec": default_vec(),
        "best_bundle_path": str(best_cfg_path),
    }
    (out_dir / "track_b_summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
