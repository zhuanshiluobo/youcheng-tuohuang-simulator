#!/usr/bin/env python3
"""多中心联赛 ES（Multi-Center League ES, MCL-ES）训练器：4 席全演化 + 双子桌 + 零和效用。

设计文档：D:/AI-Data/docs/NoMadCity/企业扩AI_4席全演化联赛ES训练方案.md

要点：
1. 3 条演化谱系（A/B 主干 + E 探索），每条是一个 u 空间（复用 train_highdim_es 的参数规格）上的可分离高斯搜索分布；
2. 每代 T 组「双子桌」：局 1 = [A+σε_A, B+σε_B, E+σε_E, R]，局 2 = [A−σε_A, B−σε_B, E−σε_E, R]，
   同一座次排列（24 种排列拉丁平衡）、同一 R 席，种子按 --rho-seed 概率共用（每代全新种子）；
3. 单席效用 U = w_D·Δ/κ_D + w_W·(W−¼)/κ_W + w_M·clip(m)/κ_M（平移不变、零和/常和，无共谋梯度）；
   Δ / W / m 先经外生控制变量（座次、开局二选一候选企业、对手评分）岭回归去噪；
4. 条件掩码梯度：企业/双企协同/城市样式叠加层参数只在该席位实际读取过对应叠加键时计入梯度
   （C# 端 NOMADCITY_TRACE_SEAT_FEATURES=1 输出 OverlayAccess）；
5. 块级稀疏扰动 + 信噪比老虎机、引导子空间（最近更新 + 动量 + 尾部爆发方向）、块级 SNES 步长、Adam 均值；
6. APR 分差评分（中心版本随机游走先验、出厂锚点 r≡0）、名人堂 PFSP、行为档案、每 T_sel 代中心替换 / 探索谱系晋升 / 回滚；
7. 探索谱系宏变异逐级减半（与常规代流水线并行）；
8. 结束后：候选导出 + Quiz + S1 盲测选拔（独立新种子混桌 APR），可选自动调用 eval_enterprise_comprehensive.py 做 S2 确认。

纯 Python 实现（devServer 无 numpy）。
"""
from __future__ import annotations

import argparse
import concurrent.futures
import itertools
import json
import math
import os
import random
import shutil
import signal
import subprocess
import sys
import time
from collections import deque
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
import train_highdim_es as hd  # noqa: E402

PERMS: list[tuple[int, ...]] = list(itertools.permutations(range(4)))  # 24 种 4 席排列
SLOT_R = 3  # 槽位 0..2 = 三个中心扰动席，槽位 3 = R 席
KAPPA_W = math.sqrt(3.0 / 16.0)
TRACE_ENV = "NOMADCITY_TRACE_SEAT_FEATURES"


# ==============================================================================
# 小型线性代数（纯 Python）
# ==============================================================================
def _dot(a: list[float], b: list[float]) -> float:
    return sum(x * y for x, y in zip(a, b))


def _norm(a: list[float]) -> float:
    return math.sqrt(sum(x * x for x in a))


def solve_spd(a: list[list[float]], b: list[float]) -> list[float] | None:
    """Cholesky 解对称正定方程组；失败返回 None。"""
    n = len(b)
    l = [[0.0] * n for _ in range(n)]
    for i in range(n):
        for j in range(i + 1):
            s = a[i][j] - sum(l[i][k] * l[j][k] for k in range(j))
            if i == j:
                if s <= 1e-12:
                    return None
                l[i][i] = math.sqrt(s)
            else:
                l[i][j] = s / l[j][j]
    y = [0.0] * n
    for i in range(n):
        y[i] = (b[i] - sum(l[i][k] * y[k] for k in range(i))) / l[i][i]
    x = [0.0] * n
    for i in reversed(range(n)):
        x[i] = (y[i] - sum(l[k][i] * x[k] for k in range(i + 1, n))) / l[i][i]
    return x


def inv_diag_spd(a: list[list[float]]) -> list[float] | None:
    """返回 SPD 矩阵逆的对角线（逐列求解，n 很小）。"""
    n = len(a)
    out = []
    for i in range(n):
        e = [0.0] * n
        e[i] = 1.0
        x = solve_spd(a, e)
        if x is None:
            return None
        out.append(x[i])
    return out


def ridge_fit(rows: list[list[float]], ys: list[float], lam: float) -> list[float] | None:
    if not rows:
        return None
    p = len(rows[0])
    xtx = [[0.0] * p for _ in range(p)]
    xty = [0.0] * p
    for x, y in zip(rows, ys):
        for i in range(p):
            if x[i] == 0.0:
                continue
            xty[i] += x[i] * y
            for j in range(p):
                xtx[i][j] += x[i] * x[j]
    for i in range(1, p):  # 第 0 列为截距，不惩罚
        xtx[i][i] += lam
    xtx[0][0] += 1e-6
    return solve_spd(xtx, xty)


def gram_schmidt(vecs: list[list[float]], tol: float = 1e-9) -> list[list[float]]:
    basis: list[list[float]] = []
    for v in vecs:
        w = list(v)
        for b in basis:
            d = _dot(w, b)
            w = [wi - d * bi for wi, bi in zip(w, b)]
        n = _norm(w)
        if n > tol:
            basis.append([wi / n for wi in w])
    return basis


def phi(x: float) -> float:
    return 0.5 * (1.0 + math.erf(x / math.sqrt(2.0)))


def centered_ranks(vals: list[float]) -> list[float]:
    n = len(vals)
    if n <= 1:
        return [0.0] * n
    order = sorted(range(n), key=lambda i: vals[i])
    ranks = [0.0] * n
    i = 0
    while i < n:
        j = i
        while j + 1 < n and vals[order[j + 1]] == vals[order[i]]:
            j += 1
        avg = 0.5 * (i + j)
        for k in range(i, j + 1):
            ranks[order[k]] = avg
        i = j + 1
    return [r / (n - 1) - 0.5 for r in ranks]


def mean(xs: list[float]) -> float:
    return sum(xs) / len(xs) if xs else 0.0


def stdev(xs: list[float]) -> float:
    if len(xs) < 2:
        return 0.0
    m = mean(xs)
    return math.sqrt(sum((x - m) ** 2 for x in xs) / (len(xs) - 1))


# ==============================================================================
# 参数空间：子块与条件掩码
# ==============================================================================
ENT_BY_PFX = {pfx: ent for ent, pfx, _ in hd.OFFICIAL_ENTERPRISE_KEYS}
ENT_BY_SHORT = {pfx[3:]: ent for ent, pfx, _ in hd.OFFICIAL_ENTERPRISE_KEYS}
STYLE_BY_PFX = {spfx: sid for sid, spfx, _ in hd.OFFICIAL_CITY_STYLE_KEYS}


def condition_keys_for_spec(key: str) -> list[str] | None:
    """返回参数生效所需的叠加读取键（任一命中即视为激活）；None 表示始终激活。"""
    if key.startswith("epair_"):
        rest = key[len("epair_"):]
        for a_short, a_ent in ENT_BY_SHORT.items():
            if rest.startswith(a_short + "_"):
                b_short = rest[len(a_short) + 1:]
                b_ent = ENT_BY_SHORT.get(b_short)
                if b_ent:
                    pair = "|".join(sorted([a_ent, b_ent]))
                    return ["pair:" + pair]
        return None
    if key.startswith("eo_"):
        for pfx, ent in sorted(ENT_BY_PFX.items(), key=lambda kv: -len(kv[0])):
            if key.startswith(pfx + "_"):
                if key == pfx + "_draft":
                    return ["offer:" + ent, "ent:" + ent]
                return ["ent:" + ent]
        return None
    if key.startswith("so_"):
        for spfx, sid in sorted(STYLE_BY_PFX.items(), key=lambda kv: -len(kv[0])):
            if key.startswith(spfx + "_"):
                if key.endswith("_act_m"):
                    return ["decl_style:" + sid]
                return ["style:" + sid]
        return None
    return None


