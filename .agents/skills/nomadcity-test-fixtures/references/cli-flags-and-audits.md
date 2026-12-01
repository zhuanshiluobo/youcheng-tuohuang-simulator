# 仓内测试夹具 CLI 参数与审计脚本速查

本参考配合 [SKILL.md](../SKILL.md) 按需查阅，整理自 `Assets/YC/Presentation/Validation/`、`Assets/YC/Presentation/PlayerJourney/` 与 `tools/tests/` 当前源码。

---

## 1. `HotseatUiValidationDriver` 核心命令行参数

生效条件：`#if UNITY_EDITOR || DEVELOPMENT_BUILD`，仅在传入 `--yc-hotseat-ui-validation-output=` 时激活，默认无参启动不挂载。

### 基础启动与模式
| 参数 | 说明 |
| --- | --- |
| `--yc-hotseat-ui-validation-output=<绝对空目录>` | 必填，输出 `运行身份.json`、`验证结果.json`、截图及首次失败现场 |
| `--yc-hotseat-ui-validation-case=<case>` | 常用整局值：`full-game`（热座整局）、`network-full-game`（四端联机整局）；另有 `normal-flow`、`resource-sales`、`save-resume`、`save-resume-continue` |
| `--yc-ui-rule-mode=<modeId>` | 规则模式：`standard`、`entrepreneur` 或 DIY 模式 ID（DIY 模式必须配 `--yc-test-content-root`） |
| `--yc-hotseat-player-count=<2\|3\|4>` | 热座/联机玩家数 |
| `--yc-campaign-expansions=<list>` | 启用扩展列表，如 `enterprise,infected`、`enterprise` 或空字符串（仅基础版） |
| `--yc-ui-campaign-path=<json路径>` | 多局累积覆盖进度文件 |
| `--yc-campaign-requested-priorities=<keys>` | 指定本局优先尝试覆盖的目标键（分号分隔） |
| `--yc-ui-defer-content-differences=true` | 遵循 2026-10-25 中断标准：非阻塞差异记录首次现场并继续跑完本局 |
| `--yc-amiya-original-viewer=true` | 保持阿米娅原始查看器路径 |
| `--yc-validation-frame-rate=<fps>` | 限制验收进程帧率（如 `30`），减轻同机四开渲染争抢，不改规则或时间尺度 |

### 隔离与本地续局
| 参数 | 说明 |
| --- | --- |
| `--yc-performance-save-root=<隔离目录>` | 重定向存读档根目录，隔离用户 `AppData\...\MatchSaves` |
| `--yc-test-content-root=<隔离目录>` | 隔离 DIY 用户内容目录 |
| `--yc-local-resume-game-id=<id>` | 指定本地续局原档 `GameId`（仅允许配合 `full-game`） |
| `--yc-local-resume-slot=<auto-1\|...>` | 续局存档槽位名 |
| `--yc-local-resume-rule-mode=<mode>` | 校验续局模式一致 |
| `--yc-local-resume-player-count=<n>` | 校验续局人数一致 |
| `--yc-local-resume-content-hash=<sha256>` | 校验内容包哈希一致 |
| `--yc-local-resume-revision=<int>` | 校验续局快照 `StateRevision` |
| `--yc-local-resume-source-mvid=<guid>` | 校验源程序集版本身份 |

### 四端本地联机（Mirror + Telepathy）
| 参数 | 说明 |
| --- | --- |
| `--yc-local-multiplayer-test` | 启用本地 Mirror/Telepathy 联机测试模式 |
| `--yc-local-player-name=<name>` | 本地联机玩家名 |
| `--yc-network-ui-root=<共享协调目录>` | 四端共享房间号与阶段协调目录 |
| `--yc-network-ui-role=<host\|client2\|client3\|client4>` | 当前实例联机角色 |
| `--yc-test-operator-id=<32位hex>` | 隔离模式下的确定性操作者身份（续局复用） |
| `--yc-network-observation` + `--yc-network-observation-output=<jsonl>` | 记录联机分段耗时与网络同步观测 |
| `--yc-network-stop-after-round=<2\|3>` | 短跑验证指定回合后停局 |
| `--yc-network-manual-reconnect-role=<client2\|3\|4>` | 触发指定客户端主动断连重连回归 |
| `--yc-cross-navigation-audit=true` | 启用联机互查页面验收 |
| `--yc-network-resume-game-id=<id>` + `--yc-network-resume-play-policy=<json>` | 联机原档续局与续局行动策略 |

