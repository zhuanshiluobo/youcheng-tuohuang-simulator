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
        private ValueProfileService activeProfile;
        private readonly IGameplayTextCatalog textCatalog;
        private readonly EffectRegistry effectRegistry;
        private readonly Dictionary<string, int> redZoneDistances;
        private static readonly Regex ScoreIconValRegex = new Regex(@"\[icon:core:resource\.score\|value=(?<val>-?\d+)\]", RegexOptions.Compiled);

        private ValueProfileService ActiveProfile => activeProfile ?? valueProfile;
        private StrategicTuningParams ActiveTuning => ActiveProfile.Profile?.StrategicTuning ?? DefaultTuning;
        private static readonly StrategicTuningParams DefaultTuning = new StrategicTuningParams();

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
        public StrategicContext UpdateIfNeeded(StrategicContext ctx, BotObservation obs, ValueProfileService activeProfileOverride = null)
        {
            if (ctx == null) ctx = new StrategicContext { SeatPlayerId = obs.SeatPlayerId };
            if (obs == null) return ctx;

            ctx.SeatPlayerId = obs.SeatPlayerId;
            if (ctx.LastUpdatedRevision == obs.StateRevision && !ctx.Dirty) return ctx;

            var trigger = DetectTriggerNode(ctx, obs);
            if (trigger == StrategicTriggerNode.None) return ctx;

            var prevActive = activeProfile;
            activeProfile = activeProfileOverride ?? valueProfile;
            try
            {
                switch (trigger)
                {
                    case StrategicTriggerNode.T0_BeforeEntrepreneur:
                        EvaluateT0EntrepreneurCombos(ctx, obs);
                        break;
                    case StrategicTriggerNode.T1_EnterpriseSelectionAndReveal:
                        EvaluatePublicCardTracker(ctx, obs);
                        EvaluateT1EnterpriseSelection(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs);
                        EvaluateEnterpriseFocus(ctx, obs);
                        EvaluateConsumptionExpectation(ctx, obs);
                        EvaluateComboSynergyPlan(ctx, obs);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T2_BeforeEntrance:
                    case StrategicTriggerNode.T2b_AfterEntrance:
                        EvaluatePublicCardTracker(ctx, obs);
                        EvaluateStyleDirections(ctx, obs);
                        EvaluateRouteStance(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs);
                        EvaluateEnterpriseFocus(ctx, obs);
                        EvaluateConsumptionExpectation(ctx, obs);
                        EvaluateComboSynergyPlan(ctx, obs);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T3_RoundPrepare:
                    case StrategicTriggerNode.T3b_BeforeCover:
                    case StrategicTriggerNode.T4_OperatorDispatchReveal:
                    case StrategicTriggerNode.T4b_CharacterSetChanged:
                        EvaluatePublicCardTracker(ctx, obs);
                        EvaluateRoundAndRolePreferences(ctx, obs);
                        EvaluateRouteStance(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs);
                        EvaluateEnterpriseFocus(ctx, obs);
                        EvaluateConsumptionExpectation(ctx, obs);
                        EvaluateComboSynergyPlan(ctx, obs);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T5_ConditionInvalidated:
                        EvaluatePublicCardTracker(ctx, obs);
                        HandleT5StyleInvalidation(ctx, obs);
                        EvaluateRouteStance(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs);
                        EvaluateEnterpriseFocus(ctx, obs);
                        EvaluateConsumptionExpectation(ctx, obs);
                        EvaluateComboSynergyPlan(ctx, obs);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T6_EndgameTransition:
                        EvaluatePublicCardTracker(ctx, obs);
                        ActivateT6EndgameTransition(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs);
                        EvaluateEnterpriseFocus(ctx, obs);
                        EvaluateConsumptionExpectation(ctx, obs);
                        EvaluateComboSynergyPlan(ctx, obs);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                }
            }
            finally
            {
                activeProfile = prevActive;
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

            bool wildcardReshape = ctx.CardTracker?.HasWildcardRetirableFacilityInGame == true;
            var ranked = new List<(string Id, double Score, int Missing)>();
            foreach (string id in styles)
            {
                if (!CityStyleDatabase.TryGet(id, out var def) || def == null) continue;
                int reqCount = def.DeclarationRequirement?.RequiredPatternCells?.Count ?? 0;
                if (reqCount <= 0) reqCount = Math.Max(1, def.DeclarationRequirement?.RequiredFacilityCount ?? 3);
                // 开启感染者扩/存在万能可回盒设施（如临时聚居点）时，可先靠万能色过渡吃分再拆掉回盒退钱腾格，
                // 面板重塑弹性显著提升：按第三层参数包调节格数惩罚与高分大样式倾向
                var tuning = ActiveTuning;
                double cellPenalty = wildcardReshape ? tuning.WildcardStyleCellPenalty : tuning.StyleCellPenalty;
                double highStyleBonus = (wildcardReshape && def.Score >= 4) ? tuning.WildcardHighStyleBonus : 0.0;
                double score = def.Score * ActiveProfile.GetBaseUnitPrice(AssetValueKind.Score) - reqCount * cellPenalty + highStyleBonus;
                ranked.Add((id, score, reqCount));
            }

            ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (ranked.Count > 0)
            {
                ctx.PrimaryStyleDirection = new StyleDirectionPlan
                {
                    CityStyleId = ranked[0].Id,
                    MissingFacilityCount = ranked[0].Missing,
                    EnableWildcardPanelReshaping = wildcardReshape,
                    SwitchCondition = "目标城市样式被他人宣告或供应区不可得"
                };
            }
            if (ranked.Count > 1)
            {
                ctx.BackupStyleDirection = new StyleDirectionPlan
                {
                    CityStyleId = ranked[1].Id,
                    MissingFacilityCount = ranked[1].Missing,
                    EnableWildcardPanelReshaping = wildcardReshape,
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

            // 4. 回合窗口修正与第三层模式/企业家路线偏向：R3-R5 正值红区开启窗口；R1-R2 基建起步性价比略高
            if (round >= 3 && round <= 5 && unrevealedRedCount > 0) redScore += 2.2;
            if (round <= 2) campScore += 1.5;
            redScore += ActiveTuning.RouteStanceRedZoneBias;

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
                // 记牌器协同 1：共享公共标记池型企业（如岩蹄安保/同类 DIY）高度依赖多人共建铺满公共池；
                // 公开盘面有对手一起推进时显著加分，孤军奋战时温和降温
                double coopScale = ActiveTuning.EnterpriseCoopBonusScale;
                if (ctx.CardTracker != null && IsSharedMarkerPoolEnterprise(st.DefId))
                {
                    ctx.CardTracker.OpponentEnterpriseActiveCounts.TryGetValue(st.DefId, out int oppActive);
                    if (oppActive >= 1)
                        trackScore += Math.Min(14.0, 6.0 + oppActive * 4.0) * coopScale;
                    else if (round >= 2)
                        trackScore -= 4.0 * coopScale;
                }
                // 记牌器协同 2：建房类企业特效（如海德 L4 / 雷神 L3/L5）遇上公开供应区摆着“入场触发企业特效”的办事处时，具备循环补动潜质
                if (ctx.CardTracker != null && ctx.CardTracker.SupplyEnterpriseSpecialFacilityCount > 0 && EnterpriseHasBuildSpecial(st.DefId))
                {
                    trackScore += 5.0 * coopScale;
                }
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
                double lvVal = EstimateLevelHeuristicValue(lv, isSpecial, isReward, txt, scoreUnit, EstimateOperatorDispatchForRound(round + Math.Max(0, dist - 1)));
                double w = dist == 1 ? 1.00 : dist == 2 ? 0.65 : dist == 3 ? 0.42 : dist == 4 ? 0.27 : 0.18;
                if (dist > maxReachable) w *= 0.25;
                total += lvVal * w;
            }
            return total;
        }

        private double EstimateOperatorDispatchForRound(int estRound)
        {
            double baseRef = valueProfile?.GetEffectReferenceValue("operator.dispatch") ?? 15.0;
            double scoreFloor = valueProfile?.GetBaseUnitPrice(AssetValueKind.Score) ?? 12.0;
            double tf = GetOperatorDispatchTimeFactor(estRound, GamePhase.RoundStart);
            return Math.Max(scoreFloor, baseRef * tf);
        }

        internal static double GetOperatorDispatchTimeFactor(int round, GamePhase phase)
        {
            if (round <= 1) return 1.50;
            if (round == 2) return 1.40;
            if (round == 3) return 1.25;
            if (round == 4) return 1.10;
            if (round == 5) return 0.90;
            if (round == 6) return 0.70;
            if (round == 7) return 0.45;
            // R8：若仍在准备/盖牌前还能盖 1 次；一旦进入行动/采集/收尾阶段，已无下一次盖牌窗口，换进手牌基本盖不出来
            bool beforeCover = phase == GamePhase.RoundStart || phase == GamePhase.CharacterCover;
            return beforeCover ? 0.35 : 0.05;
        }

        /// <summary>
        /// 干员特派换入一张角色牌在剩余回合内的期望有效出场次数（用于 operator.dispatch.choose 与“放弃拿 +1 分(12 金)”精确比价）。
        /// </summary>
        internal static double GetOperatorDispatchExpectedUses(int round, GamePhase phase, int totalDeckCards = 6)
        {
            bool beforeCover = phase == GamePhase.RoundStart || phase == GamePhase.CharacterCover;
            if (round >= 8) return beforeCover ? 0.70 : 0.05;
            double baseUses = 0.75 + Math.Max(0, 8 - round) * 0.45; // R1=3.90, R2=3.45, R3=3.00, R4=2.55, R5=2.10, R6=1.65, R7=1.20
            double deckScale = 6.0 / Math.Max(5.0, totalDeckCards > 0 ? totalDeckCards : 6.0);
            return Math.Max(0.40, baseUses * Math.Min(1.15, Math.Max(0.65, deckScale)));
        }

        private static double EstimateLevelHeuristicValue(int lv, bool isSpecial, bool isReward, string txt, double scoreUnit, double dispatchUnit)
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
                if (txt.Contains("pure_originium")) parsed += scoreUnit;
                if (txt.Contains("operator_dispatch"))
                {
                    int cnt = 0;
                    int idx = 0;
                    while ((idx = txt.IndexOf("operator_dispatch", idx, StringComparison.Ordinal)) >= 0)
                    {
                        cnt++;
                        idx += "operator_dispatch".Length;
                    }
                    parsed += Math.Max(1, cnt) * dispatchUnit;
                }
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

            // 2b. 记牌器联动前瞻资源预留（R1-R7 保护即将用于抢建高价值供应区建筑或触发建房企业特效的关键土/碎/铁，防止 R3 末贱卖）
            var tracker = ctx.CardTracker;
            if (round <= 7)
            {
                bool hasPendingBuildMilestone = false;
                foreach (var st in entStates)
                {
                    if (string.IsNullOrEmpty(st.DefId)) continue;
                    var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(st.DefId);
                    int maxCheckLv = Math.Min(5, st.Level + 1);
                    for (int lv = 1; lv <= maxCheckLv; lv++)
                    {
                        var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == lv);
                        bool isDeptReward = lvDef != null && string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase);
                        string txt = ResolveText("core:" + st.DefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".description");
                        if (isDeptReward && lv >= 3)
                        {
                            // 科室高阶奖励（如莱茵工程科 L3->L4 建设）在 R3-R4 红区开放窗口具备抢先手建房价值
                            hasPendingBuildMilestone = true;
                        }
                        if (string.IsNullOrWhiteSpace(txt)) continue;
                        bool isBuildSpec = txt.Contains("rule.build") || txt.Contains("免费建造") || txt.Contains("免费建设") || txt.Contains("进行1次建设");
                        if (!isBuildSpec) continue;
                        hasPendingBuildMilestone = true;
                        if (txt.Contains("6[icon:core:resource.orirock]") || txt.Contains("6源岩"))
                            exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, 6);
                        else if (txt.Contains("orirock") || txt.Contains("源岩"))
                            exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, 4);
                        if (txt.Contains("2[icon:core:resource.originium_shard]") || txt.Contains("2碎片"))
                            exp.ReservedShard = Math.Max(exp.ReservedShard, 2);
                    }
                }

                // 若公开供应区存在高协同建筑（免费移城/企业办事处/入场再建），尤其 R2-R4 红区开放前窗口，为抢建预留对应基础资源
                if (tracker != null &&
                    (tracker.SupplyFreeMoveFacilityCount > 0 || tracker.SupplyEnterpriseSpecialFacilityCount > 0 || tracker.SupplyExtraBuildFacilityCount > 0) &&
                    (hasPendingBuildMilestone || (round >= 2 && round <= 4 && tracker.SupplyFreeMoveFacilityCount > 0)))
                {
                    exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, Math.Min(6, tracker.SupplyHighlightOriginiumCost));
                    exp.ReservedShard = Math.Max(exp.ReservedShard, Math.Min(4, tracker.SupplyHighlightShardCost));
                    exp.ReservedIron = Math.Max(exp.ReservedIron, Math.Min(3, tracker.SupplyHighlightIronCost));
                    // 红区开放前有莱茵类科室推进或免费移城建筑时，至少保住 3 个源岩应对 R4 抢建
                    if (round >= 2 && round <= 4 && hasPendingBuildMilestone)
                    {
                        exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, 3);
                    }
                }
            }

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
            var tuningCons = ActiveTuning;
            exp.ExcessBasicLiquidationPressure = Math.Round(Math.Min(1.5, pressure * tuningCons.LiquidationPressureScale), 3);
            exp.ScoreConversionBoost = round >= 5
                ? Math.Round((2.5 + pressure * 5.5 + (exp.HasGoldToScoreOutlet && gold >= 25 ? 2.5 : 0.0)) * tuningCons.ScoreConversionScale, 2)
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

        /// <summary>
        /// 第三层角色出牌时机规划：动态计算第一行动轮（AR1）留角色牌到第二行动轮（AR2）的保留阈值。
        /// 核心覆盖：
        /// 1. 等他人带升企业（或自己 AR2 升级）解锁首个/更高阶企业特效；
        /// 2. 顺位越靠前，AR1 后待行动对手越多，等待他人带升或先观察对手落子的期望收益越高；
        /// 3. AR1 资金/资源未齐时适当留牌到 AR2 爆发；AR2 阈值自动归 0 必打。
        /// 仅读取公开状态与本人信息，绝不偷看对手隐藏信息，且完全兼容 DIY 企业与角色。
        /// </summary>
        private void EvaluateCharacterTimingPlan(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null)
            {
                ctx.CharacterTiming = new CharacterTimingPlan();
                return;
            }

            int round = Math.Max(1, obs.Round);
            double scale = Math.Max(0.0, valueProfile?.Profile?.Ar1CharacterHoldThresholdScale ?? 1.0);
            var order = (view.CurrentRoundPlayerOrder != null && view.CurrentRoundPlayerOrder.Count > 0)
                ? view.CurrentRoundPlayerOrder
                : view.LaunchPlayerOrder;
            int selfIdx = order != null ? order.IndexOf(self.PlayerId) : -1;
            int playersAfterSelf = (order != null && selfIdx >= 0) ? Math.Max(0, order.Count - 1 - selfIdx) : 0;

            var plan = new CharacterTimingPlan
            {
                PlayersAfterSelfInRound = playersAfterSelf,
                BaseAr1HoldThreshold = (round >= 7 ? 6.0 : 8.0) * scale
            };

            var entStates = GetPlayerEnterpriseStates(view, self.PlayerId);
            if (entStates.Count > 0)
            {
                bool hasAnyUnlockedSpec = false;
                bool oneStepFromHighSpec = false;
                bool oneStepFromAnySpec = false;

                foreach (var st in entStates)
                {
                    var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(st.DefId);
                    for (int lv = 1; lv <= st.Level && lv <= 5; lv++)
                    {
                        var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == lv);
                        bool isSpec = lvDef != null
                            ? string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase)
                            : !string.IsNullOrWhiteSpace(ResolveText("core:condition." + st.DefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".special"));
                        if (isSpec) hasAnyUnlockedSpec = true;
                    }

                    int nextLv = st.Level + 1;
                    if (nextLv >= 1 && nextLv <= 5)
                    {
                        var nextDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == nextLv);
                        bool nextIsSpec = nextDef != null
                            ? string.Equals(nextDef.Kind, "special", StringComparison.OrdinalIgnoreCase)
                            : !string.IsNullOrWhiteSpace(ResolveText("core:condition." + st.DefId + ".level_" + nextLv.ToString(CultureInfo.InvariantCulture) + ".special"));
                        if (nextIsSpec)
                        {
                            oneStepFromAnySpec = true;
                            if (nextLv >= 3) oneStepFromHighSpec = true;
                        }
                    }
                }

                plan.HasAnyUnlockedEnterpriseSpecial = hasAnyUnlockedSpec;
                plan.OneStepFromNextEnterpriseSpecial = oneStepFromAnySpec;

                if (!hasAnyUnlockedSpec)
                {
                    // 尚未解锁任何企业特效：AR1 打含[企特]角色会空转，强烈留到 AR2 等别人带升或自己升完再开
                    plan.EnterpriseSpecialWaitBonus = (10.0 + playersAfterSelf * 1.5) * scale;
                    plan.Reason = "wait_first_enterprise_special";
                }
                else if (oneStepFromHighSpec)
                {
                    // 距 L3/L4/L5 高阶特效仅差 1 级：靠前顺位等别人带升企业（或 AR2 自升）价值显著
                    double sharedBoost = (ctx.CardTracker?.OpponentEnterpriseActiveCounts?.Values.Any(c => c > 0) == true) ? 2.0 : 0.0;
                    plan.EnterpriseSpecialWaitBonus = (5.0 + playersAfterSelf * 2.0 + sharedBoost) * scale;
                    plan.Reason = "wait_high_enterprise_special_upgrade";
                }
                else if (oneStepFromAnySpec)
                {
                    // 距 L1/L2 特效差 1 级：温和留牌等待他人带升
                    plan.EnterpriseSpecialWaitBonus = (3.0 + playersAfterSelf * 1.5) * scale;
                    plan.Reason = "wait_next_enterprise_special_upgrade";
                }
            }

            var cons = ctx.Consumption;
            if (cons != null && cons.GoldReserveTarget > 0 && (self.Resources?.GoldVoucher ?? 0) < cons.GoldReserveTarget)
            {
                plan.ConsumptionWaitBonus = (4.0 + playersAfterSelf * 0.5) * scale;
                if (string.IsNullOrEmpty(plan.Reason)) plan.Reason = "wait_consumption_gold";
            }

            ctx.CharacterTiming = plan;
        }

        /// <summary>
        /// 第三层组合协同与持续区动态调价：
        /// 1. 扫描己方已进场持续区/奖励区/企业家区的公开描述，自动识别“你的影响力被移除/替换时叠标记或触发补偿”的通用触发器，
        ///    汇总为 RemoveOwnTriggerBonusPerUse 供第二层实时查表修正所有自拔动作；
        /// 2. 扫描手牌/弃牌/持续区，识别“未立起的持续放大器 + 自拔子角色”构筑互补，在 RolePreferences 中推动先立发动机、后打消耗卡。
        /// 100% 通用文本解析，绝不硬编码单卡，兼容官方与 DIY。
        /// </summary>
        private void EvaluateComboSynergyPlan(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            var self = obs?.Self;
            var plan = new ComboSynergyPlan();
            if (view == null || self == null)
            {
                ctx.ComboSynergy = plan;
                return;
            }

            int round = Math.Max(1, obs.Round);
            double placeRef = valueProfile?.GetEffectReferenceValue("influence.place") ?? 10.0;

            var activeZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var deckZoneIds = new HashSet<string>(StringComparer.Ordinal);
            if (view.ItemZones?.Zones != null)
            {
                foreach (var z in view.ItemZones.Zones)
                {
                    if (z?.Zone == null || z.Zone.OwnerPlayerId != self.PlayerId) continue;
                    string tpl = z.Zone.TemplateId ?? string.Empty;
                    string loc = z.Zone.LocalZoneId ?? string.Empty;
                    if (tpl == "core.zone.character_persistent" || tpl == "core.zone.player_rewards" || tpl == "core.zone.entrepreneur_cards")
                    {
                        activeZoneIds.Add(z.Zone.ZoneId);
                    }
                    else if (loc == "character_hand" || loc == "character_discard" || loc == "character_covered")
                    {
                        deckZoneIds.Add(z.Zone.ZoneId);
                    }
                }
            }

            double EstimateRemoveTriggerPerUnit(string rawText)
            {
                if (string.IsNullOrWhiteSpace(rawText)) return 0.0;
                bool mentionsRemoveTrigger =
                    (rawText.Contains("影响力被移除") || rawText.Contains("影响力被替换") || rawText.Contains("被移除或替换")) &&
                    (rawText.Contains("置于此牌") || rawText.Contains("标记") || rawText.Contains("获得") || rawText.Contains("放置"));
                if (!mentionsRemoveTrigger) return 0.0;

                // 2 标换 1 放（如多萝西计谋：[移卡标][移卡标]⇒[放]）按 placeRef / 2；单标换放按 placeRef；其他保底 4.5
                if (rawText.Contains("remove_card_marker][icon:core:rule.remove_card_marker") ||
                    rawText.Contains("2个标记") || rawText.Contains("两枚标记") || rawText.Contains("移除2"))
                {
                    return placeRef * 0.5;
                }
                if (rawText.Contains("place_influence") || rawText.Contains("rule.deploy") || rawText.Contains("放置"))
                {
                    return placeRef * 0.7;
                }
                return 4.5;
            }

            bool IsSelfRemoveCardText(string defId)
            {
                if (string.IsNullOrEmpty(defId)) return false;
                string[] keys =
                {
                    "core:character." + defId + ".strategy.detail",
                    "core:character." + defId + ".tactic.detail",
                    "core:settlement.character." + defId + ".strategy.description",
                    "core:settlement." + defId + ".strategy.description",
                    "core:condition." + defId + ".strategy",
                    "core:condition." + defId + ".tactic"
                };
                foreach (string k in keys)
                {
                    string t = ResolveText(k);
                    if (!string.IsNullOrWhiteSpace(t) &&
                        (t.Contains("remove_own_influence") || t.Contains("移除自己") || t.Contains("移除你的") || t.Contains("移除己方")))
                    {
                        return true;
                    }
                }
                return false;
            }

            string ResolveCharacterDetailText(string defId)
            {
                if (string.IsNullOrEmpty(defId)) return string.Empty;
                var parts = new List<string>();
                string[] keys =
                {
                    "core:character." + defId + ".tactic.detail",
                    "core:character." + defId + ".strategy.detail",
                    "core:settlement.character." + defId + ".tactic.description",
                    "core:settlement." + defId + ".tactic.description"
                };
                foreach (string k in keys)
                {
                    string t = ResolveText(k);
                    if (!string.IsNullOrWhiteSpace(t)) parts.Add(t);
                }
                return string.Join(" ", parts);
            }

            var inactiveEngineIds = new List<string>();
            var selfRemoveCardIds = new List<string>();

            if (view.ItemZones?.Items != null)
            {
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DefinitionId)) continue;
                    string defId = it.DefinitionId;
                    if (activeZoneIds.Contains(it.ZoneId))
                    {
                        double bonus = EstimateRemoveTriggerPerUnit(ResolveCharacterDetailText(defId));
                        if (bonus > 0.0)
                        {
                            plan.HasActiveRemoveOwnEngine = true;
                            plan.RemoveOwnTriggerBonusPerUse += bonus;
                        }
                    }
                    else if (deckZoneIds.Contains(it.ZoneId))
                    {
                        double potential = EstimateRemoveTriggerPerUnit(ResolveCharacterDetailText(defId));
                        if (potential > 0.0)
                        {
                            plan.HasInactiveRemoveOwnEngineInDeck = true;
                            if (!inactiveEngineIds.Contains(defId)) inactiveEngineIds.Add(defId);
                        }
                        if (IsSelfRemoveCardText(defId))
                        {
                            plan.SelfRemoveSourceCount++;
                            if (!selfRemoveCardIds.Contains(defId)) selfRemoveCardIds.Add(defId);
                        }
                    }
                }
            }

            // 保罗帮派循环已激活且场上有帮派时：移除己方帮派在城下免费补非帮派子并回收帮派，抵消自拔惩罚
            if (ctx.EntrepreneurPlan != null && ctx.EntrepreneurPlan.HasGangRecycleLoop && ctx.EntrepreneurPlan.DeployedGangCount > 0)
            {
                plan.HasActiveRemoveOwnEngine = true;
                plan.RemoveOwnTriggerBonusPerUse = Math.Max(plan.RemoveOwnTriggerBonusPerUse, placeRef);
            }

            // 跨回合盖牌/选牌先后顺序协同：有自拔卡组时，前中期优先立起持续放大器；立起后再拉高自拔卡优先级
            if (plan.HasInactiveRemoveOwnEngineInDeck && plan.SelfRemoveSourceCount >= 1 && round <= 6)
            {
                foreach (string engId in inactiveEngineIds)
                {
                    ctx.RolePreferences.TryGetValue(engId, out double prev);
                    ctx.RolePreferences[engId] = prev + 6.0;
                }
                if (!ctx.SynergyTags.Contains("synergy:remove_own_engine"))
                    ctx.SynergyTags.Add("synergy:remove_own_engine");
                plan.Summary = "prioritize_activate_remove_engine";
            }
            if (plan.HasActiveRemoveOwnEngine && selfRemoveCardIds.Count > 0)
            {
                foreach (string srcId in selfRemoveCardIds)
                {
                    ctx.RolePreferences.TryGetValue(srcId, out double prev);
                    ctx.RolePreferences[srcId] = prev + Math.Min(6.0, plan.RemoveOwnTriggerBonusPerUse);
                }
                if (!ctx.SynergyTags.Contains("synergy:remove_own_active"))
                    ctx.SynergyTags.Add("synergy:remove_own_active");
                plan.Summary = $"active_remove_bonus={plan.RemoveOwnTriggerBonusPerUse:F1}";
            }

            // 干员特派第三层动态估值（剩余回合复利衰减 × 牌库可退还基础弱卡稀释，严格不低于放弃特派保底 +1 分）
            int basicCharCount = 0;
            if (view.ItemZones?.Items != null)
            {
                var itemTypes = YC.Domain.Items.ItemTypeRegistry.CreateBuiltIn();
                foreach (var it in view.ItemZones.Items)
                {
                    if (it != null && deckZoneIds.Contains(it.ZoneId) &&
                        itemTypes.IsAssignableTo(it.TypeId, "core.basic_character_card"))
                    {
                        basicCharCount++;
                    }
                }
            }
            double dilution = basicCharCount >= 2 ? 1.00 : (basicCharCount == 1 ? 0.85 : 0.65);
            if (plan.RemoveOwnTriggerBonusPerUse > 0.0)
            {
                plan.RemoveOwnTriggerBonusPerUse *= ActiveTuning.RemoveOwnSynergyScale;
            }
            double timeFactor = GetOperatorDispatchTimeFactor(round, obs.Phase);
            double baseDispatchRef = ActiveProfile.GetEffectValue("operator.dispatch", round);
            double scoreFloor = ActiveProfile.GetBaseUnitPrice(AssetValueKind.Score);
            plan.OperatorDispatchUsesFactor = timeFactor;
            plan.OperatorDispatchExpectedValue = Math.Max(scoreFloor, baseDispatchRef * timeFactor * dilution);

            ctx.ComboSynergy = plan;
        }

        /// <summary>
        /// 第三层合法公开记牌器：仅读取 GameStateView 对本玩家合法公开的设施供应区、已建设施、
        /// 地图事件揭开状态、本人角色牌库循环计数与对手公开企业等级，绝不偷看任何隐藏信息。
        /// </summary>
        private void EvaluatePublicCardTracker(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            var self = obs?.Self;
            var tracker = new PublicCardTracker();
            if (view == null || self == null)
            {
                ctx.CardTracker = tracker;
                return;
            }

            bool ClassifyFacilityText(string defId, out bool isEntSpec, out bool isFreeMove, out bool isExtraBuild, out bool isWildcardRetirable, out FacilityCardDefinition def)
            {
                isEntSpec = false;
                isFreeMove = false;
                isExtraBuild = false;
                isWildcardRetirable = false;
                def = null;
                if (string.IsNullOrEmpty(defId)) return false;
                FacilityCardDatabase.TryGet(defId, out def);
                string txt = (def?.EffectText ?? string.Empty) + " " + (def?.Description ?? string.Empty);
                string resDesc = ResolveText("core:facility." + defId + ".description");
                if (!string.IsNullOrWhiteSpace(resDesc)) txt += " " + resDesc;

                bool isRainbow = def != null && string.Equals(def.Color?.Trim(), "rainbow", StringComparison.OrdinalIgnoreCase);
                if (isRainbow && (txt.Contains("回盒") || string.Equals(def.EffectType, "declaration", StringComparison.OrdinalIgnoreCase)))
                {
                    isWildcardRetirable = true;
                }
                if (string.IsNullOrWhiteSpace(txt)) return isWildcardRetirable;

                isEntSpec = txt.Contains("rule.enterprise_special") || txt.Contains("企业特效");
                isFreeMove = (txt.Contains("免费") && (txt.Contains("city_move") || txt.Contains("move_city") || txt.Contains("移动城市")));
                isExtraBuild = txt.Contains("入场时执行[icon:core:rule.build]") || txt.Contains("额外建设") || (txt.Contains("入场") && txt.Contains("rule.build"));
                return isEntSpec || isFreeMove || isExtraBuild || isWildcardRetirable;
            }

            // 检测本局是否启用感染者扩或包含万能可回盒过渡设施（如临时聚居点或同类 DIY 设施）
            var enabledExpansions = view.RuleConfiguration?.EnabledExpansionIds;
            if (enabledExpansions != null &&
                enabledExpansions.Any(e => string.Equals(e, "infected", StringComparison.OrdinalIgnoreCase)))
            {
                tracker.HasWildcardRetirableFacilityInGame = true;
            }

            // 1. 公开设施供应区记牌 + 高协同建筑资源成本提取
            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var supplyZoneIds = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    (z.Zone.TemplateId == "core.zone.facility_supply" ||
                                     (z.Zone.LocalZoneId ?? string.Empty).StartsWith("facility_supply", StringComparison.Ordinal)))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);

                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DefinitionId)) continue;
                    if (supplyZoneIds.Contains(it.ZoneId))
                    {
                        if (ClassifyFacilityText(it.DefinitionId, out bool isEntSpec, out bool isFreeMove, out bool isExtraBuild, out bool isWildRet, out var fDef))
                        {
                            if (isEntSpec) tracker.SupplyEnterpriseSpecialFacilityCount++;
                            if (isFreeMove) tracker.SupplyFreeMoveFacilityCount++;
                            if (isExtraBuild) tracker.SupplyExtraBuildFacilityCount++;
                            if (isWildRet)
                            {
                                tracker.SupplyWildcardRetirableCount++;
                                tracker.HasWildcardRetirableFacilityInGame = true;
                            }
                            if (fDef?.ResourceCost != null)
                            {
                                tracker.SupplyHighlightOriginiumCost = Math.Max(tracker.SupplyHighlightOriginiumCost, fDef.ResourceCost.Originium);
                                tracker.SupplyHighlightShardCost = Math.Max(tracker.SupplyHighlightShardCost, fDef.ResourceCost.OriginiumShard);
                                tracker.SupplyHighlightIronCost = Math.Max(tracker.SupplyHighlightIronCost, fDef.ResourceCost.Iron);
                            }
                        }
                    }
                }

                // 3. 本人角色牌库循环记牌（含流形等全部角色衍生卡）
                var ownHandZones = new HashSet<string>(StringComparer.Ordinal);
                var ownDiscardZones = new HashSet<string>(StringComparer.Ordinal);
                var ownCoveredZones = new HashSet<string>(StringComparer.Ordinal);
                var ownPersistZones = new HashSet<string>(StringComparer.Ordinal);
                foreach (var z in view.ItemZones.Zones)
                {
                    if (z?.Zone == null || z.Zone.OwnerPlayerId != self.PlayerId) continue;
                    string loc = z.Zone.LocalZoneId ?? string.Empty;
                    string tpl = z.Zone.TemplateId ?? string.Empty;
                    if (loc == "character_hand") ownHandZones.Add(z.Zone.ZoneId);
                    else if (loc == "character_discard") ownDiscardZones.Add(z.Zone.ZoneId);
                    else if (loc == "character_covered") ownCoveredZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_persistent") ownPersistZones.Add(z.Zone.ZoneId);
                }
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null) continue;
                    if (ownHandZones.Contains(it.ZoneId)) tracker.OwnHandCount++;
                    else if (ownDiscardZones.Contains(it.ZoneId)) tracker.OwnDiscardCount++;
                    else if (ownCoveredZones.Contains(it.ZoneId)) tracker.OwnCoveredCount++;
                    else if (ownPersistZones.Contains(it.ZoneId)) tracker.OwnPersistentCount++;
                }
                tracker.OwnTotalCharacterCount = tracker.OwnHandCount + tracker.OwnDiscardCount + tracker.OwnCoveredCount + tracker.OwnPersistentCount;
            }

            // 1b. 全图已建设施统计与本人面板占格追踪
            if (view.Map?.Facilities != null)
            {
                var ownOccupiedSlots = new HashSet<int>();
                foreach (var f in view.Map.Facilities)
                {
                    if (f == null || string.IsNullOrEmpty(f.FacilityCardId)) continue;
                    ClassifyFacilityText(f.FacilityCardId, out bool isEntSpec, out bool isFreeMove, out _, out bool isWildRet, out _);
                    if (isEntSpec) tracker.BuiltEnterpriseSpecialFacilityCount++;
                    if (isFreeMove) tracker.BuiltFreeMoveFacilityCount++;
                    if (f.PlayerId == self.PlayerId)
                    {
                        if (f.CityBoardSlotIndex >= 0) ownOccupiedSlots.Add(f.CityBoardSlotIndex);
                        if (isWildRet)
                        {
                            tracker.OwnBuiltWildcardRetirableCount++;
                            tracker.HasWildcardRetirableFacilityInGame = true;
                        }
                    }
                }
                tracker.OwnOccupiedBoardSlots = ownOccupiedSlots.Count;
            }

            // 2. 公开地图事件揭开状态记牌
            if (mapQuery?.Map?.Locations != null)
            {
                foreach (var loc in mapQuery.Map.Locations)
                {
                    if (loc == null) continue;
                    bool revealed = view.Map?.ResourceTokens?.Any(t => t != null && string.Equals(t.LocationId, loc.LocationId, StringComparison.Ordinal)) == true;
                    if (revealed)
                    {
                        tracker.RevealedEventCount++;
                    }
                    else
                    {
                        if (loc.IsRedZone || loc.EventColor == EventColor.Red) tracker.UnrevealedRedLocations++;
                        else if (loc.EventColor == EventColor.Yellow) tracker.UnrevealedYellowLocations++;
                        else tracker.UnrevealedGreenLocations++;
                    }
                }
            }

            // 4. 对手公开企业推进人数 & 场上共享安保标记记牌
            if (view.Players != null)
            {
                foreach (var pl in view.Players)
                {
                    if (pl == null || pl.PlayerId == self.PlayerId) continue;
                    var oppEnts = GetPlayerEnterpriseStates(view, pl.PlayerId);
                    foreach (var oe in oppEnts)
                    {
                        if (string.IsNullOrEmpty(oe.DefId) || oe.Level <= 0) continue;
                        tracker.OpponentEnterpriseActiveCounts.TryGetValue(oe.DefId, out int cnt);
                        tracker.OpponentEnterpriseActiveCounts[oe.DefId] = cnt + 1;
                    }
                }
            }
            if (view.Map?.Influences != null)
            {
                // PlayerId <= 0 或独立阵营标记即公共共享池影响力（如岩蹄安保影响力）
                tracker.TotalSharedSecurityMarkersOnBoard = view.Map.Influences.Count(inf => inf != null && inf.PlayerId <= 0);
            }

            ctx.CardTracker = tracker;
        }

        private bool IsSharedMarkerPoolEnterprise(string entDefId)
        {
            if (string.IsNullOrEmpty(entDefId)) return false;
            for (int lv = 1; lv <= 5; lv++)
            {
                string txt = ResolveText("core:" + entDefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".description");
                if (!string.IsNullOrWhiteSpace(txt) &&
                    (txt.Contains("stonehoove_security") || txt.Contains("安保影响力") || txt.Contains("公共标记") || txt.Contains("终身安保")))
                {
                    return true;
                }
            }
            return false;
        }

        private bool EnterpriseHasBuildSpecial(string entDefId)
        {
            if (string.IsNullOrEmpty(entDefId)) return false;
            for (int lv = 1; lv <= 5; lv++)
            {
                string txt = ResolveText("core:" + entDefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".description");
                if (!string.IsNullOrWhiteSpace(txt) &&
                    (txt.Contains("rule.build") || txt.Contains("免费建造") || txt.Contains("免费建设") || txt.Contains("进行1次建设")))
                {
                    return true;
                }
            }
            return false;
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
