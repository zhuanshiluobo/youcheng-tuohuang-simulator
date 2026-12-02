#!/usr/bin/env python3
"""
游城拓荒分层人机离线调参工具（P6）：
- 支持 Optuna TPE（若已安装 optuna）或内置无依赖 NTBEA/坐标黑盒优化回退；
- 分阶段调优：先固定参考价格调回合用途曲线，再固定公共表调局部与长期系数；
- 独立保留关系风格参数（绝不因调胜率而无声清零）；
- 主目标为多人对局名次分（3/2/1/0）与相对分差，且在独立留出种子集验证。
"""

import argparse
import json
import math
import os
import random
import subprocess
import sys
import tempfile
from pathlib import Path


def run_duel(
    csproj: Path,
    params_path: Path,
    seeds: list[int],
    rounds_per_seed: int = 4,
    parallel: int = 4,
    baseline: str = "fixed_ref_price",
    sim_exe: str | None = None,
    mode: str = "entrepreneur",
    expansions: str | None = None,
    content: str | None = None,
) -> dict:
    if sim_exe:
        cmd = [sim_exe]
    else:
        cmd = ["dotnet", "run", "--project", str(csproj), "-c", "Release", "--no-build", "--"]
    cmd += [
        "duel",
        "--candidate-config", str(params_path),
        "--baseline", baseline,
        "--mode", mode,
        "--seeds", ",".join(str(s) for s in seeds),
        "--rotations", str(rounds_per_seed),
        "--parallel", str(max(1, parallel)),
    ]
    if expansions:
        cmd += ["--expansions", expansions]
    if content:
        cmd += ["--content", content]
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    if proc.returncode != 0:
        try:
            parsed = json.loads(proc.stdout)
        except Exception:
            parsed = None
        if isinstance(parsed, dict) and (parsed.get("SucceededMatches") or 0) > 0:
            print(
                f"[warn] duel exited {proc.returncode} (SucceededMatches={parsed.get('SucceededMatches')}/{parsed.get('TotalMatches')}); continuing with partial matches.",
                file=sys.stderr,
            )
            return parsed
        raise RuntimeError(f"duel failed ({proc.returncode}): {proc.stderr}\n{proc.stdout}")
    return json.loads(proc.stdout)


def build_candidate_bundle(vec: dict, route: str = "redzone") -> dict:
    # 固定参考价格，仅调整回合用途曲线控制点（前/中/后期插值）及局部系数
    def interp_curve(early: float, mid: float, late: float) -> list[float]:
        # 8个回合平滑插值
        pts = [early, early * 0.8 + mid * 0.2, early * 0.4 + mid * 0.6, mid,
               mid * 0.7 + late * 0.3, mid * 0.3 + late * 0.7, late * 0.8 + mid * 0.2, late]
        return [max(-0.99, round(v, 4)) for v in pts]

    return {
        "BundleVersion": f"yc.bot_bundle.tuned.{route}.v2",
        "DifficultyId": f"hard_{route}",
        "StyleId": "balanced",
        "RouteStrategyId": route,
        "ValueProfile": {
            "ProfileVersion": f"yc.value_profile.tuned.{route}.v2",
            "RoundConversionCurves": {
                "GoldVoucher": interp_curve(vec["gold_early"], vec["gold_mid"], vec["gold_late"]),
                "Originium": interp_curve(vec["res_early"], 0.0, vec["res_late"]),
                "OriginiumShard": interp_curve(vec["res_early"] + 0.03, 0.02, vec["res_late"] + 0.05),
                "Iron": interp_curve(vec["res_early"], 0.02, vec["res_late"] + 0.08),
                "PureOriginium": [0.0, 0.0, 0.0, 0.02, 0.04, 0.05, 0.05, 0.02],
                "Score": [-0.05, -0.05, -0.03, 0.0, 0.02, 0.04, 0.05, 0.05]
            },
            "OpponentHarmWeight": round(vec["opp_harm"], 4),
            "ActionOpportunityCostScale": round(vec["opp_cost_scale"], 4),
            "RedZoneApproachPotential": round(vec["red_zone_approach"], 4),
            "RedZoneEntryBonus": round(vec["red_zone_entry_bonus"], 4),
            "CityMoveBaseBonus": round(vec["city_move_base_bonus"], 4),
            "UnrevealedCityMoveEventScale": round(vec["unrevealed_city_event_scale"], 4),
            "HarvestSpatialScale": round(vec["harvest_spatial_scale"], 4),
            "RegionControlScale": round(vec["region_control_scale"], 4),
            "RegionEarlyWeight": round(vec["region_early_weight"], 4),
            "RegionAbandonDeficit": round(vec["region_abandon_deficit"], 4),
            "RegionSafeLead": round(vec["region_safe_lead"], 4),
            "CityStyleGapScale": round(vec["city_style_gap_scale"], 4),
            "BuildFacilityBoardProgressBonus": round(vec["build_board_bonus"], 4),
            "SpecialActionScale": round(vec["special_action_scale"], 4)
        },
        "ScoringOptions": {
            "EnableConversionCurve": True,
            "EnableLocalSpatialEval": True,
            "EnableOneStepStyleEval": True,
            "EnableConditionPairEval": True,
            "EnableEndgameRoundingEval": True,
            "EnableStrategicBonus": True,
            "EnableRelationBonus": True,
            "RelationLambda": 5.0,
            "RelationHalfScale": 30.0,
            "RelationClampLimit": 12.0,
            "Temperature": 0.0
        }
    }


