# AI Track B v4 多峰寻优与硬 Bug 修复分析报告

> 日期：2026-12-07  
> 对应基准提交：`0da3941c`（4 处硬 Bug 修复）→ 本次 Track B v4 优胜参数回填  
> 运行环境：`devServer`（56 核 Linux 无头仿真器 `NoMadCity.AiSim`），全程中低负载礼貌弹性节流（`nice -n 12`、`--max-cores 18`、`--headroom 24`，峰值占用约 32%）  
> 随机种子策略：**400 局全流程每局独立抽取全局不重复真随机种子**，无固定种子复测，无基线同种子对照。  
> 第一层冻结约束：`Score = 12.0`、`PureOriginium = 12.0`、`Gold=1 / Ori=3 / Shard=3 / Iron=4` 及全部敲定效果参考值锁定不变。

---

## 一、本轮定位并修复的 4 个核心估值硬 Bug

在 Track B v3 后对 `standard` / `entrepreneur` 低建房崩盘局进行逐局 `audit-actions` 实盘诊断，定位并修复了 4 处跨模式通用硬 Bug（均不含单卡特判、100% 兼容 DIY）：

1. **城市样式一步推演漏认万能色（`rainbow`）与已宣告槽位复用**（`OneStepCityStyleEvaluator.cs`）
   - 官方内容中不仅感染者扩「临时聚居点」为 `rainbow`，**开局核心指挥塔（`setup_core_command_tower`）与企业办事处（`enterprise_office`）等也全为 `rainbow`**。此前 `ComputePatternFit` 漏判 `rainbow`，导致 AI 中途建房不知道贴着中塔/办事处拼样式，且按历史槽位号而非卡牌实例 ID + 旋转态过滤已宣告设施，导致临时聚居点回盒腾空槽与马丁叠放顶层设施被误判不可用。
   - 修复：补齐与官方 `CityStylePatternMatcher.MatchesFacilityColors` 完全一致的多色分隔与 `rainbow` 匹配，并改按 `DeclaredCityStyles.UsedFacilityIds` + `orientation == 90` 识别已宣告实例。
2. **「合计 N 个资源」吞掉同句固定费用 + `AbilityActions` 缺少支付能力校验**（`BotCandidateAdapter.cs`）
   - 诊断发现 `standard` 崩盘局（`seed=98392795`）中「复合动力系统（`composite_power_system`）」单局被空点 **74 次**（估值虚高到 `+26.34`）。原因是 `CombinedBasicCostRegex` 匹配「合计 3 个源岩/异铁」后直接 `continue` 吞掉了前面的 `1 源石`，且特殊/快速能力未校验 `CanAffordDelta`，买不起时每回合硬撞 6 次循环上限，买得起时烧光一整座设施的资源去换移动。
   - 修复：剥离「合计…」片段后先扣同句显式固定费用，再按玩家剩余持有量灵活分摊合计费用；并对所有已解析但 `!CanAffordDelta` 的 `AbilityActions` 施加 `-60.0` 惩罚。
3. **「移动城市所在资源点放置 N 个影响力」未查城下真实空位数**（`BotCandidateAdapter.cs`）
   - 诊断发现 `standard` 崩盘局（`seed=12332316`）中「拓荒者据点（`pioneer_outpost`）」单局被触发 **16 次**（估值 `+24.29`），把 64 次主行动挤得只剩 18 次建房。原因是城下仅剩 0–1 空位时仍按满放 2 枚估算。
   - 修复：直接查 `mapQuery.Map.Locations` 对应格 `InfluenceSlotCount` 与当前已占影响力数，将实际可放数截断至 `min(N, emptyAtCity, influenceSupply)`。
4. **干员特派选牌把归一化时间因子误当剩余使用次数，导致 84% 误弃**（`StrategicContextService.cs`、`BotCandidateAdapter.cs`）
   - 诊断发现 3 局 `standard` 中 19 次 `operator.dispatch.choose` 被放弃 16 次（84%）。原因是把 `~1.0` 量级的时间衰减系数当成了出场次数，导致 R1–R4 强干员净增 `+6~9` 稳定输给放弃拿 `+1 分（12.0）`。
   - 修复：新增 `GetOperatorDispatchExpectedUses(round, phase, deckCount)`（R1 约 `3.9` 次平滑递减至 R7 `1.2` 次、R8 盖牌前 `0.70` / 行动期 `0.05`），实现前中期积极拿强干员、中后期与平庸牌果断拿 `+1 分`。

---

## 二、Track B v4 2.4 小时多峰寻优总览（400 局独立随机种子）

- **阶段 1（全局探索，112 局）**：8 组跨盆地原型（含 `0da3941c` 锚点 `proto_v3_anchor`）+ 6 组 Maximin LHS，每候选 4 模式 × 2 局；
- **阶段 2（多山头精评，64 局）**：按归一化距离去重选出 4 个不同盆地（`proto_v3_anchor`、`proto_builder_economy`、`proto_proven_A_equiv`、`proto_monotone_rebalanced`），每候选 4 模式 × 4 局；
- **阶段 3（3 岛 DE 演化 + 高斯精修，192 局）**：4 轮 × 3 岛 × 16 局，强制 `gold_r8 <= -0.20`、`shard_r8 <= -0.10`、`iron_r8 <= 0.05` 杜绝终局囤积与 Quiz 漂移；
- **阶段 4（门禁 + 32 局独立随机盲测）**：优胜候选 `r1_isl2_proto_prov_mut` 通过 **`32/32` Quiz**，并在 32 局全新随机种子盲测中取得 **`33.92` 四模式宏均分 / `41.09` 胜者均分**（较训练期 `33.81` 反而高出 `+0.11`，无过拟合）。

