#!/usr/bin/env python3
"""将 NoMadCity.AiSim probe-values 产出的完整 R1-R8 实测 JSON 转换为：
1. 可直接回填人机基础数值模型与 tune_ai_params.py --init-config 的标准参数包 JSON；
2. 面向 DIY 数值设计的可读 Markdown 基准报告（含 R1-R8 全回合表、AR1/AR2 对比、移除己方影响力/弃手牌代价与拥挤度回归）。
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

from tune_ai_params import (
    BASE_EFFECT_BOUNDS,
    BASE_EFFECT_DEFAULTS,
    BASE_EFFECT_KEY_MAP,
    build_candidate_bundle,
    get_route_defaults_and_bounds,
)

RESOURCE_PROBE_TO_ASSET = {
    "res.originium": ("Originium", 3.0),
    "res.shard": ("OriginiumShard", 3.0),
    "res.iron": ("Iron", 4.0),
    "res.gold": ("GoldVoucher", 1.0),
    "res.pure": ("PureOriginium", 15.0),
}

EFFECT_PROBE_TO_PROFILE_KEY = {
    "effect.place_influence": ("eff_influence_place", "influence.place"),
    "effect.remove_opp_influence": ("eff_influence_remove", "influence.remove"),
    "effect.replace_influence": ("eff_influence_replace", "influence.replace"),
    "effect.dispatch_influence": ("eff_influence_move", "influence.move"),
    "effect.extra_main_action": ("eff_action_main", "action.main"),
    "effect.enterprise_upgrade": ("eff_enterprise_upgrade", "enterprise.upgrade"),
}

DEFAULT_CURVES = {
    "GoldVoucher": [0.20, 0.14, 0.04, -0.08, -0.28, -0.50, -0.65, -0.80],
    "Originium": [0.14, 0.12, 0.08, 0.02, -0.10, -0.22, -0.26, -0.32],
    "OriginiumShard": [0.16, 0.14, 0.10, 0.03, -0.08, -0.20, -0.24, -0.30],
    "Iron": [0.15, 0.13, 0.09, 0.03, -0.06, -0.18, -0.22, -0.28],
    "PureOriginium": [0.00, 0.00, 0.00, 0.02, 0.04, 0.05, 0.05, 0.02],
    "Score": [-0.05, -0.05, -0.03, 0.00, 0.02, 0.04, 0.05, 0.05],
}


def clamp(v: float, lo: float, hi: float) -> float:
    return max(lo, min(hi, v))


def smooth_curve_3pt(vals: list[float], strength: float = 0.25) -> list[float]:
    if len(vals) != 8 or strength <= 0.0:
        return list(vals)
    out = []
    for i in range(8):
        if i == 0:
            nbr = vals[1]
        elif i == 7:
            nbr = vals[6]
        else:
            nbr = 0.5 * (vals[i - 1] + vals[i + 1])
        out.append((1.0 - strength) * vals[i] + strength * nbr)
    return out


def fit_weighted_linear_curve(points: list[tuple[int, float, float]]) -> list[float] | None:
    """对 (round 1..8, measured_gold, weight) 做加权最小二乘线性回归，输出平滑的 R1-R8 趋势曲线。"""
    if len(points) < 2:
        return None
    w_sum = sum(w for _, _, w in points)
    if w_sum <= 1e-9:
        return None
    mx = sum(r * w for r, _, w in points) / w_sum
    my = sum(y * w for _, y, w in points) / w_sum
    sxx = sum(w * (r - mx) ** 2 for r, _, w in points)
    sxy = sum(w * (r - mx) * (y - my) for r, y, w in points)
    slope = (sxy / sxx) if sxx > 1e-9 else 0.0
    intercept = my - slope * mx
    return [intercept + slope * r for r in range(1, 9)]


def build_profile_from_probe(
    probe_data: dict[str, Any],
    route: str = "redzone",
    prior_strength: float = 16.0,
    max_blend: float = 0.85,
    smooth_strength: float = 0.25,
    trend_weight: float = 0.70,
) -> tuple[dict[str, Any], list[dict[str, Any]]]:
    mode = probe_data.get("Mode", "enterprise")
    overall_by_id = {x["ProbeId"]: x for x in probe_data.get("OverallSummary", [])}
    by_round = probe_data.get("ByRoundSummary", {})
    total_snaps = max(1, int(probe_data.get("TotalSnapshots", 1)))

    base_vec, _ = get_route_defaults_and_bounds(route)
    bundle = build_candidate_bundle(base_vec, route=route, mode=mode)
    bundle["BundleVersion"] = f"yc.bot_bundle.probe_calibrated.{mode}.{route}.v1"
    vp = bundle["ValueProfile"]
    vp["ProfileVersion"] = f"yc.value_profile.probe_calibrated.{mode}.{route}.v1"

    # 1. 回填基础效果参考值（经验贝叶斯收缩，样本量越大权重越趋近 max_blend）
    backfill_rows: list[dict[str, Any]] = []
    eff_refs = vp.setdefault("EffectReferenceValues", {})
    for probe_id, (vec_key, eff_key) in EFFECT_PROBE_TO_PROFILE_KEY.items():
        if mode == "core" and eff_key == "enterprise.upgrade":
            continue
        prior_val = BASE_EFFECT_DEFAULTS[vec_key]
        lo, hi = BASE_EFFECT_BOUNDS[vec_key]
        row = overall_by_id.get(probe_id)
        if not row or row.get("N", 0) <= 0:
            backfill_rows.append({
                "key": eff_key,
                "probe_id": probe_id,
                "n": 0,
                "prior": prior_val,
                "measured": None,
                "weight": 0.0,
                "backfilled": prior_val,
            })
            continue
        n = int(row["N"])
        measured = float(row["UnitGoldEquiv"])
        # 若该探针出现异常缺失（例如大量分支失败或跳过导致覆盖率不足且均值异常偏低），温和收缩至先验
        coverage = n / total_snaps
        eff_prior = prior_strength if coverage >= 0.96 else prior_strength * 2.5
        w = min(max_blend, n / (n + max(1e-6, eff_prior)))
        blended = clamp((1.0 - w) * prior_val + w * measured, lo, hi)
        eff_refs[eff_key] = round(blended, 3)
        backfill_rows.append({
            "key": eff_key,
            "probe_id": probe_id,
            "n": n,
            "prior": round(prior_val, 3),
            "measured": round(measured, 3),
            "weight": round(w, 3),
            "backfilled": round(blended, 3),
        })

    # 2. 回填 R1-R8 逐回合资源转化曲线：先按 1/(SE^2+baseVar) 拟合平滑趋势线，再与单点实测与先验融合，消除单回合 N=24 锯齿毛刺
    curves = vp.setdefault("RoundConversionCurves", {})
    for probe_id, (asset_name, ref_price) in RESOURCE_PROBE_TO_ASSET.items():
        prior_curve = list(curves.get(asset_name, DEFAULT_CURVES[asset_name]))
        round_map = by_round.get(probe_id, {})
        min_gold = 14.5 if asset_name == "PureOriginium" else 0.15 * ref_price
        max_gold = 2.2 * ref_price

        fit_pts: list[tuple[int, float, float]] = []
        total_n = 0
        for r in range(1, 9):
            entry = round_map.get(f"R{r}")
            if not entry or entry.get("N", 0) <= 0:
                continue
            n_r = int(entry["N"])
            total_n += n_r
            g_r = clamp(float(entry["UnitGoldEquiv"]), min_gold, max_gold)
            se_r = float(entry.get("UnitStdErrGold", 0.0))
            w_inv = n_r / (se_r * se_r + (0.5 * ref_price) ** 2)
            fit_pts.append((r, g_r, w_inv))

        trend_gold = fit_weighted_linear_curve(fit_pts)

        raw_curve = []
        for r in range(1, 9):
            entry = round_map.get(f"R{r}")
            prior_c = prior_curve[r - 1]
            if not entry or entry.get("N", 0) <= 0:
                raw_curve.append(prior_c)
                continue
            n_r = int(entry["N"])
            pt_gold = clamp(float(entry["UnitGoldEquiv"]), min_gold, max_gold)
            if trend_gold is not None:
                tr_g = clamp(trend_gold[r - 1], min_gold, max_gold)
                # 线性趋势占主导（默认 70%），保留 30% 单回合局部特征
                est_gold = trend_weight * tr_g + (1.0 - trend_weight) * pt_gold
            else:
                est_gold = pt_gold
            emp_c = est_gold / ref_price - 1.0
            w_r = min(max_blend, total_n / (total_n + max(1e-6, prior_strength)))
            c_val = clamp((1.0 - w_r) * prior_c + w_r * emp_c, -0.90, 1.50)
            raw_curve.append(c_val)

        smoothed = smooth_curve_3pt(raw_curve, strength=smooth_strength)
        # 规则物理边界约束：
        # 1) 至纯源石在 R6-R8 保持至少 0.00（>=15.0 终局保底锚点）
        # 2) 金票终局仅作平分决胜，R6-R8 必须随终局无套利上限回落（确保终局前 130 金换 10 至纯源石等变现恒正收益）
        if asset_name == "PureOriginium":
            for idx in range(5, 8):
                smoothed[idx] = max(0.0, smoothed[idx])
        elif asset_name == "GoldVoucher":
            endgame_caps = {5: 0.15, 6: -0.05, 7: -0.25}
            for idx, cap in endgame_caps.items():
                smoothed[idx] = min(smoothed[idx], cap)
            # 保持 R4->R8 总体单调不增，避免单回合阈值跳变造成后期误囤金票
            for idx in range(3, 8):
                smoothed[idx] = min(smoothed[idx], smoothed[idx - 1])
        curves[asset_name] = [round(clamp(v, -0.90, 1.50), 4) for v in smoothed]
        ov = overall_by_id.get(probe_id)
        backfill_rows.append({
            "key": f"Curve.{asset_name} (ref={ref_price})",
            "probe_id": probe_id,
            "n": total_n,
            "prior": round(ref_price * (1.0 + sum(prior_curve) / 8.0), 2),
            "measured": round(float(ov["UnitGoldEquiv"]), 2) if ov and ov.get("N", 0) > 0 else None,
            "weight": round(min(max_blend, total_n / (total_n + prior_strength)), 3) if total_n > 0 else 0.0,
            "backfilled": round(ref_price * (1.0 + sum(curves[asset_name]) / 8.0), 2),
        })

    return bundle, backfill_rows


def render_markdown_report(
    probe_data: dict[str, Any],
    bundle: dict[str, Any],
    backfill_rows: list[dict[str, Any]],
) -> str:
    lines: list[str] = []
    mode = probe_data.get("Mode", "unknown")
    seeds = probe_data.get("Seeds", [])
    rounds = probe_data.get("Rounds", [])
    ars = probe_data.get("ActionRounds", [])

    lines.append(f"# {mode} 模式全回合（R1-R8）DIY 基础数值实测与人机回填报告")
    lines.append("")
    lines.append(f"- **规则模式**：`{mode}`（`RuleModeId={probe_data.get('RuleModeId')}`，扩展：`{', '.join(probe_data.get('Expansions', []))}`）")
    lines.append(f"- **采样策略**：`{probe_data.get('Policy')}`（配置：`{probe_data.get('PolicyConfig') or '内置预设'}`）")
    lines.append(f"- **随机种子（共 {len(seeds)} 局）**：`{', '.join(str(s) for s in seeds)}`")
    lines.append(f"- **覆盖范围**：回合 `R{min(rounds) if rounds else 1}-R{max(rounds) if rounds else 8}` × 行动轮 `{', '.join('AR' + str(a) for a in ars)}` × 席位 `{probe_data.get('Seats')}`")
    lines.append(f"- **样本统计**：总快照 `{probe_data.get('TotalSnapshots')}`，有效样本 `{probe_data.get('TotalSamples')}`，失败分支 `{probe_data.get('FailedBranches')}`，跳过 `{probe_data.get('SkippedProbes')}`，耗时 `{probe_data.get('ElapsedSeconds')}s`")
    lines.append(f"- **基准锚点**：`1 分 = {probe_data.get('ScoreGoldAnchor', 15.0)} 金票`")
    lines.append("")

    lines.append("## 一、总览表（单位因果价值与早/中/后期演变）")
    lines.append("")
    lines.append("| 探针 | 类别 | N | 单位 ΔVP | 单位金票等价 (±95%CI) | 前期 R1-R3 (金票) | 中期 R4-R6 (金票) | 后期 R7-R8 (金票) | 说明 |")
    lines.append("|---|---|---:|---:|---:|---:|---:|---:|---|")
    for row in probe_data.get("OverallSummary", []):
        lines.append(
            f"| `{row['ProbeId']}` | {row['Group']} | {row['N']} | {row['UnitMeanDeltaVP']:+.4f} | "
            f"**{row['UnitGoldEquiv']:+.2f}** (±{row['UnitCI95Gold']:.2f}) | "
            f"{row['EarlyR1R3Gold']:+.2f} | {row['MidR4R6Gold']:+.2f} | {row['LateR7R8Gold']:+.2f} | {row['Description']} |"
        )
    lines.append("")

    lines.append("## 二、R1–R8 逐回合单位金票等价表")
    lines.append("")
    lines.append("| 探针 | R1 | R2 | R3 | R4 | R5 | R6 | R7 | R8 |")
    lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|")
    by_round = probe_data.get("ByRoundSummary", {})
    for row in probe_data.get("OverallSummary", []):
        pid = row["ProbeId"]
        rmap = by_round.get(pid, {})
        cells = []
        for r in range(1, 9):
            e = rmap.get(f"R{r}")
            if not e or e.get("N", 0) == 0:
                cells.append("-")
            else:
                cells.append(f"{e['UnitGoldEquiv']:+.2f} (n={e['N']})")
        lines.append(f"| `{pid}` | " + " | ".join(cells) + " |")
    lines.append("")

    lines.append("## 三、行动轮对比（AR1 vs AR2 单位金票等价）")
    lines.append("")
    lines.append("| 探针 | AR1 (金票) | AR2 (金票) | AR2 - AR1 |")
    lines.append("|---|---:|---:|---:|")
    by_ar = probe_data.get("ByActionRoundSummary", {})
    for row in probe_data.get("OverallSummary", []):
        pid = row["ProbeId"]
        amap = by_ar.get(pid, {})
        a1 = amap.get("AR1", {})
        a2 = amap.get("AR2", {})
        v1 = a1.get("UnitGoldEquiv") if a1.get("N", 0) > 0 else None
        v2 = a2.get("UnitGoldEquiv") if a2.get("N", 0) > 0 else None
        s1 = f"{v1:+.2f} (n={a1['N']})" if v1 is not None else "-"
        s2 = f"{v2:+.2f} (n={a2['N']})" if v2 is not None else "-"
        diff = f"{(v2 - v1):+.2f}" if (v1 is not None and v2 is not None) else "-"
        lines.append(f"| `{pid}` | {s1} | {s2} | {diff} |")
    lines.append("")

    regs = probe_data.get("CrowdingRegressions", {})
    if regs:
        lines.append("## 四、拥挤度与稀缺度线性回归（金票等价 vs 场上状态）")
        lines.append("")
        lines.append("| 回归项 | N | X 范围 | 截距 (金票) | 斜率 (金票/每+1 X) | R² | 低位桶 | 中位桶 | 高位桶 |")
        lines.append("|---|---:|---|---:|---:|---:|---|---|---|")
        for key, rg in regs.items():
            def fmt_b(b):
                if not b:
                    return "-"
                return f"X={b['XAvg']} → {b['GoldAvg']:+.2f} (n={b['N']})"
            lines.append(
                f"| `{key}` | {rg['N']} | [{rg['XMin']}, {rg['XMax']}] | {rg['InterceptGold']:+.2f} | "
                f"**{rg['SlopeGoldPerUnitX']:+.4f}** | {rg['R2']:.4f} | "
                f"{fmt_b(rg.get('LowBucket'))} | {fmt_b(rg.get('MidBucket'))} | {fmt_b(rg.get('HighBucket'))} |"
            )
        lines.append("")

    lines.append("## 五、自动回填人机基础数值模型对照")
    lines.append("")
    lines.append("| 模型参数键 | 来源探针 | N | 原默认基准 | 实测金票均值 | 融合权重 | 回填后数值 |")
    lines.append("|---|---|---:|---:|---:|---:|---:|")
    for r in backfill_rows:
        meas = f"{r['measured']:+.2f}" if r["measured"] is not None else "-"
        lines.append(
            f"| `{r['key']}` | `{r['probe_id']}` | {r['n']} | {r['prior']} | {meas} | {r['weight']:.2f} | **{r['backfilled']}** |"
        )
    lines.append("")
    lines.append("### 回填后的 8 回合转化曲线（`RoundConversionCurves`）")
    lines.append("")
    lines.append("```json")
    lines.append(json.dumps(bundle["ValueProfile"]["RoundConversionCurves"], ensure_ascii=False, indent=2))
    lines.append("```")
    lines.append("")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description="将 probe-values JSON 自动回填为标准 ValueProfile 参数包与 DIY 基准 Markdown 表")
    parser.add_argument("--probe-json", required=True, help="NoMadCity.AiSim probe-values 输出 JSON 路径")
    parser.add_argument("--out-profile", required=True, help="输出的回填参数包 JSON 路径（可供 benchmark / tune_ai_params --init-config 使用）")
    parser.add_argument("--out-markdown", default=None, help="可选输出的 DIY 基准报告 Markdown 路径")
    parser.add_argument("--route", default="redzone", choices=["redzone", "camp"], help="目标基础路线骨架")
    parser.add_argument("--prior-strength", type=float, default=16.0, help="经验贝叶斯先验虚拟样本数（越小越贴近实测）")
    parser.add_argument("--max-blend", type=float, default=0.85, help="实测数据最大融合权重上限")
    parser.add_argument("--smooth", type=float, default=0.25, help="8 回合资源曲线三点轻度平滑系数 (0=不平滑)")
    args = parser.parse_args()

    probe_data = json.loads(Path(args.probe_json).read_text(encoding="utf-8"))
    bundle, rows = build_profile_from_probe(
        probe_data,
        route=args.route,
        prior_strength=args.prior_strength,
        max_blend=args.max_blend,
        smooth_strength=args.smooth,
    )

    out_profile = Path(args.out_profile)
    out_profile.parent.mkdir(parents=True, exist_ok=True)
    out_profile.write_text(json.dumps(bundle, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"[OK] Wrote calibrated profile bundle -> {out_profile}")

    if args.out_markdown:
        md = render_markdown_report(probe_data, bundle, rows)
        out_md = Path(args.out_markdown)
        out_md.parent.mkdir(parents=True, exist_ok=True)
        out_md.write_text(md, encoding="utf-8")
        print(f"[OK] Wrote DIY markdown report -> {out_md}")


if __name__ == "__main__":
    main()
