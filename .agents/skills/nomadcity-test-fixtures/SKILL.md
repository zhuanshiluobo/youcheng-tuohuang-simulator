---
name: nomadcity-test-fixtures
description: >-
  Guides agents to run full-game, multi-round, hotseat, multiplayer, DIY,
  performance, and crossplay validations in NoMadCity exclusively through the
  repository's built-in test fixtures instead of computer-use or state
  injection. Use this skill whenever a task requires whole-game testing,
  normal-flow end-to-end verification, multi-game coverage campaigns, save/load
  resume verification, or full-game performance profiling. Do NOT force
  whole-game fixture runs for routine targeted bug fixes where focused EditMode
  or unit/component checks suffice.
---

# NoMadCity 仓内测试夹具使用指南

本 Skill 规定如何在 `G:\NoMadCity` 中选用并运行**仓库内置测试夹具**完成整局验证。核心目标有两条：

1. **所有整局测试一律走仓内内置夹具**：从可见独立程序的正常菜单、建房、开局与合法行动进入对局；**禁止**使用 `computer-use`、预设局面注入、改写随机种子、绕过规则校验或临时拼凑外挂点击脚本。
2. **正常修 Bug 不必强跑整局**：按改动风险分级验证，避免把耗时的 8 回合整局夹具当成每次小修复的默认动作。

---

## 1. 先判断是否需要跑整局（分层验证决策）

| 改动类型 | 推荐验证方式 | 是否需要跑整局夹具 |
| --- | --- | --- |
| 单卡 Lua、单条规则、命令校验、协议字段、纯逻辑 Bug 修复 | 定向 EditMode 测试：`powershell -ExecutionPolicy Bypass -File .\tools\Run-EditModeTests.ps1 -TestFilter "<FixtureOrMethod>"` | **不需要**（除非用户要求或波及回合主链） |
| 局部 UI 样式、布局微调、静态文案调整 | 按当前场景/Prefab 核对或定向校验；用户明确说“只改不测/全部改完再测”时直接停在修改完成 | **不需要** |
| 回合主链、阶段推进、跨回合/R6 回手、房间开局、多端同步、存读档续局、DIY 装包、性能/尾盘内存优化、发包前验收，或用户明确要求整局验收 | **必须启用本 Skill 的仓内内置整局夹具** | **必须** |

> 汇报必须如实区分验收层级：EditMode / 隔离规则定位 / 隐藏窗口冒烟 **不得** 冒充“正常流程可见界面验收”；带测试夹具的性能数据 **不得** 冒充“无夹具发版包本体性能”。

---

## 2. 整局夹具选型矩阵

按目标场景直接选用对应内置入口（所有输出目录必须是**尚不存在的全新独立子目录**，严禁覆盖旧证据）：

| 目标场景 | 仓内内置夹具入口 | 底层驱动 / 特性 |
| --- | --- | --- |
| **本地热座正常整局（标准 / DIY / 自然事件待答续局）** | `tools/tests/run_diy_local_normal_fixture.py` | `HotseatUiValidationDriver` (`full-game`)，可见窗口、自动隔离存档/内容/临时目录，支持 `--resume-source` 续局 |
| **本地热座多局累积覆盖（基础 / 企业 / 感染者）** | `tools/tests/Run-HotseatUiValidation.ps1` | `HotseatUiValidationDriver` (`full-game`)，自动建快照并串跑多局，支持 `-PriorityKeys` 补覆盖缺口 |
| **四人企业家热座性能 & 尾盘内存整局** | `tools/tests/run_hotseat_performance.py` | `HotseatUiValidationDriver` (`--yc-full-game-performance=true`)，外挂 OS 内存采样 + P95/归因分析，支持自然续档与托管优化开关 |
| **四端本地联机正常整局（含 DIY、断连重连、续局、互查）** | `tools/tests/Run-NetworkUiFullGame.ps1` | `HotseatUiValidationDriver` (`network-full-game`)，Mirror/Telepathy 四端可见窗口，强制 `-FixtureIsolation` 隔离四端存档与内容 |
| **自定义热座模式/人数/扩展的可见整局** | 直接启动冻结构建 `tuohuang.exe` + `--yc-hotseat-ui-validation-case=full-game` | 见第 4.1 节标准参数模板（如跑 `entrepreneur`、2/3 人局、自定义扩展组合） |
| **无 UI 规则级 8 回合热座批测（仅规则定位，非 UI 验收）** | `tools/tests/Run-HotseatWholeGameValidation.ps1` | EditMode `HotseatWholeGameTests`，仅用于规则/覆盖定位，需先 `-PrepareOnly` 建立输入稳定点 |
| **无 UI 冻结路线多端批测（仅规则/归档定位）** | `tools/validation/Run-ProductionGameRoutes.ps1` | `NetworkGameValidationDriver`，配合 `Test-ProductionGameRouteEvidence.ps1` 审计 |
| **基础版 PlayerJourney 快速构建冒烟** | `tools/tests/Run-PlayerJourneyBuild.ps1` | `PlayerJourneyRuntime`（`PJ-003` 等，隐藏窗口，不计视觉验收） |
| **Steam + EOS 跨端实机探针（双 PC / 鸿蒙平板）** | `NetworkDesktopProbe` / `EosAcceptanceRun` / `TabletProbeLink` | 通过 `--yc-network-desktop-probe=<dir>` 或 `--yc-eos-acceptance=<32位GUID>` / 平板包文件桥执行可见窗口点击与抓屏 |