### 历史版本跨模式演进对照（全部为独立随机盲测）

| 阶段 / 版本 | `core` | `enterprise` | `standard` | `entrepreneur` | **4 模式宏均分** | **胜者均分** | 较旧基线 `be97` |
|---|---:|---:|---:|---:|---:|---:|---:|
| 旧基线 `be97` | 30.88 | 33.44 | 30.19 | 30.86 | **31.34** | — | — |
| Track B v3（未修 `rainbow`/3 Bug） | 30.69 | 34.38 | 33.31 | 32.46 | **32.71** | 38.57 | `+1.37` |
| `0da3941c` 前置验证（仅修 `rainbow`+临时聚居点） | 31.00 | 36.19 | 31.50 | 33.25 | **32.98** | 39.44 | `+1.64` |
| **Track B v4 优胜（`r1_isl2_proto_prov_mut`，修 3 硬 Bug 后）** | **31.09** | **35.22** | **32.94** | **36.43** | **33.92** | **41.09** | **`+2.58`** |

### Stage 4 独立盲测 4 模式详细盘面指标（31/32 完成，唯一失败为已知偶发内核 `operation_window_state_invalid`）

| 模式 | 完成 | 席位均分（SD） | 胜者均分 | 场均建房 | 场均样式 | 场均至纯 | 终局余金 | 设施分 + 样式分 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `core` | 8/8 | **31.09** (`1.43`) | 36.75 | **10.84** | **4.75** | 4.84 | 8.59 | **15.81** (`6.19 + 9.62`) |
| `enterprise` | 8/8 | **35.22** (`3.26`) | 39.88 | **9.62** | **3.59** | 5.25 | 6.72 | **13.59** (`5.81 + 7.78`) |
| `standard` | 8/8 | **32.94** (`3.55`) | 38.75 | **8.00** | **2.56** | 5.53 | 8.53 | **10.72** (`5.06 + 5.66`) |
| `entrepreneur` | 7/8 | **36.43** (`3.77`) | **49.00** | **8.36** | **2.89** | **8.07** | 9.54 | **10.50** (`3.86 + 6.64`) |

---

## 三、关键规律与参数收敛分析

1. **优胜山头 `r1_isl2_proto_prov_mut` 为什么全面爆发？**
   - **保留了高建房底层姿态**：`rz_build_prog = 13.67`、`cp_style_gap = 1.89`、`rz_move_base = 2.00`、`opp_harm = 0.37`、`region_safe = 3.70`，`entrepreneur` 场均建房直接从 `6.28 → 8.36`（`+2.08` 座设施！），`core` 场均建房高达 `10.84`、样式 `4.75` 且方差压到仅 `1.43`。
   - **融合了更均衡的 5 条资源转化曲线**：
     - `PureOriginium`：`+0.920 → +0.500 → +0.250`（前中期强采矿激励，直接把 `entrepreneur` 场均至纯推到 `8.07`、`standard` 推到 `5.53`）；
     - `GoldVoucher`：`+0.250 → +0.600 → -0.250`（中期保流动性、R7–R8 平滑转负彻底杜绝屯金并稳过 `KP-01`）；
     - `Originium`：`+0.046 → -0.300 → -0.540`（前期不贱卖、后期积极建房消化）；
     - `OriginiumShard`：`+0.150 → +0.410 → -0.100`；`Iron`：`-0.200 → -0.100 → +0.050`。
   - **回调了过激的 AR1 留牌与 Camp 特殊行动倍率**：`ar1_hold_scale` 从 `1.15 → 0.60`、`cp_special_scale` 从 `1.27 → 1.2065`、`rz_style_gap` 从 `1.12 → 0.9724`，避免了过度憋牌与特殊行动抢占建房节奏。
2. **回填与 Quiz 全量验证**
   - 已将 `r1_isl2_proto_prov_mut` 回填至 `ValueProfileFactory.cs` 与 `TacticalDecisionService.cs`（第一层静态价格与效果基准值零改动），验证 `0 Error(s)`、`check-content` `14/14`、以及 `hard_auto` / `hard_redzone` / `hard_camp` 全部 **`32/32`** 通过。

---

## 四、夜间训练规划（中低负载、`max_cores = 16`、`headroom = 26`）

本次日间训练暴露出两个极具潜力的夜间深挖方向：
1. **阶段 A（四模式大样本深度多峰精修）**：以当前 `33.92`（`r1_isl2_proto_prov_mut`）和 `r4_isl1_proto_v3_a_mut`（`33.41`）、`r4_isl2_proto_prov_de`（`33.69`，`entrepreneur = 38.0`）为多岛种子，叠加新一轮大空间 LHS 探索，将精评与演化样本量提升至 `s2=5（20 局）`、`s3=6（24 局）× 6 轮`、`blind=12（48 局独立盲测）`，压低随机方差并冲击 `34.5+` 统一强峰；
2. **阶段 B（感染者扩 / 企业家专项参数探测）**：从阶段 A 统一强峰出发，分别单独针对 `standard`（感染者扩）与 `entrepreneur`（企业家）各跑一轮独立随机种子专项寻优，量化对比「统一参数 vs 分环境第三层/曲线叠加层」的真实边际增益（重点观察 `standard` 场均样式能否从 `2.56` 进一步推高至 `3.3+`）。
