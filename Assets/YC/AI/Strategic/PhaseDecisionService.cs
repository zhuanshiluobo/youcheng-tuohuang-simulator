using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Domain.Cards;
using YC.Domain.Rules;

namespace YC.AI.Strategic
{
    /// <summary>
    /// P5 阶段选择调用接口：
    /// 复用公共数值、长期取舍与即时评分能力，统一处理企业家、企业、入场、抉择、盖放、干员特派获取与退还。
    /// 它只是调用接口，不是第三套独立规划模型。
    /// </summary>
    public sealed class PhaseDecisionService
    {
        private readonly TacticalDecisionService tactical;

        public PhaseDecisionService(TacticalDecisionService tactical)
        {
            this.tactical = tactical ?? throw new ArgumentNullException(nameof(tactical));
        }

        /// <summary>
        /// P5 统一阶段特征提供器：阶段决策不再绕过唯一评分器，仅向 ScoreCandidate 提供可归因的阶段特征增量。
        /// </summary>
        public double ComputePhaseAdjustment(
            BotObservation observation,
            BotCandidate candidate,
            StrategicContext strategicContext,
            ValueProfileService routeProfileSvc,
            out string sourceTag)
        {
            sourceTag = string.Empty;
            if (observation == null || candidate == null || string.IsNullOrEmpty(candidate.RequestKind))
                return 0.0;

            var req = observation.OpenRequests?.FirstOrDefault(r => r != null && r.InteractionId == candidate.RequestId);

            // 1. 企业家选择（T0）：按已评估组合期望分直接计入统一评分（不绕过选择器，不硬塞固定 10.0）
            if (candidate.RequestKind == EntrepreneurFlow.ChooseInteraction &&
                strategicContext?.EnterpriseComboScores != null &&
                strategicContext.EnterpriseComboScores.Count > 0)
            {
                string candDef = !string.IsNullOrEmpty(candidate.SourceId) ? candidate.SourceId : candidate.TargetId;
                double bestExpected = double.NegativeInfinity;
                for (int i = 0; i < strategicContext.EnterpriseComboScores.Count; i++)
                {
                    var e = strategicContext.EnterpriseComboScores[i];
                    if (e != null && string.Equals(e.EntrepreneurDefinitionId, candDef, StringComparison.Ordinal))
                    {
                        if (e.ExpectedScore > bestExpected) bestExpected = e.ExpectedScore;
                    }
                }
                if (!double.IsNegativeInfinity(bestExpected))
                {
                    sourceTag = "phase:T0_entrepreneur_combo";
                    return bestExpected;
                }
            }

            // 2. 初始企业选择（T1）：保留偏好序的微小决胜偏置，主价值仍由唯一评分器比较
            if (candidate.RequestKind == ExpansionSetupFlow.EnterpriseChoiceInteraction &&
                strategicContext?.PreferredEnterpriseIds != null &&
                strategicContext.PreferredEnterpriseIds.Count > 0 &&
                req != null &&
                candidate.OptionIds != null)
            {
                var prefIds = strategicContext.PreferredEnterpriseIds;
                int prefCount = prefIds.Count;
                double bonus = 0.0;
                for (int i = 0; i < candidate.OptionIds.Count; i++)
                {
                    string defId = BotCandidateAdapter.ResolveCandidateDefinitionId(observation.View, req, candidate.OptionIds[i]);
                    int rank = prefIds.IndexOf(defId);
                    if (rank >= 0)
                    {
                        bonus += (prefCount - rank) * 0.001;
                    }
                }
                if (bonus > 0.0)
                {
                    sourceTag = "phase:T1_enterprise_preference";
                    return bonus;
                }
            }

            // 3. 干员特派退还（T4）：基础角色牌可回收再利用，作为明确策略特征纳入统一评分
            if (candidate.RequestKind == "operator.dispatch.return" &&
                candidate.OptionIds != null &&
                observation.View?.ItemZones?.Items != null)
            {
                bool isBasic = observation.View.ItemZones.Items.Any(i =>
                    i != null &&
                    candidate.OptionIds.Contains(i.ItemId) &&
                    YC.Domain.Items.ItemTypeRegistry.CreateBuiltIn().IsAssignableTo(i.TypeId, "core.basic_character_card"));
                if (isBasic)
                {
                    sourceTag = "phase:T4_character_return";
                    return routeProfileSvc?.Profile?.FormulaTuning?.DispatchReturnBasicCardBonus ?? 8.0;
                }
            }

            return 0.0;
        }