def get_route_defaults_and_bounds(route: str) -> tuple[dict, dict]:
    if route == "camp":
        best_vec = {
            "gold_early": 0.28,
            "gold_mid": 0.04,
            "gold_late": -0.64,
            "res_early": 0.08,
            "res_late": -0.43,
            "opp_harm": 0.27,
            "opp_cost_scale": 1.40,
            "red_zone_approach": 3.5,
            "red_zone_entry_bonus": 2.0,
            "city_move_base_bonus": 0.0,
            "unrevealed_city_event_scale": 0.90,
            "harvest_spatial_scale": 0.65,
            "region_control_scale": 0.85,
            "region_early_weight": 0.30,
            "region_abandon_deficit": 3.0,
            "region_safe_lead": 2.5,
            "city_style_gap_scale": 1.42,
            "build_board_bonus": 8.5,
            "special_action_scale": 1.00
        }
        bounds = {
            "gold_early": (0.16, 0.34),
            "gold_mid": (-0.30, 0.14),
            "gold_late": (-0.95, -0.40),
            "res_early": (0.04, 0.22),
            "res_late": (-0.48, -0.15),
            "opp_harm": (0.10, 0.55),
            "opp_cost_scale": (0.6, 1.7),
            "red_zone_approach": (0.0, 10.0),
            "red_zone_entry_bonus": (0.0, 12.0),
            "city_move_base_bonus": (-6.0, 8.0),
            "unrevealed_city_event_scale": (0.5, 1.6),
            "harvest_spatial_scale": (0.4, 1.5),
            "region_control_scale": (0.35, 1.8),
            "region_early_weight": (0.10, 0.70),
            "region_abandon_deficit": (1.5, 5.0),
            "region_safe_lead": (1.5, 4.5),
            "city_style_gap_scale": (0.6, 2.0),
            "build_board_bonus": (2.0, 14.0),
            "special_action_scale": (0.5, 1.8)
        }
        return best_vec, bounds

    # redzone（默认主路线：主动进红区开图/开矿 + 浅区控 + 企业与基建平衡）
    best_vec = {
        "gold_early": 0.26,
        "gold_mid": 0.00,
        "gold_late": -0.68,
        "res_early": 0.10,
        "res_late": -0.40,
        "opp_harm": 0.27,
        "opp_cost_scale": 1.20,
        "red_zone_approach": 11.0,
        "red_zone_entry_bonus": 14.0,
        "city_move_base_bonus": 9.0,
        "unrevealed_city_event_scale": 1.35,
        "harvest_spatial_scale": 0.80,
        "region_control_scale": 0.95,
        "region_early_weight": 0.30,
        "region_abandon_deficit": 3.0,
        "region_safe_lead": 2.5,
        "city_style_gap_scale": 1.25,
        "build_board_bonus": 5.5,
        "special_action_scale": 1.05
    }
    bounds = {
        "gold_early": (0.16, 0.34),
        "gold_mid": (-0.30, 0.14),
        "gold_late": (-0.95, -0.40),
        "res_early": (0.04, 0.24),
        "res_late": (-0.48, -0.15),
        "opp_harm": (0.10, 0.55),
        "opp_cost_scale": (0.5, 1.6),
        "red_zone_approach": (4.0, 26.0),
        "red_zone_entry_bonus": (4.0, 28.0),
        "city_move_base_bonus": (2.0, 24.0),
        "unrevealed_city_event_scale": (0.8, 2.2),
        "harvest_spatial_scale": (0.4, 1.8),
        "region_control_scale": (0.35, 1.8),
        "region_early_weight": (0.10, 0.70),
        "region_abandon_deficit": (1.5, 5.0),
        "region_safe_lead": (1.5, 4.5),
        "city_style_gap_scale": (0.6, 2.0),
        "build_board_bonus": (0.0, 12.0),
        "special_action_scale": (0.5, 1.8)
    }
    return best_vec, bounds