---

## 3. 运行前必检步骤

1. **检查进程与锁文件**：
   - 确认没有其他占用 `G:\NoMadCity` 的 `Unity.exe`（构建/EditMode 前必须独占，**禁止关闭用户的 Unity Editor**，禁止擅自删锁或强杀非本轮进程）。
   - 跑可见独立 Player 夹具前，检查是否存在未隔离的 `tuohuang.exe` 实例，避免争抢共享存档或本地联机端口。
2. **构建 Development Player（仅在源码有变更且无对应冻结构建时执行）**：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\tools\tests\BuildLocalhost.ps1 `
     -Development `
     -UnityPath "D:\2022.3.62f1c1\Editor\Unity.exe"
   ```
   > 注意：`BuildLocalhost.ps1` 默认 `-UnityPath` 仍为历史旧路径，**必须显式传入本机 `D:\2022.3.62f1c1\Editor\Unity.exe`**。
3. **冻结独立构建清单（供 `run_diy_local_normal_fixture.py` / `Run-NetworkUiFullGame.ps1` 校验防漂移）**：
   ```powershell
   # 先将 Builds\LocalhostDevelopment 复制到 Builds\<独立快照子目录> 或直接冻结明确子目录
   python -X utf8 tools/tests/freeze_diy_player.py `
     --build Builds/LocalhostDevelopment `
     --output TestResults/<run-tag>/frozen-player.json
   ```
4. **保持路径隔离**：
   - 任何时候都优先提供独立存档根 `--yc-performance-save-root` 与独立内容根 `--yc-test-content-root`（或脚本的 `-FixtureIsolation`），**绝不污染** `AppData\LocalLow\zhuanshiluobo\游城拓荒模拟器\MatchSaves`。
   - 全程严禁访问或枚举受限原档案 `G:\NoMadCity\游城拓荒\UI素材`。

---

## 4. 各场景标准执行命令

### 4.1 本地热座正常整局

**方式 A：标准隔离整局（推荐，自动挂载事件待答观察器与隔离目录）**
```powershell
python -X utf8 tools/tests/run_diy_local_normal_fixture.py `
  --output TestResults/<run-tag>/local-full `
  --build-manifest TestResults/<run-tag>/frozen-player.json
```
自然产生的待答原档续局校验：
```powershell
python -X utf8 tools/tests/run_diy_local_normal_fixture.py `
  --output TestResults/<run-tag>/local-resume `
  --build-manifest TestResults/<run-tag>/frozen-player.json `
  --resume-source TestResults/<run-tag>/local-full
```

**方式 B：多局累积覆盖（基础 / 企业 / 感染者）**
```powershell
powershell -ExecutionPolicy Bypass -File .\tools\tests\Run-HotseatUiValidation.ps1 `
  -SnapshotRoot "G:\NoMadCity\Builds\ValidationSnapshots\<已有快照>" `
  -Games 2 `
  -CampaignExpansions "enterprise,infected"
```

**方式 C：自定义规则模式 / 人数 / 扩展（直接调用 `HotseatUiValidationDriver`）**
在先建好空目录 `<out>`、`<save>`、`<content>` 后启动独立 `tuohuang.exe`：
```powershell
& "G:\NoMadCity\Builds\LocalhostDevelopment\tuohuang.exe" `
  -screen-fullscreen 0 -screen-width 1280 -screen-height 720 `
  -logFile "<out>\Player.log" `
  --yc-hotseat-ui-validation-case=full-game `
  --yc-hotseat-ui-validation-output="<out>" `
  --yc-ui-rule-mode=entrepreneur `
  --yc-hotseat-player-count=4 `
  --yc-campaign-expansions=enterprise,infected `
  --yc-ui-defer-content-differences=true `
  --yc-amiya-original-viewer=true `
  --yc-ui-campaign-path="<out>\campaign.json" `
  --yc-performance-save-root="<save>" `
  --yc-test-content-root="<content>" `
  --yc-validation-frame-rate=30
```
- `--yc-ui-rule-mode` 取 `standard` 或 `entrepreneur`（DIY 模式需配合隔离内容根）。
- 仅在 `UNITY_EDITOR || DEVELOPMENT_BUILD` 中生效；正常无参启动游戏不会触发任何夹具。

### 4.2 四人企业家热座性能与尾盘内存整局

