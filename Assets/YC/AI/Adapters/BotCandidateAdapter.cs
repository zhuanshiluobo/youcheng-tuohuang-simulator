using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Maps;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Adapters
{
    /// <summary>
    /// 将本人观察快照映射为全部当前合法命令候选（绝不绕过规则或访问隐藏状态）。
    /// 无可变调用状态（线程安全），具体候选生成委派给 Interaction / Route / ActionRound 构造器。
    /// </summary>
    public sealed class BotCandidateAdapter
    {
        private readonly IMapQueryService mapQuery;
        private readonly GameContentDefinitions publicDefinitions;
        private readonly EffectRegistry effectRegistry;
        private readonly ValueProfileService defaultValueProfile = new ValueProfileService();
        private readonly OneStepCityStyleEvaluator styleEvaluator;
        private readonly EffectSpecValuationAnalyzer specAnalyzer;
        private readonly EnterpriseAndFacilityValuationService entFacValuation;
        private readonly ContentCapabilityInspector capabilityInspector;
        private readonly Dictionary<string, (EventCardDefinition Card, EventCardChoice Choice, int Index)> eventOptionIndex;
        private readonly Dictionary<string, List<AbilitySourceDeclaration>> customRegionScoringDeclsByDefId;
        private readonly object regionControlCacheLock = new object();
        private readonly Dictionary<string, Dictionary<string, RegionControlObservation>> regionControlCache =
            new Dictionary<string, Dictionary<string, RegionControlObservation>>(StringComparer.Ordinal);
        private const int MaxRegionControlCacheEntries = 256;

        public BotCandidateAdapter(
            IMapQueryService mapQuery,
            GameContentDefinitions publicDefinitions = null,
            IGameplayTextCatalog textCatalog = null,
            EffectRegistry effectRegistry = null)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.publicDefinitions = publicDefinitions ?? effectRegistry?.ContentDefinitions ?? new GameContentDefinitions();
            this.effectRegistry = effectRegistry;
            if (this.effectRegistry != null)
                YC.Domain.Scoring.ScoringModifierQueryService.Register(this.effectRegistry);
            specAnalyzer = new EffectSpecValuationAnalyzer(this.mapQuery);
            styleEvaluator = new OneStepCityStyleEvaluator(this.publicDefinitions);
            entFacValuation = new EnterpriseAndFacilityValuationService(this.effectRegistry, specAnalyzer);
            capabilityInspector = new ContentCapabilityInspector(this.publicDefinitions, this.effectRegistry, specAnalyzer, entFacValuation);
            eventOptionIndex = BuildEventOptionIndex(this.publicDefinitions);
            customRegionScoringDeclsByDefId = BuildCustomRegionScoringDeclarationIndex(this.effectRegistry);
        }

        private static Dictionary<string, List<AbilitySourceDeclaration>> BuildCustomRegionScoringDeclarationIndex(EffectRegistry registry)
        {
            var map = new Dictionary<string, List<AbilitySourceDeclaration>>(StringComparer.Ordinal);
            var decls = registry?.GetAllAbilityDeclarationsSummary();
            if (decls == null || decls.Count == 0) return map;

            for (int i = 0; i < decls.Count; i++)
            {
                var d = decls[i];
                if (d == null || string.IsNullOrEmpty(d.DefinitionId) || d.Kind != "ruleQuery") continue;
                if (string.Equals(d.DefinitionId, YC.Domain.Influence.CompanyInfluenceRules.ContractDefinitionId, StringComparison.Ordinal))
                    continue;
                if (d.QueryKinds == null || !d.QueryKinds.Contains(YC.Domain.Scoring.ScoringModifierProtocol.QueryKind))
                    continue;
                if (d.AllowedOperations == null ||
                    (!d.AllowedOperations.Contains("scoring.influence_delta") &&
                     !d.AllowedOperations.Contains("scoring.tie_claim") &&
                     !d.AllowedOperations.Contains("scoring.region_value_delta")))
                {
                    continue;
                }

                if (!map.TryGetValue(d.DefinitionId, out var list))
                {
                    list = new List<AbilitySourceDeclaration>();
                    map[d.DefinitionId] = list;
                }
                list.Add(d);
            }
            return map;
        }

        private bool HasActiveCustomRegionScoringSource(GameStateView view)
        {
            if (customRegionScoringDeclsByDefId.Count == 0 || view?.ItemZones?.Items == null || view.ItemZones.Items.Count == 0)
                return false;

            var items = view.ItemZones.Items;
            var zones = view.ItemZones.Zones;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null || string.IsNullOrEmpty(item.DefinitionId)) continue;
                if (!customRegionScoringDeclsByDefId.TryGetValue(item.DefinitionId, out var decls)) continue;

                string templateId = null;
                if (zones != null && !string.IsNullOrEmpty(item.ZoneId))
                {
                    for (int z = 0; z < zones.Count; z++)
                    {
                        var zv = zones[z];
                        if (zv?.Zone != null && string.Equals(zv.Zone.ZoneId, item.ZoneId, StringComparison.Ordinal))
                        {
                            templateId = zv.Zone.TemplateId;
                            break;
                        }
                    }
                }

                string itemFace = item.LocalState?.Properties?.FirstOrDefault(p => p.Name == "activeFaceId")?.Value?.StringValue ?? string.Empty;
                for (int d = 0; d < decls.Count; d++)
                {
                    var decl = decls[d];
                    if (decl.EffectiveZones != null && decl.EffectiveZones.Count > 0 &&
                        (string.IsNullOrEmpty(templateId) || !decl.EffectiveZones.Contains(templateId)))
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(decl.ActiveFaceId) &&
                        !string.Equals(itemFace, decl.ActiveFaceId, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    return true;
                }
            }
            return false;
        }

        private string BuildRegionBoardSignature(GameStateView view)
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append(view.GameId ?? string.Empty).Append('|').Append(view.Round).Append('|');

            if (view.Players != null)
            {
                for (int i = 0; i < view.Players.Count; i++)
                {
                    var p = view.Players[i];
                    if (p == null) continue;
                    sb.Append(p.PlayerId).Append(':').Append(p.CityLocationId ?? string.Empty).Append(';');
                }
            }
            sb.Append('|');

            if (view.Map?.Influences != null)
            {
                var infList = new List<string>(view.Map.Influences.Count);
                for (int i = 0; i < view.Map.Influences.Count; i++)
                {
                    var inf = view.Map.Influences[i];
                    if (inf == null || inf.PlayerId <= 0) continue;
                    infList.Add((inf.SlotId ?? string.Empty) + ":" + inf.PlayerId);
                }
                infList.Sort(StringComparer.Ordinal);
                for (int i = 0; i < infList.Count; i++)
                    sb.Append(infList[i]).Append(',');
            }
            sb.Append('|');

            if (view.CompanyControl != null)
            {
                for (int i = 0; i < view.CompanyControl.Count; i++)
                {
                    var cc = view.CompanyControl[i];
                    if (cc == null || cc.Contribution == 0) continue;
                    sb.Append(cc.RegionId ?? string.Empty).Append(':').Append(cc.PlayerId).Append('=').Append(cc.Contribution).Append(';');
                }
            }
            sb.Append('|');

            if (view.ItemZones?.Items != null)
            {
                for (int i = 0; i < view.ItemZones.Items.Count; i++)
                {
                    var item = view.ItemZones.Items[i];
                    if (item == null || string.IsNullOrEmpty(item.DefinitionId)) continue;
                    if (!customRegionScoringDeclsByDefId.ContainsKey(item.DefinitionId)) continue;
                    string face = item.LocalState?.Properties?.FirstOrDefault(p => p.Name == "activeFaceId")?.Value?.StringValue ?? string.Empty;
                    sb.Append(item.ItemId).Append('@').Append(item.ZoneId).Append('#').Append(face).Append(';');
                }
            }

            return sb.ToString();
        }

        private void EnsureLightweightCustomRegionControl(CandidateEvaluationContext ctx)
        {
            var obs = ctx.Observation;
            var view = ctx.View;
            if (obs.RegionControlById != null || effectRegistry == null || view == null || view.Phase == GamePhase.Setup)
                return;
            if (!HasActiveCustomRegionScoringSource(view))
                return;

            string sig = BuildRegionBoardSignature(view);
            lock (regionControlCacheLock)
            {
                if (regionControlCache.TryGetValue(sig, out var cached))
                {
                    obs.RegionControlById = cached;
                    return;
                }
            }

            var preview = ctx.PreviewStateOrNull;
            if (preview == null) return;
            if (!effectRegistry.TryPreviewRegionScoringModifiers(preview, mapQuery, out var previewMap) ||
                previewMap == null || previewMap.Count == 0)
            {
                return;
            }

            var mapped = new Dictionary<string, RegionControlObservation>(StringComparer.Ordinal);
            foreach (var kv in previewMap)
            {
                var src = kv.Value;
                if (src == null || string.IsNullOrEmpty(src.RegionId)) continue;
                mapped[kv.Key] = new RegionControlObservation
                {
                    RegionId = src.RegionId,
                    ScoreValue = src.ScoreValue,
                    EffectiveCounts = src.EffectiveCounts != null ? new Dictionary<int, int>(src.EffectiveCounts) : new Dictionary<int, int>(),
                    CityCounts = src.CityCounts != null ? new Dictionary<int, int>(src.CityCounts) : new Dictionary<int, int>(),
                    TieClaimPlayerIds = src.TieClaimPlayerIds != null ? new List<int>(src.TieClaimPlayerIds) : new List<int>(),
                    TieWinValueDeltaByPlayer = src.TieWinValueDeltaByPlayer != null ? new Dictionary<int, int>(src.TieWinValueDeltaByPlayer) : new Dictionary<int, int>()
                };
            }

            if (mapped.Count > 0)
            {
                obs.RegionControlById = mapped;
                lock (regionControlCacheLock)
                {
                    if (regionControlCache.Count >= MaxRegionControlCacheEntries)
                        regionControlCache.Clear();
                    regionControlCache[sig] = mapped;
                }
            }
        }

        private static Dictionary<string, (EventCardDefinition Card, EventCardChoice Choice, int Index)> BuildEventOptionIndex(GameContentDefinitions defs)
        {
            var map = new Dictionary<string, (EventCardDefinition, EventCardChoice, int)>(StringComparer.Ordinal);
            if (defs?.Events == null) return map;
            foreach (var ev in defs.Events)
            {
                if (ev == null || string.IsNullOrEmpty(ev.CardId)) continue;
                if (ev.Choices != null)
                {
                    for (int i = 0; i < ev.Choices.Count; i++)
                    {
                        var ch = ev.Choices[i];
                        if (ch == null || string.IsNullOrEmpty(ch.ChoiceId)) continue;
                        try
                        {
                            string stableChoiceId = EventCardOptionIdFactory.CreateChoice(ev.CardId, ch.ChoiceId);
                            map[stableChoiceId] = (ev, ch, i);
                        }
                        catch (ArgumentException) { }
                        map[EventCardOptionIdFactory.Create(ev.CardId, i)] = (ev, ch, i);
                    }
                }
                int legacyCount = Math.Max(ev.ChoiceRewards?.Count ?? 0, ev.ChoiceDescriptions?.Count ?? 0);
                for (int i = 0; i < legacyCount; i++)
                {
                    string legacyId = EventCardOptionIdFactory.Create(ev.CardId, i);
                    if (!map.ContainsKey(legacyId))
                        map[legacyId] = (ev, null, i);
                }
            }
            return map;
        }

        public List<BotCandidate> EnumerateCandidates(
            BotObservation observation,
            CurrentOperationIntent intent = null,
            bool allowOptionalInsertions = true,
            ValueProfileService valueProfileService = null,
            StrategicContext strategicContext = null)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            if (observation.PublicDefinitions == null)
                observation.PublicDefinitions = publicDefinitions;

            var ctx = new CandidateEvaluationContext(
                observation,
                mapQuery,
                publicDefinitions,
                effectRegistry,
                eventOptionIndex,
                specAnalyzer,
                entFacValuation,
                capabilityInspector,
                styleEvaluator,
                valueProfileService ?? defaultValueProfile,
                strategicContext,
                intent,
                allowOptionalInsertions);
            EnsureLightweightCustomRegionControl(ctx);
            ctx.EnsureDynamicPricingBound();

            var view = ctx.View;
            var result = new List<BotCandidate>();

            // 1. 开放交互请求优先枚举
            if (observation.OpenRequests.Count > 0)
            {
                if (observation.OpenRequests.Count == 1)
                {
                    BotInteractionCandidateBuilder.EnumerateSingleOpenRequest(ctx, observation.OpenRequests[0], result);
                    return result;
                }

                var ordered = observation.GetOrderedOpenRequests();
                int idx = 0;
                foreach (var req in ordered)
                {
                    var reqCandidates = new List<BotCandidate>();
                    BotInteractionCandidateBuilder.EnumerateSingleOpenRequest(ctx, req, reqCandidates);
                    string prefix = $"r{idx++}:";
                    foreach (var cand in reqCandidates)
                    {
                        cand.CandidateId = prefix + cand.CandidateId;
                        result.Add(cand);
                    }
                }
                return result;
            }

            // 2. 等待其他玩家且非并行资源收集阶段
            if (view.WaitingForPlayerIds != null && view.WaitingForPlayerIds.Count > 0 && view.Phase != GamePhase.ResourceCollection)
            {
                return result;
            }

            // 3. 资源收集阶段
            if (view.Phase == GamePhase.ResourceCollection)
            {
                BotActionRoundCandidateBuilder.EnumerateResourceCollection(ctx, result);
                return result;
            }

            if (view.CurrentPlayerId != ctx.PlayerId)
            {
                return result;
            }

            // 4. 活跃结算/收尾窗口
            if (!string.IsNullOrEmpty(view.ActiveSettlementWindowId))
            {
                BotActionRoundCandidateBuilder.EnumerateSettlementWindow(ctx, result);
                return result;
            }

            // 5. 入场阶段空窗结束
            if (view.Phase == GamePhase.Entrance)
            {
                BotActionRoundCandidateBuilder.EnumerateEntranceEnd(ctx, result);
                return result;
            }

            // 6. 行动阶段（ActionRound1 / ActionRound2）
            if (view.Phase == GamePhase.ActionRound1 || view.Phase == GamePhase.ActionRound2)
            {
                if (ctx.Self.ActedMainActionThisTurn)
                {
                    BotActionRoundCandidateBuilder.EnumeratePostMainActionCandidates(ctx, result);
                    return result;
                }

                BotActionRoundCandidateBuilder.EnumerateActionRoundCandidates(ctx, result);
            }

            return result;
        }

        public double EstimateCharacterCardValue(GameStateView view, int playerId, string cardDefId, ValueProfileService valueProfile = null)
        {
            GameState preview = null;
            if (effectRegistry != null && view != null)
            {
                try
                {
                    preview = GameStateViewProjector.ToClientState(view);
                    if (preview.ContentDefinitions == null) preview.ContentDefinitions = publicDefinitions;
                    if (preview.EffectRuntime == null) preview.EffectRuntime = new EffectRuntimeState();
                }
                catch
                {
                    preview = null;
                }
            }
            return capabilityInspector.EstimateCharacterDefinitionValue(
                preview, view, playerId, cardDefId, valueProfile ?? defaultValueProfile, checkCurrentAffordability: false);
        }

        public static void TagBotActor(GameCommand cmd)
        {
            // 不往规则层注入干扰参数；由会话外部调用者或录像层识别 Bot
        }

        public static string ResolveCandidateDefinitionId(GameStateView view, InteractionView request, string candidateId)
        {
            return CandidateEvaluationContext.ResolveCandidateDefinitionId(view, request, candidateId);
        }
    }
}