### 性能与内存剖析
| 参数 | 说明 |
| --- | --- |
| `--yc-full-game-performance=true` | 开启整局性能逐步采样（供 `run_hotseat_performance.py`） |
| `--yc-interaction-latency` | 记录交互延迟链路 |
| `--yc-memory-attribution` | 开启内存归因采样 |
| `--yc-network-owner-timing` / `--yc-network-owner-memory` | 记录联机拥有者侧耗时与内存 |

---

## 2. 跨端实机探针参数（Steam + EOS / 鸿蒙平板）

| 参数 / 宏 | 位置 | 说明 |
| --- | --- | --- |
| `--yc-network-desktop-probe=<已建目录>` | `NetworkDesktopProbe.cs` | 通过 `request.json` 驱动可见窗口点击、拖拽与 `capture` 抓屏 |
| `YC_EOS_ACCEPTANCE` + `--yc-eos-acceptance=<32位GUID>` | `EosAcceptanceRun.cs` | EOS 实机验收运行根（`%LOCALAPPDATA%\NoMadCity\EosLab\ReleaseChecks\<id>`） |
| `--yc-eos` / `--yc-eos-force-relay` / `--yc-test-eos-direct` | `OnlineRoomServiceProvider.cs` / `EosMirrorTransport.Connections.cs` | 切换 EOS 后端、强制中继或直连对照 |
| `UNITY_ANDROID && YC_CROSSPLAY_TABLET` | `TabletProbeLink.cs` | 专用平板测试包 TCP 文件桥，转发 `request.json`/`ack-<seq>.json`、`trace.jsonl`、`route.log` 及 `lab-route-*`/`lab-timing-*`/`lab-memory-*` 开关 |

---

## 3. 配套准备、汇总与审计脚本

| 脚本 | 用途 |
| --- | --- |
| `tools/tests/freeze_diy_player.py` | 为构建目录生成 SHA-256 冻结清单（防运行期文件漂移） |
| `tools/tests/Summarize-NetworkUiFullGame.py` | 审计从头开局的四端联机一致性、恢复边界与原回执 |
| `tools/tests/audit_diy_resume_run.py` | 审计原档续局（确认原前缀与续局边界） |
| `tools/tests/audit_diy_competition_run.py` | 审计包含竞争下旧前缀拒绝的联机对局 |
| `tools/tests/audit_diy_network_exit.py` / `audit_diy_cleanup_run.py` | 审计联机退出与收尾阶段覆盖 |
| `tools/tests/audit_diy_local_pending_resume.py` | 审计本地自然事件待答原档续局 |
| `tools/tests/prepare_network_short_resume_fixture.py` / `prepare_diy_resume_fixture.py` | 从自然对局原档生成续局元数据与策略文件 |
| `tools/tests/summarize_hotseat_performance.py` / `report_hotseat_p95_target.py` / `attribute_hotseat_performance.py` | 汇总热座整局耗时、P95 达标判定与本体/夹具归因 |
| `tools/validation/Test-ProductionGameRouteEvidence.ps1` / `Update-ProductionGameCoveragePriorities.ps1` | 审计无 UI 冻结路线证据并滚动计算下一局覆盖优先级 |

---

## 4. 关键输出原件速查

- **本地可见整局（`game/` 下）**：`运行身份.json`、`验证结果.json`、`Player.log`、`首失败.json`（失败时）、`运行错误首次原件.json`（发生非阻塞错误时）、截图 `.png`。
- **本地隔离脚本根目录**：`启动记录.json`、`事件待答原档观察.json`、`事件待答原档.json`、`实际退出记录.json`。
- **四端联机目录（`四端正常联机/<role>/`）**：各自独立的 `Player.log`、`验证结果.json`、`coverage.json`、`网络分段观测.jsonl`（若开启）、`联机终局原回执清单.json`。
- **热座性能目录（`Logs/HotseatPerf-.../<TAG>/`）**：`build-inputs.json`、`build-result.json`、`process.json`、`os-memory.jsonl`、`exit.json`、`game/`。
