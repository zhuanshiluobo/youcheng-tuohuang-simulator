"""检查训练器默认热启动与内置困难人机的一致性，不启动训练或修改参数。"""
import argparse
import json
from pathlib import Path
import subprocess

import train_highdim_es as es


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sim-exe", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True, help="新建独立输出目录")
    parser.add_argument("--assert", dest="assert_mode", action="store_true", help="断言往返无截断且三组探针一致，失败返回非零退出码")
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=False)
    sim = str(args.sim_exe.resolve())
    profiles = args.out / "profiles.json"
    subprocess.run([sim, "export-profiles", "--out", str(profiles)], check=True)
    factory = json.loads(profiles.read_text(encoding="utf-8-sig"))
    report = {"version": factory["ProfileVersion"], "modes": {}}
    for mode, profile in factory["EnvironmentProfiles"].items():
        specs = es.active_specs_for_mode(mode)
        start = es.parse_env_profile_to_vec(profile, specs)
        normalized = es.clamp_u(es.vec_to_u(start, specs), specs)
        actual = es.u_to_vec(normalized, specs)
        bundle = es.build_highdim_bundle(mode, actual, "audit")
        restored = es.parse_env_profile_to_vec(bundle["ValueProfile"]["EnvironmentProfiles"][mode], specs)
        report["modes"][mode] = {
            "dimensions": len(specs),
            "factory_to_start": {k: [start[k], v] for k, v in actual.items() if abs(start[k] - v) > 1e-8},
            "start_to_bundle": {k: [v, restored[k]] for k, v in actual.items() if abs(restored[k] - v) > 1e-8},
        }
        if mode == "infected":
            (args.out / "warm.json").write_text(json.dumps(bundle), encoding="utf-8")
            # 对照组直接保留工厂值，让房间的平衡风格决定倍率。
            aligned = es.build_highdim_bundle(mode, start, "aligned")
            aligned["ScoringOptions"].pop("RelationLambda", None)
            (args.out / "aligned.json").write_text(json.dumps(aligned), encoding="utf-8")

    report["infected_probes"] = {}
    for name in ("builtin", "warm", "aligned"):
        cmd = [sim, "audit-architecture"]
        if name != "builtin":
            cmd.extend(["--policy-config", str(args.out / f"{name}.json")])
        probe = json.loads(subprocess.check_output(cmd, encoding="utf-8-sig"))
        if probe["Environment"] != "infected":
            raise ValueError(probe["Environment"])
        report["infected_probes"][name] = probe
    failures = []
    for mode, mdata in report["modes"].items():
        if mdata["factory_to_start"]:
            failures.append(f"T05: mode={mode} factory_to_start truncated: {mdata['factory_to_start']}")
        if mdata["start_to_bundle"]:
            failures.append(f"T05: mode={mode} start_to_bundle mismatch: {mdata['start_to_bundle']}")
    builtin_p = report["infected_probes"]["builtin"]
    warm_p = report["infected_probes"]["warm"]
    aligned_p = report["infected_probes"]["aligned"]
    for label, other in (("warm", warm_p), ("aligned", aligned_p)):
        if abs(builtin_p["Ar1CharacterHoldThresholdScale"] - other["Ar1CharacterHoldThresholdScale"]) > 1e-6:
            failures.append(
                f"T05: Ar1CharacterHoldThresholdScale mismatch builtin={builtin_p['Ar1CharacterHoldThresholdScale']} vs {label}={other['Ar1CharacterHoldThresholdScale']}"
            )
        if abs(builtin_p["RelationBonus"] - other["RelationBonus"]) > 1e-6:
            failures.append(
                f"T05: RelationBonus mismatch builtin={builtin_p['RelationBonus']} vs {label}={other['RelationBonus']}"
            )
    if args.assert_mode:
        for name, probe in report["infected_probes"].items():
            if not probe.get("AssertionPassed", True):
                for err in probe.get("AssertionFailures", []):
                    failures.append(f"probe[{name}] {err}")
    report["assertion_mode"] = args.assert_mode
    report["assertion_passed"] = len(failures) == 0
    report["assertion_failures"] = failures
    result = args.out / "report.json"
    result.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(result)
    if args.assert_mode and failures:
        for f in failures:
            print("FAIL:", f)
        raise SystemExit(2)


if __name__ == "__main__":
    main()