```powershell
# 新建冻结构建并跑完整 8 回合 + 外部 OS 内存采样
python -X utf8 tools/tests/run_hotseat_performance.py R1 - --optimize-managed-code

# 复用既有冻结构建 R1，并从 R1 自然生成的 auto-1 档续局
python -X utf8 tools/tests/run_hotseat_performance.py R2 R1 R1 --optimize-managed-code
```
跑完后生成汇总与 P95 达标报告（目标 8 类单次操作 P95 ≤ 6s）：
```powershell
python -X utf8 tools/tests/summarize_hotseat_performance.py <Logs/HotseatPerf-.../R1>
python -X utf8 tools/tests/report_hotseat_p95_target.py <Logs/HotseatPerf-.../R1>
```

### 4.3 四端本地联机正常整局

```powershell
# 先新建空目录 TestResults\<run-tag>\net-run
powershell -ExecutionPolicy Bypass -File .\tools\tests\Run-NetworkUiFullGame.ps1 `
  -EvidenceRoot "G:\NoMadCity\TestResults\<run-tag>\net-run" `
  -ExecutablePath "G:\NoMadCity\Builds\LocalhostDevelopment\tuohuang.exe" `
  -FrozenPackageManifest "G:\NoMadCity\TestResults\<run-tag>\frozen-player.json" `
  -RuleMode entrepreneur `
  -CampaignExpansions "enterprise,infected" `
  -FixtureIsolation `
  -NetworkObservation
```
常用专项开关：
- `-FixtureResumeMetadata <meta.json>`：基于原档的四端联机续局（需先用 `prepare_network_short_resume_fixture.py` 生成元数据）。
- `-ManualReconnectRole client2`：测试指定客户端主动断连与恢复。
- `-CrossNavigationAudit`：互查页面验收。
- `-FixtureDiyReleaseManifests @(...) -FixtureDiyTool <DiyPackTool.dll>`：隔离安装并验证 DIY 包。

跑完后按场景运行对应只读审计脚本：
- 从头开局四端一致性汇总：`python -X utf8 tools/tests/Summarize-NetworkUiFullGame.py <EvidenceRoot>\四端正常联机`
- 原档续局审计：`python -X utf8 tools/tests/audit_diy_resume_run.py ...`
- 含竞争旧前缀拒绝的对局：`python -X utf8 tools/tests/audit_diy_competition_run.py ...`

### 4.4 规则级无 UI 批测与跨端实机探针

- **EditMode 无 UI 热座批测**：先运行 `Run-HotseatWholeGameValidation.ps1 -PrepareOnly`，核验稳定点后再传 `-StableInputManifest` 正式执行；**结果只作规则/覆盖证据，不计 UI 验收**。
- **Steam + EOS 双 PC / 鸿蒙平板**：使用 `NetworkDesktopProbe`（`--yc-network-desktop-probe=<dir>`）或 `EosAcceptanceRun`（`--yc-eos-acceptance=<32位GUID>` + `--yc-eos` / `--yc-eos-force-relay`），平板端用 `tools/packaging/build_android_test.ps1` 构建专用探针包；**统一使用房间号入房，真机长测前解锁桌面/Steam、开 HDC 调试并防休眠**。

更多完整参数、审计脚本清单与输出文件说明见 [CLI 参数与审计脚本速查](./references/cli-flags-and-audits.md)。

---

## 5. 结果判定、中断标准与收尾纪律

1. **通过判定（可见整局）**：
   - 进程自然退出码 `0`（非强杀、非超时截断）；
   - `验证结果.json` 中 `Passed == true`、`FullGameCompleted == true`、`NaturalExitRequested == true`、`DeferredContentDifferences == 0`（若有非阻塞差异须逐条核查原因，不得修改期望洗白）；
   - 联机整局还须通过 `Summarize-NetworkUiFullGame.py`（或对应续局/竞争审计）确认四端状态与回执一致。
2. **中断标准（遵守 2026-10-25 用户规定）**：
   - 内容/候选/文案/收益/页面与夹具预期不符但游戏仍可合法推进时，依托 `--yc-ui-defer-content-differences=true` 记录首次现场并**继续跑完本局**，留到局末一并处理。
   - 出现真实崩溃、多端不同步、必答请求或操作权限丢失、无合法下一步等真实阻塞时，保留 `首失败.json` 与截图现场并立即中断受影响部分。
   - 忽略 Windows 防火墙弹窗不将其视为阻塞。
3. **夹具缺口处理**：
   - 若仓内夹具暂不支持某个新模式、新页面或新交互，**不得退回 `computer-use` 或临时注入状态**；向用户说明缺口并申请授权补齐夹具后再测。
4. **收尾与防爆盘**：
   - 确认所有本轮启动的 `tuohuang.exe` 与辅助观察进程均已退出。
   - 整局日志、截图与构建快照体积增长极快，阶段验收结束后按授权及时清理项目内临时目录（`TestResults/`、`Builds/`、`Logs/`），绝不提交至 Git。
