using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Domain.CityStyles;
using YC.Domain.Facilities;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Strategic
{
    /// <summary>
    /// P5 长期取舍模型服务：
    /// 管理 T0-T6 关键节点更新，合并同一效果链中的脏标记，绝不偷看其他玩家隐藏企业/手牌，
    /// 输出可解释偏好、有效期限与失效切换条件（不输出未来命令序列）。
    /// </summary>
    public sealed class StrategicContextService
    {
        private readonly IMapQueryService mapQuery;
        private readonly ValueProfileService valueProfile;

        public StrategicContextService(IMapQueryService mapQuery, ValueProfileService valueProfile = null)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.valueProfile = valueProfile ?? new ValueProfileService();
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

            // T5 关键条件失效：主目标城市样式已被人抢先宣告（或从公开供应区消失）
            if (ctx.PrimaryStyleDirection != null && !string.IsNullOrEmpty(ctx.PrimaryStyleDirection.CityStyleId))
            {
                bool stillInSupply = IsStyleInPublicSupply(view, ctx.PrimaryStyleDirection.CityStyleId);
                if (!stillInSupply)
                    return StrategicTriggerNode.T5_ConditionInvalidated;
            }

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
                    break;
                case StrategicTriggerNode.T2_BeforeEntrance:
                case StrategicTriggerNode.T2b_AfterEntrance:
                    EvaluateStyleDirections(ctx, obs);
                    break;
                case StrategicTriggerNode.T3_RoundPrepare:
                case StrategicTriggerNode.T3b_BeforeCover:
                case StrategicTriggerNode.T4_OperatorDispatchReveal:
                case StrategicTriggerNode.T4b_CharacterSetChanged:
                    EvaluateRoundAndRolePreferences(ctx, obs);
                    break;
                case StrategicTriggerNode.T5_ConditionInvalidated:
                    HandleT5StyleInvalidation(ctx, obs);
                    break;
                case StrategicTriggerNode.T6_EndgameTransition:
                    ActivateT6EndgameTransition(ctx, obs);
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
                double score = def.Score * 15.0 - reqCount * 6.0;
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
                // 前期经营：适度偏好经济与部署类角色，不覆盖基础单价重复奖励
                ctx.RolePreferences["operator.elysium"] = 5.0;
                ctx.RolePreferences["operator.liskarm"] = 5.0;
                ctx.RolePreferences["operator.texas"] = 4.0;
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
            // 先保留统一基准估值，不针对单个昵称硬编码，按能力标签差异微调
            double score = 30.0;
            if (entDef.Contains("M13", StringComparison.OrdinalIgnoreCase)) score += 2.0; // 马丁城市化联动
            if (seatOrderIdx == 0) score += 1.5;
            return score;
        }

        private static double ScoreEnterpriseBaseline(string empDef, List<string> gaps)
        {
            if (string.IsNullOrEmpty(empDef) || empDef == "enterprise.none")
            {
                gaps?.Add("missing_enterprise_id");
                return 0.0;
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
