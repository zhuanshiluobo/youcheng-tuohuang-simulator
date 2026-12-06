# 基础数值标定与 DIY 数值参考方案

> **适用范围**：游城拓荒（`NoMadCity`）分层人机决策引擎（`YC.AI`）、离线无头仿真器（`NoMadCity.AiSim`）及玩家 DIY 内容平衡参考。本文档确立“**先用方式 B（分回合边际 VP 探针）标定客观基准标尺，再用方式 A（按对局烈度开放基础数值表自对弈校准）动态调优**”的闭环实施规范，在不破坏既有 130 轮双路线成果与实体规则口径的前提下，产出可用于 DIY 卡牌/设施/企业家数值设计的可靠参考基准。

---

## 一、定位、核心原则与硬边界

### 1.1 为什么采用“B 定标尺 + A 按烈度调整”
当前训练器（`tools/ai/tune_ai_params.py`）与无头配置加载器（`tools/ai/NoMadCity.AiSim/Program.cs`）已覆盖回合用途曲线 `RoundConversionCurves` 及 12 项空间/区控/基建系数，但公共基础层 `ReferencePrices` 与 `EffectReferenceValues` 仍固定为人工经验默认值。若直接放开基础表自由搜索，偏差会被外围势能项或用途曲线吸收，导致数值失去可解释性；反之，若永久锁死基础表，又无法为不同模式、不同对局烈度下的 DIY 创作提供准确的单卡预算依据。

因此采用两阶段分工：
1. **阶段一（方式 B：`calibrate-diy` 分回合边际 VP 探针）**：依托已有高强度、双路线共存的实战 AI 环境，直接通过受控微扰测量“在 R1 / R3 / R5 / R7 额外获得某项资源或原子效果，最终真实能多拿多少终局分（VP）”，形成不依赖启发式假设的**客观标尺**。
2. **阶段二（方式 A：`--stage base_values` 按对局烈度自对弈校准）**：在锁定计价锚与去共线性约束后，将方式 B 的标定结果作为先验中心与合理搜索区间，按具体对局烈度（人数、扩展池、路线配比、对手对抗强度）放开 `ReferencePrices`、`EffectReferenceValues` 与 `SpecialMarkerValues` 参与自对弈调参，最后再回到方式 B 做双向收敛校验。

### 1.2 核心语义：局内估值总和不需要、也不应该等于终局分数
本体系**不要求**一局内所有步骤的模型估值累加和等于该局终局真实得分，原因如下：
1. **边际流量 vs 终局存量**：前期获得的资源会被反复投入设施建造、样式凑图与后续采集产能转化，并非一次性线性加到终局总分。
2. **势能引导项不兑现为真实分数**：向红区靠拢（`RedZoneApproachPotential`）、样式缺口收窄（`CityStyleGapScale`）、关系倾向加减项（`f(R)`）均属于局内决策引导势能（Potential Shaping），终局时不直接转化为 VP。
3. **多人博弈的相互抵消**：同一回合内的占点与拔点、过路费收支在多人间相互对冲，双方单步评估均为正收益操作但终局总分不会同幅度累加。
4. **终局向下取整与金券归零**：终局计分严格执行 `PureOriginium + ⌊Iron/6⌋ + ⌊OriginiumShard/8⌋ + ⌊Originium/9⌋`，零头舍去且 `GoldVoucher` 仅作平局决胜，局内流通价值自然高于终局残值。

DIY 设计与模型校准真正需要对齐的是**锚定 `Score = 15.0` 下的单步边际 VP 等价尺度**：
- 约定 **`1 终局分（VP）= 15.0 标准单位`**（与实体规则 `PureOriginium = 1 VP = 15.0` 及 `ValueProfileFactory` 口径一致）；
- 某项资源或原子效果的校准值为 $V$ 标准单位，其明确含义是：**在对应对局烈度与回合阶段下，玩家额外获得 1 单位该资源/效果，平均可带来约 $V / 15$ 终局分的期望提升（或等价于节省 $V$ 单位其他预算）。**