        public bool TrySelectPhaseCandidate(
            BotObservation observation,
            IReadOnlyList<BotCandidate> candidates,
            StrategicContext strategicContext,
            InteractionLedger ledger,
            out BotCandidate chosen,
            out ScoreBreakdown breakdown)
        {
            chosen = null;
            breakdown = null;
            if (observation == null || candidates == null || candidates.Count == 0 || observation.OpenRequests.Count == 0)
                return false;

            var req = observation.SelectPrimaryOpenRequest();
            if (req == null) return false;

            var reqCandidates = candidates
                .Where(c => c != null && (string.IsNullOrEmpty(c.RequestId) || c.RequestId == req.InteractionId))
                .ToList();
            if (reqCandidates.Count == 0) return false;

            // 1. 企业家选择（T0）
            if (req.Kind == EntrepreneurFlow.ChooseInteraction && strategicContext?.EnterpriseComboScores?.Count > 0)
            {
                var bestEnt = strategicContext.EnterpriseComboScores
                    .GroupBy(e => e.EntrepreneurDefinitionId, StringComparer.Ordinal)
                    .Select(g => new { DefId = g.Key, BestExpected = g.Max(x => x.ExpectedScore) })
                    .OrderByDescending(x => x.BestExpected)
                    .Select(x => x.DefId)
                    .ToList();

                foreach (string targetDef in bestEnt)
                {
                    var match = reqCandidates.FirstOrDefault(c => c.SourceId == targetDef || c.TargetId == targetDef);
                    if (match != null)
                    {
                        chosen = match;
                        breakdown = new ScoreBreakdown
                        {
                            StrategicBonus = bestEnt.Count > 0 ? 10.0 : 0.0,
                            FinalScore = 10.0,
                            CoverageRatio = 1.0,
                            Sources = { "phase:T0_entrepreneur_combo" }
                        };
                        return true;
                    }
                }
            }

            // 2. 初始企业选择（T1）
            if (req.Kind == ExpansionSetupFlow.EnterpriseChoiceInteraction)
            {
                var prefIds = strategicContext?.PreferredEnterpriseIds;
                int prefCount = prefIds?.Count ?? 0;
                var scored = new List<(BotCandidate Candidate, ScoreBreakdown Breakdown, double Score)>();
                foreach (var c in reqCandidates)
                {
                    var bd = tactical.ScoreCandidate(observation, c, strategicContext, ledger, null);
                    double score = bd.FinalScore;
                    if (prefCount > 0 && c.OptionIds != null)
                    {
                        foreach (string optId in c.OptionIds)
                        {
                            string defId = BotCandidateAdapter.ResolveCandidateDefinitionId(observation.View, req, optId);
                            int rank = prefIds.IndexOf(defId);
                            if (rank >= 0)
                            {
                                score += (prefCount - rank) * 0.001;
                            }
                        }
                    }
                    scored.Add((c, bd, score));
                }
                var top = scored
                    .OrderByDescending(x => x.Score)
                    .ThenBy(x => x.Candidate.CandidateId, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (top.Candidate != null)
                {
                    chosen = top.Candidate;
                    breakdown = top.Breakdown ?? new ScoreBreakdown { FinalScore = top.Score, CoverageRatio = 1.0 };
                    breakdown.FinalScore = top.Score;
                    if (!breakdown.Sources.Contains("phase:T1_enterprise_preference"))
                        breakdown.Sources.Add("phase:T1_enterprise_preference");
                    return true;
                }
            }

            // 3. 干员特派接受/放弃与退还（T4）：避免把基础角色无条件弃置，优先退还弱牌或基础回收牌
            if (req.Kind == "operator.dispatch.return" || req.Kind == ExpansionSetupFlow.BasicCharacterInteraction)
            {
                double basicBonus = tactical.ResolveProfileForObservation(observation, strategicContext)?.Profile?.FormulaTuning?.DispatchReturnBasicCardBonus ?? 8.0;
                var ranked = reqCandidates.Select(c =>
                {
                    double score = tactical.ScoreCandidate(observation, c, strategicContext, ledger, null).FinalScore;
                    if (req.Kind == "operator.dispatch.return")
                    {
                        bool isBasic = observation.View.ItemZones?.Items?.Any(i =>
                            c.OptionIds.Contains(i.ItemId) &&
                            YC.Domain.Items.ItemTypeRegistry.CreateBuiltIn().IsAssignableTo(i.TypeId, "core.basic_character_card")) == true;
                        if (isBasic) score += basicBonus; // 基础牌可回收再利用，优先退还
                    }
                    return (Candidate: c, Score: score);
                }).OrderByDescending(x => x.Score).FirstOrDefault();

                if (ranked.Candidate != null)
                {
                    chosen = ranked.Candidate;
                    breakdown = new ScoreBreakdown
                    {
                        StrategicBonus = ranked.Score,
                        FinalScore = ranked.Score,
                        CoverageRatio = 1.0,
                        Sources = { "phase:T4_character_return" }
                    };
                    return true;
                }
            }

            // 4. 盖放选择（T3b）与企业家抉择（T3）及入场落点（T2）：统一交由 TacticalDecisionService 综合长期偏好与空间/数值评分
            return false;
        }
    }
}