def build_sub_blocks(specs: list[tuple], max_size: int) -> list[tuple[str, list[int]]]:
    big = hd.build_strategic_blocks(specs)
    keys = [s[0] for s in specs]
    subs: list[tuple[str, list[int]]] = []
    for bname, idxs in big.items():
        cond: dict[str, list[int]] = {"eo": [], "epair": [], "so": []}
        rest: list[int] = []
        for i in idxs:
            k = keys[i]
            if k.startswith("eo_"):
                cond["eo"].append(i)
            elif k.startswith("epair_"):
                cond["epair"].append(i)
            elif k.startswith("so_"):
                cond["so"].append(i)
            else:
                rest.append(i)
        for cname, cidx in cond.items():
            if cidx:
                subs.append((f"{bname}:{cname}", sorted(cidx)))
        rest.sort(key=lambda i: keys[i])
        n = len(rest)
        if n:
            nch = max(1, math.ceil(n / max_size))
            for c in range(nch):
                part = rest[c * n // nch:(c + 1) * n // nch]
                if part:
                    subs.append((f"{bname}:{c}", part))
    return subs


class ParamSpace:
    def __init__(self, mode: str, specs: list[tuple], max_block: int) -> None:
        self.mode = mode
        self.specs = specs
        self.dim = len(specs)
        self.keys = [s[0] for s in specs]
        self.u_lo = [(lo - n) / max(1e-9, s) for _, n, lo, hi, s in specs]
        self.u_hi = [(hi - n) / max(1e-9, s) for _, n, lo, hi, s in specs]
        self.big_blocks = hd.build_strategic_blocks(specs)
        self.blocks = build_sub_blocks(specs, max_block)
        self.block_of = [0] * self.dim
        for b, (_, idxs) in enumerate(self.blocks):
            for i in idxs:
                self.block_of[i] = b
        self.cond_keys: dict[int, list[str]] = {}
        for i, k in enumerate(self.keys):
            ck = condition_keys_for_spec(k)
            if ck:
                self.cond_keys[i] = ck
        self.curve_dims = sum(1 for k in self.keys if not k.startswith(("ft_", "eo_", "so_", "epair_")) and "_r" in k[-3:])

    def clamp(self, u: list[float]) -> list[float]:
        return [min(self.u_hi[i], max(self.u_lo[i], u[i])) for i in range(self.dim)]

    def mirror(self, u: list[float]) -> list[float]:
        out = []
        for i, x in enumerate(u):
            lo, hi = self.u_lo[i], self.u_hi[i]
            width = hi - lo
            if width <= 0:
                out.append(lo)
                continue
            y = (x - lo) % (2.0 * width)
            out.append(lo + (y if y <= width else 2.0 * width - y))
        return out

    def to_vec(self, u: list[float]) -> dict[str, float]:
        return hd.u_to_vec(u, self.specs)

    def from_vec(self, vec: dict[str, float]) -> list[float]:
        return self.clamp(hd.vec_to_u(vec, self.specs))

    def bound_saturation(self, u: list[float], frac: float = 0.02) -> float:
        cnt = 0
        for i, x in enumerate(u):
            w = self.u_hi[i] - self.u_lo[i]
            if w > 0 and (x - self.u_lo[i] < frac * w or self.u_hi[i] - x < frac * w):
                cnt += 1
        return cnt / max(1, self.dim)

    def active_mask(self, access: set[str] | None) -> set[int] | None:
        """返回本席位未激活的条件参数下标集合（None = 无追踪数据，视作全部激活）。"""
        if access is None:
            return None
        inactive = set()
        for i, cks in self.cond_keys.items():
            if not any(ck in access for ck in cks):
                inactive.add(i)
        return inactive


# ==============================================================================
# 中心（搜索分布）
# ==============================================================================
class Center:
    def __init__(self, name: str, role: str, u: list[float], sigma0: float, lr: float,
                 weights: tuple[float, float, float], n_blocks: int, protect: int = 0) -> None:
        self.name = name
        self.role = role  # "main" | "explorer"
        self.u = list(u)
        self.ema = list(u)
        self.sigma0 = sigma0
        self.sigma_b = [sigma0] * n_blocks
        self.lr = lr
        self.lr0 = lr
        self.w = weights
        self.m = [0.0] * len(u)
        self.v = [0.0] * len(u)
        self.t = 0
        self.age = 0
        self.protect = protect
        self.version = 0
        self.recent_steps: deque[list[float]] = deque(maxlen=6)
        self.tail_dir: list[float] | None = None
        self.basis: list[list[float]] = []
        self.block_p = [1.0] * n_blocks
        self.g_ema: list[list[float]] | None = None
        self.g_dev_ema = [0.0] * n_blocks
        self.best_u = list(u)
        self.best_lcb = -1e9
        self.a_hist: list[float] = []
        self.rollback_strikes = 0
        self.trail_gens = 0
        self.lineage = name

    @property
    def ident(self) -> str:
        return f"{self.name}@{self.version}"

    def reset_state(self, u: list[float], sigma: float, space: ParamSpace) -> None:
        self.u = list(u)
        self.ema = list(u)
        self.sigma_b = [sigma] * len(space.blocks)
        self.m = [0.0] * space.dim
        self.v = [0.0] * space.dim
        self.t = 0
        self.age = 0
        self.recent_steps.clear()
        self.tail_dir = None
        self.basis = []
        self.g_ema = None
        self.g_dev_ema = [0.0] * len(space.blocks)
        self.best_u = list(u)
        self.best_lcb = -1e9
        self.a_hist = []
        self.rollback_strikes = 0
        self.trail_gens = 0
        self.lr = self.lr0

    def sample_eps(self, rng: random.Random, space: ParamSpace, alpha: float) -> tuple[list[float], list[int]]:
        active_blocks = [b for b in range(len(space.blocks)) if rng.random() < self.block_p[b]]
        if not active_blocks:
            active_blocks = [rng.randrange(len(space.blocks))]
        active_idx = [i for b in active_blocks for i in space.blocks[b][1]]
        eps = [0.0] * space.dim
        r = len(self.basis)
        if r > 0:
            sa = math.sqrt(alpha)
            sb = math.sqrt(1.0 - alpha) * math.sqrt(space.dim / r)
            zeta = [rng.gauss(0.0, 1.0) for _ in range(r)]
            for i in active_idx:
                g = sum(zeta[k] * self.basis[k][i] for k in range(r))
                eps[i] = sa * rng.gauss(0.0, 1.0) + sb * g
        else:
            for i in active_idx:
                eps[i] = rng.gauss(0.0, 1.0)
        return eps, sorted(active_idx)

    def sigma_vec(self, space: ParamSpace) -> list[float]:
        return [self.sigma_b[space.block_of[i]] for i in range(space.dim)]

    def to_state(self) -> dict[str, Any]:
        return {
            "name": self.name, "role": self.role, "u": self.u, "ema": self.ema, "sigma0": self.sigma0,
            "sigma_b": self.sigma_b, "lr": self.lr, "lr0": self.lr0, "w": list(self.w), "m": self.m, "v": self.v,
            "t": self.t, "age": self.age, "protect": self.protect, "version": self.version,
            "recent_steps": list(self.recent_steps), "tail_dir": self.tail_dir, "block_p": self.block_p,
            "g_ema": self.g_ema, "g_dev_ema": self.g_dev_ema, "best_u": self.best_u, "best_lcb": self.best_lcb,
            "a_hist": self.a_hist, "rollback_strikes": self.rollback_strikes, "trail_gens": self.trail_gens,
            "lineage": self.lineage,
        }

    @classmethod
    def from_state(cls, d: dict[str, Any], space: ParamSpace) -> "Center":
        c = cls(d["name"], d["role"], d["u"], d["sigma0"], d["lr0"], tuple(d["w"]), len(space.blocks), d.get("protect", 0))
        for k in ("ema", "sigma_b", "lr", "m", "v", "t", "age", "version", "tail_dir", "block_p", "g_ema",
                  "g_dev_ema", "best_u", "best_lcb", "a_hist", "rollback_strikes", "trail_gens", "lineage"):
            if k in d:
                setattr(c, k, d[k])
        c.recent_steps = deque(d.get("recent_steps") or [], maxlen=6)
        c.rebuild_basis()
        return c

    def rebuild_basis(self) -> None:
        vecs = list(self.recent_steps)
        if any(abs(x) > 0 for x in self.m):
            vecs.append(list(self.m))
        if self.tail_dir:
            vecs.append(list(self.tail_dir))
        self.basis = gram_schmidt(vecs)[:8]


# ==============================================================================
# 训练器
# ==============================================================================
class LeagueTrainer:
    def __init__(self, args: argparse.Namespace) -> None:
        self.args = args
        self.rng = random.Random(args.seed)
        self.mode = "infected" if args.mode in ("standard", "enterprise_infected") else args.mode
        self.out_dir = Path(args.out_dir)
        self.out_dir.mkdir(parents=True, exist_ok=True)
        self.err_dir = self.out_dir / "errors"
        self.hof_dir = self.out_dir / "hof"
        self.hof_dir.mkdir(exist_ok=True)
        self.env = dict(os.environ)
        if "DOTNET_ROOT" not in self.env:
            hdn = Path.home() / ".dotnet"
            if hdn.exists():
                self.env["DOTNET_ROOT"] = str(hdn)
                self.env["PATH"] = f"{hdn}:{self.env.get('PATH', '')}"
        self.env[TRACE_ENV] = "1"
        self.sim_cmd = hd.resolve_sim_cmd(args.sim_exe, args.dotnet_exe)
        self.hard_errors: list[dict[str, Any]] = []
        self.seed_gen = hd.FreshSeedGen()
        self.governor: Any = None
        self.space: ParamSpace | None = None
        self.centers: dict[str, Center] = {}
        self.anchors: list[dict[str, Any]] = []
        self.hof: list[dict[str, Any]] = []
        self.archive: dict[str, dict[str, Any]] = {}
        self.records: list[dict[str, Any]] = []  # 近期席位记录（评分 / 控制变量窗口）
        self.ratings: dict[str, float] = {}
        self.rating_sd: dict[str, float] = {}
        self.kappa_d = 10.0
        self.kappa_m = 10.0
        self.gen = 0
        self.history: list[dict[str, Any]] = []
        self.ent_ids: list[str] = []
        self.quiz_baseline: int | None = None
        self.macro: dict[str, Any] | None = None
        self.factory_vec: dict[str, float] = {}
        self.manifest_report: dict[str, Any] = {}
        self.start_ts = time.time()
        self.deadline = self.start_ts + args.duration_hours * 3600.0 if args.duration_hours > 0 else None
        self.gen_durations: deque[float] = deque(maxlen=5)

    # ------------------------------------------------------------------ setup
    def log(self, msg: str) -> None:
        print(msg, flush=True)

    def setup(self) -> None:
        a = self.args
        specs = hd.active_specs_for_mode(self.mode)
        if not a.dry_run:
            specs, self.manifest_report = hd.sync_specs_with_param_manifest(self.sim_cmd, specs, self.env, a.cwd, tmp_dir=self.out_dir)
            self.log(
                f"[MANIFEST] mapped={self.manifest_report.get('mapped_count')}/{self.manifest_report.get('total_specs')} "
                f"synced={self.manifest_report.get('synced')} unmapped={len(self.manifest_report.get('unmapped_keys') or [])} "
                f"conflicts={len(self.manifest_report.get('bound_conflicts') or [])}"
            )
        self.space = ParamSpace(self.mode, specs, a.max_block_size)
        sp = self.space
        self.ent_ids = sorted({ENT_BY_PFX[k[:k.index('_', 3)]] for k in sp.keys
                               if k.startswith("eo_") and k.endswith("_draft") and k[:k.index('_', 3)] in ENT_BY_PFX})
        self.log(
            f"[SPACE] mode={self.mode} dims={sp.dim} sub_blocks={len(sp.blocks)} cond_dims={len(sp.cond_keys)} "
            f"enterprises={len(self.ent_ids)} big_blocks={ {k: len(v) for k, v in sp.big_blocks.items()} }"
        )
        if a.dry_run:
            return
        self.governor = hd.BuildQueueAwareCpuGovernor(
            idle_max_cores=a.idle_max_cores,
            build_max_cores=a.build_max_cores,
            build_total_cpu_cap_pct=a.build_cpu_cap_pct,
            min_mem_gib=a.min_mem_gib,
            status_path=self.out_dir / "cpu_governor_live.json",
        )
        exp_path = self.out_dir / "_factory_export.json"
        subprocess.run([*self.sim_cmd, "export-profiles", "--out", str(exp_path)], cwd=a.cwd, env=self.env, check=True, capture_output=True)
        prof_doc = json.loads(exp_path.read_text(encoding="utf-8"))
        exp_path.unlink(missing_ok=True)
        env_prof = (prof_doc.get("EnvironmentProfiles") or {}).get(self.mode) or prof_doc
        self.factory_vec = hd.parse_env_profile_to_vec(env_prof, sp.specs)
        self._setup_anchors()
        if a.resume and (self.out_dir / "state.json").exists():
            self.load_state()
            self.log(f"[RESUME] gen={self.gen} centers={list(self.centers)} hof={len(self.hof)}")
        else:
            self._init_centers()
        if not a.no_quiz and self.quiz_baseline is None:
            fac_cfg = self.out_dir / "_quiz_factory.json"
            hd.atomic_write_json(fac_cfg, hd.build_highdim_bundle(self.mode, self.factory_vec, "quiz_factory"))
            ok, score, total = hd.run_quiz_gate(self.sim_cmd, fac_cfg, self.env, a.cwd)
            self.quiz_baseline = score
            self.log(f"[QUIZ] factory baseline {score}/{total}")

    def _load_u_from_spec(self, spec: str) -> list[float]:
        sp = self.space
        assert sp is not None
        if spec == "factory":
            return sp.from_vec(self.factory_vec)
        if spec == "neutral":
            return [0.0] * sp.dim
        path_s, _, key = spec.partition("::")
        doc = json.loads(Path(path_s).read_text(encoding="utf-8"))
        if isinstance(doc, dict) and "ValueProfile" in doc:
            envs = (doc["ValueProfile"].get("EnvironmentProfiles") or {})
            env_prof = envs.get(self.mode) or (next(iter(envs.values())) if envs else {})
            vec = hd.parse_env_profile_to_vec(env_prof, sp.specs)
            return sp.from_vec({**self.factory_vec, **{k: v for k, v in vec.items()}})
        for k in ([key] if key else []) + ["best_win_vec", "best_vec", "best_score_vec"]:
            if k and isinstance(doc.get(k), dict):
                return sp.from_vec({**self.factory_vec, **doc[k]})
        if isinstance(doc, dict) and all(isinstance(v, (int, float)) for v in doc.values()):
            return sp.from_vec({**self.factory_vec, **doc})
        raise ValueError(f"无法从 {spec} 解析参数向量")

    def _setup_anchors(self) -> None:
        a = self.args
        weights = {}
        for tok in filter(None, (a.anchor_weights or "").split(",")):
            n, _, w = tok.partition("=")
            weights[n.strip()] = float(w)
        anchor_dir = self.out_dir / "anchors"
        anchor_dir.mkdir(exist_ok=True)
        if a.anchor_bundles:
            for tok in a.anchor_bundles.split(","):
                name, _, path = tok.partition("=")
                name, path = name.strip(), path.strip()
                if not Path(path).is_file():
                    raise FileNotFoundError(f"锚点包不存在: {path}")
                dst = anchor_dir / f"{name}.json"
                shutil.copyfile(path, dst)
                self.anchors.append({"name": name, "path": str(dst), "weight": weights.get(name, 1.0)})
        fac = anchor_dir / "factory_export.json"
        hd.atomic_write_json(fac, hd.build_highdim_bundle(self.mode, self.factory_vec, "anchor_factory_export"))
        if not any(x["name"] == "factory" for x in self.anchors):
            self.anchors.append({"name": "factory", "path": str(fac), "weight": weights.get("factory", 1.0)})
        self.log(f"[ANCHORS] {[(x['name'], x['weight']) for x in self.anchors]}")

    def _init_centers(self) -> None:
        a = self.args
        sp = self.space
        assert sp is not None
        specs = dict(tok.split("=", 1) for tok in a.center_init.split(","))
        nb = len(sp.blocks)
        wm = tuple(float(x) for x in a.main_weights.split(","))
        we = tuple(float(x) for x in a.explorer_weights.split(","))
        names = ["A", "B", "E"][: a.num_centers] if a.num_centers <= 3 else ["A", "B", "C", "E"]
        if a.num_centers == 2:
            names = ["A", "E"]
        for nm in names:
            role = "explorer" if nm == "E" else "main"
            u = self._load_u_from_spec(specs.get(nm, "factory"))
            if role == "explorer":
                u = self._block_jitter(u, a.explorer_jitter, n_blocks=2)
                c = Center(nm, role, u, a.sigma_explorer, a.lr_explorer, we, nb, protect=a.explorer_protect)
            else:
                c = Center(nm, role, u, a.sigma_main, a.lr_main, wm, nb)
            c.block_p = [a.block_p0] * nb
            self.centers[nm] = c
        self.log(f"[INIT] centers={ {k: (c.role, c.sigma0, c.lr) for k, c in self.centers.items()} }")

    def _block_jitter(self, u: list[float], scale: float, n_blocks: int) -> list[float]:
        sp = self.space
        assert sp is not None
        out = list(u)
        names = list(sp.big_blocks.keys())
        for bn in self.rng.sample(names, k=min(n_blocks, len(names))):
            for i in sp.big_blocks[bn]:
                out[i] += self.rng.gauss(0.0, scale)
        return sp.mirror(out)

    # --------------------------------------------------------------- bundles
    def write_bundle(self, path: Path, u: list[float], tag: str) -> str:
        assert self.space is not None
        path.write_text(json.dumps(hd.build_highdim_bundle(self.mode, self.space.to_vec(u), tag), ensure_ascii=False), encoding="utf-8")
        return str(path)

    # ------------------------------------------------------------- R 席采样
    def sample_ring(self, gdir: Path, mean_files: dict[str, str]) -> tuple[str, str, str, str | None]:
        """返回 (配置路径, 身份, 种类, 所属中心)。"""
        a = self.args
        r = self.rng.random()
        if r < a.ring_center_frac:
            nm = self.rng.choice(list(self.centers))
            return mean_files[nm], self.centers[nm].ident, "mean", nm
        if r < a.ring_center_frac + a.ring_hof_frac and self.hof:
            rc = mean([self.rating_of(c.ident) for c in self.centers.values()])
            ws = []
            for h in self.hof:
                rh = self.ratings.get(h["ident"], h.get("rating", 0.0))
                p = phi((rh - rc) / a.pfsp_scale)
                ws.append(max(p, a.pfsp_floor) ** a.pfsp_power)
            h = self.rng.choices(self.hof, weights=ws, k=1)[0]
            return h["path"], h["ident"], "hof", None
        an = self.rng.choices(self.anchors, weights=[x["weight"] for x in self.anchors], k=1)[0]
        return an["path"], f"anc:{an['name']}", "anchor", None

    # ---------------------------------------------------------- 一代训练
    def build_generation_jobs(self, gdir: Path) -> tuple[list[dict[str, Any]], dict[tuple[str, int], dict[str, Any]]]:
        a = self.args
        sp = self.space
        assert sp is not None
        mean_files = {nm: self.write_bundle(gdir / f"mean_{nm}.json", c.u, f"g{self.gen}mean{nm}") for nm, c in self.centers.items()}
        center_names = list(self.centers)
        slots_per_table = 3
        # 每张桌 3 个扰动槽：K=3 时每中心 1 槽；K=2 时 A 占 2 槽；K=4 时轮流缺席一个中心
        perms = list(PERMS)
        self.rng.shuffle(perms)
        jobs: list[dict[str, Any]] = []
        pairs: dict[tuple[str, int], dict[str, Any]] = {}
        pair_id = 0
        for k in range(a.twins_per_gen):
            perm = perms[k % len(perms)]
            if len(center_names) == 3:
                slot_centers = list(center_names)
            elif len(center_names) == 2:
                slot_centers = [center_names[0], center_names[0], center_names[1]]
            else:
                skip = center_names[k % len(center_names)]
                slot_centers = [c for c in center_names if c != skip][:slots_per_table]
            ring_cfg, ring_id, ring_kind, ring_center = self.sample_ring(gdir, mean_files)
            seed1 = self.seed_gen.draw(1)[0]
            seed2 = seed1 if self.rng.random() < a.rho_seed else self.seed_gen.draw(1)[0]
            cfg_plus: dict[int, str] = {}
            cfg_minus: dict[int, str] = {}
            meta_plus: dict[int, dict[str, Any]] = {}
            meta_minus: dict[int, dict[str, Any]] = {}
            for slot, cname in enumerate(slot_centers):
                c = self.centers[cname]
                eps, active_idx = c.sample_eps(self.rng, sp, a.guided_alpha)
                sig = c.sigma_vec(sp)
                up = sp.mirror([c.u[i] + sig[i] * eps[i] for i in range(sp.dim)])
                um = sp.mirror([c.u[i] - sig[i] * eps[i] for i in range(sp.dim)])
                eff = {i: (up[i] - um[i]) / max(1e-9, 2.0 * sig[i]) for i in active_idx}
                pid = perm[slot] + 1
                pair_id += 1
                pairs[(cname, pair_id)] = {"center": cname, "pair": pair_id, "eps": eps, "eff": eff, "active_idx": active_idx, "seats": {}}
                cfg_plus[pid] = self.write_bundle(gdir / f"p{pair_id:04d}_{cname}_p.json", up, f"g{self.gen}{cname}p{pair_id}")
                cfg_minus[pid] = self.write_bundle(gdir / f"p{pair_id:04d}_{cname}_m.json", um, f"g{self.gen}{cname}m{pair_id}")
                meta_plus[pid] = {"ident": c.ident, "kind": "pert", "center": cname, "pair": pair_id, "sign": 1}
                meta_minus[pid] = {"ident": c.ident, "kind": "pert", "center": cname, "pair": pair_id, "sign": -1}
            rpid = perm[SLOT_R] + 1
            for cfgs, metas in ((cfg_plus, meta_plus), (cfg_minus, meta_minus)):
                cfgs[rpid] = ring_cfg
                metas[rpid] = {"ident": ring_id, "kind": ring_kind, "center": ring_center, "pair": None, "sign": 0}
            for sign, seed, cfgs, metas in ((1, seed1, cfg_plus, meta_plus), (-1, seed2, cfg_minus, meta_minus)):
                tag = f"g{self.gen:03d}_tw{k:03d}{'P' if sign > 0 else 'M'}"
                jobs.append({
                    "tag": tag, "seed": seed, "kind": "twin", "twin": k, "sign": sign,
                    "seat_configs": [cfgs[p] for p in (1, 2, 3, 4)],
                    "seat_meta": {str(p): metas[p] for p in (1, 2, 3, 4)},
                    "out_json": gdir / f"{tag}_{seed}.json",
                })
        return jobs, pairs

    # ------------------------------------------------------------ 结果解析
    def parse_rows(self, rows: list[dict[str, Any]], stage: str) -> list[dict[str, Any]]:
        seats: list[dict[str, Any]] = []
        for r in rows:
            if r.get("ok") is not True:
                continue
            try:
                scores, winners, det = hd._parse_strict_4p_game_row({"players": r["players"], "winners": r["winners"]})
            except ValueError:
                continue
            raw_by_pid = {int(p["PlayerId"]): p for p in r["players"]}
            for pid in (1, 2, 3, 4):
                s = float(scores[pid])
                others = [float(scores[q]) for q in (1, 2, 3, 4) if q != pid]
                meta = (r.get("seat_meta") or {}).get(str(pid)) or {}
                raw = raw_by_pid.get(pid, {})
                access = raw.get("OverlayAccess")
                if isinstance(access, list):
                    decl_styles = [f"decl_style:{st}" for st in (raw.get("DeclaredCityStyleIds") or []) if isinstance(st, str) and st]
                    access = sorted(set(access) | set(decl_styles))
                else:
                    access = None
                seats.append({
                    "gen": self.gen, "stage": stage, "tag": r.get("tag"), "seed": int(r["seed"]), "pid": pid,
                    "kind": meta.get("kind"), "ident": meta.get("ident"), "center": meta.get("center"),
                    "pair": meta.get("pair"), "sign": meta.get("sign", 0), "twin": r.get("twin"), "game_sign": r.get("sign"),
                    "macro": meta.get("macro"),
                    "score": s, "delta": s - sum(others) / 3.0, "margin": s - max(others),
                    "win": float(det[pid]["win_share"]), "realtime": float(det[pid]["realtime"]),
                    "region": float(det[pid]["reg_vp"]), "resource": float(det[pid]["res_vp"]),
                    "opp_idents": [((r.get("seat_meta") or {}).get(str(q)) or {}).get("ident") for q in (1, 2, 3, 4) if q != pid],
                    "opp_scores": others,
                    "access": access,
                    "offered": raw.get("OfferedEnterprises") if isinstance(raw.get("OfferedEnterprises"), list) else None,
                    "cmd_kinds": raw.get("CommandKindCounts") if isinstance(raw.get("CommandKindCounts"), dict) else None,
                })
        return seats

    # --------------------------------------------------------- 控制变量
    def cv_features(self, s: dict[str, Any]) -> list[float]:
        x = [1.0, 1.0 if s["pid"] == 2 else 0.0, 1.0 if s["pid"] == 3 else 0.0, 1.0 if s["pid"] == 4 else 0.0]
        off = set(s.get("offered") or [])
        x.extend(1.0 if e in off else 0.0 for e in self.ent_ids)
        opp = [self.rating_of(i) for i in s.get("opp_idents") or [] if i]
        x.append(mean(opp) / 5.0 if opp else 0.0)
        return x

    def rating_of(self, ident: str | None) -> float:
        if not ident:
            return 0.0
        if ident in self.ratings:
            return self.ratings[ident]
        if "@" in ident:
            nm, _, ver = ident.partition("@")
            try:
                v = int(ver)
            except ValueError:
                return 0.0
            for back in range(1, 4):
                key = f"{nm}@{v - back}"
                if key in self.ratings:
                    return self.ratings[key]
        return 0.0

    def apply_control_variates(self, seats: list[dict[str, Any]]) -> dict[str, Any]:
        window = [s for s in self.records[-self.args.cv_window:]] + seats
        info: dict[str, Any] = {"n": len(window)}
        if len(window) < 200 or self.args.no_cv:
            for s in seats:
                s["delta_cv"], s["margin_cv"], s["win_cv"] = s["delta"], s["margin"], s["win"]
            info["applied"] = False
            return info
        xs = [self.cv_features(s) for s in window]
        coefs = {}
        for fld in ("delta", "margin", "win"):
            ys = [s[fld] for s in window]
            beta = ridge_fit(xs, ys, self.args.cv_ridge)
            coefs[fld] = beta
            if beta is not None:
                pred = [_dot(beta, x) for x in xs]
                var_y = stdev(ys) ** 2
                var_r = stdev([y - p + beta[0] for y, p in zip(ys, pred)]) ** 2
                info[f"r2_{fld}"] = round(1.0 - var_r / var_y, 4) if var_y > 0 else 0.0
        for s in seats:
            x = self.cv_features(s)
            for fld, out in (("delta", "delta_cv"), ("margin", "margin_cv"), ("win", "win_cv")):
                beta = coefs.get(fld)
                s[out] = s[fld] - (_dot(beta, x) - beta[0]) if beta is not None else s[fld]
        info["applied"] = True
        return info

    def utility(self, s: dict[str, Any], w: tuple[float, float, float], cv: bool = True) -> float:
        d = s["delta_cv"] if cv else s["delta"]
        m = s["margin_cv"] if cv else s["margin"]
        win = s["win_cv"] if cv else s["win"]
        cm = self.args.margin_clip
        return (w[0] * d / max(1e-6, self.kappa_d)
                + w[1] * (win - 0.25) / KAPPA_W
                + w[2] * max(-cm, min(cm, m)) / max(1e-6, self.kappa_m))

    # ------------------------------------------------------------- APR
    def fit_apr(self) -> dict[str, Any]:
        a = self.args
        min_gen = self.gen - a.apr_window + 1
        obs = [s for s in self.records if s["gen"] >= min_gen and s.get("ident")]
        idents = sorted({s["ident"] for s in obs} | {i for s in obs for i in s["opp_idents"] if i})
        if not idents:
            return {}
        idx = {k: i for i, k in enumerate(idents)}
        n = len(idents)
        A = [[0.0] * n for _ in range(n)]
        b = [0.0] * n
        sig2 = max(1.0, self.kappa_d ** 2)
        wt = 1.0 / sig2
        for s in obs:
            row: dict[int, float] = {idx[s["ident"]]: 1.0}
            for o in s["opp_idents"]:
                if o:
                    row[idx[o]] = row.get(idx[o], 0.0) - 1.0 / 3.0
            y = s["delta"]
            for i, xi in row.items():
                b[i] += wt * xi * y
                for j, xj in row.items():
                    A[i][j] += wt * xi * xj
        for i, k in enumerate(idents):
            A[i][i] += 1.0 / (a.apr_prior_sd ** 2)
            if k == "anc:factory":
                A[i][i] += 1e6
        tau_w = 1.0 / (a.apr_tau ** 2)
        for k in idents:
            if "@" in k and not k.startswith(("hof:", "anc:", "mut:", "cand:")):
                nm, _, ver = k.partition("@")
                prev = f"{nm}@{int(ver) - 1}"
                if prev in idx:
                    i, j = idx[k], idx[prev]
                    A[i][i] += tau_w
                    A[j][j] += tau_w
                    A[i][j] -= tau_w
                    A[j][i] -= tau_w
        x = solve_spd(A, b)
        if x is None:
            return {}
        dg = inv_diag_spd(A) or [float("nan")] * n
        for k, i in idx.items():
            self.ratings[k] = x[i]
            self.rating_sd[k] = math.sqrt(max(0.0, dg[i]))
        for h in self.hof:
            if h["ident"] in self.ratings:
                h["rating"] = self.ratings[h["ident"]]
        return {"n_obs": len(obs), "n_ident": n}

    # ---------------------------------------------------------- 梯度更新
    def es_update(self, c: Center, seats: list[dict[str, Any]], pairs: dict[tuple[str, int], dict[str, Any]]) -> dict[str, Any]:
        a = self.args
        sp = self.space
        assert sp is not None
        by_pair: dict[int, dict[int, dict[str, Any]]] = {}
        for s in seats:
            if s["kind"] == "pert" and s["center"] == c.name and s["pair"] is not None:
                by_pair.setdefault(int(s["pair"]), {})[int(s["sign"])] = s
        valid = [(pid, d) for pid, d in by_pair.items() if 1 in d and -1 in d and (c.name, pid) in pairs]
        if len(valid) < 4:
            return {"valid_pairs": len(valid), "skipped": True}
        flat: list[dict[str, Any]] = [d[sg] for _, d in valid for sg in (1, -1)]
        us = [self.utility(s, c.w) for s in flat]
        qs = centered_ranks(us)
        for s, q, uval in zip(flat, qs, us):
            s["_q"], s["_u"] = q, uval

        def grad_of(pair_list: list[tuple[int, dict[int, dict[str, Any]]]]) -> tuple[list[float], list[int]]:
            g = [0.0] * sp.dim
            cnt = [0] * sp.dim
            for pid, d in pair_list:
                pr = pairs[(c.name, pid)]
                eff = pr["eff"]
                for sg in (1, -1):
                    s = d[sg]
                    inactive = sp.active_mask(set(s["access"])) if s.get("access") is not None else None
                    coef = s["_q"] * sg
                    for i, e in eff.items():
                        if inactive is not None and i in inactive:
                            continue
                        g[i] += coef * e
                        cnt[i] += 1
            return [g[i] / cnt[i] if cnt[i] else 0.0 for i in range(sp.dim)], cnt

        g, cnt = grad_of(valid)
        # 半批余弦自检
        shuffled = list(valid)
        self.rng.shuffle(shuffled)
        h = len(shuffled) // 2
        g1, _ = grad_of(shuffled[:h])
        g2, _ = grad_of(shuffled[h:])
        n1, n2 = _norm(g1), _norm(g2)
        cos_half = _dot(g1, g2) / (n1 * n2) if n1 > 0 and n2 > 0 else 0.0

        # Adam
        c.t += 1
        b1, b2 = a.adam_beta1, a.adam_beta2
        bc1 = 1.0 - b1 ** c.t
        bc2 = 1.0 - b2 ** c.t
        step = [0.0] * sp.dim
        for i in range(sp.dim):
            if cnt[i] == 0:
                c.m[i] *= b1
                continue
            c.m[i] = b1 * c.m[i] + (1 - b1) * g[i]
            c.v[i] = b2 * c.v[i] + (1 - b2) * g[i] * g[i]
            st = c.lr * (c.m[i] / bc1) / (math.sqrt(c.v[i] / bc2) + 1e-8)
            step[i] = max(-3.0 * c.lr, min(3.0 * c.lr, st))
        u_new = sp.clamp([c.u[i] + step[i] for i in range(sp.dim)])
        real_step = [u_new[i] - c.u[i] for i in range(sp.dim)]
        c.u = u_new
        c.ema = [a.ema_decay * e + (1 - a.ema_decay) * x for e, x in zip(c.ema, c.u)]
        c.recent_steps.append(real_step)

        # 块级 SNES 步长 + 信噪比老虎机
        nb = len(sp.blocks)
        sig_stats = []
        g_blocks = [[g[i] for i in sp.blocks[b][1]] for b in range(nb)]
        if c.g_ema is None:
            c.g_ema = [list(gb) for gb in g_blocks]
        snr = []
        for b in range(nb):
            idxs = sp.blocks[b][1]
            zs = []
            for pid, d in valid:
                eps = pairs[(c.name, pid)]["eps"]
                if not any(eps[i] != 0.0 for i in idxs):
                    continue
                z = sum(eps[i] * eps[i] for i in idxs) / len(idxs) - 1.0
                for sg in (1, -1):
                    zs.append(d[sg]["_q"] * z)
            if len(zs) >= 8:
                dl = max(-0.1, min(0.1, a.eta_sigma * 2.0 * mean(zs)))
                c.sigma_b[b] = max(a.sigma_min, min(a.sigma_max, c.sigma_b[b] * math.exp(dl)))
            ge = c.g_ema[b]
            gb = g_blocks[b]
            dev = sum((x - y) ** 2 for x, y in zip(gb, ge))
            c.g_dev_ema[b] = 0.9 * c.g_dev_ema[b] + 0.1 * dev
            c.g_ema[b] = [0.9 * y + 0.1 * x for x, y in zip(gb, ge)]
            snr.append(sum(y * y for y in c.g_ema[b]) / (c.g_dev_ema[b] + 1e-12))
            sig_stats.append(c.sigma_b[b])
        if c.t >= 3 and snr:
            ms = mean(snr) or 1.0
            c.block_p = [max(a.block_p_min, min(1.0, a.block_p0 * (0.5 + s_ / ms))) for s_ in snr]

        # 尾部爆发方向
        tail = []
        dsorted = sorted(s["delta"] for s in flat)
        thr = dsorted[int(0.95 * (len(dsorted) - 1))] if dsorted else 1e9
        for pid, d in valid:
            eff = pairs[(c.name, pid)]["eff"]
            for sg in (1, -1):
                s = d[sg]
                if (s["win"] > 0 and s["margin"] >= a.tail_margin) or s["delta"] >= thr:
                    tail.append((sg, eff))
        if tail:
            tv = [0.0] * sp.dim
            for sg, eff in tail:
                for i, e in eff.items():
                    tv[i] += sg * e
            c.tail_dir = [x / len(tail) for x in tv]
        c.rebuild_basis()
        c.version += 1
        c.age += 1
        return {
            "valid_pairs": len(valid), "cos_half": round(cos_half, 4), "grad_norm": round(_norm(g), 4),
            "step_rms": round(math.sqrt(sum(x * x for x in real_step) / sp.dim), 5),
            "sigma_mean": round(mean(sig_stats), 4), "sigma_min": round(min(sig_stats), 4), "sigma_max": round(max(sig_stats), 4),
            "block_p_mean": round(mean(c.block_p), 3), "basis_rank": len(c.basis), "tail_n": len(tail),
            "u_mean_util": round(mean(us), 4), "saturation": round(sp.bound_saturation(c.u), 4),
        }

    # -------------------------------------------------------- 名人堂 / 档案
    def quiz_ok(self, cfg: Path) -> tuple[bool, int]:
        if self.args.no_quiz:
            return True, -1
        ok, score, total = hd.run_quiz_gate(self.sim_cmd, cfg, self.env, self.args.cwd)
        base = self.quiz_baseline if self.quiz_baseline is not None else total
        return score >= base - self.args.quiz_slack, score

    def hof_snapshot(self) -> None:
        cands = []
        for c in self.centers.values():
            tag = f"{c.name}ema_g{self.gen:03d}"
            path = self.hof_dir / f"{tag}.json"
            self.write_bundle(path, c.ema, tag)
            cands.append((c, tag, path, list(c.ema)))
        with concurrent.futures.ThreadPoolExecutor(max_workers=len(cands)) as ex:
            results = list(ex.map(lambda t: self.quiz_ok(t[2]), cands))
        for (c, tag, path, u), (ok, qscore) in zip(cands, results):
            if not ok:
                self.log(f"  [HOF] reject {tag}: quiz={qscore}")
                path.unlink(missing_ok=True)
                continue
            self.hof.append({
                "tag": tag, "ident": f"hof:{tag}", "path": str(path), "u": u, "admitted_gen": self.gen,
                "rating": self.rating_of(c.ident), "quiz": qscore, "center": c.name,
            })
            self.log(f"  [HOF] admit {tag} quiz={qscore} rating≈{self.rating_of(c.ident):+.2f}")
        cap = self.args.hof_cap
        if len(self.hof) > cap:
            keep_old = sorted(self.hof, key=lambda h: h["admitted_gen"])[: self.args.hof_keep_oldest]
            rest = [h for h in self.hof if h not in keep_old]
            rest.sort(key=lambda h: (self.ratings.get(h["ident"], h.get("rating", 0.0)), h["admitted_gen"]), reverse=True)
            dropped = rest[cap - len(keep_old):]
            self.hof = keep_old + rest[: cap - len(keep_old)]
            for h in dropped:
                Path(h["path"]).unlink(missing_ok=True)

    def behavior(self, cname: str, seats: list[dict[str, Any]]) -> tuple[float, float] | None:
        rows = [s for s in seats if s.get("center") == cname]
        tot = sum(s["score"] for s in rows)
        if not rows or tot <= 0:
            return None
        return (sum(s["realtime"] for s in rows) / tot, sum(s["region"] for s in rows) / tot)

    def archive_insert(self, c: Center, bd: tuple[float, float] | None) -> None:
        if bd is None:
            return
        bx = min(5, max(0, int((bd[0] - 0.30) / 0.10)))
        by = min(5, max(0, int(bd[1] / 0.06)))
        key = f"{bx},{by}"
        r = self.ratings.get(c.ident, self.rating_of(c.ident))
        cur = self.archive.get(key)
        if cur is None or r > cur["rating"]:
            self.archive[key] = {"u": list(c.ema), "rating": r, "bd": list(bd), "tag": f"{c.name}g{self.gen}", "cell": key}

    # ------------------------------------------------------------ 选择
    def head_to_head(self, cname: str, window_gens: int) -> dict[str, tuple[float, int]]:
        min_gen = self.gen - window_gens + 1
        groups: dict[str, list[float]] = {}
        old_hof = {h["ident"] for h in self.hof if h["admitted_gen"] <= self.gen - 8}
        for s in self.records:
            if s["gen"] < min_gen or s.get("center") != cname or s["kind"] not in ("pert", "mean"):
                continue
            for oid, osc in zip(s["opp_idents"], s["opp_scores"]):
                if not oid:
                    continue
                if oid.startswith("anc:"):
                    g = oid
                elif oid in old_hof:
                    g = "hof_old"
                elif "@" in oid and not oid.startswith("hof:") and not oid.startswith(cname + "@"):
                    g = "centers"
                else:
                    continue
                groups.setdefault(g, []).append(s["score"] - osc)
        return {g: (mean(v), len(v)) for g, v in groups.items()}

    def robust_fitness(self, c: Center) -> tuple[float, float, dict[str, Any]]:
        r = self.rating_of(c.ident)
        sd = self.rating_sd.get(c.ident) or self.rating_sd.get(f"{c.name}@{c.version - 1}", 1.0)
        h2h = self.head_to_head(c.name, self.args.select_every)
        vals = [m for m, n in h2h.values() if n >= self.args.h2h_min]
        f = 0.5 * r + 0.5 * (min(vals) if vals else r)
        return f, sd, {"r": round(r, 3), "sd": round(sd, 3), "h2h": {k: [round(v[0], 2), v[1]] for k, v in h2h.items()}}

    def anchor_strength(self, c: Center) -> float:
        anc = [self.ratings[k] for k in self.ratings if k.startswith("anc:")]
        return self.rating_of(c.ident) - (mean(anc) if anc else 0.0)

    def crossover(self, best: Center, donor_u: list[float]) -> list[float]:
        sp = self.space
        assert sp is not None
        child = list(best.u)
        for bn, idxs in sp.big_blocks.items():
            src = best.u if self.rng.random() < self.args.crossover_p_best else donor_u
            for i in idxs:
                child[i] = src[i]
        return sp.clamp(child)

    def selection_step(self, last_seats: list[dict[str, Any]]) -> dict[str, Any]:
        a = self.args
        sp = self.space
        assert sp is not None
        rep: dict[str, Any] = {}
        fit = {nm: self.robust_fitness(c) for nm, c in self.centers.items()}
        rep["fitness"] = {nm: {"F": round(f, 3), **info} for nm, (f, sd, info) in fit.items()}
        mains = [nm for nm, c in self.centers.items() if c.role == "main"]
        # 回滚检查
        for nm, c in self.centers.items():
            A = self.anchor_strength(c)
            sd = fit[nm][1]
            lcb = A - 0.84 * sd
            c.a_hist.append(A)
            if lcb > c.best_lcb:
                c.best_lcb = lcb
                c.best_u = list(c.ema)
                c.rollback_strikes = 0
            elif A < c.best_lcb - a.rollback_drop:
                c.rollback_strikes += 1
                if c.rollback_strikes >= 2:
                    c.u = list(c.best_u)
                    c.ema = list(c.best_u)
                    c.m = [0.0] * sp.dim
                    c.lr = max(c.lr0 * 0.125, c.lr * 0.5)
                    c.rollback_strikes = 0
                    rep.setdefault("rollback", []).append(nm)
                    self.log(f"  [ROLLBACK] {nm}: A={A:+.2f} < best_lcb={c.best_lcb:+.2f} - {a.rollback_drop}; lr→{c.lr:.4f}")
            else:
                c.rollback_strikes = 0
        if len(mains) >= 2:
            mains.sort(key=lambda nm: fit[nm][0])
            worst, best = mains[0], mains[-1]
            gap = fit[best][0] - fit[worst][0]
            sdg = math.sqrt(fit[best][1] ** 2 + fit[worst][1] ** 2) or 1.0
            p_gap = phi((gap - a.replace_gap) / sdg)
            rep["main_gap"] = {"best": best, "worst": worst, "gap": round(gap, 3), "p": round(p_gap, 3)}
            if self.centers[worst].age >= a.select_every and p_gap >= a.replace_prob:
                donor = self._archive_donor(exclude_u=self.centers[best].u) or self.centers[worst].u
                child = self.crossover(self.centers[best], donor)
                cw = self.centers[worst]
                cw.reset_state(child, cw.sigma0 * 1.25, sp)
                cw.lineage = f"{best}x{self.gen}"
                rep["replaced"] = worst
                self.log(f"  [REPLACE] {worst} ← crossover({best}, archive) gap={gap:+.2f} p={p_gap:.2f}")
        # 探索谱系
        if "E" in self.centers and mains:
            E = self.centers["E"]
            best = max(mains, key=lambda nm: fit[nm][0])
            fe, fb = fit["E"][0], fit[best][0]
            bd_e = self.behavior("E", last_seats)
            bd_b = self.behavior(best, last_seats)
            bd_dist = math.dist(bd_e, bd_b) if bd_e and bd_b else 0.0
            if E.age >= E.protect:
                if fe >= fb - a.promote_gap and bd_dist > a.bd_min:
                    worst = min(mains, key=lambda nm: fit[nm][0])
                    cw = self.centers[worst]
                    cw.reset_state(E.u, cw.sigma0, sp)
                    cw.lineage = f"E→{worst}@{self.gen}"
                    self._restart_explorer(prefer_high_realtime=True)
                    rep["promoted_E_to"] = worst
                    self.log(f"  [PROMOTE] E → {worst} (F_E={fe:+.2f} vs F_best={fb:+.2f}, bd_dist={bd_dist:.3f})")
                elif fe < fb - a.explorer_restart_gap:
                    E.trail_gens += a.select_every
                    if E.trail_gens >= a.explorer_protect:
                        self._restart_explorer(prefer_high_realtime=False)
                        rep["restarted_E"] = True
                        self.log(f"  [RESTART] E trailing {fb - fe:.2f} for {E.trail_gens} gens")
                else:
                    E.trail_gens = 0
        return rep

    def _archive_donor(self, exclude_u: list[float]) -> list[float] | None:
        if not self.archive:
            return None
        cells = sorted(self.archive.values(), key=lambda e: e["rating"], reverse=True)
        for e in cells:
            if math.dist(e["u"], exclude_u) > 1e-6:
                return e["u"]
        return None

    def _restart_explorer(self, prefer_high_realtime: bool) -> None:
        sp = self.space
        assert sp is not None
        E = self.centers["E"]
        occupied = set()
        src = None
        if self.archive:
            cells = list(self.archive.values())
            if prefer_high_realtime:
                cells.sort(key=lambda e: (e["bd"][0], e["rating"]), reverse=True)
            else:
                self.rng.shuffle(cells)
            for e in cells:
                if e["cell"] not in occupied:
                    src = e["u"]
                    break
        if src is None:
            best = max((c for c in self.centers.values() if c.role == "main"), key=lambda c: self.rating_of(c.ident))
            src = best.u
        u = self._block_jitter(src, self.args.explorer_jitter, n_blocks=2)
        E.reset_state(u, E.sigma0, sp)
        E.protect = self.args.explorer_protect
        E.lineage = f"E@{self.gen}"

    # -------------------------------------------------------- 宏变异流水线
    def macro_jobs(self, gdir: Path) -> list[dict[str, Any]]:
        a = self.args
        sp = self.space
        assert sp is not None
        if "E" not in self.centers or a.macro_every <= 0:
            return []
        if self.macro is None and self.gen > 0 and self.gen % a.macro_every == 0:
            E = self.centers["E"]
            muts = []
            names = list(sp.big_blocks.keys())
            for mi in range(a.macro_mutants):
                u = list(E.u)
                for bn in self.rng.sample(names, k=self.rng.choice([1, 2])):
                    for i in sp.big_blocks[bn]:
                        if self.rng.random() < 0.3:
                            u[i] = self.rng.uniform(sp.u_lo[i], sp.u_hi[i])
                        else:
                            cauchy = math.tan(math.pi * (min(1 - 1e-4, max(1e-4, self.rng.random())) - 0.5))
                            u[i] += max(-3.0, min(3.0, cauchy * a.macro_scale))
                muts.append({"id": f"mut{self.gen:03d}_{mi:02d}", "u": sp.mirror(u), "scores": []})
            self.macro = {"stage": 1, "muts": muts, "born": self.gen}
            self.log(f"  [MACRO] start round with {len(muts)} mutants of E")
        if self.macro is None:
            return []
        st = self.macro["stage"]
        jobs: list[dict[str, Any]] = []
        if st == 1:
            muts = self.macro["muts"]
            groups = [muts[i:i + 4] for i in range(0, len(muts) - len(muts) % 4, 4)]
            for gi, grp in enumerate(groups):
                jobs += self._macro_table_jobs(gdir, grp, games=a.macro_r1_games, label=f"r1g{gi}")
        elif st == 2:
            jobs += self._macro_table_jobs(gdir, self.macro["muts"][:4], games=a.macro_r2_games, label="r2")
        elif st == 3:
            top = self.macro["muts"][0]
            jobs += self._macro_duel_jobs(gdir, top, games=a.macro_r3_games)
        return jobs

    def _macro_table_jobs(self, gdir: Path, grp: list[dict[str, Any]], games: int, label: str) -> list[dict[str, Any]]:
        files = {m["id"]: self.write_bundle(gdir / f"{m['id']}.json", m["u"], m["id"]) for m in grp}
        jobs = []
        for gi in range(games):
            perm = PERMS[(gi * 7) % 24]
            seat_ids = {perm[k] + 1: grp[k]["id"] for k in range(4)}
            seed = self.seed_gen.draw(1)[0]
            tag = f"g{self.gen:03d}_macro_{label}_{gi:02d}"
            jobs.append({
                "tag": tag, "seed": seed, "kind": "macro",
                "seat_configs": [files[seat_ids[p]] for p in (1, 2, 3, 4)],
                "seat_meta": {str(p): {"ident": f"mut:{seat_ids[p]}", "kind": "macro", "center": None, "macro": seat_ids[p]} for p in (1, 2, 3, 4)},
                "out_json": gdir / f"{tag}_{seed}.json",
            })
        return jobs

    def _macro_duel_jobs(self, gdir: Path, mut: dict[str, Any], games: int) -> list[dict[str, Any]]:
        E = self.centers["E"]
        fm = self.write_bundle(gdir / f"{mut['id']}.json", mut["u"], mut["id"])
        fe = self.write_bundle(gdir / f"macro_E_{self.gen}.json", E.u, f"macroE{self.gen}")
        jobs = []
        layouts = [(1, 3), (2, 4), (1, 4), (2, 3), (1, 2), (3, 4)]
        for gi in range(games):
            ms = layouts[gi % len(layouts)]
            seed = self.seed_gen.draw(1)[0]
            tag = f"g{self.gen:03d}_macro_r3_{gi:02d}"
            meta = {}
            cfgs = []
            for p in (1, 2, 3, 4):
                if p in ms:
                    cfgs.append(fm)
                    meta[str(p)] = {"ident": f"mut:{mut['id']}", "kind": "macro", "center": None, "macro": mut["id"]}
                else:
                    cfgs.append(fe)
                    meta[str(p)] = {"ident": E.ident, "kind": "macro_ref", "center": None, "macro": "E"}
            jobs.append({"tag": tag, "seed": seed, "kind": "macro", "seat_configs": cfgs, "seat_meta": meta,
                         "out_json": gdir / f"{tag}_{seed}.json"})
        return jobs

    def macro_consume(self, seats: list[dict[str, Any]]) -> None:
        if self.macro is None:
            return
        a = self.args
        rows = [s for s in seats if s["kind"] in ("macro", "macro_ref")]
        if not rows:
            return
        E = self.centers.get("E")
        st = self.macro["stage"]
        w = E.w if E else (0.25, 0.45, 0.30)
        if st in (1, 2):
            for m in self.macro["muts"]:
                m["scores"] += [self.utility(s, w, cv=False) for s in rows if s.get("macro") == m["id"]]
            self.macro["muts"].sort(key=lambda m: mean(m["scores"]) if m["scores"] else -1e9, reverse=True)
            self.macro["stage"] = st + 1
            self.log(f"  [MACRO] stage {st} → top: {[(m['id'], round(mean(m['scores']), 3), len(m['scores'])) for m in self.macro['muts'][:4]]}")
            if st == 2:
                self.macro["muts"] = self.macro["muts"][:1]
        elif st == 3:
            top = self.macro["muts"][0]
            by_game: dict[str, list[float]] = {}
            for s in rows:
                by_game.setdefault(s["tag"], [0.0, 0.0, 0, 0])
                rec = by_game[s["tag"]]
                if s["kind"] == "macro":
                    rec[0] += s["score"]
                    rec[2] += 1
                else:
                    rec[1] += s["score"]
                    rec[3] += 1
            diffs = [r[0] / r[2] - r[1] / r[3] for r in by_game.values() if r[2] and r[3]]
            md, se = mean(diffs), (stdev(diffs) / math.sqrt(len(diffs)) if len(diffs) > 1 else 1e9)
            lcb = md - 0.84 * se
            adopted = E is not None and lcb > 0
            self.log(f"  [MACRO] duel {top['id']} vs E: diff={md:+.2f} se={se:.2f} lcb80={lcb:+.2f} → {'ADOPT' if adopted else 'reject'}")
            if adopted and E is not None:
                E.u = list(top["u"])
                E.ema = list(top["u"])
                E.m = [0.0] * len(E.u)
                E.recent_steps.clear()
                E.rebuild_basis()
            self.macro = None

    # ----------------------------------------------------------- 主循环
    def run_jobs(self, jobs: list[dict[str, Any]], stage: str) -> list[dict[str, Any]]:
        return hd.run_batch_jobs(self.sim_cmd, stage, self.mode, jobs, self.env, self.args.cwd, self.governor,
                                 self.err_dir, self.hard_errors)

    def time_left(self) -> float:
        if self.deadline is None:
            return float("inf")
        return self.deadline - time.time()

    def train(self) -> None:
        a = self.args
        sp = self.space
        assert sp is not None
        while True:
            if self.deadline is None and self.gen >= a.gens:
                break
            est = (mean(list(self.gen_durations)) if self.gen_durations else 0.0)
            if self.deadline is not None and self.time_left() < est + a.final_reserve_hours * 3600.0:
                self.log(f"[TIME-BUDGET] stop training at gen {self.gen} (left={self.time_left()/3600:.2f}h, est_gen={est/60:.1f}min)")
                break
            t0 = time.time()
            self.gen += 1
            gdir = self.out_dir / f"gen_{self.gen:04d}"
            gdir.mkdir(parents=True, exist_ok=True)
            jobs, pairs = self.build_generation_jobs(gdir)
            mjobs = self.macro_jobs(gdir)
            self.log(
                f"[Gen {self.gen:03d} | {(time.time()-self.start_ts)/3600:.2f}h] twins={a.twins_per_gen} "
                f"games={len(jobs)}+macro{len(mjobs)} | " +
                " ".join(f"{nm}:{c.ident} σ̄={mean(c.sigma_b):.3f} lr={c.lr:.4f}" for nm, c in self.centers.items())
            )
            rows = self.run_jobs(jobs + mjobs, f"gen{self.gen:03d}")
            seats = self.parse_rows(rows, "train")
            if not a.keep_gen_dirs:
                shutil.rmtree(gdir, ignore_errors=True)
            if not seats:
                self.log(f"  [WARN] no valid seats in gen {self.gen}")
                continue
            ds = [s["delta"] for s in seats if s["kind"] != "macro"]
            ms_ = [s["margin"] for s in seats if s["kind"] != "macro"]
            if len(ds) > 20:
                self.kappa_d = 0.8 * self.kappa_d + 0.2 * max(3.0, stdev(ds))
                self.kappa_m = 0.8 * self.kappa_m + 0.2 * max(3.0, stdev(ms_))
            train_seats = [s for s in seats if s["kind"] not in ("macro", "macro_ref")]
            cv_info = self.apply_control_variates(train_seats)
            self.records.extend({k: v for k, v in s.items() if k not in ("access", "_q", "_u")} for s in train_seats)
            keep_from = self.gen - max(a.apr_window, a.select_every, 12) + 1
            self.records = [s for s in self.records if s["gen"] >= keep_from][-max(a.cv_window, 6000):]
            apr_info = self.fit_apr()
            upd = {nm: self.es_update(c, train_seats, pairs) for nm, c in self.centers.items()}
            self.macro_consume(seats)
            sel = None
            for nm, c in self.centers.items():
                self.archive_insert(c, self.behavior(nm, train_seats))
            if a.hof_every > 0 and self.gen % a.hof_every == 0:
                self.hof_snapshot()
            if a.select_every > 0 and self.gen % a.select_every == 0:
                sel = self.selection_step(train_seats)
            dt = time.time() - t0
            self.gen_durations.append(dt)
            self.record_history(train_seats, upd, cv_info, apr_info, sel, dt)
            self.save_state()

    def record_history(self, seats, upd, cv_info, apr_info, sel, dt) -> None:
        games = {s["tag"] for s in seats}
        winners = {}
        for s in seats:
            if s["win"] > 0:
                winners.setdefault(s["tag"], s)
        win_scores = [w["score"] for w in winners.values()]
        rt = [s["realtime"] for s in seats]
        tab_tot = {}
        for s in seats:
            tab_tot[s["tag"]] = tab_tot.get(s["tag"], 0.0) + s["score"]
        rec = {
            "gen": self.gen, "elapsed_h": round((time.time() - self.start_ts) / 3600, 3), "gen_minutes": round(dt / 60, 2),
            "games": len(games), "seat_avg": round(mean([s["score"] for s in seats]), 2),
            "table_total": round(mean(list(tab_tot.values())), 2), "winner_avg": round(mean(win_scores), 2),
            "winner_ge50": round(mean([1.0 if x >= 50 else 0.0 for x in win_scores]), 3),
            "dominant_m11": round(mean([1.0 if w["margin"] >= 11 else 0.0 for w in winners.values()]), 3),
            "realtime_avg": round(mean(rt), 2), "realtime_p90": round(sorted(rt)[int(0.9 * (len(rt) - 1))], 2) if rt else 0.0,
            "kappa_d": round(self.kappa_d, 3), "kappa_m": round(self.kappa_m, 3), "cv": cv_info, "apr": apr_info,
            "centers": {
                nm: {**upd.get(nm, {}), "ident": c.ident, "lineage": c.lineage, "rating": round(self.rating_of(c.ident), 3),
                     "rating_sd": round(self.rating_sd.get(c.ident, float("nan")), 3) if c.ident in self.rating_sd else None,
                     "A": round(self.anchor_strength(c), 3), "age": c.age}
                for nm, c in self.centers.items()
            },
            "anchors": {k: round(v, 3) for k, v in self.ratings.items() if k.startswith("anc:")},
            "hof_size": len(self.hof), "archive_cells": len(self.archive), "selection": sel,
            "hard_errors": len(self.hard_errors),
        }
        self.history.append(rec)
        with (self.out_dir / "history.jsonl").open("a", encoding="utf-8") as fh:
            fh.write(json.dumps(rec, ensure_ascii=False) + "\n")
        with (self.out_dir / "seats.jsonl").open("a", encoding="utf-8") as fh:
            for s in seats:
                fh.write(json.dumps({k: v for k, v in s.items() if not k.startswith("_") and k != "access"}, ensure_ascii=False) + "\n")
        cs = " | ".join(
            f"{nm}: r={rec['centers'][nm]['rating']:+.2f} A={rec['centers'][nm]['A']:+.2f} cos½={upd.get(nm, {}).get('cos_half', 0):+.3f} "
            f"step={upd.get(nm, {}).get('step_rms', 0):.4f}"
            for nm in self.centers
        )
        self.log(
            f"  [Gen {self.gen:03d}] {dt/60:.1f}min seat={rec['seat_avg']:.2f} table={rec['table_total']:.1f} "
            f"win={rec['winner_avg']:.2f} RT={rec['realtime_avg']:.2f}/P90={rec['realtime_p90']:.1f} "
            f"dom11={rec['dominant_m11']:.2f} cvR2={cv_info.get('r2_delta', 'n/a')} || {cs}"
        )
        for nm, c in self.centers.items():
            hd.atomic_write_json(self.out_dir / f"live_{nm}_bundle.json", hd.build_highdim_bundle(self.mode, self.space.to_vec(c.ema), f"live_{nm}_g{self.gen}"))
        hd.atomic_write_json(self.out_dir / "summary_live.json", {
            "task": "mcl_es_live", "mode": self.mode, "dims": self.space.dim, "gen": self.gen,
            "elapsed_hours": rec["elapsed_h"], "latest": rec, "history_tail": self.history[-30:],
            "hof": [{k: v for k, v in h.items() if k != "u"} for h in self.hof],
            "center_vecs": {nm: self.space.to_vec(c.ema) for nm, c in self.centers.items()},
            "hard_error_count": len(self.hard_errors),
        })

    # ------------------------------------------------------------ 状态
    def save_state(self) -> None:
        st = {
            "gen": self.gen, "centers": {nm: c.to_state() for nm, c in self.centers.items()}, "hof": self.hof,
            "archive": self.archive, "ratings": self.ratings, "rating_sd": self.rating_sd,
            "kappa_d": self.kappa_d, "kappa_m": self.kappa_m, "quiz_baseline": self.quiz_baseline,
            "records": [{k: v for k, v in s.items() if not k.startswith("_")} for s in self.records],
            "seeds_used": sorted(self.seed_gen.used),
        }
        hd.atomic_write_json(self.out_dir / "state.json", st, indent=None)

    def load_state(self) -> None:
        sp = self.space
        assert sp is not None
        st = json.loads((self.out_dir / "state.json").read_text(encoding="utf-8"))
        self.gen = st["gen"]
        self.centers = {nm: Center.from_state(d, sp) for nm, d in st["centers"].items()}
        self.hof = [h for h in st["hof"] if Path(h["path"]).is_file()]
        self.archive = st.get("archive") or {}
        self.ratings = st.get("ratings") or {}
        self.rating_sd = st.get("rating_sd") or {}
        self.kappa_d = st.get("kappa_d", 10.0)
        self.kappa_m = st.get("kappa_m", 10.0)
        self.quiz_baseline = st.get("quiz_baseline")
        self.records = st.get("records") or []
        self.seed_gen.used.update(st.get("seeds_used") or [])

    # ----------------------------------------------------------- Phase 0
    def pilot(self) -> None:
        a = self.args
        sp = self.space
        assert sp is not None
        pdir = self.out_dir / "pilot"
        pdir.mkdir(exist_ok=True)
        A = self.centers[list(self.centers)[0]]
        fa = self.write_bundle(pdir / "pilot_center.json", A.u, "pilot_center")
        jobs = []
        for gi in range(a.pilot_mirror_games):
            seed = self.seed_gen.draw(1)[0]
            tag = f"pilot_mirror_{gi:03d}"
            jobs.append({"tag": tag, "seed": seed, "kind": "pilot_mirror", "seat_configs": [fa] * 4,
                         "seat_meta": {str(p): {"ident": "pilot", "kind": "mean", "center": None} for p in (1, 2, 3, 4)},
                         "out_json": pdir / f"{tag}_{seed}.json"})
        self.gen = 0
        saved_twins = a.twins_per_gen
        saved_rho = a.rho_seed
        twin_jobs_all, pairs_all = [], {}
        for rho, n in ((1.0, a.pilot_twins // 2), (0.0, a.pilot_twins - a.pilot_twins // 2)):
            a.twins_per_gen, a.rho_seed = n, rho
            self.gen += 1
            gdir = pdir / f"twins_rho{int(rho)}"
            gdir.mkdir(exist_ok=True)
            tj, pr = self.build_generation_jobs(gdir)
            for j in tj:
                j["pilot_rho"] = rho
            twin_jobs_all += tj
            pairs_all.update(pr)
        a.twins_per_gen, a.rho_seed = saved_twins, saved_rho
        self.log(f"[PILOT] mirror={len(jobs)} twin_games={len(twin_jobs_all)}")
        rows = self.run_jobs(jobs + twin_jobs_all, "pilot")
        seats = self.parse_rows(rows, "pilot")
        rho_of_tag = {j["tag"]: j.get("pilot_rho") for j in twin_jobs_all}
        mirror = [s for s in seats if str(s["tag"]).startswith("pilot_mirror")]
        rep: dict[str, Any] = {"mirror_seats": len(mirror)}
        if mirror:
            ds = [s["delta"] for s in mirror]
            rep["sigma_delta"] = round(stdev(ds), 3)
            rep["sigma_margin"] = round(stdev([s["margin"] for s in mirror]), 3)
            rep["seat_effect"] = {p: round(mean([s["delta"] for s in mirror if s["pid"] == p]), 3) for p in (1, 2, 3, 4)}
            rep["table_total_mean"] = round(mean([s["score"] for s in mirror]) * 4, 2)
            rep["winner_mean"] = round(mean([s["score"] for s in mirror if s["win"] > 0]), 2)
            rep["realtime_mean"] = round(mean([s["realtime"] for s in mirror]), 2)
            xs = [self.cv_features(s) for s in mirror]
            beta = ridge_fit(xs, ds, a.cv_ridge)
            if beta:
                res = [d - _dot(beta, x) for d, x in zip(ds, xs)]
                rep["cv_r2_in_sample"] = round(1 - stdev(res) ** 2 / max(1e-9, stdev(ds) ** 2), 4)
            rep["trace_coverage"] = round(mean([1.0 if s.get("access") is not None else 0.0 for s in mirror]), 3)
            rep["offered_coverage"] = round(mean([1.0 if s.get("offered") else 0.0 for s in mirror]), 3)
        self.kappa_d = rep.get("sigma_delta", 10.0) or 10.0
        self.kappa_m = rep.get("sigma_margin", 10.0) or 10.0
        for s in seats:
            s["delta_cv"], s["margin_cv"], s["win_cv"] = s["delta"], s["margin"], s["win"]
        for rho in (1.0, 0.0):
            us_p, us_m = [], []
            by: dict[tuple[str, int], dict[int, dict[str, Any]]] = {}
            for s in seats:
                if s["kind"] == "pert" and rho_of_tag.get(s["tag"]) == rho:
                    by.setdefault((s["center"], s["pair"]), {})[s["sign"]] = s
            for _, d in by.items():
                if 1 in d and -1 in d:
                    w = self.centers[d[1]["center"]].w
                    us_p.append(self.utility(d[1], w, cv=False))
                    us_m.append(self.utility(d[-1], w, cv=False))
            if len(us_p) >= 5:
                dif = [x - y for x, y in zip(us_p, us_m)]
                v = stdev(us_p + us_m) ** 2
                rho_hat = 1.0 - (stdev(dif) ** 2) / (2.0 * v) if v > 0 else 0.0
                rep[f"rho_twin_seed{'same' if rho == 1.0 else 'rand'}"] = round(rho_hat, 4)
                rep[f"n_pairs_seed{'same' if rho == 1.0 else 'rand'}"] = len(us_p)
        rs, rr = rep.get("rho_twin_seedsame"), rep.get("rho_twin_seedrand")
        if rs is not None and rr is not None:
            gain = rs - rr
            rep["recommended_rho_seed"] = 1.0 if gain >= 0.25 else (0.0 if gain < 0.10 else 0.5)
            rep["speedup_same_vs_rand"] = round((1 - rr) / max(1e-6, 1 - rs), 3)
        hd.atomic_write_json(self.out_dir / "pilot_report.json", rep)
        with (self.out_dir / "pilot_seats.jsonl").open("w", encoding="utf-8") as fh:
            for s in seats:
                fh.write(json.dumps({k: v for k, v in s.items() if not k.startswith("_")}, ensure_ascii=False) + "\n")
        if not a.keep_gen_dirs:
            shutil.rmtree(pdir, ignore_errors=True)
        self.log(f"[PILOT REPORT] {json.dumps(rep, ensure_ascii=False)}")

    # ------------------------------------------------------- 结束与门禁
    def finalize(self) -> None:
        a = self.args
        sp = self.space
        assert sp is not None
        cdir = self.out_dir / "candidates"
        cdir.mkdir(exist_ok=True)
        cands: list[tuple[str, list[float]]] = []
        for nm, c in self.centers.items():
            cands.append((f"{nm}_final", c.u))
            cands.append((f"{nm}_ema", c.ema))
        for h in sorted(self.hof, key=lambda h: self.ratings.get(h["ident"], h.get("rating", 0.0)), reverse=True)[:2]:
            cands.append((f"hof_{h['tag']}", h["u"]))
        files = {}
        for name, u in cands:
            files[name] = str(cdir / f"{name}.json")
            self.write_bundle(Path(files[name]), u, f"cand_{name}")
        quiz = {}
        if not a.no_quiz:
            with concurrent.futures.ThreadPoolExecutor(max_workers=min(6, len(files))) as ex:
                res = dict(zip(files, ex.map(lambda p: self.quiz_ok(Path(p)), files.values())))
            quiz = {k: v[1] for k, v in res.items()}
            files = {k: v for k, v in files.items() if res[k][0]}
        self.log(f"[FINAL] candidates after S0 quiz: {list(files)} quiz={quiz}")
        report: dict[str, Any] = {"quiz": quiz, "candidates": list(files)}
        if files and a.s1_games > 0:
            fac = next(x for x in self.anchors if x["name"] == "factory")
            pool = list(files.items()) + [("anc_factory", fac["path"])]
            sdir = self.out_dir / "s1"
            sdir.mkdir(exist_ok=True)
            jobs = []
            for gi in range(a.s1_games):
                pick = self.rng.sample(pool, k=min(4, len(pool)))
                while len(pick) < 4:
                    pick.append(self.rng.choice(pool))
                seed = self.seed_gen.draw(1)[0]
                tag = f"s1_{gi:03d}"
                jobs.append({"tag": tag, "seed": seed, "kind": "s1", "seat_configs": [p[1] for p in pick],
                             "seat_meta": {str(i + 1): {"ident": f"cand:{pick[i][0]}", "kind": "cand", "center": None} for i in range(4)},
                             "out_json": sdir / f"{tag}_{seed}.json"})
            rows = self.run_jobs(jobs, "s1")
            seats = self.parse_rows(rows, "s1")
            saved = self.records
            self.records = seats
            g0 = self.gen
            for s in seats:
                s["gen"] = g0
            self.ratings, self.rating_sd = {}, {}
            # S1 以 anc:factory 作为零点
            for s in seats:
                if s["ident"] == "cand:anc_factory":
                    s["ident"] = "anc:factory"
                s["opp_idents"] = ["anc:factory" if o == "cand:anc_factory" else o for o in s["opp_idents"]]
            self.fit_apr()
            self.records = saved
            ranking = sorted(((k, self.ratings.get(f"cand:{k}", float("nan")), self.rating_sd.get(f"cand:{k}", float("nan"))) for k in files),
                             key=lambda t: t[1], reverse=True)
            winrate = {k: mean([s["win"] for s in seats if s["ident"] == f"cand:{k}"]) for k in files}
            report["s1"] = [{"name": k, "apr": round(r, 3), "sd": round(sd, 3), "win_share": round(winrate[k], 3)} for k, r, sd in ranking]
            top = [k for k, _, _ in ranking[:2]]
            report["s2_candidates"] = {k: files[k] for k in top}
            self.log(f"[S1] ranking: {report['s1']}")
            if not a.keep_gen_dirs:
                shutil.rmtree(sdir, ignore_errors=True)
            if top:
                cmd = [sys.executable, str(Path(__file__).resolve().parent / "eval_enterprise_comprehensive.py"),
                       "--mode", self.args.mode, "--sim-exe", self.args.sim_exe, "--cwd", self.args.cwd,
                       "--out-dir", str(self.out_dir / "s2"), "--candidates", *[f"{k}={files[k]}" for k in top]]
                if a.s2_anchors_dir:
                    cmd += ["--anchors-dir", a.s2_anchors_dir]
                report["s2_command"] = " ".join(cmd)
                if a.post_comprehensive_eval:
                    self.log(f"[S2] running: {report['s2_command']}")
                    proc = subprocess.run(cmd, cwd=a.cwd, env=self.env)
                    report["s2_returncode"] = proc.returncode
        report["hard_error_count"] = len(self.hard_errors)
        report["hard_errors_tail"] = self.hard_errors[-20:]
        hd.atomic_write_json(self.out_dir / "final_report.json", report)
        self.log(f"[DONE] final_report.json written; S2 candidates={list((report.get('s2_candidates') or {}).keys())}")


# ==============================================================================
def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="多中心联赛 ES（4 席全演化 + 双子桌）")
    p.add_argument("--mode", default="enterprise")
    p.add_argument("--sim-exe", required=True)
    p.add_argument("--dotnet-exe", default="dotnet")
    p.add_argument("--out-dir", required=True)
    p.add_argument("--cwd", default="/ext/wang_zilong/NoMadCity")
    p.add_argument("--seed", type=int, default=20261225)
    p.add_argument("--duration-hours", type=float, default=20.0)
    p.add_argument("--gens", type=int, default=60, help="--duration-hours<=0 时的固定代数")
    p.add_argument("--final-reserve-hours", type=float, default=1.2, help="为结束阶段（Quiz + S1 + 可选 S2）预留的时间")
    p.add_argument("--pilot", action="store_true", help="只运行 Phase 0 试点（方差分解与双子桌相关性），输出 pilot_report.json")
    p.add_argument("--pilot-mirror-games", type=int, default=160)
    p.add_argument("--pilot-twins", type=int, default=60)
    p.add_argument("--resume", action="store_true")
    p.add_argument("--dry-run", action="store_true")
    p.add_argument("--keep-gen-dirs", action="store_true")
    # 中心
    p.add_argument("--num-centers", type=int, default=3, choices=[2, 3, 4])
    p.add_argument("--center-init", default="A=factory,B=factory,E=factory",
                   help="NAME=factory|neutral|<bundle.json>|<summary.json>[::vec_key]，逗号分隔")
    p.add_argument("--sigma-main", type=float, default=0.35, help="u 空间初始扰动（u=参数/规格 sigma）")
    p.add_argument("--sigma-explorer", type=float, default=0.50)
    p.add_argument("--sigma-min", type=float, default=0.08)
    p.add_argument("--sigma-max", type=float, default=1.20)
    p.add_argument("--lr-main", type=float, default=0.08)
    p.add_argument("--lr-explorer", type=float, default=0.12)
    p.add_argument("--adam-beta1", type=float, default=0.9)
    p.add_argument("--adam-beta2", type=float, default=0.99)
    p.add_argument("--eta-sigma", type=float, default=0.10)
    p.add_argument("--ema-decay", type=float, default=0.9)
    p.add_argument("--main-weights", default="0.5,0.3,0.2", help="w_D,w_W,w_M")
    p.add_argument("--explorer-weights", default="0.25,0.45,0.30")
    p.add_argument("--margin-clip", type=float, default=15.0)
    p.add_argument("--explorer-jitter", type=float, default=0.6)
    p.add_argument("--explorer-protect", type=int, default=16)
    # 扰动结构
    p.add_argument("--max-block-size", type=int, default=36)
    p.add_argument("--block-p0", type=float, default=0.5)
    p.add_argument("--block-p-min", type=float, default=0.25)
    p.add_argument("--guided-alpha", type=float, default=0.6)
    p.add_argument("--tail-margin", type=float, default=8.0)
    # 赛程
    p.add_argument("--twins-per-gen", type=int, default=72)
    p.add_argument("--rho-seed", type=float, default=1.0, help="双子桌两局共用种子的概率（每代全新种子）")
    p.add_argument("--ring-center-frac", type=float, default=0.30)
    p.add_argument("--ring-hof-frac", type=float, default=0.40)
    p.add_argument("--anchor-bundles", default="", help="name=path,...（建议 factory / farm / vindictive）")
    p.add_argument("--anchor-weights", default="vindictive=0.4,factory=0.3,farm=0.3")
    p.add_argument("--pfsp-power", type=float, default=2.0)
    p.add_argument("--pfsp-floor", type=float, default=0.15)
    p.add_argument("--pfsp-scale", type=float, default=4.0)
    # 控制变量 / 评分
    p.add_argument("--no-cv", action="store_true")
    p.add_argument("--cv-window", type=int, default=3000)
    p.add_argument("--cv-ridge", type=float, default=1.0)
    p.add_argument("--apr-window", type=int, default=8)
    p.add_argument("--apr-tau", type=float, default=0.7)
    p.add_argument("--apr-prior-sd", type=float, default=10.0)
    # 名人堂 / 选择
    p.add_argument("--hof-every", type=int, default=4)
    p.add_argument("--hof-cap", type=int, default=16)
    p.add_argument("--hof-keep-oldest", type=int, default=4)
    p.add_argument("--no-quiz", action="store_true")
    p.add_argument("--quiz-slack", type=int, default=1)
    p.add_argument("--select-every", type=int, default=8)
    p.add_argument("--h2h-min", type=int, default=24)
    p.add_argument("--replace-gap", type=float, default=1.0)
    p.add_argument("--replace-prob", type=float, default=0.9)
    p.add_argument("--crossover-p-best", type=float, default=0.65)
    p.add_argument("--promote-gap", type=float, default=0.5)
    p.add_argument("--explorer-restart-gap", type=float, default=3.0)
    p.add_argument("--bd-min", type=float, default=0.03)
    p.add_argument("--rollback-drop", type=float, default=1.5)
    # 宏变异
    p.add_argument("--macro-every", type=int, default=8)
    p.add_argument("--macro-mutants", type=int, default=12)
    p.add_argument("--macro-scale", type=float, default=0.8)
    p.add_argument("--macro-r1-games", type=int, default=8)
    p.add_argument("--macro-r2-games", type=int, default=16)
    p.add_argument("--macro-r3-games", type=int, default=12)
    # 结束门禁
    p.add_argument("--s1-games", type=int, default=120)
    p.add_argument("--post-comprehensive-eval", action="store_true")
    p.add_argument("--s2-anchors-dir", default="")
    # CPU 调度
    p.add_argument("--idle-max-cores", type=int, default=46)
    p.add_argument("--build-max-cores", type=int, default=20)
    p.add_argument("--build-cpu-cap-pct", type=float, default=71.0)
    p.add_argument("--min-mem-gib", type=float, default=24.0)
    return p


def main() -> None:
    args = build_parser().parse_args()
    signal.signal(signal.SIGTERM, hd._cleanup_all_workers_on_signal)
    signal.signal(signal.SIGINT, hd._cleanup_all_workers_on_signal)
    tr = LeagueTrainer(args)
    tr.setup()
    if args.dry_run:
        sp = tr.space
        assert sp is not None
        games = 2 * args.twins_per_gen
        tr.log(f"[DRY-RUN] {games} games/gen, seats/gen={4*games}, pert seats/center/gen≈{2*args.twins_per_gen*3//max(1,args.num_centers)}")
        for name, idxs in sp.blocks:
            n_cond = sum(1 for i in idxs if i in sp.cond_keys)
            tr.log(f"  block {name:40s} dims={len(idxs):3d} cond={n_cond}")
        return
    if args.pilot:
        tr.pilot()
        return
    tr.train()
    tr.finalize()


if __name__ == "__main__":
    main()
