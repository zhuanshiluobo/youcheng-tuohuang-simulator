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


BASE_EFFECT_KEY_MAP = {
    "eff_influence_place": "influence.place",
    "eff_influence_remove": "influence.remove",
    "eff_influence_replace": "influence.replace",
    "eff_influence_move": "influence.move",
    "eff_action_main": "action.main",
    "eff_enterprise_upgrade": "enterprise.upgrade",
    "eff_enterprise_special": "enterprise.special",
    "eff_character_cover": "character.cover",
    "eff_event_green": "event.green",
    "eff_event_yellow": "event.yellow",
    "eff_event_red": "event.red",
    "eff_facility_build": "facility.build",
}

BASE_EFFECT_DEFAULTS = {
    "eff_influence_place": 10.0,
    "eff_influence_remove": 10.0,
    "eff_influence_replace": 18.0,
    "eff_influence_move": 5.0,
    "eff_action_main": 20.0,
    "eff_enterprise_upgrade": 10.0,
    "eff_enterprise_special": 20.0,
    "eff_character_cover": 25.0,
    "eff_event_green": 9.5,
    "eff_event_yellow": 15.0,
    "eff_event_red": 19.5,
    "eff_facility_build": 30.0,
}

BASE_EFFECT_BOUNDS = {
    "eff_influence_place": (3.0, 22.0),
    "eff_influence_remove": (3.0, 22.0),
    "eff_influence_replace": (8.0, 32.0),
    "eff_influence_move": (1.0, 14.0),
    "eff_action_main": (10.0, 38.0),
    "eff_enterprise_upgrade": (4.0, 26.0),
    "eff_enterprise_special": (8.0, 38.0),
    "eff_character_cover": (10.0, 42.0),
    "eff_event_green": (4.0, 18.0),
    "eff_event_yellow": (8.0, 26.0),
    "eff_event_red": (10.0, 34.0),
    "eff_facility_build": (14.0, 46.0),
}