### 1.3 架构与规则红线
- **绝不修改 `YC.Domain` 游戏规则**：探针与校准不得为配合测量去更改规则校验、计分公式或放行非法状态；原子效果探针必须通过 `GameSession` / `EffectTreeExecutor` 正式效果链完成结算。
- **不污染 `YC.AI` 运行时无克隆契约**：中局状态检查点保存与分叉（Branch-from-Midgame）仅限离线无头工具 `NoMadCity.AiSim` 的 `calibrate-diy` 探针子命令使用；正式对局决策路径（`TacticalDecisionService` / `SpatialValuationService` / `OneStepCityStyleEvaluator`）严禁引入完整状态克隆与树搜索。
- **遵循唯一事实源**：基础规则与终局计分公式严格以 `YC.Domain.Scoring.FinalScoringService` 与实体规则书为准。

---

## 二、既有 130 轮双路线训练成果的封存与复用

服务器已经完成的 130 轮 `redzone` / `camp` 双路线训练成果**不应丢弃或回滚**，而是作为后续标定与校准的高质量实战底座，按以下规范固化复用：

1. **封存为只读强基线档案**（拟新增目录 `tools/ai/benchmarks/baselines/`）：
   - 将当前已固化的两套最优参数导出并版本化归档（例如 `redzone_baseline_v2.json`、`camp_baseline_v2.json`，参数本体对应 `ValueProfileFactory.CreateRedZoneRouteProfile` 与 `CreateCampRouteProfile` 的当前产出）。
   - 该目录仅作只读基线对比、探针背景对局与回归验收使用，不被后续调参脚本就地覆写。
2. **在阶段一（方式 B）中的复用**：
   - 测量任何资产/效果值多少 VP 必须在接近真实强度的对局环境下进行（弱 AI 无法将前期铁/碎/金券兑现为后期得分）。
   - 直接用封存的 `redzone` 与 `camp` 按真实席位比例（4 人局按 3:1 或 4:0）担任场上全部 AI，使方式 B 在零重训的前提下即可立即采样出真实可靠的边际 VP 表，并可分别输出 `redzone` 视角与 `camp` 视角的分路线参考价。
3. **在阶段二（方式 A）中的复用**：
   - **作为热启动初始外围配置与固定强对手池**：训练阶段让候选基础表在多烈度池中直接与封存的 `redzone`/`camp` 强基线同桌对抗；
   - **价值回流原则**：开放基础表后适当收紧纯经验性补差项，使原先被外围参数“代偿”的价值回流至 `ReferencePrices` 与 `EffectReferenceValues`，再固定新基础表做短轮路线微调，从而兼顾对局胜率/得分与数值可解释性。

---

## 三、阶段一（方式 B）：分回合边际 VP 探针标定（`calibrate-diy`）

### 3.1 核心难点与“不足 1 VP”微扰的 4 项解决方案

在桌面规则下，终局 VP 为整数，而诸如 `+1 金券`（约 `0.05 ~ 0.08 VP`）或 `+1 原石`（约 `0.15 ~ 0.22 VP`）的单次微扰在单局中大多呈现 $\Delta\text{VP} = 0$，少数跨过设施/样式/取整门槛的局才跳变 $+1$ 或 $+2$。直接测单次 `+1` 会因信噪比过低而需要极高局数。本方案采用以下 4 项机制联合解决：

#### 1）同随机数流（CRN）多局配对期望
- 任意样本在完全相同的 `ExplicitSeed`、`GameId`、发牌序列、首家顺位及全员 BOT 种子下成对运行，统计配对均值 $\mathbb{E}[\Delta\text{VP}]$。
- 期望值为天然连续实数（如 80% 为 0、18% 为 +1、2% 为 +2 时，配对期望为 `0.22 VP = 3.30` 标准单位），并同步计算配对差的 95% 置信区间：
  $$\text{CI}_{95} = \pm 1.96 \cdot \frac{s_{\Delta}}{\sqrt{N}}$$

#### 2）“约 0.5 ~ 1.0 VP 小包裹”批量探针 + 线性区校验 + 对称中心差分
- 不直接测量远小于 `0.3 VP` 的单单位资源，而是注入接近半个到 1 个 VP 的小批量 $k$，再除以 $k$ 还原单位价值：
  - `GoldVoucher`：优先测 $k \in \{6, 10\}$；
  - `Originium` / `OriginiumShard` / `Iron`：优先测 $k \in \{3, 4\}$（若需要细究取整阶跃则补测 $k=2$）；
  - `PureOriginium`（自检锚）与原子效果（`PlaceInfluence`、`RemoveInfluence`、`EnterpriseUpgrade`、`CoverCharacter`、`MainAction`、`CityMove`）：单次本身位于 `0.6 ~ 1.7 VP` 区间，直接测 $k = 1$。