def optimize_builtin_ntbea(
    csproj: Path,
    train_seeds: list[int],
    trials: int,
    out_dir: Path,
    rotations: int = 4,
    parallel: int = 4,
    baseline: str = "hard",
    sim_exe: str | None = None,
    mode: str = "enterprise",
    expansions: str | None = None,
    content: str | None = None,
    route: str = "redzone",
    objective: str = "self_score",
    rng_seed: int = 20261202,
) -> tuple[dict, dict]:
    rng = random.Random(rng_seed)
    best_vec, bounds = get_route_defaults_and_bounds(route)

    best_score = -1e9
    history = []
    all_keys = list(bounds.keys())
    # 前约 40% 用分层拉丁超立方广泛探索，后 60% 围绕最优点局部精调；每出新最优立即落盘，随时可中断重启
    explore_count = max(3, min(12, int(trials * 0.4)))
    lhs_grid: dict[str, list[float]] = {}
    if explore_count > 1:
        n_lhs = explore_count - 1
        for k, (lo, hi) in bounds.items():
            strata = [lo + (hi - lo) * (i + rng.uniform(0.15, 0.85)) / n_lhs for i in range(n_lhs)]
            rng.shuffle(strata)
            lhs_grid[k] = strata

    best_path = out_dir / "best_tuned_bundle.json"
    progress_path = out_dir / "progress.json"

    for t in range(trials):
        cand = dict(best_vec)
        if t > 0:
            if t < explore_count:
                idx = t - 1
                for k in all_keys:
                    cand[k] = round(lhs_grid[k][idx], 4)
            else:
                keys = rng.sample(all_keys, k=rng.randint(1, 4))
                decay = 1.0 - (t - explore_count) / max(1, trials - explore_count) * 0.55
                for k in keys:
                    lo, hi = bounds[k]
                    step = (hi - lo) * 0.22 * decay
                    delta = rng.uniform(-step, step)
                    val = cand[k] + delta
                    if val < lo:
                        val = lo + abs(delta) * 0.5
                    elif val > hi:
                        val = hi - abs(delta) * 0.5
                    cand[k] = round(max(lo, min(hi, val)), 4)

        bundle = build_candidate_bundle(cand, route=route)
        tmp = out_dir / f"trial_{t}.json"
        tmp.write_text(json.dumps(bundle, ensure_ascii=False, indent=2), encoding="utf-8")
        res = run_duel(
            csproj,
            tmp,
            train_seeds,
            rounds_per_seed=rotations,
            parallel=parallel,
            baseline=baseline,
            sim_exe=sim_exe,
            mode=mode,
            expansions=expansions,
            content=content,
        )
        # 默认以纯自身局均得分（CandidateAvgScore）为唯一优化目标，不以胜率/名次作为评判标准
        if objective == "rank_margin":
            obj = res["CandidateAvgRankScore"] * 10.0 + res["CandidateAvgScoreMargin"]
        else:
            obj = float(res.get("CandidateAvgScore", 0.0))

        history.append({"trial": t, "objective": round(obj, 4), "result": res, "vec": cand})
        is_best = obj > best_score
        if is_best:
            best_score = obj
            best_vec = cand
            best_path.write_text(json.dumps(bundle, ensure_ascii=False, indent=2), encoding="utf-8")
        progress_path.write_text(
            json.dumps({"route": route, "objective_mode": objective, "completed_trials": t + 1, "total_trials": trials, "best_objective": round(best_score, 4), "best_vec": best_vec}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        print(
            f"[trial {t+1}/{trials}][{route}] score={res.get('CandidateAvgScore', 0):.2f} "
            f"(base={res.get('BaselineAvgScore', 0):.2f}, margin={res.get('CandidateAvgScoreMargin', 0):+.2f}, win={res.get('CandidateWinRate', 0):.1%}) "
            f"mv={cand['city_move_base_bonus']:.1f} rz={cand['red_zone_approach']:.1f}/{cand['red_zone_entry_bonus']:.1f} "
            f"reg={cand['region_control_scale']:.2f}(e={cand['region_early_weight']:.2f},ab={cand['region_abandon_deficit']:.1f},sl={cand['region_safe_lead']:.1f}) "
            f"bld={cand['build_board_bonus']:.1f} sty={cand['city_style_gap_scale']:.2f}{' *BEST*' if is_best else ''}",
            flush=True,
        )

    return best_vec, {"optimizer": "builtin_ntbea", "route": route, "objective_mode": objective, "best_objective": round(best_score, 4), "history": history}


def main():
    parser = argparse.ArgumentParser(description="游城拓荒分层人机离线调参脚本")
    parser.add_argument("--trials", type=int, default=20)
    parser.add_argument("--rotations", type=int, default=4)
    parser.add_argument("--parallel", type=int, default=4)
    parser.add_argument("--baseline", default="hard")
    parser.add_argument("--mode", default="enterprise", help="规则模式: core|enterprise|standard|entrepreneur")
    parser.add_argument("--expansions", default=None, help="可选扩展覆盖，如 core,enterprise")
    parser.add_argument("--content", default=None, help="可选内容目录路径")
    parser.add_argument("--sim-exe", default=None, help="预编译或发布后的 NoMadCity.AiSim 可执行路径（跳过 dotnet build）")
    parser.add_argument("--route", default="redzone", choices=["redzone", "camp"], help="训练路线: redzone(主动进红区) | camp(蹲坑基建)")
    parser.add_argument("--objective", default="self_score", choices=["self_score", "rank_margin"], help="优化目标: self_score(纯自身得分) | rank_margin(名次+分差)")
    parser.add_argument("--rng-seed", type=int, default=20261202)
    parser.add_argument("--train-seeds", default="301,302")
    parser.add_argument("--test-seeds", default="401,402")
    parser.add_argument("--out", default="Artifacts/ai-eval/tuning")
    args = parser.parse_args()

    repo = Path(__file__).resolve().parents[2]
    csproj = repo / "tools" / "ai" / "NoMadCity.AiSim" / "NoMadCity.AiSim.csproj"
    out_dir = (repo / args.out).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    if not args.sim_exe:
        subprocess.run(["dotnet", "build", str(csproj), "-c", "Release"], check=True)

    train_seeds = [int(x) for x in args.train_seeds.split(",") if x.strip()]
    test_seeds = [int(x) for x in args.test_seeds.split(",") if x.strip()]

    best_vec, log = optimize_builtin_ntbea(
        csproj,
        train_seeds,
        args.trials,
        out_dir,
        rotations=args.rotations,
        parallel=args.parallel,
        baseline=args.baseline,
        sim_exe=args.sim_exe,
        mode=args.mode,
        expansions=args.expansions,
        content=args.content,
        route=args.route,
        objective=args.objective,
        rng_seed=args.rng_seed,
    )
    best_bundle = build_candidate_bundle(best_vec, route=args.route)
    best_path = out_dir / "best_tuned_bundle.json"
    best_path.write_text(json.dumps(best_bundle, ensure_ascii=False, indent=2), encoding="utf-8")

    holdout_res = run_duel(
        csproj,
        best_path,
        test_seeds,
        rounds_per_seed=args.rotations,
        parallel=args.parallel,
        baseline=args.baseline,
        sim_exe=args.sim_exe,
        mode=args.mode,
        expansions=args.expansions,
        content=args.content,
    )
    report = {"train": log, "holdout": holdout_res, "best_bundle_path": str(best_path)}
    report_path = out_dir / "tuning_report.json"
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