def build_candidate_bundle(vec: dict, route: str = "redzone", mode: str = "enterprise") -> dict:
    # 固定 Score=15.0 锚点；支持同步写入 12 项基础效果参考值（与房间高级人机设置同源）及曲线/路线系数
    def interp_curve(early: float, mid: float, late: float) -> list[float]:
        pts = [early, early * 0.8 + mid * 0.2, early * 0.4 + mid * 0.6, mid,
               mid * 0.7 + late * 0.3, mid * 0.3 + late * 0.7, late * 0.8 + mid * 0.2, late]
        return [max(-0.99, round(v, 4)) for v in pts]

    effect_refs = {
        eff_key: round(float(vec.get(vec_key, BASE_EFFECT_DEFAULTS[vec_key])), 2)
        for vec_key, eff_key in BASE_EFFECT_KEY_MAP.items()
    }

    return {
        "BundleVersion": f"yc.bot_bundle.tuned.{mode}.{route}.v3",
        "DifficultyId": f"hard_{route}",
        "StyleId": "balanced",
        "RouteStrategyId": route,
        "ModeId": mode,
        "ValueProfile": {
            "ProfileVersion": f"yc.value_profile.tuned.{mode}.{route}.v3",
            "EffectReferenceValues": effect_refs,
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


def apply_init_config(vec: dict, init_config_path: str | None) -> dict:
    if not init_config_path:
        return vec
    p = Path(init_config_path)
    if not p.exists():
        raise FileNotFoundError(f"init config not found: {p}")
    data = json.loads(p.read_text(encoding="utf-8"))
    vp = data.get("ValueProfile") or {}
    out = dict(vec)
    scalar_map = {
        "OpponentHarmWeight": "opp_harm",
        "ActionOpportunityCostScale": "opp_cost_scale",
        "RedZoneApproachPotential": "red_zone_approach",
        "RedZoneEntryBonus": "red_zone_entry_bonus",
        "CityMoveBaseBonus": "city_move_base_bonus",
        "UnrevealedCityMoveEventScale": "unrevealed_city_event_scale",
        "HarvestSpatialScale": "harvest_spatial_scale",
        "RegionControlScale": "region_control_scale",
        "RegionEarlyWeight": "region_early_weight",
        "RegionAbandonDeficit": "region_abandon_deficit",
        "RegionSafeLead": "region_safe_lead",
        "CityStyleGapScale": "city_style_gap_scale",
        "BuildFacilityBoardProgressBonus": "build_board_bonus",
        "SpecialActionScale": "special_action_scale",
    }
    for json_k, vec_k in scalar_map.items():
        if json_k in vp and vp[json_k] is not None:
            out[vec_k] = float(vp[json_k])
    curves = vp.get("RoundConversionCurves") or {}
    if isinstance(curves.get("GoldVoucher"), list) and len(curves["GoldVoucher"]) == 8:
        out["gold_early"] = float(curves["GoldVoucher"][0])
        out["gold_mid"] = float(curves["GoldVoucher"][3])
        out["gold_late"] = float(curves["GoldVoucher"][7])
    if isinstance(curves.get("Originium"), list) and len(curves["Originium"]) == 8:
        out["res_early"] = float(curves["Originium"][0])
        out["res_late"] = float(curves["Originium"][7])
    eff_refs = vp.get("EffectReferenceValues") or {}
    for vec_k, eff_k in BASE_EFFECT_KEY_MAP.items():
        if eff_k in eff_refs:
            raw = eff_refs[eff_k]
            if isinstance(raw, dict) and "DefaultValue" in raw:
                out[vec_k] = float(raw["DefaultValue"])
            elif isinstance(raw, (int, float)):
                out[vec_k] = float(raw)
    return out


def get_route_defaults_and_bounds(route: str) -> tuple[dict, dict]:
    if route == "camp":
        best_vec = {
            **BASE_EFFECT_DEFAULTS,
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
            **BASE_EFFECT_BOUNDS,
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

    best_vec = {
        **BASE_EFFECT_DEFAULTS,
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
        **BASE_EFFECT_BOUNDS,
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


def select_active_keys(stage: str, mode: str, all_bounds: dict) -> list[str]:
    base_keys = list(BASE_EFFECT_KEY_MAP.keys()) + ["gold_early", "gold_mid", "gold_late", "res_early", "res_late"]
    if mode == "core":
        base_keys = [k for k in base_keys if k not in ("eff_enterprise_upgrade", "eff_enterprise_special")]
    route_keys = [
        "opp_harm", "opp_cost_scale", "red_zone_approach", "red_zone_entry_bonus",
        "city_move_base_bonus", "unrevealed_city_event_scale", "harvest_spatial_scale",
        "region_control_scale", "region_early_weight", "region_abandon_deficit",
        "region_safe_lead", "city_style_gap_scale", "build_board_bonus", "special_action_scale"
    ]
    if stage == "base_effects":
        return [k for k in base_keys if k in all_bounds]
    if stage == "route_spatial":
        return [k for k in route_keys if k in all_bounds]
    return [k for k in (base_keys + route_keys) if k in all_bounds]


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
    stage: str = "base_effects",
    objective: str = "self_score",
    rng_seed: int = 20261202,
    init_config: str | None = None,
) -> tuple[dict, dict]:
    rng = random.Random(rng_seed)
    best_vec, bounds = get_route_defaults_and_bounds(route)
    best_vec = apply_init_config(best_vec, init_config)
    active_keys = select_active_keys(stage, mode, bounds)

    best_score = -1e9
    history = []
    # 前约 35% 用分层拉丁超立方广泛探索活动子空间，后 65% 围绕最优点小步坐标精调；失败局施加严厉惩罚避免掉局污染
    explore_count = max(3, min(10, int(trials * 0.35)))
    lhs_grid: dict[str, list[float]] = {}
    if explore_count > 1:
        n_lhs = explore_count - 1
        for k in active_keys:
            lo, hi = bounds[k]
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
                for k in active_keys:
                    cand[k] = round(lhs_grid[k][idx], 4)
            else:
                k_mut = min(len(active_keys), rng.randint(1, 3))
                keys = rng.sample(active_keys, k=k_mut)
                decay = 1.0 - (t - explore_count) / max(1, trials - explore_count) * 0.55
                for k in keys:
                    lo, hi = bounds[k]
                    step = (hi - lo) * 0.20 * decay
                    delta = rng.uniform(-step, step)
                    val = cand[k] + delta
                    if val < lo:
                        val = lo + abs(delta) * 0.5
                    elif val > hi:
                        val = hi - abs(delta) * 0.5
                    cand[k] = round(max(lo, min(hi, val)), 4)

        bundle = build_candidate_bundle(cand, route=route, mode=mode)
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
        total_m = int(res.get("TotalMatches") or 0)
        ok_m = int(res.get("SucceededMatches") or 0)
        failed_m = max(0, total_m - ok_m)
        fail_penalty = failed_m * 5.0
        if objective == "rank_margin":
            raw_obj = res["CandidateAvgRankScore"] * 10.0 + res["CandidateAvgScoreMargin"]
        else:
            raw_obj = float(res.get("CandidateAvgScore", 0.0))
        obj = raw_obj - fail_penalty

        history.append({"trial": t, "objective": round(obj, 4), "raw_objective": round(raw_obj, 4), "failed_matches": failed_m, "result": res, "vec": cand})
        is_best = obj > best_score
        if is_best:
            best_score = obj
            best_vec = cand
            best_path.write_text(json.dumps(bundle, ensure_ascii=False, indent=2), encoding="utf-8")
        progress_path.write_text(
            json.dumps({
                "mode": mode, "route": route, "stage": stage, "objective_mode": objective,
                "completed_trials": t + 1, "total_trials": trials,
                "best_objective": round(best_score, 4), "best_vec": best_vec
            }, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        if stage == "base_effects":
            summary_tail = (
                f"pl={cand['eff_influence_place']:.1f} rm={cand['eff_influence_remove']:.1f} "
                f"rp={cand['eff_influence_replace']:.1f} mvI={cand['eff_influence_move']:.1f} "
                f"act={cand['eff_action_main']:.1f} upg={cand['eff_enterprise_upgrade']:.1f} "
                f"esp={cand['eff_enterprise_special']:.1f} cov={cand['eff_character_cover']:.1f} "
                f"bld={cand['eff_facility_build']:.1f}"
            )
        else:
            summary_tail = (
                f"mv={cand['city_move_base_bonus']:.1f} rz={cand['red_zone_approach']:.1f}/{cand['red_zone_entry_bonus']:.1f} "
                f"reg={cand['region_control_scale']:.2f}(e={cand['region_early_weight']:.2f},ab={cand['region_abandon_deficit']:.1f},sl={cand['region_safe_lead']:.1f}) "
                f"bld={cand['build_board_bonus']:.1f} sty={cand['city_style_gap_scale']:.2f}"
            )
        print(
            f"[trial {t+1}/{trials}][{mode}/{route}/{stage}] ok={ok_m}/{total_m} score={res.get('CandidateAvgScore', 0):.2f} "
            f"(base={res.get('BaselineAvgScore', 0):.2f}, margin={res.get('CandidateAvgScoreMargin', 0):+.2f}, win={res.get('CandidateWinRate', 0):.1%}) "
            f"{summary_tail}{' *BEST*' if is_best else ''}",
            flush=True,
        )

    return best_vec, {
        "optimizer": "builtin_ntbea", "mode": mode, "route": route, "stage": stage,
        "objective_mode": objective, "best_objective": round(best_score, 4), "history": history
    }


def main():
    parser = argparse.ArgumentParser(description="游城拓荒分层人机离线调参脚本")
    parser.add_argument("--trials", type=int, default=20)
    parser.add_argument("--rotations", type=int, default=4)
    parser.add_argument("--parallel", type=int, default=4)
    parser.add_argument("--baseline", default="hard")
    parser.add_argument("--mode", default="enterprise", help="规则模式: core|enterprise|enterprise_infected|standard|entrepreneur")
    parser.add_argument("--expansions", default=None, help="可选扩展覆盖，如 core,enterprise")
    parser.add_argument("--content", default=None, help="可选内容目录路径")
    parser.add_argument("--sim-exe", default=None, help="预编译或发布后的 NoMadCity.AiSim 可执行路径（跳过 dotnet build）")
    parser.add_argument("--route", default="redzone", choices=["redzone", "camp"], help="训练路线: redzone(主动进红区) | camp(蹲坑基建)")
    parser.add_argument("--stage", default="base_effects", choices=["base_effects", "route_spatial", "joint"], help="分阶段调参: base_effects(12项基础数值+曲线) | route_spatial(路线与浅区控) | joint(联合)")
    parser.add_argument("--init-config", default=None, help="可选热启动参数包 JSON 路径（如阶段A产出的 best_tuned_bundle.json）")
    parser.add_argument("--objective", default="self_score", choices=["self_score", "rank_margin"], help="优化目标: self_score(纯自身得分) | rank_margin(名次+分差)")
    parser.add_argument("--rng-seed", type=int, default=20261202)
    parser.add_argument("--train-seeds", default="301,302,303,304,305,306")
    parser.add_argument("--test-seeds", default="401,402,403,404")
    parser.add_argument("--random-train-seeds", type=int, default=0, help="若>0则使用N个全新随机训练种子（不与测试种子重复，并记录进报告）")
    parser.add_argument("--random-test-seeds", type=int, default=0, help="若>0则使用N个全新随机盲测种子（不与训练种子重复，并记录进报告）")
    parser.add_argument("--out", default="Artifacts/ai-eval/tuning")
    args = parser.parse_args()

    repo = Path(__file__).resolve().parents[2]
    csproj = repo / "tools" / "ai" / "NoMadCity.AiSim" / "NoMadCity.AiSim.csproj"
    out_dir = (repo / args.out).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    if not args.sim_exe:
        subprocess.run(["dotnet", "build", str(csproj), "-c", "Release"], check=True)

    sys_rng = random.SystemRandom()
    if args.random_train_seeds > 0:
        train_seeds = sorted(sys_rng.sample(range(100000, 99999999), args.random_train_seeds))
    else:
        train_seeds = [int(x) for x in args.train_seeds.split(",") if x.strip()]

    if args.random_test_seeds > 0:
        used = set(train_seeds)
        test_seeds = []
        while len(test_seeds) < args.random_test_seeds:
            cand_s = sys_rng.randrange(100000, 99999999)
            if cand_s not in used:
                used.add(cand_s)
                test_seeds.append(cand_s)
        test_seeds.sort()
    else:
        test_seeds = [int(x) for x in args.test_seeds.split(",") if x.strip()]

    print(f"[seeds] train={train_seeds} test={test_seeds}", flush=True)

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
        stage=args.stage,
        objective=args.objective,
        rng_seed=args.rng_seed,
        init_config=args.init_config,
    )
    best_bundle = build_candidate_bundle(best_vec, route=args.route, mode=args.mode)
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
    report = {
        "train_seeds": train_seeds,
        "test_seeds": test_seeds,
        "train": log,
        "holdout": holdout_res,
        "best_bundle_path": str(best_path),
    }
    report_path = out_dir / "tuning_report.json"
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