- **两档线性校验（Linearity Check）**：对每类资产抽检 $k$ 与 $2k$（或对称 $k$ 与 $-k$），验证 $\frac{\Delta\text{VP}(2k)}{2k} \approx \frac{\Delta\text{VP}(k)}{k}$，防止单包过大造成边际递减失真。
- **对称中心差分（在储备允许且不触发负值非法的回合）**：
  $$\widehat{v}_{\text{center}}(k) = \frac{\text{VP}(+k) - \text{VP}(-k)}{2k}$$
  用于消除单一方向跨越离散门槛带来的单边偏差（对会触及 `0` 下限的负向扣减样本予以合法性跳过并在报告中标注样本数）。

#### 3）双轨输出：真实整数分差 $\Delta\text{VP}_{\text{exact}}$ 与连续残值分差 $\Delta\text{VP}_{\text{cont}}$
根据 `FinalScoringService` 正式计分公式，终局取整规则会导致余数临界锯齿方差。探针报告强制**同时输出两套指标**：
1. **真实规则整数分（$\text{VP}_{\text{exact}}$）**：
   $$\text{VP}_{\text{exact}} = \text{Score} + \text{PureOriginium} + \left\lfloor\frac{\text{Iron}}{6}\right\rfloor + \left\lfloor\frac{\text{OriginiumShard}}{8}\right\rfloor + \left\lfloor\frac{\text{Originium}}{9}\right\rfloor$$
   代表严格符合实体规则书的真实收益，不改变游戏行为。
2. **连续残值终局分（$\text{VP}_{\text{cont}}$）**：
   $$\text{VP}_{\text{cont}} = \text{Score} + \text{PureOriginium} + \frac{\text{Iron}}{6.0} + \frac{\text{OriginiumShard}}{8.0} + \frac{\text{Originium}}{9.0}$$
   仅作为**离线统计降方差指标**（去除第 8 回合最后一步 `floor` 阶跃锯齿），在大样本下两者均值一致而 $\text{VP}_{\text{cont}}$ 方差显著更低。仅在需要区分“真取整临界价值”（例如 R7/R8 铁/碎/土是否真能凑整）时以 $\text{VP}_{\text{exact}}$ 为准。

#### 4）同盘中局分叉（Branch-from-Midgame）
- 测量第 $r$ 回合（基准采点为 `R1`、`R3`、`R5`、`R7` 的 `ActionRound1` 首轮玩家操作前）的边际价值时，不再从第 1 回合各自重跑整局：
  1. 原局先正常跑到目标检查点（第 $r$ 回合），导出一次完整确定性存档/运行时快照（复用 `MatchReplayCommandLog` / `CaptureStableSavePoint` 与 `GameStateCloneService`）；
  2. 在检查点位置分叉出对照分支（$k=0$）与微扰分支（对目标席位施加微扰）；
  3. 两分支使用各自独立隔离的随机数副本继续跑完至第 8 回合终局。
- 这样注入之前的全部方差严格为 0，单次样本计算量缩减约 40%～70%。

### 3.2 探针清单与正式注入机制

所有探针均按**合法规则语义**在检查点向目标席位施加单次可控变化（拟在 `NoMadCity.AiSim` 新增 `calibrate-diy` 子命令实现，绝不进入游戏运行时代码）：

