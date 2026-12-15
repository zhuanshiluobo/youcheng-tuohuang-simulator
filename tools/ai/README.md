# NoMadCity 无头 AI 仿真与离线参数训练指南（Linux / 无 Unity 环境）

`NoMadCity.AiSim` 与 `YC.AI`、`YC.Domain`、`YC.Application`、`YC.Infrastructure.Lua` 完全解耦 `UnityEngine` 与 Unity `Library/` 目录，可在没有安装 Unity 的 **Linux / Windows / macOS** 服务器上直接编译并多核并行训练、评估。

## 1. 环境要求（无需安装 Unity）

- **.NET 9 SDK**（9.0+）
- **Python 3.10+**（可选 `optuna`，未安装时 `tune_ai_params.py` 自动使用内置 NTBEA 局部黑盒搜索）

## 2. 编译与基础自检（Linux 示例）

在仓库根目录执行：

```bash
# 1. 编译发布版（自动从 NuGet 还原 Newtonsoft.Json 与 MoonSharp，不依赖 Library/）
dotnet build tools/ai/NoMadCity.AiSim/NoMadCity.AiSim.csproj -c Release

# 2. 内容包与 Lua 估值哈希一致性校验（兼容 Windows CRLF / Linux LF）
dotnet run --project tools/ai/NoMadCity.AiSim/NoMadCity.AiSim.csproj -c Release --no-build -- \
  check-content

# 3. 核心单元测试自检（PRNG / 存档裁剪 / 交互拒绝退避 / 零中文 DIY EffectSpec / 账本 / 分层 Softmax）
dotnet run --project tools/ai/NoMadCity.AiSim/NoMadCity.AiSim.csproj -c Release --no-build -- \
  self-test

# 4. 关键局 32 题回归（要求 32/32 通过）
dotnet run --project tools/ai/NoMadCity.AiSim/NoMadCity.AiSim.csproj -c Release --no-build -- \
  quiz --file tools/ai/benchmarks/key_positions.json --policy hard

# 5. 无头快通道 vs 全校验重放等价性校验（支持 core / enterprise / standard / entrepreneur）
dotnet run --project tools/ai/NoMadCity.AiSim/NoMadCity.AiSim.csproj -c Release --no-build -- \
  verify-headless --seed 2026 --players 4 --mode entrepreneur
```

> 说明：`benchmark` 与 `duel` 在 `--parallel > 1` 时默认采用**多进程隔离并行**（规避同进程静态表锁与 GC 争用）；如需单进程多线程调试可显式传 `--in-process`。`--mode` 支持 `core`（纯基础）、`enterprise`（标准模式 + 企业扩）、`standard`/`enterprise_infected`（标准模式 + 企业 + 感染者扩）与 `entrepreneur`（企业家模式），也可用 `--expansions` 显式覆盖扩展列表。

## 3. 正式离线参数训练（多核推荐用法）

推荐先用 `--sim-exe` 方式运行（先 `dotnet build` 或 `dotnet publish`，避免多轮调用 `dotnet run` 的启动开销）：

```bash
# 发布到独立目录（含可执行文件 NoMadCity.AiSim）
dotnet publish tools/ai/NoMadCity.AiSim/NoMadCity.AiSim.csproj -c Release --no-self-contained -o Artifacts/ai-linux-bin

# 在多核 Linux 服务器上运行大规模参数搜索与独立留出集验证
python3 tools/ai/tune_ai_params.py \
  --sim-exe Artifacts/ai-linux-bin/NoMadCity.AiSim \
  --trials 24 \
  --parallel 16 \
  --rotations 4 \
  --train-seeds 101,102,103,104 \
  --test-seeds 301,302,303,304 \
  --out Artifacts/ai-eval/tuning
```

产物将写入 `--out` 指定目录：
- `best_tuned_bundle.json`：最优参数包（含 8 回合用途曲线与权重配置）
- `tuning_report.json`：每轮试验历史及独立留出集（Holdout）评测对比

## 4. 消融对抗与对手池评测

```bash
# 4 席全轮换 CRN 对抗（hard vs random_baseline）
./Artifacts/ai-linux-bin/NoMadCity.AiSim duel \
  --candidate hard --baseline random_baseline \
  --seeds 101,102 --rotations 4 --parallel 8 \
  --out Artifacts/ai-eval/duel_hard.json

# 指定已调优参数包参与 Gauntlet 对手池评测
./Artifacts/ai-linux-bin/NoMadCity.AiSim gauntlet \
  --candidate hard --seeds 301,302 --parallel 8 \
  --out Artifacts/ai-eval/gauntlet_hard.json
```

## 5. 检查二三层估值和工厂热启动

2026-12-15 的隔离实验保留了[人机估值补丁](experiments/20261215/prototype.patch)和[训练器补丁](experiments/20261215/trainer.patch)，均未应用到正式代码。复现实验时先测原版，再在同一提交的独立副本里应用两个补丁，重新编译并用新目录复测。

在仓库根目录运行。下面的 PowerShell 示例使用独立输出目录，不会启动训练、提交对局命令或回填参数。

```powershell
$root = "Artifacts/ai-eval/audit-$(Get-Date -Format yyyyMMdd-HHmmss)"
dotnet build tools/ai/NoMadCity.AiSim -c Release -o "$root/bin"
python -X utf8 tools/ai/audit_factory_start.py --sim-exe "$root/bin/NoMadCity.AiSim.exe" --out "$root/metrics"
```

在 Linux 上使用对应的可执行文件 `NoMadCity.AiSim`。脚本要求 `--out` 为尚不存在的目录。结果在 `metrics/report.json`，包括四种环境的工厂向量、热启动与写包往返差异，以及感染者扩展下的内置困难、训练包、保留工厂值且沿用平衡风格倍率的对照包三组结果。只检查映射到训练维度的字段。

单独执行 `NoMadCity.AiSim audit-architecture` 可查看阶段预算、末轮资源排序、角色偏好重算和对手库存对照。可加 `--policy-config <感染者参数包路径>`。这组输入仅用于组件诊断。命令成功表示完成测量，仍须查看结果中的逆序、平局和偏好变化。测试定义与解释见[分层人机决策与训练实施方案第十八节](../../docs/设计/分层人机决策与训练实施方案.md#十八-2026-12-15-二三层决策审计与改造建议)。
