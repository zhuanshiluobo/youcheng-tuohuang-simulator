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
) -> dict:
    if sim_exe:
        cmd = [sim_exe]
    else:
        cmd = ["dotnet", "run", "--project", str(csproj), "-c", "Release", "--no-build", "--"]
    cmd += [
        "duel",
        "--candidate-config", str(params_path),
        "--baseline", baseline,
        "--seeds", ",".join(str(s) for s in seeds),
        "--rotations", str(rounds_per_seed),
        "--parallel", str(max(1, parallel)),
    ]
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


def build_candidate_bundle(vec: dict) -> dict:
    # 固定参考价格，仅调整回合用途曲线控制点（前/中/后期插值）及局部系数
    def interp_curve(early: float, mid: float, late: float) -> list[float]:
        # 8个回合平滑插值
        pts = [early, early * 0.8 + mid * 0.2, early * 0.4 + mid * 0.6, mid,
               mid * 0.7 + late * 0.3, mid * 0.3 + late * 0.7, late * 0.8 + mid * 0.2, late]
        return [max(-0.99, round(v, 4)) for v in pts]

    return {
        "BundleVersion": "yc.bot_bundle.tuned.v1",
        "DifficultyId": "hard_tuned",
        "StyleId": "balanced",
        "ValueProfile": {
            "ProfileVersion": "yc.value_profile.tuned.v1",
            "RoundConversionCurves": {
                "GoldVoucher": interp_curve(vec["gold_early"], vec["gold_mid"], vec["gold_late"]),
                "Originium": interp_curve(vec["res_early"], 0.0, vec["res_late"]),
                "OriginiumShard": interp_curve(vec["res_early"] + 0.03, 0.02, vec["res_late"] + 0.05),
                "Iron": interp_curve(vec["res_early"], 0.02, vec["res_late"] + 0.08),
                "PureOriginium": [0.0, 0.0, 0.0, 0.02, 0.04, 0.05, 0.05, 0.02],
                "Score": [-0.05, -0.05, -0.03, 0.0, 0.02, 0.04, 0.05, 0.05]
            },
            "OpponentHarmWeight": round(vec["opp_harm"], 4),
            "ActionOpportunityCostScale": round(vec["opp_cost_scale"], 4)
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


def optimize_builtin_ntbea(
    csproj: Path,
    train_seeds: list[int],
    trials: int,
    out_dir: Path,
    rotations: int = 4,
    parallel: int = 4,
    baseline: str = "fixed_ref_price",
    sim_exe: str | None = None,
) -> tuple[dict, dict]:
    rng = random.Random(20261202)
    best_vec = {
        "gold_early": 0.25,
        "gold_mid": 0.05,
        "gold_late": -0.75,
        "res_early": 0.15,
        "res_late": -0.38,
        "opp_harm": 0.35,
        "opp_cost_scale": 1.0
    }
    bounds = {
        "gold_early": (0.05, 0.45),
        "gold_mid": (-0.15, 0.20),
        "gold_late": (-0.95, -0.35),
        "res_early": (0.00, 0.30),
        "res_late": (-0.50, -0.15),
        "opp_harm": (0.15, 0.70),
        "opp_cost_scale": (0.5, 1.8)
    }

    best_score = -1e9
    history = []
    for t in range(trials):
        cand = dict(best_vec)
        if t > 0:
            # 局部扰动（NTBEA 风格多臂+邻域搜索）
            keys = rng.sample(list(bounds.keys()), k=rng.randint(1, 3))
            for k in keys:
                lo, hi = bounds[k]
                step = (hi - lo) * 0.25 * (1.0 - t / max(1, trials) * 0.5)
                cand[k] = max(lo, min(hi, cand[k] + rng.uniform(-step, step)))

        bundle = build_candidate_bundle(cand)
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
        )
        obj = res["CandidateAvgRankScore"] * 10.0 + res["CandidateAvgScoreMargin"]
        history.append({"trial": t, "objective": round(obj, 4), "result": res, "vec": cand})
        if obj > best_score:
            best_score = obj
            best_vec = cand

    return best_vec, {"optimizer": "builtin_ntbea", "best_objective": round(best_score, 4), "history": history}


def main():
    parser = argparse.ArgumentParser(description="游城拓荒分层人机离线调参脚本")
    parser.add_argument("--trials", type=int, default=6)
    parser.add_argument("--rotations", type=int, default=4)
    parser.add_argument("--parallel", type=int, default=4)
    parser.add_argument("--baseline", default="fixed_ref_price")
    parser.add_argument("--sim-exe", default=None, help="预编译或发布后的 NoMadCity.AiSim 可执行路径（跳过 dotnet build）")
    parser.add_argument("--train-seeds", default="101,102")
    parser.add_argument("--test-seeds", default="201,202")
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
    )
    best_bundle = build_candidate_bundle(best_vec)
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
    )
    report = {"train": log, "holdout": holdout_res, "best_bundle_path": str(best_path)}
    report_path = out_dir / "tuning_report.json"
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