| 探针类别 | 探针 ID | 建议注入量 $k$ | 结算与合法性规则要求 |
| :--- | :--- | :---: | :--- |
| **自检锚点** | `anchor.pure_originium` | `+1` | 直接增加 1 至纯源石；理论标尺恒贴近 **`+1.0 VP`（`15.0` 单位）** |
| **基础资源** | `res.gold_voucher` | `+6` / `+10` | 通过 `Effect.GainResource`（或正式资源增量）发放到目标席位 |
| **基础资源** | `res.originium` | `+3` / `+4` | 同上 |
| **基础资源** | `res.originium_shard` | `+3` / `+4` | 同上 |
| **基础资源** | `res.iron` | `+3` / `+4` | 同上 |
| **原子效果** | `eff.place_influence` | `+1` | 通过正式放置影响力效果链向当前合法空位放 1 枚（或给予 1 次免支付放置机会，空位耗尽记为饱和） |
| **原子效果** | `eff.remove_influence` | `+1` | 通过正式移除影响力效果链触发由玩家自选的移除 1 枚 |
| **原子效果** | `eff.replace_influence` | `+1` | 通过正式替换效果执行（不得拆成先移除再放置） |
| **原子效果** | `eff.move_influence` | `+1` | 合法调动已有 1 枚影响力 |
| **原子效果** | `eff.enterprise_upgrade` | `+1` | 触发 1 次合法企业升级 |
| **原子效果** | `eff.main_action` | `+1` | 在当轮为目标席位追加 1 次正式主要行动预算 |
| **原子效果** | `eff.cover_character` | `+1` | 仅当手牌有可盖角色时，通过正式盖牌效果执行并记录触发先决条件覆盖率 |
| **原子效果** | `eff.build_discount` | `+4` / `+6` 金券等价 | 在建设支付阶段提供通用建设费减免（仅于当轮建设发生时兑现） |

> **关键设计约束**：带有先决条件的效果探针（如“盖牌”“企业升级”“放置影响力”）在部分中后期局可能因手牌为空或无合法位置而空集失效，报告必须同时统计 **有效触发率（ValidTriggerRate）**，并同时输出**“按全部局均摊的期望价值”**与**“按实际可触发局的条件边际价值”**两栏，避免 DIY 设计者把条件受限动作的上限误当无条件收益。

### 3.3 标定维度与输出报告

`calibrate-diy` 支持按以下维度切片采样与聚合：
- **模式与扩展切片**：`core`、`enterprise`、`standard`（企业+感染者）、`entrepreneur`（企业家模式）；
- **路线切片**：全员 `redzone` 视图、`camp` 视角、`3:1` 混合实战视图；
- **席位轮换**：每个种子建议至少做 2～4 席全轮换（尤其首家/末家席位），抑制先后手偏差。

输出两份产物（落盘于 `Artifacts/ai-eval/diy-calibration/`）：
1. **`calibration_report.json`**：机器可读完整原始统计（各模式 × 各回合 × 各探针的 `N`、`ValidTriggerRate`、`DeltaVpExactMean`、`DeltaVpExactCi95`、`DeltaVpContMean`、`DeltaVpContCi95`、标准单位 `UnitValue = 15 * Mean`、以及 $k$ vs $2k$ 线性比）。
2. **`diy_value_reference.md`**：自动生成的简体中文《DIY 卡牌与机制数值参考表》，直接按“前期 R1–R2 / 中期 R3–R5 / 后期 R6–R8 / 全程均价”给出每种资源和效果的标准单位价与 VP 换算建议、推荐牌面费用区间与高风险膨胀提示。

---

## 四、阶段二（方式 A）：按对局烈度开放基础数值表自对弈校准

当需要针对**特定对局烈度**优化 AI 自身实力并观测基础价在不同竞争格局下的平衡点时，进入阶段二（方式 A）。

### 4.1 “对局烈度（Match Intensity）”定义与分级配置
对局烈度由游戏配置与场上博弈特征共同决定，预设 4 类典型烈度模板，训练时可通过 `--intensity` 或 `--baseline` / `--route-mix` 指定：

| 烈度档位 / 场景 | 典型特征 | 对基础数值的主要影响方向 |
| :--- | :--- | :--- |
| **`core_casual`（纯基础标准）** | 3–4 人纯基础包，无企业/感染者/企业家能力 | 节奏较缓，金券防卡手与常规建设/事件占主导，资源兑现周期长 |
| **`enterprise_mid`（标准 + 企业扩）** | 启用企业升级/特效/科室系统 | 企业升级（`enterprise.upgrade`）与特定矿产/金券流转显著抬升 |
| **`entrepreneur_high`（企业家高烈度）** | 4 人企业家全扩，`Hard` 档全开、含 `3:1` 红区/蹲坑混编 | 回合经济与分数扩张最快、红区收益权重提升、单行动机会成本显著抬高 |
| **`adversarial_vindictive`（强对抗高仇恨）** | 高频互拔影响力、含 `Vindictive` 风格对手 | 防御与移除/替换影响力（`influence.remove` / `replace`）、浅区控止损权重显著上升 |

