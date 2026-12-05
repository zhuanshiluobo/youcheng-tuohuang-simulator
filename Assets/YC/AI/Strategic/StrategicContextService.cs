using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Domain.CityStyles;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Strategic
{
    /// <summary>
    /// P5 长期取舍模型服务（第三层战略决策）：
    /// 管理 T0-T6 关键节点更新，合并同一效果链中的脏标记，绝不偷看其他玩家隐藏企业/手牌，
    /// 统一自主决策：进红区 vs 蹲坑基建路线姿态、主攻/次选企业与前期升级加速引擎、城市样式方向与终局转换。
    /// </summary>
    public sealed class StrategicContextService
    {
        private readonly IMapQueryService mapQuery;
        private readonly ValueProfileService valueProfile;
        private readonly IGameplayTextCatalog textCatalog;
        private readonly EffectRegistry effectRegistry;
        private readonly Dictionary<string, int> redZoneDistances;
        private static readonly Regex ScoreIconValRegex = new Regex(@"\[icon:core:resource\.score\|value=(?<val>-?\d+)\]", RegexOptions.Compiled);

        public StrategicContextService(
            IMapQueryService mapQuery,
            ValueProfileService valueProfile = null,
            IGameplayTextCatalog textCatalog = null,
            EffectRegistry effectRegistry = null)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.valueProfile = valueProfile ?? new ValueProfileService();
            this.textCatalog = textCatalog;
            this.effectRegistry = effectRegistry;
            redZoneDistances = ComputeRedZoneDistances(this.mapQuery);
        }

        private static Dictionary<string, int> ComputeRedZoneDistances(IMapQueryService mq)
        {
            var dist = new Dictionary<string, int>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            if (mq?.Map?.Locations == null) return dist;
            foreach (var loc in mq.Map.Locations)
            {
                if (loc != null && loc.IsRedZone && !dist.ContainsKey(loc.LocationId))
                {
                    dist[loc.LocationId] = 0;
                    queue.Enqueue(loc.LocationId);
                }
            }
            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                int d = dist[cur];
                try
                {
                    foreach (var adj in mq.GetAdjacentLocations(cur))
                    {
                        if (adj != null && !dist.ContainsKey(adj.LocationId))
                        {
                            dist[adj.LocationId] = d + 1;
                            queue.Enqueue(adj.LocationId);
                        }
                    }
                }
                catch (ArgumentException) { }
            }
            return dist;
        }

        public StrategicTriggerNode DetectTriggerNode(StrategicContext ctx, BotObservation obs)
        {
            if (ctx == null || obs == null) return StrategicTriggerNode.None;
            var view = obs.View;
            int round = Math.Max(0, obs.Round);

            // T6 终局转换（第 7-8 回合）
            if (round >= 7 && !ctx.EndgameModeActive)
                return StrategicTriggerNode.T6_EndgameTransition;

            if (obs.OpenRequests.Any(r => r.Kind == EntrepreneurFlow.ChooseInteraction))
                return StrategicTriggerNode.T0_BeforeEntrepreneur;

            if (obs.OpenRequests.Any(r => r.Kind == ExpansionSetupFlow.EnterpriseChoiceInteraction))
                return StrategicTriggerNode.T1_EnterpriseSelectionAndReveal;

            if (obs.OpenRequests.Any(r => r.Kind == "entrance.location"))
                return StrategicTriggerNode.T2_BeforeEntrance;

            if (obs.Phase == GamePhase.Entrance && ctx.LastTriggerNode == StrategicTriggerNode.T2_BeforeEntrance &&
                obs.OpenRequests.Count == 0 && !string.IsNullOrEmpty(obs.Self?.CityLocationId))
                return StrategicTriggerNode.T2b_AfterEntrance;

            if (obs.OpenRequests.Any(r => r.Kind == EntrepreneurFlow.FaceInteraction || r.Kind == ExpansionSetupFlow.SupplyRetirementInteraction))
                return StrategicTriggerNode.T3_RoundPrepare;

            if (obs.OpenRequests.Any(r => r.Kind == "character.cover.card"))
                return StrategicTriggerNode.T3b_BeforeCover;

            if (obs.OpenRequests.Any(r => r.Kind == "operator.dispatch.choose"))
                return StrategicTriggerNode.T4_OperatorDispatchReveal;

            // T5 关键条件失效：主目标城市样式被抢先宣告，或主攻企业已满级需切下一目标
            if (ctx.PrimaryStyleDirection != null && !string.IsNullOrEmpty(ctx.PrimaryStyleDirection.CityStyleId))
            {
                bool stillInSupply = IsStyleInPublicSupply(view, ctx.PrimaryStyleDirection.CityStyleId);
                if (!stillInSupply)
                    return StrategicTriggerNode.T5_ConditionInvalidated;
            }
            if (ctx.EnterpriseFocus != null && !string.IsNullOrEmpty(ctx.EnterpriseFocus.PrimaryEnterpriseDefId))
            {
                var entStates = GetPlayerEnterpriseStates(view, obs.SeatPlayerId);
                var primary = entStates.FirstOrDefault(e => string.Equals(e.DefId, ctx.EnterpriseFocus.PrimaryEnterpriseDefId, StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(primary.DefId) && primary.Level >= 5 && entStates.Any(e => e.Level < 5))
                    return StrategicTriggerNode.T5_ConditionInvalidated;
            }

            if (ctx.RouteStance == StrategicRouteStance.Undecided && !string.IsNullOrEmpty(obs.Self?.CityLocationId))
                return StrategicTriggerNode.T2b_AfterEntrance;

            if (ctx.Dirty || round > ctx.LastUpdatedRound)
                return round >= 7 ? StrategicTriggerNode.T6_EndgameTransition : StrategicTriggerNode.T3_RoundPrepare;

            return StrategicTriggerNode.None;
        }

        /// <summary>
        /// 仅在存在可回答请求或稳定边界时处理脏标记更新，避免同链内频繁重评。
        /// </summary>
        public StrategicContext UpdateIfNeeded(StrategicContext ctx, BotObservation obs)
        {
            if (ctx == null) ctx = new StrategicContext { SeatPlayerId = obs.SeatPlayerId };
            if (obs == null) return ctx;

            ctx.SeatPlayerId = obs.SeatPlayerId;
            if (ctx.LastUpdatedRevision == obs.StateRevision && !ctx.Dirty) return ctx;

            var trigger = DetectTriggerNode(ctx, obs);
            if (trigger == StrategicTriggerNode.None) return ctx;

            switch (trigger)
            {
                case StrategicTriggerNode.T0_BeforeEntrepreneur:
                    EvaluateT0EntrepreneurCombos(ctx, obs);
                    break;
                case StrategicTriggerNode.T1_EnterpriseSelectionAndReveal:
                    EvaluateT1EnterpriseSelection(ctx, obs);
                    EvaluateEntrepreneurPlan(ctx, obs);
                    EvaluateEnterpriseFocus(ctx, obs);
                    EvaluateConsumptionExpectation(ctx, obs);
                    break;
                case StrategicTriggerNode.T2_BeforeEntrance:
                case StrategicTriggerNode.T2b_AfterEntrance:
                    EvaluateStyleDirections(ctx, obs);
                    EvaluateRouteStance(ctx, obs);
                    EvaluateEntrepreneurPlan(ctx, obs);
                    EvaluateEnterpriseFocus(ctx, obs);
                    EvaluateConsumptionExpectation(ctx, obs);
                    break;
                case StrategicTriggerNode.T3_RoundPrepare:
                case StrategicTriggerNode.T3b_BeforeCover:
                case StrategicTriggerNode.T4_OperatorDispatchReveal:
                case StrategicTriggerNode.T4b_CharacterSetChanged:
                    EvaluateRoundAndRolePreferences(ctx, obs);
                    EvaluateRouteStance(ctx, obs);
                    EvaluateEntrepreneurPlan(ctx, obs);
                    EvaluateEnterpriseFocus(ctx, obs);
                    EvaluateConsumptionExpectation(ctx, obs);
                    break;
                case StrategicTriggerNode.T5_ConditionInvalidated:
                    HandleT5StyleInvalidation(ctx, obs);
                    EvaluateRouteStance(ctx, obs);
                    EvaluateEntrepreneurPlan(ctx, obs);
                    EvaluateEnterpriseFocus(ctx, obs);
                    EvaluateConsumptionExpectation(ctx, obs);
                    break;
                case StrategicTriggerNode.T6_EndgameTransition:
                    ActivateT6EndgameTransition(ctx, obs);
                    EvaluateEntrepreneurPlan(ctx, obs);
                    EvaluateEnterpriseFocus(ctx, obs);
                    EvaluateConsumptionExpectation(ctx, obs);
                    break;
            }

            ctx.LastTriggerNode = trigger;
            ctx.LastUpdatedRound = obs.Round;
            ctx.LastUpdatedRevision = obs.StateRevision;
            ctx.Dirty = false;
            return ctx;
        }

        private void EvaluateT0EntrepreneurCombos(StrategicContext ctx, BotObservation obs)
        {
            var view = obs.View;
            var entReq = obs.OpenRequests.FirstOrDefault(r => r.Kind == EntrepreneurFlow.ChooseInteraction);
            if (entReq == null) return;

            var ownEnterpriseDefs = view.Entrepreneurs?.OwnEnterpriseCandidates?
                .Select(c => c.DefinitionId)
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? new List<string>();
            if (ownEnterpriseDefs.Count == 0) ownEnterpriseDefs.Add("enterprise.none");

            var entrepreneurDefs = entReq.CandidateIds
                .Select(id => BotCandidateAdapter.ResolveCandidateDefinitionId(view, entReq, id))
                .Select((def, idx) => string.IsNullOrEmpty(def) ? entReq.CandidateIds[idx] : def)
                .ToList();

            // 构造有限数量的对手隐藏企业情景（绝不读取任何其他玩家私有信息）
            var publicKnownEnterprises = new HashSet<string>(ownEnterpriseDefs, StringComparer.Ordinal);
            var opponentCount = Math.Max(1, (view.Players?.Count ?? 4) - 1);
            var scenarios = new List<int> { 0, 1, 2, 3, 4, 5 };

            int seatOrderIdx = view.LaunchPlayerOrder?.IndexOf(obs.SeatPlayerId) ?? 0;
            if (seatOrderIdx < 0) seatOrderIdx = 0;

            ctx.EnterpriseComboScores.Clear();
            foreach (string entDef in entrepreneurDefs)
            {
                foreach (string empDef in ownEnterpriseDefs)
                {
                    var scenarioScores = new List<double>(scenarios.Count);
                    var gaps = new List<string>();
                    foreach (int sc in scenarios)
                    {
                        double basePower = ScoreEntrepreneurBaseline(entDef, seatOrderIdx, gaps)
                                         + ScoreEnterpriseBaseline(empDef, gaps)
                                         + ScoreComboSynergy(entDef, empDef);
                        // 不同对手情景引入有限扰动（代表竞争强度差异，不窥探真实隐藏答案）
                        double competitionNoise = ((sc % 3) - 1) * 3.5 - opponentCount * 0.5;
                        scenarioScores.Add(basePower + competitionNoise);
                    }

                    scenarioScores.Sort();
                    double expected = scenarioScores.Average();
                    double p10 = scenarioScores[0];
                    double p90 = scenarioScores[scenarioScores.Count - 1];

                    ctx.EnterpriseComboScores.Add(new EnterpriseComboEvaluation
                    {
                        EntrepreneurDefinitionId = entDef,
                        EnterpriseDefinitionId = empDef,
                        ExpectedScore = expected,
                        ScenarioP10 = p10,
                        ScenarioP90 = p90,
                        ScenarioCoverage = 1.0,
                        ValuationGaps = gaps.Distinct(StringComparer.Ordinal).ToList()
                    });
                }
            }

            var best = ctx.EnterpriseComboScores
                .OrderByDescending(c => c.ExpectedScore)
                .ThenBy(c => c.EntrepreneurDefinitionId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best != null)
            {
                ctx.SelectedEntrepreneurId = best.EntrepreneurDefinitionId;
                ctx.PreferredEnterpriseIds = ctx.EnterpriseComboScores
                    .Where(c => c.EntrepreneurDefinitionId == best.EntrepreneurDefinitionId)
                    .OrderByDescending(c => c.ExpectedScore)
                    .Select(c => c.EnterpriseDefinitionId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
        }

        private void EvaluateT1EnterpriseSelection(StrategicContext ctx, BotObservation obs)
        {
            var view = obs.View;
            var ownEnterpriseDefs = view.Entrepreneurs?.OwnEnterpriseCandidates?
                .Select(c => c.DefinitionId)
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? new List<string>();

            if (ownEnterpriseDefs.Count == 0) return;

            string currentEnt = view.Entrepreneurs?.Players?.FirstOrDefault(p => p.PlayerId == obs.SeatPlayerId)?.DefinitionId ?? ctx.SelectedEntrepreneurId;
            ctx.PreferredEnterpriseIds = ownEnterpriseDefs
                .OrderByDescending(e => ScoreEnterpriseBaseline(e, null) + ScoreComboSynergy(currentEnt, e))
                .ToList();
        }

        private void EvaluateStyleDirections(StrategicContext ctx, BotObservation obs)
        {
            var view = obs.View;
            var styles = CollectPublicStyleIds(view);
            if (styles.Count == 0) return;

            var ranked = new List<(string Id, double Score, int Missing)>();
            foreach (string id in styles)
            {
                if (!CityStyleDatabase.TryGet(id, out var def) || def == null) continue;
                int reqCount = def.DeclarationRequirement?.RequiredPatternCells?.Count ?? 0;
                if (reqCount <= 0) reqCount = Math.Max(1, def.DeclarationRequirement?.RequiredFacilityCount ?? 3);
                // 优先选择性价比高且需求设施数适中的城市样式
                double score = def.Score * valueProfile.GetBaseUnitPrice(AssetValueKind.Score) - reqCount * 6.0;
                ranked.Add((id, score, reqCount));
            }

            ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (ranked.Count > 0)
            {
                ctx.PrimaryStyleDirection = new StyleDirectionPlan
                {
                    CityStyleId = ranked[0].Id,
                    MissingFacilityCount = ranked[0].Missing,
                    SwitchCondition = "目标城市样式被他人宣告或供应区不可得"
                };
            }
            if (ranked.Count > 1)
            {
                ctx.BackupStyleDirection = new StyleDirectionPlan
                {
                    CityStyleId = ranked[1].Id,
                    MissingFacilityCount = ranked[1].Missing,
                    SwitchCondition = "主样式失效时切入"
                };
            }
        }

        private void HandleT5StyleInvalidation(StrategicContext ctx, BotObservation obs)
        {
            ctx.InvalidationConditions.Add($"R{obs.Round}:primary_style_invalidated:{ctx.PrimaryStyleDirection?.CityStyleId}");
            if (ctx.BackupStyleDirection != null && IsStyleInPublicSupply(obs.View, ctx.BackupStyleDirection.CityStyleId))
            {
                ctx.PrimaryStyleDirection = ctx.BackupStyleDirection;
                ctx.BackupStyleDirection = null;
            }
            EvaluateStyleDirections(ctx, obs);
        }

        private void EvaluateRoundAndRolePreferences(StrategicContext ctx, BotObservation obs)
        {
            if (ctx.EndgameModeActive) return;

            int round = Math.Max(1, obs.Round);
            // 为已知角色偏好设置有限有效期和来源，避免无限叠加
            ctx.RolePreferences.Clear();
            ctx.ValueAdjustments.RemoveAll(a => round > a.ValidUntilRound);

            if (round <= 3)
            {
                // 前期经营：适度偏好经济与部署类角色（匹配真实 definitionId，不覆盖基础单价重复奖励）
                ctx.RolePreferences["elysium"] = 5.0;
                ctx.RolePreferences["liskarm"] = 5.0;
                ctx.RolePreferences["texas"] = 4.0;
            }
            else if (round >= 5)
            {
                // 中后期：偏好高转化率与终局计分转化卡（如林策略高钱换矿）
                ctx.RolePreferences["infected.character.lin"] = 7.0;
                ctx.RolePreferences["operator.silverash"] = 5.0;
            }

            if (ctx.PrimaryStyleDirection == null || !IsStyleInPublicSupply(obs.View, ctx.PrimaryStyleDirection.CityStyleId))
            {
                EvaluateStyleDirections(ctx, obs);
            }
        }

        private void ActivateT6EndgameTransition(StrategicContext ctx, BotObservation obs)
        {
            ctx.EndgameModeActive = true;
            ctx.RolePreferences.Clear();
            ctx.SynergyTags.Clear();
            // 撤销所有无法在终局兑现的经营保留加项
            ctx.ValueAdjustments.RemoveAll(a => a.ValidUntilRound < 7 || a.InvalidationCondition == "endgame_cancel");
            ctx.InvalidationConditions.Add($"R{obs.Round}:T6_endgame_activated");
        }

        private static bool IsStyleInPublicSupply(GameStateView view, string styleId)
        {
            if (view == null || string.IsNullOrEmpty(styleId)) return false;
            return CollectPublicStyleIds(view).Contains(styleId);
        }

        private static List<string> CollectPublicStyleIds(GameStateView view)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (view?.Decks?.PublicCityStyleSupplyIds != null)
            {
                foreach (var id in view.Decks.PublicCityStyleSupplyIds)
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
            }
            if (view?.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var zones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null && (z.Zone.TemplateId == "core.zone.city_style_supply" || z.Zone.LocalZoneId.Contains("city_style_supply")))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                foreach (var item in view.ItemZones.Items)
                {
                    if (item != null && zones.Contains(item.ZoneId) && !string.IsNullOrEmpty(item.DefinitionId))
                        ids.Add(item.DefinitionId);
                }
            }
            return ids.ToList();
        }

        private static double ScoreEntrepreneurBaseline(string entDef, int seatOrderIdx, List<string> gaps)
        {
            if (string.IsNullOrEmpty(entDef))
            {
                gaps?.Add("missing_entrepreneur_id");
                return 0.0;
            }
            // 保持官方企业家与 DIY 企业家完全平权，不做具体卡名/编号特判
            double score = 30.0;
            if (seatOrderIdx == 0) score += 1.5;
            return score;
        }

        private void EvaluateRouteStance(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null) return;

            int round = Math.Max(1, obs.Round);
            double redScore = 0.0;
            double campScore = 0.0;

            // 1. 红区开放度与对手拥挤度（仅读公开地图状态）
            int unrevealedRedCount = 0;
            int rivalCitiesInRed = 0;
            int rivalInfInRed = 0;
            bool selfInRed = false;
            var redIds = new HashSet<string>(StringComparer.Ordinal);
            if (mapQuery?.Map?.Locations != null)
            {
                foreach (var loc in mapQuery.Map.Locations)
                {
                    if (loc == null || !loc.IsRedZone) continue;
                    redIds.Add(loc.LocationId);
                    bool revealed = view.Map?.ResourceTokens?.Any(t => t.LocationId == loc.LocationId) == true;
                    if (!revealed) unrevealedRedCount++;
                }
            }
            if (view.Players != null)
            {
                foreach (var p in view.Players)
                {
                    if (p == null || string.IsNullOrEmpty(p.CityLocationId)) continue;
                    if (!redIds.Contains(p.CityLocationId)) continue;
                    if (p.PlayerId == self.PlayerId) selfInRed = true;
                    else rivalCitiesInRed++;
                }
            }
            if (view.Map?.Influences != null)
            {
                foreach (var inf in view.Map.Influences)
                {
                    if (inf != null && inf.PlayerId != self.PlayerId && redIds.Contains(inf.LocationId))
                        rivalInfInRed++;
                }
            }

            redScore += Math.Min(11.0, unrevealedRedCount * 2.0);
            redScore -= rivalCitiesInRed * 3.0 + Math.Min(6.0, rivalInfInRed * 0.75);
            if (selfInRed) redScore += 6.0;
            if (rivalCitiesInRed >= 2) campScore += 4.5;

            // 2. 当前城市距红区步数（未入场时略微偏向红区开图窗口，入场后按真实距离裁定）
            if (!string.IsNullOrEmpty(self.CityLocationId) && redZoneDistances.TryGetValue(self.CityLocationId, out int dist))
            {
                if (dist == 0) redScore += 4.0;
                else if (dist == 1) redScore += 5.0;
                else if (dist == 2) redScore += 3.0;
                else if (dist == 3) redScore += 0.5;
                else { redScore -= 2.5; campScore += 3.5; }
            }
            else
            {
                // 尚未入场：给红区温和正期望，同时留出与蹲坑样式竞争的空间
                redScore += 2.0;
            }

            // 3. 移动燃料（源石碎片）与建城经济/样式进度
            int shards = self.Resources?.OriginiumShard ?? 0;
            int gold = self.Resources?.GoldVoucher ?? 0;
            int basicRes = (self.Resources?.Originium ?? 0) + (self.Resources?.Iron ?? 0) + shards;
            if (shards >= 4) redScore += 4.5;
            else if (shards >= 2) redScore += 2.5;
            else if (round <= 2) campScore += 2.5;

            int builtCount = view.Map?.Facilities?.Count(f => f != null && f.PlayerId == self.PlayerId) ?? 0;
            int emptySlots = Math.Max(0, 9 - builtCount);
            if (emptySlots >= 4 && (gold >= 10 || basicRes >= 4)) campScore += 4.0;
            if (builtCount >= 6) redScore += 3.0; // 城市盘面较满后自然转出红区/区控抢分

            // 估算距离主目标城市样式的实时缺口
            int styleMissing = EstimateStyleMissingCount(view, self, ctx.PrimaryStyleDirection?.CityStyleId);
            if (styleMissing > 0 && styleMissing <= 2) campScore += 6.5;
            else if (styleMissing == 3) campScore += 3.0;

            // 4. 回合窗口修正：R3-R5 正值红区开启窗口；R1-R2 基建起步性价比略高
            if (round >= 3 && round <= 5 && unrevealedRedCount > 0) redScore += 2.2;
            if (round <= 2) campScore += 1.5;

            // 5. 滞回防抖：避免每回合在边界值附近来回摇摆
            double diff = redScore - campScore;
            StrategicRouteStance nextStance;
            if (ctx.RouteStance == StrategicRouteStance.Undecided)
            {
                nextStance = diff >= 0.0 ? StrategicRouteStance.RedZone : StrategicRouteStance.Camp;
            }
            else if (ctx.RouteStance == StrategicRouteStance.RedZone)
            {
                nextStance = diff < -2.5 ? StrategicRouteStance.Camp : StrategicRouteStance.RedZone;
            }
            else
            {
                nextStance = diff > 2.5 ? StrategicRouteStance.RedZone : StrategicRouteStance.Camp;
            }

            if (ctx.RouteStance != StrategicRouteStance.Undecided && nextStance != ctx.RouteStance)
            {
                ctx.InvalidationConditions.Add($"R{round}:route_switched:{ctx.RouteStance}->{nextStance}(diff={diff:F1})");
            }
            ctx.RouteStance = nextStance;
            ctx.RouteConfidence = Math.Abs(diff);
            ctx.RouteReason = $"R{round}:red={redScore:F1},camp={campScore:F1},unrevRed={unrevealedRedCount},rivalRed={rivalCitiesInRed},styleGap={styleMissing},shards={shards}";
        }

        private static int EstimateStyleMissingCount(GameStateView view, PlayerStateView self, string styleId)
        {
            if (self == null || string.IsNullOrEmpty(styleId)) return 99;
            if (!CityStyleDatabase.TryGet(styleId, out var def) || def == null) return 99;
            int req = def.DeclarationRequirement?.RequiredPatternCells?.Count ?? 0;
            if (req <= 0) req = Math.Max(1, def.DeclarationRequirement?.RequiredFacilityCount ?? 3);
            int built = view?.Map?.Facilities?.Count(f => f != null && f.PlayerId == self.PlayerId) ?? 0;
            return Math.Max(1, req - Math.Min(req - 1, built / 2));
        }

        private void EvaluateEnterpriseFocus(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            if (view == null) return;
            var states = GetPlayerEnterpriseStates(view, obs.SeatPlayerId);
            if (states.Count == 0) return;

            int round = Math.Max(1, obs.Round);
            var plan = new EnterpriseFocusPlan
            {
                SwitchCondition = "主攻企业到达L5满级或前期升级引擎已解锁后自动切换"
            };

            // 1. 扫描 4 家企业，基于真实定义与文本通用评估剩余整轨价值，决定主攻（Primary）与次选（Secondary）
            var ranked = new List<(string DefId, int Level, double Score)>();
            string bestAccelDef = string.Empty;
            int bestAccelLevel = 0;
            double bestAccelScore = -1.0;

            bool hasOtherNonFull = states.Count(s => s.Level < 5) >= 2;
            foreach (var st in states)
            {
                if (string.IsNullOrEmpty(st.DefId)) continue;
                double trackScore = EstimateEnterpriseRemainingTrackValue(st.DefId, st.Level, round);
                // 马丁（蓝图叠放流）与岩蹄安保等高影响力/安保联动企业有天然协同（软偏向，不强制）
                if (ctx.EntrepreneurPlan != null &&
                    ctx.EntrepreneurPlan.HasBlueprintStackPlan &&
                    st.DefId.IndexOf("stonehoove", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    trackScore += 6.5;
                }
                plan.EnterpriseTrackScores[st.DefId] = Math.Round(trackScore, 2);
                if (st.Level < 5)
                {
                    ranked.Add((st.DefId, st.Level, trackScore));
                }

                // 2. 通用识别前期“升级加速引擎”企业（如罗德岛 L1 另一家企业升 1 级 / 岩蹄 L2 升 1 级 / 同类 DIY 企业），绝不硬编码卡名
                if (round <= 5 && hasOtherNonFull && TryFindEarlyUpgradeAcceleratorLevel(st.DefId, out int accelLv))
                {
                    // 越低级（L1 优于 L2）、且尚未解锁或已临近解锁的加速引擎价值越高
                    double accelScore = (accelLv == 1 ? 10.0 : 6.0) + (st.Level < accelLv ? 2.0 : 0.0);
                    if (accelScore > bestAccelScore)
                    {
                        bestAccelScore = accelScore;
                        bestAccelDef = st.DefId;
                        bestAccelLevel = accelLv;
                    }
                }
            }

            ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (ranked.Count > 0)
            {
                // 若主攻企业恰好也是 L1 加速引擎且尚有其他高上限未满级企业，优先把高上限企业设为 Primary（让引擎喂养它！）
                if (!string.IsNullOrEmpty(bestAccelDef) &&
                    ranked.Count > 1 &&
                    string.Equals(ranked[0].DefId, bestAccelDef, StringComparison.Ordinal) &&
                    bestAccelLevel == 1)
                {
                    plan.PrimaryEnterpriseDefId = ranked[1].DefId;
                    plan.SecondaryEnterpriseDefId = ranked[0].DefId;
                }
                else
                {
                    plan.PrimaryEnterpriseDefId = ranked[0].DefId;
                    if (ranked.Count > 1) plan.SecondaryEnterpriseDefId = ranked[1].DefId;
                }
            }

            if (!string.IsNullOrEmpty(bestAccelDef) &&
                !string.Equals(bestAccelDef, plan.PrimaryEnterpriseDefId, StringComparison.Ordinal))
            {
                plan.OpeningAcceleratorDefId = bestAccelDef;
                plan.AcceleratorTargetLevel = bestAccelLevel;
            }

            ctx.EnterpriseFocus = plan;
        }

        private bool TryFindEarlyUpgradeAcceleratorLevel(string entDefId, out int accelLevel)
        {
            accelLevel = 0;
            if (string.IsNullOrEmpty(entDefId)) return false;
            var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(entDefId);
            for (int lv = 1; lv <= 2; lv++)
            {
                var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == lv);
                if (lvDef != null && !string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase))
                    continue;
                string txt = ResolveText("core:" + entDefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".description");
                if (string.IsNullOrWhiteSpace(txt)) continue;
                if (txt.Contains("rule.enterprise_upgrade") ||
                    txt.Contains("升级1级") ||
                    txt.Contains("升级企业") ||
                    txt.Contains("提升该企业1合作等级") ||
                    txt.Contains("提升1级"))
                {
                    accelLevel = lv;
                    return true;
                }
            }
            return false;
        }

        private double EstimateEnterpriseRemainingTrackValue(string entDefId, int curLevel, int round)
        {
            if (string.IsNullOrEmpty(entDefId) || curLevel >= 5) return -10.0;
            var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(entDefId);
            double scoreUnit = valueProfile.GetBaseUnitPrice(AssetValueKind.Score);
            int maxReachable = round <= 4 ? 5 : (round == 5 ? 4 : (round == 6 ? 3 : (round == 7 ? 2 : 1)));

            double total = curLevel * 6.5; // 已投入的沉没进度自然形成集中冲顶惯性
            for (int lv = curLevel + 1; lv <= 5; lv++)
            {
                int dist = lv - curLevel;
                var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == lv);
                bool isSpecial = lvDef != null && string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase);
                bool isReward = lvDef != null && (string.Equals(lvDef.Kind, "reward", StringComparison.OrdinalIgnoreCase) ||
                                                  string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase));
                string txt = ResolveText("core:" + entDefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".description");
                double lvVal = EstimateLevelHeuristicValue(lv, isSpecial, isReward, txt, scoreUnit);
                double w = dist == 1 ? 1.00 : dist == 2 ? 0.65 : dist == 3 ? 0.42 : dist == 4 ? 0.27 : 0.18;
                if (dist > maxReachable) w *= 0.25;
                total += lvVal * w;
            }
            return total;
        }

        private static double EstimateLevelHeuristicValue(int lv, bool isSpecial, bool isReward, string txt, double scoreUnit)
        {
            double parsed = 0.0;
            if (!string.IsNullOrWhiteSpace(txt))
            {
                var matches = ScoreIconValRegex.Matches(txt);
                foreach (Match m in matches)
                {
                    if (int.TryParse(m.Groups["val"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sc) && sc > 0)
                        parsed += sc * scoreUnit;
                }
                if (txt.Contains("pure_originium")) parsed += 15.0;
                if (txt.Contains("operator_dispatch")) parsed += 18.0;
                if (txt.Contains("授勋")) parsed += 18.0;
                if (txt.Contains("免费") && txt.Contains("建造")) parsed += 22.0;
                if (txt.Contains("终身")) parsed += 14.0;
                if (txt.Contains("rule.enterprise_upgrade") || txt.Contains("提升该企业1合作等级")) parsed += 14.0;
                // 若含条件式付费，折减以反映支付代价
                if (txt.Contains("syntax.condition")) parsed *= 0.65;
            }
            if (isSpecial) return Math.Max(6.0 + lv * 4.5, parsed + lv * 2.0);
            if (isReward) return Math.Max(7.0 + lv * 3.0, parsed);
            return parsed;
        }

        private string ResolveText(string key)
        {
            if (textCatalog == null || string.IsNullOrEmpty(key)) return string.Empty;
            return textCatalog.TryGetTemplate(key, out var def) && def != null && !string.IsNullOrEmpty(def.Template)
                ? def.Template
                : string.Empty;
        }

        private static List<(string ItemId, string DefId, int Level)> GetPlayerEnterpriseStates(GameStateView view, int playerId)
        {
            var list = new List<(string ItemId, string DefId, int Level)>();
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0) return list;
            string localId = "cooperation_" + playerId.ToString(CultureInfo.InvariantCulture);
            foreach (var z in view.ItemZones.Zones)
            {
                if (z?.Zone == null ||
                    z.Zone.ParentKind != ZoneParentKind.Item ||
                    z.Zone.TemplateId != "core.zone.board_marker_track" ||
                    z.Zone.LocalZoneId != localId ||
                    z.Zone.OwnerPlayerId != playerId)
                    continue;
                var marker = view.ItemZones.Items.FirstOrDefault(i => i != null && i.ZoneId == z.Zone.ZoneId);
                if (marker == null || string.IsNullOrEmpty(marker.SlotId) || !marker.SlotId.StartsWith("level_", StringComparison.Ordinal))
                    continue;
                if (!int.TryParse(marker.SlotId.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out int lvl))
                    continue;
                string entItemId = z.Zone.ParentId;
                var entItem = view.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, entItemId, StringComparison.Ordinal));
                string entDefId = entItem?.DefinitionId ?? string.Empty;
                list.Add((entItemId, entDefId, lvl));
            }
            return list;
        }

        /// <summary>
        /// 第三层通用消费预期：资源优先通过高效率渠道变现换分（林策略、约翰老妈 L4、梅兰德 L3、设施建设等），
        /// 避免将大量普通资源留到终局承受 9土/8碎/6铁=1分 的严重折损。
        /// </summary>
        private void EvaluateConsumptionExpectation(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null) return;

            int round = Math.Max(1, obs.Round);
            var exp = new ConsumptionExpectation();

            // 1. 检测己方手牌/盖牌/弃牌区是否持有高倍率金券换分/矿角色（如林）
            bool hasHighGoldConvertCard = false;
            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var ownCardZones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    z.Zone.OwnerPlayerId == self.PlayerId &&
                                    (z.Zone.LocalZoneId == "character_hand" ||
                                     z.Zone.LocalZoneId == "character_covered" ||
                                     z.Zone.LocalZoneId == "character_discard"))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || !ownCardZones.Contains(it.ZoneId) || string.IsNullOrEmpty(it.DefinitionId))
                        continue;
                    if (it.DefinitionId.IndexOf(".lin", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasHighGoldConvertCard = true;
                        break;
                    }
                }
            }

            // 2. 检测己方已解锁或临近解锁的高倍率企业特效（通过企业定义描述通用识别，零硬编码局限）
            var entStates = GetPlayerEnterpriseStates(view, self.PlayerId);
            bool hasGoldToScoreEnt = false;
            bool hasBasicToScoreEnt = false;
            foreach (var st in entStates)
            {
                if (string.IsNullOrEmpty(st.DefId)) continue;
                int maxCheckLv = Math.Min(5, st.Level + 1);
                for (int lv = 1; lv <= maxCheckLv; lv++)
                {
                    string txt = ResolveText("core:" + st.DefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".description");
                    if (string.IsNullOrWhiteSpace(txt) || !txt.Contains("syntax.condition")) continue;
                    int idx = txt.IndexOf("syntax.condition", StringComparison.Ordinal);
                    string left = txt.Substring(0, idx);
                    string right = txt.Substring(idx);
                    bool rightHasScore = right.Contains("resource.score") || right.Contains("pure_originium") || right.Contains("建造") || right.Contains("rule.build");
                    if (!rightHasScore) continue;
                    if (left.Contains("gold_voucher")) hasGoldToScoreEnt = true;
                    if (left.Contains("orirock") || left.Contains("iron") || left.Contains("originium_shard")) hasBasicToScoreEnt = true;
                }
            }

            exp.HasGoldToScoreOutlet = hasHighGoldConvertCard || hasGoldToScoreEnt;
            exp.HasBasicToScoreOutlet = hasBasicToScoreEnt;
            if (hasHighGoldConvertCard) exp.GoldReserveTarget = 130;
            else if (hasGoldToScoreEnt) exp.GoldReserveTarget = 25;
            else exp.GoldReserveTarget = 18;

            // 3. 计算中后期普通资源积压变现压力（R5-R8 资源终局计分折损大，且若无保罗 P07 优惠计分则更应积极变现）
            int ori = self.Resources?.Originium ?? 0;
            int shard = self.Resources?.OriginiumShard ?? 0;
            int iron = self.Resources?.Iron ?? 0;
            int gold = self.Resources?.GoldVoucher ?? 0;
            int basicBook = ori * 3 + shard * 3 + iron * 4;

            bool hasP07ImprovedRatio = false;
            var entPlayer = view.Entrepreneurs?.Players?.FirstOrDefault(p => p.PlayerId == self.PlayerId);
            if (entPlayer?.RoundSlots != null)
            {
                hasP07ImprovedRatio = entPlayer.RoundSlots.Any(s =>
                    s != null &&
                    ((s.ActiveFaceId ?? string.Empty).IndexOf("P07", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     (s.SelectedCandidateId ?? string.Empty).IndexOf("P07", StringComparison.OrdinalIgnoreCase) >= 0));
            }

            double pressure = 0.0;
            if (round >= 5)
            {
                double roundFactor = round == 5 ? 0.35 : round == 6 ? 0.60 : round == 7 ? 0.85 : 1.00;
                if (exp.HasGoldToScoreOutlet && gold < exp.GoldReserveTarget && basicBook >= 12)
                {
                    pressure = Math.Min(1.0, roundFactor + 0.25);
                }
                else if (basicBook >= 20 && !hasP07ImprovedRatio)
                {
                    pressure = roundFactor * 0.75;
                }
                else if (round >= 7 && !hasP07ImprovedRatio && (ori % 9 >= 3 || shard % 8 >= 3 || iron % 6 >= 2))
                {
                    // R7-R8 零头基础资源在终局计分里完全浪费，优先变现凑金建房或换分
                    pressure = Math.Max(pressure, 0.55);
                }
            }
            exp.ExcessBasicLiquidationPressure = Math.Round(pressure, 3);
            exp.ScoreConversionBoost = round >= 5
                ? Math.Round(2.5 + pressure * 5.5 + (exp.HasGoldToScoreOutlet && gold >= 25 ? 2.5 : 0.0), 2)
                : 0.0;
            exp.Summary = $"R{round}:goldOut={exp.HasGoldToScoreOutlet},basicOut={exp.HasBasicToScoreOutlet},liq={exp.ExcessBasicLiquidationPressure:F2},convBoost={exp.ScoreConversionBoost:F1}";
            ctx.Consumption = exp;
        }

        /// <summary>
        /// 第三层企业家跨回合节奏与专属闭环规划（仅读本人公开状态与已选回合卡）：
        /// - 骰子哥（D09）：R1-R4 留声望等 R5 拿 5A 减费（3:1 -> 2:1），拿到减费或终局集中兑现；
        /// - 保罗（P09）：识别帮派循环闭环（移/换帮派触发 P01 脚下补非帮派子 -> 喂 1AB 调走或 5AB 刷资源）；
        /// - 马丁（M13）：1AB 塞红蓝城市化进图纸，R1-R2 等 R3 双核心指挥塔再建，多建资源建筑做叠放底。
        /// </summary>
        private void EvaluateEntrepreneurPlan(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null) return;

            var entPlayer = view.Entrepreneurs?.Players?.FirstOrDefault(p => p.PlayerId == self.PlayerId);
            string entDefId = entPlayer?.DefinitionId ?? ctx.SelectedEntrepreneurId ?? string.Empty;
            if (string.IsNullOrEmpty(entDefId))
            {
                ctx.EntrepreneurPlan = null;
                return;
            }

            int round = Math.Max(1, obs.Round);
            var plan = new EntrepreneurStrategicPlan { EntrepreneurDefId = entDefId };

            // 收集当前已激活的回合卡面文本与 ID
            var activeFaceIds = new List<string>();
            if (entPlayer?.RoundSlots != null)
            {
                foreach (var slot in entPlayer.RoundSlots)
                {
                    if (slot == null) continue;
                    if (!string.IsNullOrEmpty(slot.ActiveFaceId)) activeFaceIds.Add(slot.ActiveFaceId);
                    if (!string.IsNullOrEmpty(slot.SelectedCandidateId)) activeFaceIds.Add(slot.SelectedCandidateId);
                }
            }

            // 1. 骰子哥（声望 / 基金投资体系）
            string entDesc = ResolveText("core:" + entDefId + ".description");
            bool isPrestigeEnt = entDefId.IndexOf("D09", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 (!string.IsNullOrWhiteSpace(entDesc) && entDesc.Contains("声望"));
            if (isPrestigeEnt)
            {
                plan.HasPrestigeEngine = true;
                bool hasDiscount = activeFaceIds.Any(f => f.IndexOf("D05", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!hasDiscount)
                {
                    foreach (string fid in activeFaceIds)
                    {
                        string ftxt = ResolveText("core:" + fid + ".description");
                        if (!string.IsNullOrWhiteSpace(ftxt) && ftxt.Contains("少支付1声望"))
                        {
                            hasDiscount = true;
                            break;
                        }
                    }
                }
                plan.HasPrestigeDiscount = hasDiscount;

                // 统计企业家卡上的当前声望标记数
                int prestigeCount = 0;
                if (!string.IsNullOrEmpty(entPlayer?.AbilityItemId) && view.ItemZones?.Zones != null && view.ItemZones.Items != null)
                {
                    var abilityZoneIds = new HashSet<string>(
                        view.ItemZones.Zones
                            .Where(z => z?.Zone != null && z.Zone.ParentKind == ZoneParentKind.Item && z.Zone.ParentId == entPlayer.AbilityItemId)
                            .Select(z => z.Zone.ZoneId),
                        StringComparer.Ordinal);
                    if (abilityZoneIds.Count > 0)
                    {
                        prestigeCount = view.ItemZones.Items.Count(i => i != null && abilityZoneIds.Contains(i.ZoneId));
                    }
                }
                plan.CurrentPrestigeCount = prestigeCount;
                // R1-R4 尚未拿到 5A（D05 减费）且声望未溢出时，暂不按 3:1 提前换分；R5 拿到减费或 R7-R8 终局集中兑现
                plan.HoldPrestigeForDiscount = round <= 4 && !hasDiscount && prestigeCount < 6;
            }

            // 2. 保罗（帮派循环体系）
            bool isGangEnt = entDefId.IndexOf("P09", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             (!string.IsNullOrWhiteSpace(entDesc) && entDesc.Contains("帮派标记"));
            if (isGangEnt)
            {
                bool hasP01 = activeFaceIds.Any(f => f.IndexOf("P01", StringComparison.OrdinalIgnoreCase) >= 0) ||
                              round >= 1; // P01 为 R1 抉择面之一，若尚未到 R1 也检查场上帮派
                if (activeFaceIds.Count > 0)
                {
                    hasP01 = activeFaceIds.Any(f => f.IndexOf("P01", StringComparison.OrdinalIgnoreCase) >= 0);
                }
                var gangItemIds = new HashSet<string>(StringComparer.Ordinal);
                if (view.ItemZones?.Items != null)
                {
                    foreach (var it in view.ItemZones.Items)
                    {
                        if (it != null &&
                            it.OwnerSubject?.PlayerId == self.PlayerId &&
                            string.Equals(it.TypeId, "entrepreneur.gang_marker", StringComparison.Ordinal))
                        {
                            gangItemIds.Add(it.ItemId);
                        }
                    }
                }
                int deployedGangs = 0;
                int nonGangAtCity = 0;
                if (view.Map?.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId != self.PlayerId) continue;
                        bool isGang = gangItemIds.Contains(inf.InfluenceId);
                        if (isGang) deployedGangs++;
                        else if (!string.IsNullOrEmpty(self.CityLocationId) && string.Equals(inf.LocationId, self.CityLocationId, StringComparison.Ordinal))
                            nonGangAtCity++;
                    }
                }
                plan.HasGangRecycleLoop = hasP01 && gangItemIds.Count > 0;
                plan.DeployedGangCount = deployedGangs;
                plan.NonGangAtCityCount = nonGangAtCity;
            }

            // 3. 马丁（建设图纸 + 核心指挥塔叠放体系）
            bool isBlueprintEnt = entDefId.IndexOf("M13", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  (!string.IsNullOrWhiteSpace(entDesc) && entDesc.Contains("建设图纸"));
            if (isBlueprintEnt)
            {
                plan.HasBlueprintStackPlan = true;
                int coreTowers = view.Map?.Facilities?.Count(f =>
                    f != null &&
                    f.PlayerId == self.PlayerId &&
                    !string.IsNullOrEmpty(f.FacilityCardId) &&
                    f.FacilityCardId.IndexOf("core_tower", StringComparison.OrdinalIgnoreCase) >= 0) ?? 0;
                plan.CoreTowerCount = coreTowers;
                plan.WaitForCoreTowersBeforeBlueprintBuild = round <= 2 && coreTowers < 2;
                plan.PreferUrbanizationRedBlueInBlueprint = true;
                plan.PreferResourceFacilitiesForStackBase = true;
            }

            ctx.EntrepreneurPlan = plan;
        }

        private double ScoreEnterpriseBaseline(string empDef, List<string> gaps)
        {
            if (string.IsNullOrEmpty(empDef) || empDef == "enterprise.none")
            {
                gaps?.Add("missing_enterprise_id");
                return 0.0;
            }
            if (effectRegistry?.EnterpriseDefinitions?.FindEnterprise(empDef) != null)
            {
                return EstimateEnterpriseRemainingTrackValue(empDef, 0, 1) * 0.55;
            }
            return 25.0;
        }

        private static double ScoreComboSynergy(string entDef, string empDef)
        {
            if (string.IsNullOrEmpty(entDef) || string.IsNullOrEmpty(empDef)) return 0.0;
            return 3.0;
        }
    }
}