### 4.2 开放 `ReferencePrices` 与 `EffectReferenceValues` 的防退化约束

为防止开放基础数值后出现数值整体漂移、尺度失真或被外围项吸收，阶段二强制执行以下 **5 条数学与工程约束**：

1. **锁死唯一计价基准锚**：
   - `ReferencePrices[Score] = 15.0` 与 `ReferencePrices[PureOriginium] = 15.0` 永远锁定不参与搜索（仅允许作为固定常锚）。
2. **彻底解除 `b` 与 `c[x, r]` 的共线性**：
   - 由于某资产在回合 $r$ 的有效单价为 $v[x, r] = b_x \cdot (1 + c[x, r])$：
   - **子阶段 A1（纯公共基础表校准）**：将 `RoundConversionCurves` 锁定为当前已校准曲线且施加**零均值中心化惩罚/重参数化**（或先归零 `c=0` 拟合静态基础表），确保调整 `ReferencePrices` 只改变资产之间的**相对价格比**，不能和曲线平移相互抵消；
   - **子阶段 A2（分回合用途与路线性格微调）**：固定 A1 收敛后的 `ReferencePrices` 与 `EffectReferenceValues`，再放开 `RoundConversionCurves` 及各路线专属空间系数做微调。
3. **以方式 B 标定结果为先验中心与合理护栏箱**：
   - 从方式 B（`calibration_report.json`）读取各资源/效果的实测全程均价 $\hat{b}_x^{\text{B}}$，将方式 A 中对应基础参数的搜索边界约束在 $[\max(0.5,\, 0.65 \hat{b}_x^{\text{B}}),\, 1.45 \hat{b}_x^{\text{B}}]$ 内（特殊机制参考如事件区间同步按实体规则合理范围限定），彻底杜绝自由度过高造成的极端畸形价格。
4. **外围找补项显式收敛**：
   - 在子阶段 A1 中，限制无物理语义的纯补差常数（如 `BuildFacilityBoardProgressBonus` 约束在较窄区间内或归并与 `facility.build` 参考值联动），避免 `facility.build` 的真实收益被外围补差项分流。
5. **双目标校验防止自刷退化**：
   - 在 `tune_ai_params.py` 中支持按烈度选择主目标：`self_score`（自身局均得分，适合开发强转化与红区节奏）或 `rank_margin`（四人名次分 + 净分差，尤其在 `adversarial_vindictive` 烈度下防止各自刷分忽视卡点），且报告同时记录两项指标及留出集对照表现。

### 4.3 拟扩展配置加载与命令行接口

- **`tools/ai/NoMadCity.AiSim/Program.cs`**（拟扩展 `CreatePolicy` 的 JSON 加载逻辑）：
  - 支持从 `--candidate-config` 的 `ValueProfile` 节点读取：
    - `ReferencePrices`（按 `AssetValueKind` 覆盖，校验 `Score == 15.0` 且全部 `>= 0`）；
    - `EffectReferenceValues`（按 `effectKey` 更新 `DefaultValue`，未列出项保持默认）；
    - `SpecialMarkerValues` 与 `CategoryFallbackPriors`（按 key 覆盖）。
  - 保留 `ValueProfileFactory.ValidateProfile` 运行前校验（`c >= -1`、非负价、必填锚点完整）。
- **`tools/ai/tune_ai_params.py`**（拟扩展参数）：
  - `--stage curves_spatial | base_values | joint`：分阶段控制调优参数集；
  - `--calibration <path/to/calibration_report.json>`：自动根据方式 B 实测数据生成基础表初值与合法区间；
  - `--intensity core_casual | enterprise_mid | entrepreneur_high | adversarial_vindictive`：一键切换对应模式、扩展、对手池与路线配比；
  - 输出的 `best_tuned_bundle.json` 可直接作为 `--candidate-config` 传入 `duel` / `gauntlet` 或后续新开局使用。

---

## 五、B ↔ A 双向收敛检验与 DIY 参考表发布规范

方式 B 与方式 A 构成一个可自我纠偏的闭环：

```text
  既定双路线强基线（130轮成果）
              │
              ▼  [阶段一：方式 B calibrate-diy]
  客观边际 VP 参考表（含 R1/R3/R5/R7 与 95% CI）
              │
              ▼  [先验锚点 + 合理边界]
  按指定对局烈度开放基础表自对弈校准（阶段二：方式 A）
              │
              ▼  [得到适配该烈度的强 AI + 新基础表]
  用新 AI 再跑一次方式 B 复测校验（验证收敛性）
```

发布一份正式可信的《DIY 数值参考表》需同时满足以下 4 条收敛门禁：
1. **锚点自洽门禁**：方式 B 探针中 `anchor.pure_originium`（`+1 至纯源石`）在 R1～R7 抽样均满足 $\Delta\text{VP}_{\text{cont}} \in [0.92, 1.08]$（即 `13.8 ~ 16.2` 标准单位），确认环境未出现严重卡死或规则异常吞收益。
2. **线性稳定性门禁**：核心资源（金券/原石/碎片/铁）两档包裹（$k$ vs $2k$）换算单位价值偏差一般不超过 20%（否则显式标明饱和阈值与边际递减区间）。
3. **B ↔ A 一致性与收敛门禁**：经过阶段二校准后的新 AI 再次运行阶段一复测，主要资源与效果的中盘均价变化收敛至 $\le 10\%$，且方式 A 自对弈基础价与方式 B 实测均价相对偏差可控。
4. **实力非退化门禁**：新基础表配合对应路线参数在独立留出种子集上的 `CompletionRate`、`AvgRankScore` 与 `CandidateAvgScore` 不低于封存的 130 轮强基线。

---

## 六、分步实施清单与后续验证要点

| 里程碑 | 实施内容 | 对应验证要点 |
| :--- | :--- | :--- |
| **M1：归档基线与增强配置加载** | 建立 `tools/ai/benchmarks/baselines/` 封存现有 `redzone`/`camp` 最优配置；扩展 `Program.cs` 支持 JSON 读取 `ReferencePrices`/`EffectReferenceValues`/`SpecialMarkerValues`/`CategoryFallbackPriors`。 | EditMode 与 `NoMadCity.AiSim` 测试加载自定义基础表后 `ValidateProfile` 校验严格生效；`verify-headless` 等价性不变。 |
| **M2：实现方式 B（`calibrate-diy` 探针）** | 在 `NoMadCity.AiSim` 实现中局检查点分叉、资源/效果正式探针注入、`ΔVP_exact` / `ΔVP_cont` 双统计及 `calibration_report.json` + `diy_value_reference.md` 导出。 | 跑通 `anchor.pure_originium` 锚点自检（贴近 `1.0 VP`）；核验对照与微扰分支共用同一检查点前置序列与零规则篡改；在 Linux 与 Windows 下可复现。 |
| **M3：产出首版基线 DIY 参考表** | 复用已封存的 130 轮双路线成果，在 `core` / `enterprise` / `entrepreneur` 下跑通 R1/R3/R5/R7 探针采样，生成首版带置信区间的 DIY 数值参考表。 | 输出完整覆盖金券/土/碎/铁及核心原子效果；高触发率与低触发率条目均有显式 `ValidTriggerRate` 区分。 |
| **M4：实现方式 A（按烈度自对弈校准与复测）** | 升级 `tune_ai_params.py` 支持 `--stage base_values`、`--calibration` 与 `--intensity`；完成至少一种高烈度（如 `entrepreneur_high`）的 A1→A2 校准与二次 B 复测收敛验证。 | 留出集不劣于封存强基线，B ↔ A 偏差满足收敛门禁；全套不修改游戏规则且不回归 `YC.Tests.EditMode.AI`。 |

---

项目关联：[分层人机决策与训练实施方案](分层人机决策与训练实施方案.md)、[总体架构](../架构/总体架构.md)、[DIY 内容编写](../../内置DIY/文档/DIY内容开发-JSON编写.md)。
