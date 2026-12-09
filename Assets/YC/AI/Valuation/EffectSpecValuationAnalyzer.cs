using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Harvest;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.AI.Valuation
{
    /// <summary>
    /// 纯只读结构化 EffectSpec 递归分析器：
    /// 直接解析编译后的 EffectSpec 树（Condition / Choice / AllocateEffects / Resource / Influence / Build / MoveCity / ItemTransfer 等），
    /// 彻底替代中文规则文本正则与散文字符串解析，对官方卡面与任意复杂嵌套 DIY 卡面一视同仁。
    /// </summary>
    public sealed class EffectSpecValuationAnalyzer
    {
        private const int MaxCacheEntries = 4096;
        private const int MaxRecursionDepth = 12;

        private static readonly ConcurrentDictionary<string, IMapQueryService> FallbackMapCache =
            new ConcurrentDictionary<string, IMapQueryService>(StringComparer.Ordinal);

        private readonly IMapQueryService defaultMapQuery;
        private readonly Dictionary<string, CandidateEffectSummary> cache =
            new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
        private readonly object cacheLock = new object();

        public EffectSpecValuationAnalyzer(IMapQueryService mapQuery = null)
        {
            defaultMapQuery = mapQuery;
        }

        private static readonly Dictionary<string, CandidateEffectSummary> BuiltinLuaBindings = BuildLuaBindingMap();

        private static Dictionary<string, CandidateEffectSummary> BuildLuaBindingMap()
        {
            var dict = new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
            foreach (var b in LuaCardValuationRegistry.BuildBuiltinBindings())
            {
                if (b != null && !string.IsNullOrEmpty(b.ContentId) && b.StaticSummary != null)
                {
                    dict[b.ContentId] = b.StaticSummary;
                }
            }
            return dict;
        }

        public static bool TryGetBuiltinLuaSummary(string contentId, out CandidateEffectSummary summary)
        {
            if (string.IsNullOrEmpty(contentId))
            {
                summary = null;
                return false;
            }
            return BuiltinLuaBindings.TryGetValue(contentId, out summary);
        }

        public CandidateEffectSummary AnalyzeSpecs(
            IList<EffectSpec> specs,
            GameStateView view,
            int selfPlayerId,
            int round,
            ValueProfileService valueProfile,
            bool isCleanupContext = false,
            bool defaultAsCost = false,
            string cacheKey = "",
            string sourceCategory = "",
            string sourceDefinitionId = "",
            EffectRegistry effectRegistry = null,
            GameState previewState = null,
            bool ignoreCurrentAffordability = false,
            bool preserveDirectConditionNetValue = false,
            IMapQueryService mapQuery = null)
        {
            var vp = valueProfile ?? new ValueProfileService();
            int effRound = Math.Max(1, round);
            var effMap = mapQuery ?? defaultMapQuery;
            string effCacheKey = string.IsNullOrEmpty(cacheKey)
                ? string.Empty
                : cacheKey + (ignoreCurrentAffordability ? "|ignAff" : "|liveAff") +
                  (preserveDirectConditionNetValue ? "|rawCond" : "|optCond") +
                  (effMap?.Map != null && !string.IsNullOrEmpty(effMap.Map.MapId) ? "|" + effMap.Map.MapId : string.Empty);

            if (!string.IsNullOrEmpty(effCacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, effCacheKey);
                lock (cacheLock)
                {
                    if (cache.TryGetValue(fullKey, out var cached))
                    {
                        return CloneSummary(cached);
                    }
                }
            }

            var result = new CandidateEffectSummary
            {
                SourceCategory = sourceCategory ?? string.Empty,
                SourceDefinitionId = sourceDefinitionId ?? string.Empty,
                CoverageLevel = ValuationCoverageLevel.Full
            };

            if (specs == null || specs.Count == 0)
            {
                if (TryGetBuiltinLuaSummary(sourceDefinitionId, out var fallbackLua))
                {
                    CopySummaryInto(fallbackLua, result);
                }
                return result;
            }

            var ctx = new AnalysisContext
            {
                View = view,
                SelfPlayerId = selfPlayerId,
                SelfPlayer = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId),
                Round = effRound,
                ValueProfile = vp,
                IsCleanupContext = isCleanupContext,
                DefaultAsCost = defaultAsCost,
                EffectRegistry = effectRegistry,
                PreviewState = previewState,
                IgnoreCurrentAffordability = ignoreCurrentAffordability,
                PreserveDirectConditionNetValue = preserveDirectConditionNetValue,
                PendingCostDelta = new AssetDelta(),
                MapQuery = effMap
            };
            ctx.VirtualSupplyRemaining = ignoreCurrentAffordability ? 20 : (ctx.SelfPlayer?.InfluenceSupply ?? 20);

            bool anyQuantified = false;
            bool anyUncovered = false;
            for (int i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                if (spec == null) continue;
                var piece = EvaluateSingleSpec(spec, ctx, depth: 0, out bool pieceQuantified, out bool pieceUncovered);
                if (piece != null)
                {
                    MergeSummary(result, piece);
                }
                anyQuantified |= pieceQuantified;
                anyUncovered |= pieceUncovered;
            }

            // 同一次调用内「强定落点于己方已知单点 + 移动自己影响力」物理去重与滞留折损（如拓荒者据点：先脚下放 2 再移走 X 枚）
            int totalPinned = 0;
            foreach (int c in ctx.PinnedLocationPlacements.Values)
            {
                totalPinned += c;
            }
            if (totalPinned > 0)
            {
                int rescued = Math.Min(totalPinned, Math.Max(0, result.SelfDelta.MoveInfluenceCount));
                if (rescued > 0)
                {
                    result.SelfDelta.MoveInfluenceCount -= rescued;
                }
                int stranded = totalPinned - rescued;
                if (stranded > 0 && !ctx.IgnoreCurrentAffordability)
                {
                    double placeVal = Math.Max(0.0, ctx.ValueProfile.GetEffectValue("influence.place", ctx.Round));
                    result.MechanismScoreBonus -= stranded * (placeVal * 0.60);
                    string cityLoc = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
                    if (!string.IsNullOrEmpty(cityLoc) && ctx.PinnedLocationPlacements.ContainsKey(cityLoc))
                    {
                        var mqPin = ResolveMapQuery(ctx);
                        var cityDef = mqPin?.Map?.Locations?.FirstOrDefault(l => l != null && string.Equals(l.LocationId, cityLoc, StringComparison.Ordinal));
                        bool cityIsRed = cityDef != null && cityDef.IsRedZone;
                        int ownAtCity = view?.Map?.Influences?.Count(inf =>
                            inf != null && inf.PlayerId == selfPlayerId &&
                            string.Equals(inf.LocationId, cityLoc, StringComparison.Ordinal) &&
                            inf.OwnerSubject?.SubjectType != "company") ?? 0;
                        if (!cityIsRed || ownAtCity > 0)
                        {
                            result.MechanismScoreBonus -= stranded * 1.5;
                        }
                    }
                }
            }
            if (!ctx.IgnoreCurrentAffordability && result.SelfDelta.MoveInfluenceCount > 0 && view?.Map?.Influences != null)
            {
                int ownOnBoard = view.Map.Influences.Count(inf =>
                    inf != null && inf.PlayerId == selfPlayerId && inf.OwnerSubject?.SubjectType != "company");
                int maxMovable = ownOnBoard + Math.Max(0, totalPinned);
                if (result.SelfDelta.MoveInfluenceCount > maxMovable)
                {
                    result.SelfDelta.MoveInfluenceCount = maxMovable;
                }
            }

            if (!anyQuantified && anyUncovered)
            {
                if (TryGetBuiltinLuaSummary(sourceDefinitionId, out var luaFallback))
                {
                    CopySummaryInto(luaFallback, result);
                }
                else
                {
                    result.CoverageLevel = ValuationCoverageLevel.Uncovered;
                }
            }
            else if (anyUncovered)
            {
                result.CoverageLevel = ValuationCoverageLevel.Partial;
            }
            else
            {
                result.CoverageLevel = ValuationCoverageLevel.Full;
            }

            if (!string.IsNullOrEmpty(effCacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, effCacheKey);
                lock (cacheLock)
                {
                    if (cache.Count >= MaxCacheEntries)
                    {
                        cache.Clear();
                    }
                    cache[fullKey] = CloneSummary(result);
                }
            }

            return result;
        }

        public static double EvaluateSummaryNetValue(
            CandidateEffectSummary summary,
            ValueProfileService valueProfile,
            GameStateView view,
            int selfPlayerId,
            int round,
            double overflowActionValue = 10.0)
        {
            if (summary == null || valueProfile == null) return 0.0;
            int r = Math.Max(1, round);
            var self = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId);
            double assetVal = r >= 7
                ? valueProfile.EvaluateEndgameRoundingDelta(self?.Resources, summary.SelfDelta).TotalValue
                : valueProfile.EvaluateDelta(summary.SelfDelta, r, summary.IsExchange, summary.IncludesWholeActionBudget).TotalValue;

            // EvaluateDelta 默认不计行动预算；统一将效果内净补出来的动数按长期规划溢出动数用途的实际价值估算。
            double effOverflow = Math.Max(5.0, overflowActionValue);
            double extraBudgetVal = 0.0;
            if (summary.SelfDelta != null)
            {
                if (!summary.IncludesWholeActionBudget)
                {
                    if (summary.ExtraActionCount > 0)
                    {
                        extraBudgetVal += summary.ExtraActionCount * effOverflow;
                        if (summary.SelfDelta.MainActionCount > summary.ExtraActionCount)
                            extraBudgetVal += (summary.SelfDelta.MainActionCount - summary.ExtraActionCount) * valueProfile.GetEffectValue("action.main", r);
                    }
                    else
                    {
                        if (summary.SelfDelta.MainActionCount > 0)
                            extraBudgetVal += summary.SelfDelta.MainActionCount * valueProfile.GetEffectValue("action.main", r);
                        if (summary.SelfDelta.BuildFacilityCount > 0 && summary.SelfDelta.Score == 0 && !summary.ConsumesMainAction)
                            extraBudgetVal += summary.SelfDelta.BuildFacilityCount * effOverflow;
                    }
                }
                else if (summary.SelfDelta.MainActionCount > 1)
                {
                    // 1 换 >=2 主行动（如 1 特换 2 动）：第 1 动覆盖 action.main，多出部分按溢出动数折算差值
                    double mainRef = valueProfile.GetEffectValue("action.main", r);
                    extraBudgetVal += (summary.SelfDelta.MainActionCount - 1) * (effOverflow - mainRef);
                }
            }

            double oppHarmBonus = 0.0;
            if (summary.DirectPlayerImpacts != null && summary.DirectPlayerImpacts.Count > 0)
            {
                foreach (var imp in summary.DirectPlayerImpacts)
                {
                    if (imp == null || imp.TargetPlayerId <= 0 || imp.TargetPlayerId == selfPlayerId || imp.IsUnknownAmount)
                        continue;
                    double oppV = valueProfile.EvaluateDelta(imp.TargetDelta, r, isExchange: false).TotalValue;
                    if (oppV < 0) oppHarmBonus += (-oppV) * valueProfile.Profile.OpponentHarmWeight;
                    else if (oppV > 0) oppHarmBonus -= oppV * valueProfile.Profile.OpponentHarmWeight * 0.6;
                }
            }

            return assetVal + extraBudgetVal + summary.MechanismScoreBonus + oppHarmBonus;
        }

        public static bool CanAffordDelta(ResourceSet resources, AssetDelta delta)
        {
            if (delta == null) return true;
            if (resources == null)
            {
                return delta.GoldVoucher >= 0 && delta.Originium >= 0 && delta.OriginiumShard >= 0 &&
                       delta.Iron >= 0 && delta.PureOriginium >= 0 && delta.Score >= 0;
            }
            if (delta.GoldVoucher < 0 && resources.GoldVoucher < -delta.GoldVoucher) return false;
            if (delta.Originium < 0 && resources.Originium < -delta.Originium) return false;
            if (delta.OriginiumShard < 0 && resources.OriginiumShard < -delta.OriginiumShard) return false;
            if (delta.Iron < 0 && resources.Iron < -delta.Iron) return false;
            if (delta.PureOriginium < 0 && resources.PureOriginium < -delta.PureOriginium) return false;
            return true;
        }

        /// <summary>
        /// 从活跃交互请求的 OwnerEffectId 溯源 EffectSpec 树（当 EffectRegistry 可用时），并结合 PromptParameters
        /// 结构化字段进行条件式 / 分配式 / 选择式的无正则估值。
        /// </summary>
        public bool TryAnalyzeOpenRequest(
            EffectRegistry registry,
            GameState previewState,
            GameStateView view,
            InteractionView request,
            int playerId,
            int round,
            ValueProfileService valueProfile,
            out CandidateEffectSummary summary)
        {
            summary = null;
            if (view == null || request == null) return false;

            // 先尝试通过 EffectRegistry 溯源到所属能力/企业家/企业/设施/事件根节点预览 EffectSpec 树
            if (registry != null && previewState != null && !string.IsNullOrEmpty(request.OwnerEffectId))
            {
                if (TryResolveOwningSpecsFromView(registry, previewState, view, request.OwnerEffectId, playerId, out var specs, out bool isCleanup))
                {
                    var matchedSpec = LocateSubSpecForRequest(specs, request);
                    if (matchedSpec != null)
                    {
                        var single = new[] { matchedSpec };
                        summary = AnalyzeSpecs(
                            single,
                            view,
                            playerId,
                            round,
                            valueProfile,
                            isCleanupContext: isCleanup,
                            defaultAsCost: false,
                            cacheKey: string.Empty,
                            sourceCategory: request.Kind,
                            sourceDefinitionId: request.OwnerEffectId,
                            effectRegistry: registry,
                            previewState: previewState,
                            ignoreCurrentAffordability: false,
                            preserveDirectConditionNetValue: matchedSpec.EffectTypeId == EffectTypeIds.Condition);
                        if (summary != null && summary.CoverageLevel == ValuationCoverageLevel.Full)
                        {
                            return true;
                        }
                    }
                }
            }

            // 兜底：当企业/科室 arrival_reward 条件式脱离父升级节点直接以 core:condition.<abilityId> 提示时，按 abilityId 预览
            if (registry != null && previewState != null && !string.IsNullOrEmpty(request.PromptKey))
            {
                string promptAbilityId = request.PromptKey.StartsWith("core:condition.", StringComparison.Ordinal)
                    ? request.PromptKey.Substring("core:condition.".Length)
                    : string.Empty;
                if (!string.IsNullOrEmpty(promptAbilityId) &&
                    registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, string.Empty, promptAbilityId, out var directEntSpecs) &&
                    directEntSpecs != null && directEntSpecs.Count > 0)
                {
                    var matchedSpec = LocateSubSpecForRequest(directEntSpecs, request) ?? directEntSpecs[0];
                    if (matchedSpec != null)
                    {
                        summary = AnalyzeSpecs(
                            new[] { matchedSpec },
                            view,
                            playerId,
                            round,
                            valueProfile,
                            isCleanupContext: false,
                            defaultAsCost: false,
                            cacheKey: string.Empty,
                            sourceCategory: request.Kind,
                            sourceDefinitionId: promptAbilityId,
                            effectRegistry: registry,
                            previewState: previewState,
                            ignoreCurrentAffordability: false,
                            preserveDirectConditionNetValue: matchedSpec.EffectTypeId == EffectTypeIds.Condition);
                        if (summary != null && summary.CoverageLevel == ValuationCoverageLevel.Full)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private sealed class AnalysisContext
        {
            public GameStateView View;
            public PlayerStateView SelfPlayer;
            public int SelfPlayerId;
            public int Round;
            public ValueProfileService ValueProfile;
            public bool IsCleanupContext;
            public bool DefaultAsCost;
            public int VirtualSupplyRemaining;
            public EffectRegistry EffectRegistry;
            public GameState PreviewState;
            public bool IgnoreCurrentAffordability;
            public bool PreserveDirectConditionNetValue;
            public AssetDelta PendingCostDelta;
            public IMapQueryService MapQuery;
            public Dictionary<string, int> PinnedLocationPlacements = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private CandidateEffectSummary EvaluateSingleSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary { CoverageLevel = ValuationCoverageLevel.Full };
            if (spec == null) return s;

            if (depth > MaxRecursionDepth)
            {
                hasUncovered = true;
                s.CoverageLevel = ValuationCoverageLevel.Partial;
                s.CoverageGaps.Add("recursion_depth_limit:" + spec.EffectTypeId);
                return s;
            }

            string typeId = spec.EffectTypeId ?? string.Empty;
            var args = spec.NormalizedArguments;
            bool hasContinuation = !string.IsNullOrEmpty(spec.CompletionHandlerId);

            // 1. 条件式（effect.flow.condition）
            if (typeId == EffectTypeIds.Condition)
            {
                return EvaluateConditionSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 2. 分支选择式（effect.flow.choice）— 串入同一 if/else-if 链避免落入兜底 else，同时流向 CompletionHandlerId 与 Children
            else if (typeId == LuaDomainEffectTypeIds.Choice)
            {
                s = EvaluateChoiceSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 3. 有序次数分配（effect.flow.allocate_effects）
            else if (typeId == AllocationEffects.TypeId)
            {
                return EvaluateAllocationSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 4. 收尾包装节点（effect.character.content.cleanup_offer）
            else if (typeId == CharacterContentEffectExecutor.CleanupOfferTypeId)
            {
                if (spec.NestedEffectGroups != null && spec.NestedEffectGroups.Count > 0)
                {
                    var prevCleanup = ctx.IsCleanupContext;
                    ctx.IsCleanupContext = true;
                    try
                    {
                        return EvaluateSpecList(spec.NestedEffectGroups[0], ctx, depth + 1, out quantified, out hasUncovered);
                    }
                    finally
                    {
                        ctx.IsCleanupContext = prevCleanup;
                    }
                }
                return s;
            }

            // 5. 资源获取 / 支付 / 对手资源 / 分数增减 / 资源兑换
            else if (typeId == ResourceEffectTypeIds.Gain)
            {
                int targetPid = ReadPlayerArg(args, "executingPlayer", ReadPlayerArg(args, "player", ctx.SelfPlayerId));
                int amount = ReadInt(args, "amount", 0);
                if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount != 0)
                {
                    int signed = ctx.DefaultAsCost ? -Math.Abs(amount) : amount;
                    if (targetPid == ctx.SelfPlayerId)
                    {
                        s.SelfDelta.AddResource(rt, signed);
                        quantified = true;
                    }
                    else if (targetPid > 0)
                    {
                        AddOpponentDelta(s, targetPid, d => d.AddResource(rt, signed));
                        quantified = true;
                    }
                }
            }
            else if (typeId == ResourceEffectTypeIds.GainOpponents)
            {
                int amount = ReadInt(args, "amount", 0);
                if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount != 0 && ctx.View?.Players != null)
                {
                    foreach (var pl in ctx.View.Players)
                    {
                        if (pl == null || pl.PlayerId == ctx.SelfPlayerId) continue;
                        AddOpponentDelta(s, pl.PlayerId, d => d.AddResource(rt, amount));
                    }
                    quantified = true;
                }
            }
            else if (typeId == ResourceEffectTypeIds.Pay)
            {
                s.IsExchange = true;
                var costNode = GetProp(args, "cost");
                if (costNode?.Kind == NormalizedValueKind.Object && costNode.Properties != null && costNode.Properties.Count > 0)
                {
                    foreach (var p in costNode.Properties)
                    {
                        if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                        {
                            s.SelfDelta.AddResource(rt, -(int)p.Value.IntegerValue);
                            quantified = true;
                        }
                    }
                }
                if (ResourcePaymentDemandParser.IsTotal(args))
                {
                    int totalAmt = ReadInt(args, "amount", 0);
                    var allowed = GetProp(args, "allowedResourceTypes");
                    if (totalAmt > 0 && allowed?.Kind == NormalizedValueKind.Array && allowed.Items != null)
                    {
                        ApplyFlexibleBasicCost(s.SelfDelta, totalAmt, allowed.Items, ctx);
                        quantified = true;
                    }
                }
                else
                {
                    int amount = ReadInt(args, "amount", 0);
                    if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount > 0)
                    {
                        s.SelfDelta.AddResource(rt, -amount);
                        quantified = true;
                    }
                }
            }
            else if (typeId == ResourceEffectTypeIds.GainScore)
            {
                int targetPid = ReadPlayerArg(args, "executingPlayer", ReadPlayerArg(args, "player", ctx.SelfPlayerId));
                int amount = ReadInt(args, "amount", 0);
                int signed = ctx.DefaultAsCost ? -Math.Abs(amount) : amount;
                if (targetPid == ctx.SelfPlayerId)
                {
                    s.SelfDelta.Score += signed;
                    quantified = true;
                }
                else if (targetPid > 0)
                {
                    AddOpponentDelta(s, targetPid, d => d.Score += signed);
                    quantified = true;
                }
            }
            else if (typeId == LuaDomainEffectTypeIds.LoseScore)
            {
                int targetPid = ReadPlayerArg(args, "player", ReadPlayerArg(args, "targetPlayer", ctx.SelfPlayerId));
                int amount = Math.Abs(ReadInt(args, "amount", 0));
                if (targetPid == ctx.SelfPlayerId)
                {
                    s.SelfDelta.Score -= amount;
                    quantified = true;
                }
                else if (targetPid > 0)
                {
                    AddOpponentDelta(s, targetPid, d => d.Score -= amount);
                    quantified = true;
                }
            }
            else if (typeId == ResourceLossEffectExecutor.TypeId)
            {
                int targetPid = ReadPlayerArg(args, "targetPlayer", ctx.SelfPlayerId);
                int amount = Math.Abs(ReadInt(args, "amount", 0));
                if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount > 0)
                {
                    if (targetPid == ctx.SelfPlayerId)
                    {
                        s.SelfDelta.AddResource(rt, -amount);
                        quantified = true;
                    }
                    else if (targetPid > 0)
                    {
                        AddOpponentDelta(s, targetPid, d => d.AddResource(rt, -amount));
                        quantified = true;
                    }
                }
            }
            else if (typeId == ResourceExchangeFlow.TypeId)
            {
                s.IsExchange = true;
                if (TryParseResourceType(ReadString(args, "resourceType"), out var fromType) &&
                    TryParseResourceType(ReadString(args, "receiveResourceType"), out var toType))
                {
                    int rate = Math.Max(1, ReadInt(args, "rate", 1));
                    int stock = ctx.IgnoreCurrentAffordability ? 3 : (ctx.SelfPlayer?.Resources?.Get(fromType) ?? 1);
                    int estUnits = Math.Min(stock, 3);
                    if (estUnits > 0)
                    {
                        s.SelfDelta.AddResource(fromType, -estUnits);
                        s.SelfDelta.AddResource(toType, estUnits * rate);
                    }
                    else
                    {
                        s.SelfDelta.AddResource(fromType, -1);
                        s.SelfDelta.AddResource(toType, rate);
                    }
                    quantified = true;
                }
            }
            else if (typeId == LuaDomainEffectTypeIds.ResourceSell)
            {
                s.IsExchange = true;
                s.MechanismScoreBonus += EstimateBestResourceSaleGain(ctx);
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.ResourceDiscount)
            {
                int disc = Math.Max(1, ReadInt(args, "amount", 1));
                s.MechanismScoreBonus += disc * 3.0;
                quantified = true;
            }
            else if (typeId == ContentPrimitiveEffectExecutor.ChooseResources)
            {
                int amt = Math.Max(1, ReadInt(args, "amount", ReadInt(args, "count", 1)));
                var bestType = PickHighestValueAllowedResource(args, ctx);
                s.SelfDelta.AddResource(bestType, ctx.DefaultAsCost ? -amt : amt);
                quantified = true;
            }

            // 6. 影响力操作
            else if (typeId == InfluenceEffectTypeIds.PlaceInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                var ownerObj = GetProp(args, "ownerSubject");
                string subjType = ownerObj?.Kind == NormalizedValueKind.Object ? ReadString(ownerObj, "subjectType") : "player";
                if (string.IsNullOrEmpty(subjType) || string.Equals(subjType, "player", StringComparison.OrdinalIgnoreCase))
                {
                    if (ctx.DefaultAsCost)
                    {
                        s.SelfDelta.PlaceInfluenceCount -= count;
                    }
                    else
                    {
                        string targetLocId = ReadString(args, "targetLocationId");
                        if (string.IsNullOrEmpty(targetLocId)) targetLocId = ReadString(args, "locationId");
                        int capLimited = count;
                        if (!string.IsNullOrEmpty(targetLocId) && !ctx.IgnoreCurrentAffordability && ctx.View?.Map != null)
                        {
                            var mqLoc = ResolveMapQuery(ctx);
                            var locDef = mqLoc?.Map?.Locations?.FirstOrDefault(l => l != null && string.Equals(l.LocationId, targetLocId, StringComparison.Ordinal));
                            if (locDef != null)
                            {
                                int existing = ctx.View.Map.Influences?.Count(inf => inf != null && string.Equals(inf.LocationId, targetLocId, StringComparison.Ordinal)) ?? 0;
                                ctx.PinnedLocationPlacements.TryGetValue(targetLocId, out int alreadyPinned);
                                int freeSlots = Math.Max(0, locDef.InfluenceSlotCount - existing - alreadyPinned);
                                capLimited = Math.Min(count, freeSlots);
                            }
                        }

                        int usable = Math.Min(capLimited, Math.Max(0, ctx.VirtualSupplyRemaining));
                        ctx.VirtualSupplyRemaining = Math.Max(0, ctx.VirtualSupplyRemaining - usable);
                        s.SelfDelta.PlaceInfluenceCount += usable;
                        if (!string.IsNullOrEmpty(targetLocId) && usable > 0)
                        {
                            ctx.PinnedLocationPlacements.TryGetValue(targetLocId, out int curPin);
                            ctx.PinnedLocationPlacements[targetLocId] = curPin + usable;
                        }
                    }
                    quantified = true;
                }
                else
                {
                    // 非玩家共享/公司标记（如安保影响力或 DIY 阵营标记）
                    string companyId = ReadString(ownerObj, "definitionId");
                    if (string.IsNullOrEmpty(companyId)) companyId = ReadString(ownerObj, "instanceId");
                    double sharedVal = !string.IsNullOrEmpty(companyId)
                        ? ctx.ValueProfile.GetSpecialMarkerValue(companyId, ctx.Round)
                        : 0.0;
                    s.MechanismScoreBonus += count * (sharedVal > 0.0 ? sharedVal : ctx.ValueProfile.GetEffectValue("influence.place", ctx.Round) * 0.45);
                    quantified = true;
                }
            }
            else if (typeId == InfluenceEffectTypeIds.RemoveInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                string filter = ReadString(args, "subjectFilter");
                bool isSelfTarget = string.Equals(filter, "self", StringComparison.OrdinalIgnoreCase);
                if (!isSelfTarget && string.Equals(filter, string.Empty, StringComparison.Ordinal))
                {
                    string targetInfId = ReadRefOrString(args, "targetInfluence");
                    if (!string.IsNullOrEmpty(targetInfId) && ctx.View?.Map?.Influences != null)
                    {
                        var inf = ctx.View.Map.Influences.FirstOrDefault(i => i != null && string.Equals(i.InfluenceId, targetInfId, StringComparison.Ordinal));
                        if (inf != null && inf.PlayerId == ctx.SelfPlayerId) isSelfTarget = true;
                    }
                }

                if (isSelfTarget)
                {
                    if (ctx.IsCleanupContext)
                        s.SelfDelta.DelayedRemoveOwnInfluenceCount += count;
                    else
                        s.SelfDelta.RemoveOwnInfluenceCount += count;
                    quantified = true;
                }
                else
                {
                    int oppCount = ctx.IgnoreCurrentAffordability
                        ? count
                        : (ctx.View?.Map?.Influences != null
                            ? ctx.View.Map.Influences.Count(i => i != null && i.PlayerId > 0 && i.PlayerId != ctx.SelfPlayerId)
                            : count);
                    int ownCount = ctx.IgnoreCurrentAffordability
                        ? count
                        : (ctx.View?.Map?.Influences != null
                            ? ctx.View.Map.Influences.Count(i => i != null && i.PlayerId == ctx.SelfPlayerId)
                            : 0);
                    int takeOpp = Math.Min(count, oppCount);
                    if (takeOpp > 0)
                    {
                        s.SelfDelta.RemoveInfluenceCount += takeOpp;
                    }
                    if (!spec.AllowDecline && count > takeOpp && ownCount > 0 &&
                        !string.Equals(filter, "opponent", StringComparison.OrdinalIgnoreCase))
                    {
                        int forcedOwn = Math.Min(count - takeOpp, ownCount);
                        if (ctx.IsCleanupContext)
                            s.SelfDelta.DelayedRemoveOwnInfluenceCount += forcedOwn;
                        else
                            s.SelfDelta.RemoveOwnInfluenceCount += forcedOwn;
                    }
                    quantified = true;
                }
            }
            else if (typeId == InfluenceEffectTypeIds.ReplaceInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                string filter = ReadString(args, "subjectFilter");
                if (string.Equals(filter, "self", StringComparison.OrdinalIgnoreCase))
                {
                    // 替换自己的影响力不等于替换对手；保底视为 0~微调（帮派循环由第三层叠加）
                    s.MechanismScoreBonus += 1.0 * count;
                }
                else
                {
                    int usable = Math.Min(count, Math.Max(0, ctx.VirtualSupplyRemaining));
                    ctx.VirtualSupplyRemaining = Math.Max(0, ctx.VirtualSupplyRemaining - usable);
                    s.SelfDelta.ReplaceInfluenceCount += usable;
                    if (count > usable)
                    {
                        s.SelfDelta.RemoveInfluenceCount += (count - usable);
                    }
                }
                quantified = true;
            }
            else if (typeId == InfluenceEffectTypeIds.MoveInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                s.SelfDelta.MoveInfluenceCount += count;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.PlaceRoad)
            {
                s.SelfDelta.PlaceInfluenceCount += 1;
                quantified = true;
            }
            else if (typeId == ContentPrimitiveEffectExecutor.ClearRouteRoad)
            {
                EvaluateClearRouteRoadSpec(args, ctx, s);
                quantified = true;
            }

            // 7. 设施、城市移动、探索、收集、主行动
            else if (typeId == FacilityEntryEffectTypeIds.Build)
            {
                string payMode = ReadString(args, "paymentMode", "auto");
                bool consumeMain = ReadBool(args, "consumeMainAction", false);
                if (string.Equals(payMode, "free", StringComparison.OrdinalIgnoreCase))
                {
                    if (HasFreeFacilityBuildSlot(ctx))
                    {
                        s.SelfDelta.BuildFacilityCount += 1;
                        s.MechanismScoreBonus += 15.0;
                        if (!consumeMain) s.ExtraActionCount += 1;
                    }
                }
                else
                {
                    EvaluateUnfreeBuildSpec(args, payMode, consumeMain, ctx, s);
                }
                if (consumeMain) s.ConsumesMainAction = true;
                quantified = true;
            }
            else if (typeId == CityMoveEffectTypeIds.Move)
            {
                bool waive = ReadBool(args, "waiveBaseCost", false);
                bool consumeMain = ReadBool(args, "consumeMainAction", false);
                s.UnboundCityMoveCount += 1;
                if (ctx.VirtualSupplyRemaining > 0)
                {
                    ctx.VirtualSupplyRemaining--;
                    s.SelfDelta.PlaceInfluenceCount += 1;
                }
                if (!waive) s.SelfDelta.OriginiumShard -= 2;
                if (!consumeMain && ctx.Round <= 5)
                {
                    // 前期不占主行动的移动：由长期规划溢出动数用途估算补动价值，仅额外计入免路费差值
                    s.ExtraActionCount += 1;
                    if (waive) s.MechanismScoreBonus += 3.0;
                }
                else
                {
                    s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("city.move", ctx.Round);
                }
                quantified = true;
            }
            else if (typeId == ExplorationEffectTypeIds.Explore)
            {
                bool consumeMain = ReadBool(args, "consumeMainAction", false);
                s.UnboundExploreCount += 1;
                if (ctx.VirtualSupplyRemaining > 0)
                {
                    ctx.VirtualSupplyRemaining--;
                    s.SelfDelta.PlaceInfluenceCount += 1;
                }
                if (!consumeMain && ctx.Round <= 5)
                {
                    s.ExtraActionCount += 1;
                    s.MechanismScoreBonus += 2.0;
                }
                else
                {
                    s.MechanismScoreBonus += 8.0;
                }
                quantified = true;
            }
            else if (typeId == ResourceCollectionEffectExecutor.TypeId)
            {
                if (ctx.IgnoreCurrentAffordability || ctx.View?.Map == null)
                {
                    s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("location.harvest", ctx.Round);
                }
                else
                {
                    EvaluateImmediateBoardHarvest(ctx, s);
                }
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.ExecuteMainAction ||
                     typeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions ||
                     typeId == LuaDomainEffectTypeIds.MainActionBuild ||
                     typeId == LuaDomainEffectTypeIds.MainActionDeploy ||
                     typeId == LuaDomainEffectTypeIds.MainActionDispatch ||
                     typeId == LuaDomainEffectTypeIds.MainActionMoveCity ||
                     typeId == LuaDomainEffectTypeIds.MainActionSpecial)
            {
                int grantCount = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                s.SelfDelta.MainActionCount += grantCount;
                s.IncludesWholeActionBudget = true;
                var allowedProp = GetProp(args, "allowedActionTypes");
                if (allowedProp?.Kind == NormalizedValueKind.Array && allowedProp.Items != null)
                {
                    foreach (var item in allowedProp.Items)
                    {
                        string actType = item?.Kind == NormalizedValueKind.String ? item.StringValue : string.Empty;
                        if (!string.IsNullOrEmpty(actType) && !s.AllowedWrappedMainActions.Contains(actType))
                            s.AllowedWrappedMainActions.Add(actType);
                    }
                }
                quantified = true;
            }

            // 8. 企业与干员特派 / 奖励 / 角色生命周期 / 样式
            else if (typeId == LuaDomainEffectTypeIds.UpgradeEnterprise ||
                     typeId == EnterpriseEffectExecutor.ChangeLevelTypeId ||
                     typeId == EnterpriseDistinctUpgradeFlow.TypeId)
            {
                int levels = Math.Abs(ReadInt(args, "levels", ReadInt(args, "levelDelta", ReadInt(args, "count", 1))));
                int distinctCount = typeId == EnterpriseDistinctUpgradeFlow.TypeId ? Math.Max(1, ReadInt(args, "count", 1)) : 1;
                int targetPid = ReadPlayerArg(args, "targetPlayer", ctx.SelfPlayerId);
                if (targetPid == ctx.SelfPlayerId)
                {
                    s.SelfDelta.EnterpriseUpgradeCount += levels * distinctCount;
                }
                quantified = true;
            }
            else if (typeId == EnterpriseEffectExecutor.UpgradeAllPlayersTypeId)
            {
                // 对称全员升级不按 3 名对手全额叠加扣分（避免把共享/对称推进压成严重负分），仅对领先威胁对手做温和折算
                s.SelfDelta.EnterpriseUpgradeCount += 1;
                s.MechanismScoreBonus -= 1.5;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial)
            {
                s.SelfDelta.EnterpriseSpecialCount += 1;
                quantified = true;
            }
            else if (typeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId)
            {
                int levels = Math.Max(1, ReadInt(args, "levels", 1));
                s.SelfDelta.EnterpriseUpgradeCount += levels;
                s.SelfDelta.EnterpriseSpecialCount += 1;
                quantified = true;
            }
            else if (typeId == EnterpriseSpecialSelectionExecutor.ActivateAllTypeId)
            {
                s.SelfDelta.EnterpriseSpecialCount += 2;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.SwitchDepartment)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.DispatchOperator || typeId == OperatorDispatchFlow.ReplaceTypeId)
            {
                double dispRef = ctx.ValueProfile.GetEffectValue("operator.dispatch", ctx.Round);
                s.MechanismScoreBonus += dispRef > 0 ? dispRef : 14.0;
                quantified = true;
            }
            else if (typeId == RewardAcquisitionFlow.TypeId || typeId == RewardGrantEffectExecutor.TypeId)
            {
                string role = ReadString(args, "poolRole");
                if (role == "contracts")
                {
                    double contractVal = ctx.ValueProfile.GetSpecialMarkerValue(CompanyInfluenceRules.ContractDefinitionId, ctx.Round);
                    s.MechanismScoreBonus += contractVal > 0 ? contractVal : 14.0;
                }
                else
                {
                    s.MechanismScoreBonus += 16.0;
                }
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.SetCharacterDoubleUseRule)
            {
                s.MechanismScoreBonus += 16.0;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.OpenPlayerTaskGroup)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.DeclareCityStyle || typeId == ContentLifecycleEffectExecutor.ReturnMarkerTypeId)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
            }
            else if (typeId == ContentLifecycleEffectExecutor.RetireFacilityTypeId)
            {
                s.MechanismScoreBonus += ctx.ValueProfile.Profile?.StrategicTuning?.WildcardRetireSlotBonus ?? 4.0;
                quantified = true;
            }

            // 9. 物品 / 卡标 / 燃料方块转移、延迟收尾义务、数量选择转移、子动作调用与快速角色行动
            else if (typeId == CleanupObligation.ScheduleType)
            {
                string handlerRef = ReadString(args, "handlerRef");
                var contextArg = GetProp(args, "context");
                if (depth < MaxRecursionDepth &&
                    ctx.EffectRegistry != null &&
                    ctx.PreviewState != null &&
                    !string.IsNullOrEmpty(handlerRef) &&
                    ctx.EffectRegistry.TryPreviewAbilityBodyByHandlerRef(ctx.PreviewState, handlerRef, ctx.SelfPlayerId, spec.SourceId ?? string.Empty, contextArg, out var obSpecs) &&
                    obSpecs != null && obSpecs.Count > 0)
                {
                    bool prevCleanup = ctx.IsCleanupContext;
                    ctx.IsCleanupContext = true;
                    try
                    {
                        var obSum = EvaluateSpecList(obSpecs, ctx, depth + 1, out bool obQ, out bool obUnc);
                        if (obSum.SelfDelta.RemoveOwnInfluenceCount > 0)
                        {
                            obSum.SelfDelta.DelayedRemoveOwnInfluenceCount += obSum.SelfDelta.RemoveOwnInfluenceCount;
                            obSum.SelfDelta.RemoveOwnInfluenceCount = 0;
                        }
                        MergeSummary(s, obSum);
                        quantified |= obQ;
                        hasUncovered |= obUnc;
                    }
                    finally
                    {
                        ctx.IsCleanupContext = prevCleanup;
                    }
                }
                else
                {
                    s.SelfDelta.DelayedRemoveOwnInfluenceCount += 1;
                    quantified = true;
                }
            }
            else if (typeId == TransferCountChoiceFlow.TypeId || typeId == TransferCountChoiceFlow.SequenceTypeId)
            {
                EvaluateTransferCountSpec(spec, ctx, s, ref quantified, ref hasUncovered);
            }
            else if (typeId == AbilityActionExecutor.DirectTypeId || typeId == AbilityActionExecutor.TypeId)
            {
                EvaluateSubActionInvokeSpec(spec, ctx, depth, s, ref quantified, ref hasUncovered);
            }
            else if (typeId == ContentPrimitiveEffectExecutor.StoreRemoved)
            {
                string cardInstId = ReadString(args, "cardInstanceId");
                string cardDefId = string.Empty;
                int storedCount = 0;
                if (!string.IsNullOrEmpty(cardInstId) && ctx.View?.ItemZones?.Items != null)
                {
                    var cardItem = ctx.View.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, cardInstId, StringComparison.Ordinal));
                    if (cardItem != null) cardDefId = cardItem.DefinitionId ?? string.Empty;
                    string localZone = ReadString(args, "localZoneId");
                    var cardZone = ctx.View.ItemZones.Zones?.FirstOrDefault(z => z?.Zone != null &&
                        z.Zone.ParentKind == ZoneParentKind.Item &&
                        string.Equals(z.Zone.ParentId, cardInstId, StringComparison.Ordinal) &&
                        (string.IsNullOrEmpty(localZone) || string.Equals(z.Zone.LocalZoneId, localZone, StringComparison.Ordinal)))?.Zone;
                    if (cardZone != null)
                        storedCount = ctx.View.ItemZones.Items.Count(i => i != null && string.Equals(i.ZoneId, cardZone.ZoneId, StringComparison.Ordinal));
                }
                double markerVal = !string.IsNullOrEmpty(cardDefId) ? ctx.ValueProfile.GetSpecialMarkerValue(cardDefId, ctx.Round) : 0.0;
                double storeBonus = markerVal > 0.0 ? markerVal : (storedCount >= 6 ? 4.5 : 7.0);
                s.MechanismScoreBonus += storeBonus;
                quantified = true;
            }
            else if (typeId == CharacterLifecycleService.QuickActionTypeId)
            {
                string abilityId = ReadString(args, "abilityId");
                string cardId = ReadRefOrString(args, "cardInstanceId");
                if (string.IsNullOrEmpty(abilityId)) abilityId = spec.SourceId ?? string.Empty;
                if (depth < MaxRecursionDepth &&
                    ctx.EffectRegistry != null &&
                    ctx.PreviewState != null &&
                    !string.IsNullOrEmpty(abilityId) &&
                    ctx.EffectRegistry.TryPreviewCharacterModeSpecs(ctx.PreviewState, ctx.SelfPlayerId, cardId, abilityId, out _, out var qImm, out _))
                {
                    if (qImm != null && qImm.Count > 0)
                    {
                        var qSum = EvaluateSpecList(qImm, ctx, depth + 1, out bool qQ, out bool qUnc);
                        MergeSummary(s, qSum);
                        quantified |= qQ;
                        hasUncovered |= qUnc;
                    }
                    else
                    {
                        s.MechanismScoreBonus += 4.0;
                        quantified = true;
                    }
                }
                else
                {
                    s.MechanismScoreBonus += 5.0;
                    quantified = true;
                }
            }
            else if (typeId == ItemTransferEffectExecutor.TypeId ||
                     typeId == LuaDomainEffectTypeIds.MoveCharacterCard ||
                     typeId == LuaDomainEffectTypeIds.MoveFacilityCard ||
                     typeId == LuaDomainEffectTypeIds.OperateToken)
            {
                EvaluateItemTransferSpec(spec, ctx, s, ref quantified, ref hasUncovered);
            }

            // 10. 骰子与动态完成回调（先标定量化部分，保留覆盖度提示）
            else if (typeId == LuaDomainEffectTypeIds.RollDice)
            {
                s.MechanismScoreBonus += 5.0;
                quantified = true;
                hasUncovered = true;
                s.CoverageGaps.Add("dice_roll");
            }
            else
            {
                hasUncovered = true;
                s.CoverageGaps.Add("effect_spec:" + typeId);
            }

            // 若 Spec 挂有动态 CompletionHandlerId（说明后续收益要在运行后二次展开），优先通过 EffectRegistry 实时预览续接效果
            if (hasContinuation)
            {
                bool contResolved = false;
                if (depth < MaxRecursionDepth &&
                    ctx.EffectRegistry != null &&
                    ctx.PreviewState != null &&
                    ctx.EffectRegistry.TryPreviewContinuationSpecs(ctx.PreviewState, ctx.SelfPlayerId, spec, out var contSpecs) &&
                    contSpecs != null && contSpecs.Count > 0)
                {
                    var contSum = EvaluateSpecList(contSpecs, ctx, depth + 1, out bool contQ, out bool contUnc);
                    MergeSummary(s, contSum);
                    quantified |= contQ;
                    hasUncovered |= contUnc;
                    contResolved = true;
                }
                else if (TryGetBuiltinLuaSummary(spec.CompletionHandlerId, out var handlerLua))
                {
                    MergeSummary(s, handlerLua);
                    quantified = true;
                    contResolved = true;
                }

                if (!contResolved)
                {
                    hasUncovered = true;
                    s.CoverageGaps.Add("completion_handler:" + spec.CompletionHandlerId);
                }
            }

            // 递归合并 Children（若存在静态子规格）
            if (spec.Children != null && spec.Children.Count > 0)
            {
                var childSum = EvaluateSpecList(spec.Children, ctx, depth + 1, out bool childQ, out bool childUnc);
                MergeSummary(s, childSum);
                quantified |= childQ;
                hasUncovered |= childUnc;
            }

            return s;
        }

        private CandidateEffectSummary EvaluateConditionSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary { IsExchange = true };

            var groups = spec.NestedEffectGroups;
            if (groups == null || groups.Count < 2)
            {
                hasUncovered = true;
                s.CoverageGaps.Add("condition_missing_groups");
                return s;
            }

            bool isOptional = spec.AllowDecline || ReadBool(spec.NormalizedArguments, "optional", true);

            int savedSupply = ctx.VirtualSupplyRemaining;

            // 左式（成本）
            bool prevCost = ctx.DefaultAsCost;
            ctx.DefaultAsCost = true;
            CandidateEffectSummary leftSum;
            bool leftQ;
            bool leftUnc;
            try
            {
                leftSum = EvaluateSpecList(groups[0], ctx, depth + 1, out leftQ, out leftUnc);
            }
            finally
            {
                ctx.DefaultAsCost = prevCost;
            }

            bool leftPayable = ctx.IgnoreCurrentAffordability ||
                               (CanAffordDeltaWithPending(ctx.SelfPlayer?.Resources, leftSum.SelfDelta, ctx.PendingCostDelta) &&
                                (leftSum.SelfDelta.Score >= 0 || (ctx.SelfPlayer?.Score ?? 0) + Math.Min(0, ctx.PendingCostDelta?.Score ?? 0) >= -leftSum.SelfDelta.Score));
            if (leftPayable && !ctx.IgnoreCurrentAffordability && leftSum.SelfDelta.RemoveOwnInfluenceCount > 0)
            {
                int ownOnBoard = ctx.View?.Map?.Influences?.Count(i => i != null && i.PlayerId == ctx.SelfPlayerId) ?? 0;
                if (ownOnBoard < leftSum.SelfDelta.RemoveOwnInfluenceCount) leftPayable = false;
            }

            // 右式（收益）：暂存左式承诺开销进 PendingCostDelta，避免右式 Build(auto)/Collect 对已花费资源产生虚幻支付能力
            var prevPending = ctx.PendingCostDelta;
            var nextPending = new AssetDelta();
            AddAssetDelta(nextPending, prevPending);
            AddAssetDelta(nextPending, leftSum.SelfDelta);
            ctx.PendingCostDelta = nextPending;
            CandidateEffectSummary rightSum;
            bool rightQ;
            bool rightUnc;
            try
            {
                rightSum = EvaluateSpecList(groups[1], ctx, depth + 1, out rightQ, out rightUnc);
            }
            finally
            {
                ctx.PendingCostDelta = prevPending;
            }

            bool keepDirectOutcome = ctx.PreserveDirectConditionNetValue && depth == 0;

            if (!leftPayable)
            {
                ctx.VirtualSupplyRemaining = savedSupply;
                if (isOptional && !keepDirectOutcome)
                {
                    // 可选条件无法支付：放弃代价为 0，净收益 0
                    quantified = leftQ || rightQ;
                    return new CandidateEffectSummary
                    {
                        IsOptional = true,
                        IsExchange = true,
                        CoverageLevel = ValuationCoverageLevel.Full
                    };
                }
                // 强制条件或直面交互确认且不可支付：给出明确负惩罚避免误选或误点 continue
                quantified = true;
                s.MechanismScoreBonus = -35.0;
                return s;
            }

            // 合并左式 + 右式并检查可选条件式的正期望过滤
            var combined = new CandidateEffectSummary { IsExchange = true, IsOptional = isOptional };
            MergeSummary(combined, leftSum);
            MergeSummary(combined, rightSum);

            double netVal = EvaluateSummaryNetValue(combined, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round);
            if (isOptional && netVal < 0.0 && !rightUnc)
            {
                if (!keepDirectOutcome)
                {
                    // 整卡/前瞻模式下可选且净负期望：理性对局可跳过不亏
                    ctx.VirtualSupplyRemaining = savedSupply;
                    quantified = true;
                    return new CandidateEffectSummary
                    {
                        IsOptional = true,
                        IsExchange = true,
                        CoverageLevel = ValuationCoverageLevel.Full
                    };
                }
                // 直面交互/选特效时，完整保留真实负净值以触发 decline 或降级选，严禁抹平为 0 回退盲估封顶
                if (combined.SelfDelta.IsZero() && Math.Abs(combined.MechanismScoreBonus) < 1e-6)
                {
                    combined.MechanismScoreBonus = -2.0;
                }
            }

            quantified = leftQ || rightQ;
            hasUncovered = leftUnc || rightUnc;
            return combined;
        }

        private CandidateEffectSummary EvaluateChoiceSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary();

            var args = spec.NormalizedArguments;
            bool hasCont = !string.IsNullOrEmpty(spec.CompletionHandlerId);
            var rangeVal = GetProp(args, "amountRange");
            if (rangeVal?.Kind == NormalizedValueKind.Object)
            {
                if (!hasCont)
                {
                    s.MechanismScoreBonus += 6.0;
                    quantified = true;
                }
                return s;
            }

            var groups = spec.NestedEffectGroups;
            if (groups == null || groups.Count == 0)
            {
                string promptKey = ReadString(args, "promptKey");
                if (string.Equals(promptKey, "effect.influence.replace.target", StringComparison.Ordinal))
                {
                    int oppCount = ctx.IgnoreCurrentAffordability
                        ? 1
                        : (ctx.View?.Map?.Influences != null
                            ? ctx.View.Map.Influences.Count(i => i != null && i.PlayerId > 0 && i.PlayerId != ctx.SelfPlayerId)
                            : 0);
                    if (oppCount > 0)
                    {
                        if (ctx.VirtualSupplyRemaining > 0)
                        {
                            ctx.VirtualSupplyRemaining--;
                            s.SelfDelta.ReplaceInfluenceCount += 1;
                        }
                        else
                        {
                            s.SelfDelta.RemoveInfluenceCount += 1;
                        }
                    }
                    quantified = true;
                    return s;
                }
                var options = GetProp(args, "options");
                if (hasCont)
                {
                    // 选项本身只做点选（如选目标玩家/地图槽位），真实收益全在 CompletionHandlerId 续接脚本中展开
                    return s;
                }
                if (options?.Kind == NormalizedValueKind.Array && options.Items != null &&
                    options.Items.Any(it => it?.Kind == NormalizedValueKind.String && TryParseResourceType(it.StringValue, out _)))
                {
                    // 若确为纯资源多选 1 选项，按最佳可选资源计价
                    s.SelfDelta.AddResource(PickHighestValueAllowedResource(args, ctx), 1);
                    quantified = true;
                    return s;
                }
                hasUncovered = true;
                s.CoverageGaps.Add("choice_empty_branches");
                return s;
            }

            int minSel = ReadInt(args, "minSelections", 1);
            int maxSel = Math.Max(minSel, ReadInt(args, "maxSelections", minSel));
            int savedSupply = ctx.VirtualSupplyRemaining;
            var evaluatedBranches = new List<(CandidateEffectSummary Summary, double NetValue, bool Affordable, bool Q, bool Unc, int ConsumedSupply)>();
            for (int i = 0; i < groups.Count; i++)
            {
                ctx.VirtualSupplyRemaining = savedSupply;
                var br = EvaluateSpecList(groups[i], ctx, depth + 1, out bool bq, out bool bunc);
                int consumed = Math.Max(0, savedSupply - ctx.VirtualSupplyRemaining);
                bool afford = ctx.IgnoreCurrentAffordability || CanAffordDelta(ctx.SelfPlayer?.Resources, br.SelfDelta);
                double val = EvaluateSummaryNetValue(br, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round);
                evaluatedBranches.Add((br, val, afford, bq, bunc, consumed));
            }

            var ranked = evaluatedBranches
                .OrderByDescending(b => b.Affordable ? 1 : 0)
                .ThenByDescending(b => b.NetValue)
                .ToList();

            int takeCount = Math.Min(ranked.Count, Math.Max(1, maxSel));
            int totalConsumed = 0;
            for (int i = 0; i < takeCount; i++)
            {
                var br = ranked[i];
                if (i >= minSel && br.NetValue <= 0.0) break;
                MergeSummary(s, br.Summary);
                quantified |= br.Q;
                hasUncovered |= br.Unc;
                totalConsumed += br.ConsumedSupply;
            }
            ctx.VirtualSupplyRemaining = Math.Max(0, savedSupply - totalConsumed);

            return s;
        }

        private CandidateEffectSummary EvaluateAllocationSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary();

            var groups = spec.NestedEffectGroups;
            if (groups == null || groups.Count == 0)
            {
                hasUncovered = true;
                s.CoverageGaps.Add("allocation_missing_groups");
                return s;
            }

            int total = Math.Max(1, ReadInt(spec.NormalizedArguments, "totalExecutions", 1));
            bool allowEnd = ReadBool(spec.NormalizedArguments, "allowEndAction", false);

            int savedSupply = ctx.VirtualSupplyRemaining;
            var rows = new List<(int Index, int MaxExec, CandidateEffectSummary Sum, double StepVal, bool Q, bool Unc, int StepConsumedSupply)>();
            for (int i = 0; i < groups.Count; i++)
            {
                int rowMax = spec.AllocationOptions != null && i < spec.AllocationOptions.Count && spec.AllocationOptions[i] != null
                    ? Math.Max(0, spec.AllocationOptions[i].MaxExecutions)
                    : total;
                if (rowMax <= 0) continue;

                ctx.VirtualSupplyRemaining = savedSupply;
                var stepSum = EvaluateSpecList(groups[i], ctx, depth + 1, out bool rq, out bool runc);
                int stepConsumed = Math.Max(0, savedSupply - ctx.VirtualSupplyRemaining);
                double stepVal = EvaluateSummaryNetValue(stepSum, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round);
                rows.Add((i, rowMax, stepSum, stepVal, rq, runc, stepConsumed));
            }

            var ordered = rows.OrderByDescending(r => r.StepVal).ToList();
            int remaining = total;
            int remSupply = savedSupply;
            var runningDelta = new AssetDelta();

            foreach (var row in ordered)
            {
                if (remaining <= 0) break;
                if (allowEnd && row.StepVal <= 0.0 && !row.Unc) break;

                int execCount = Math.Min(remaining, row.MaxExec);
                int executed = 0;
                for (int k = 0; k < execCount; k++)
                {
                    var trial = new AssetDelta();
                    AddAssetDelta(trial, runningDelta);
                    AddAssetDelta(trial, row.Sum.SelfDelta);
                    if (!ctx.IgnoreCurrentAffordability && !CanAffordDelta(ctx.SelfPlayer?.Resources, trial))
                    {
                        if (allowEnd) break;
                        if (executed > 0) break;
                    }
                    int beforePlace = s.SelfDelta.PlaceInfluenceCount;
                    runningDelta = trial;
                    MergeSummary(s, row.Sum);
                    if (row.Sum.SelfDelta.PlaceInfluenceCount > 0)
                    {
                        int allowedPlace = Math.Min(row.Sum.SelfDelta.PlaceInfluenceCount, Math.Max(0, remSupply));
                        s.SelfDelta.PlaceInfluenceCount = beforePlace + allowedPlace;
                    }
                    remSupply = Math.Max(0, remSupply - row.StepConsumedSupply);
                    quantified |= row.Q;
                    hasUncovered |= row.Unc;
                    executed++;
                    remaining--;
                }
            }
            ctx.VirtualSupplyRemaining = remSupply;

            return s;
        }

        private CandidateEffectSummary EvaluateSpecList(
            IList<EffectSpec> specs,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var total = new CandidateEffectSummary();
            if (specs == null) return total;
            for (int i = 0; i < specs.Count; i++)
            {
                var piece = EvaluateSingleSpec(specs[i], ctx, depth, out bool pq, out bool punc);
                MergeSummary(total, piece);
                quantified |= pq;
                hasUncovered |= punc;
            }
            return total;
        }

        private void EvaluateItemTransferSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            CandidateEffectSummary s,
            ref bool quantified,
            ref bool hasUncovered)
        {
            var args = spec.NormalizedArguments;
            string opProfile = ReadString(args, "operationProfileId");
            string operation = ReadString(args, "operation");
            int reqCount = Math.Max(1, ReadInt(args, "requiredCount", 1));
            var itemIds = GetProp(args, "itemIds");
            if (itemIds?.Kind == NormalizedValueKind.Array && itemIds.Items != null && itemIds.Items.Count > reqCount)
                reqCount = itemIds.Items.Count;

            string destZoneId = ReadString(GetProp(args, "destination"), "zoneId");
            string destKind = ReadString(GetProp(args, "destination"), "kind");
            string srcZoneId = ReadString(GetProp(args, "expectedSource"), "zoneId");

            bool isDestRetiredOrSupply = destKind == "original_supply" ||
                                         destZoneId.IndexOf("retired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         destZoneId.IndexOf("supply", StringComparison.OrdinalIgnoreCase) >= 0;

            if (string.Equals(opProfile, "core.character_card_transfer", StringComparison.Ordinal) ||
                spec.EffectTypeId == LuaDomainEffectTypeIds.MoveCharacterCard)
            {
                // 弃牌回手 / 抽牌正收益；手牌回弃牌或退回为负向成本
                bool toHand = destZoneId.IndexOf("hand", StringComparison.OrdinalIgnoreCase) >= 0;
                bool toDiscard = destZoneId.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0;
                if (toHand)
                {
                    s.MechanismScoreBonus += reqCount * 6.0;
                    quantified = true;
                }
                else if (toDiscard)
                {
                    double discCost = ctx.ValueProfile.GetEffectReferenceValue("card.discard_hand");
                    s.MechanismScoreBonus += reqCount * (discCost < 0 ? discCost : -6.0);
                    quantified = true;
                }
                else
                {
                    s.MechanismScoreBonus += reqCount * 3.0;
                    quantified = true;
                }
                return;
            }

            if (string.Equals(opProfile, "core.cube_storage", StringComparison.Ordinal) ||
                opProfile.IndexOf("marker", StringComparison.OrdinalIgnoreCase) >= 0 ||
                opProfile.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0 ||
                string.Equals(operation, "transfer", StringComparison.Ordinal))
            {
                var entTuning = ctx.ValueProfile.Profile?.ActiveEntrepreneurTuning;
                double gainScale = entTuning?.FuelTokenGainScale ?? 1.0;
                double spendScale = entTuning?.FuelTokenSpendScale ?? 1.0;

                // 检查是否引用了已配置 RoundValues 的 SpecialMarkerValues（例如终身合作标记等）
                string tokenDefId = ReadString(args, "definitionId");
                double markerUnit = !string.IsNullOrEmpty(tokenDefId)
                    ? ctx.ValueProfile.GetSpecialMarkerValue(tokenDefId, ctx.Round)
                    : 0.0;

                if (isDestRetiredOrSupply || srcZoneId.IndexOf("ability", StringComparison.OrdinalIgnoreCase) >= 0 && !destZoneId.Contains("ability"))
                {
                    // 从卡牌/供应消耗燃料/充能标记
                    double unitLoss = markerUnit > 0.0
                        ? -markerUnit
                        : ctx.ValueProfile.GetEffectReferenceValue("card.remove_marker");
                    if (unitLoss >= 0.0) unitLoss = -4.0;
                    s.MechanismScoreBonus += reqCount * unitLoss * spendScale;
                }
                else
                {
                    // 往技能卡/载体上蓄能或获得特殊标记
                    double unitGain = markerUnit > 0.0 ? markerUnit : 6.0;
                    s.MechanismScoreBonus += reqCount * unitGain * gainScale;
                }
                quantified = true;
                return;
            }

            if (string.Equals(opProfile, "core.facility_card_transfer", StringComparison.Ordinal) ||
                spec.EffectTypeId == LuaDomainEffectTypeIds.MoveFacilityCard)
            {
                s.MechanismScoreBonus += reqCount * 5.0;
                quantified = true;
                return;
            }

            if (spec.EffectTypeId == LuaDomainEffectTypeIds.OperateToken)
            {
                // 如调动衍生 Token（核心指挥塔/特殊位置 token）
                s.MechanismScoreBonus += 6.0;
                quantified = true;
                return;
            }

            hasUncovered = true;
            s.CoverageGaps.Add("item_transfer:" + opProfile);
        }

        private void EvaluateTransferCountSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            CandidateEffectSummary s,
            ref bool quantified,
            ref bool hasUncovered)
        {
            var args = spec.NormalizedArguments;
            var itemIdsProp = GetProp(args, "itemIds");
            int itemCount = itemIdsProp?.Kind == NormalizedValueKind.Array && itemIdsProp.Items != null ? itemIdsProp.Items.Count : 0;
            bool isSequence = spec.EffectTypeId == TransferCountChoiceFlow.SequenceTypeId;
            int maxCount = isSequence ? Math.Max(1, itemCount) : Math.Max(1, ReadInt(args, "maximumCount", Math.Max(1, itemCount)));
            if (itemCount > 0) maxCount = Math.Min(maxCount, itemCount);
            bool allowDecline = !isSequence && ReadBool(args, "allowDecline", true);

            string destZoneId = ReadString(args, "destinationZoneId");
            string srcZoneId = ReadString(args, "sourceZoneId");
            bool isSpendToBox = destZoneId.IndexOf("retired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                destZoneId.IndexOf("supply", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                destZoneId.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (srcZoneId.IndexOf("ability", StringComparison.OrdinalIgnoreCase) >= 0 && destZoneId.IndexOf("ability", StringComparison.OrdinalIgnoreCase) < 0);

            string firstItemId = itemCount > 0 ? (itemIdsProp.Items[0]?.StringValue ?? string.Empty) : string.Empty;
            string markerDefId = string.Empty;
            if (!string.IsNullOrEmpty(firstItemId) && ctx.View?.ItemZones?.Items != null)
            {
                markerDefId = ctx.View.ItemZones.Items
                    .FirstOrDefault(i => i != null && string.Equals(i.ItemId, firstItemId, StringComparison.Ordinal))?.DefinitionId ?? string.Empty;
            }
            double markerUnit = !string.IsNullOrEmpty(markerDefId) ? ctx.ValueProfile.GetSpecialMarkerValue(markerDefId, ctx.Round) : 0.0;
            double unitGainVal = isSpendToBox
                ? (markerUnit > 0.0 ? -markerUnit : -4.0)
                : (markerUnit > 0.0 ? markerUnit : 6.5);

            var unitCostDelta = new AssetDelta();
            var unitCostProp = GetProp(args, "unitCost");
            if (unitCostProp?.Kind == NormalizedValueKind.Object && unitCostProp.Properties != null)
            {
                foreach (var p in unitCostProp.Properties)
                {
                    if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                    {
                        unitCostDelta.AddResource(rt, -checked((int)p.Value.IntegerValue));
                    }
                }
            }

            double unitCostVal = unitCostDelta.IsZero()
                ? 0.0
                : -ctx.ValueProfile.EvaluateDelta(unitCostDelta, ctx.Round, isExchange: true).TotalValue;

            int minK = allowDecline ? 0 : 1;
            int bestK = minK;
            double bestNet = double.NegativeInfinity;
            for (int k = minK; k <= maxCount; k++)
            {
                var kCost = new AssetDelta
                {
                    Originium = unitCostDelta.Originium * k,
                    OriginiumShard = unitCostDelta.OriginiumShard * k,
                    Iron = unitCostDelta.Iron * k,
                    PureOriginium = unitCostDelta.PureOriginium * k,
                    GoldVoucher = unitCostDelta.GoldVoucher * k
                };
                bool affordable = k == 0 || CanAffordDelta(ctx.SelfPlayer?.Resources, kCost);
                if (!affordable && allowDecline) break;
                double net = k * (unitGainVal - unitCostVal) - (affordable ? 0.0 : 35.0);
                if (net > bestNet)
                {
                    bestNet = net;
                    bestK = k;
                }
            }

            if (bestK > 0)
            {
                s.SelfDelta.Originium += unitCostDelta.Originium * bestK;
                s.SelfDelta.OriginiumShard += unitCostDelta.OriginiumShard * bestK;
                s.SelfDelta.Iron += unitCostDelta.Iron * bestK;
                s.SelfDelta.PureOriginium += unitCostDelta.PureOriginium * bestK;
                s.SelfDelta.GoldVoucher += unitCostDelta.GoldVoucher * bestK;
                if (!unitCostDelta.IsZero()) s.IsExchange = true;
                s.MechanismScoreBonus += bestK * unitGainVal;
            }
            quantified = true;
        }

        private void EvaluateSubActionInvokeSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            CandidateEffectSummary s,
            ref bool quantified,
            ref bool hasUncovered)
        {
            if (depth >= MaxRecursionDepth || ctx.EffectRegistry == null || ctx.PreviewState == null)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
                return;
            }

            var args = spec.NormalizedArguments;
            IList<EffectSpec> costSpecs = null, bodySpecs = null, afterSpecs = null;
            bool ok = false;
            bool omitCost = false;
            bool omitAfter = false;

            if (spec.EffectTypeId == AbilityActionExecutor.DirectTypeId)
            {
                string itemId = ReadString(args, "itemId");
                string actionId = ReadString(args, "actionId");
                omitCost = ReadBool(args, "omitEntryCost", false);
                omitAfter = ReadBool(args, "omitEntryAfterEffects", false);
                if (!string.IsNullOrEmpty(actionId))
                {
                    ok = ctx.EffectRegistry.TryPreviewAuthorizedActionSpecs(ctx.PreviewState, ctx.SelfPlayerId, itemId, actionId,
                        out costSpecs, out bodySpecs, out afterSpecs);
                }
            }
            else
            {
                string optionId = ReadString(args, "optionId");
                var opt = ctx.View?.AbilityActions?.FirstOrDefault(a => a != null && string.Equals(a.OptionId, optionId, StringComparison.Ordinal));
                if (opt?.SourceRef != null && !string.IsNullOrEmpty(opt.ActionId))
                {
                    ok = ctx.EffectRegistry.TryPreviewAbilityActionSpecs(ctx.PreviewState, opt.SourceRef, opt.ActionId, null,
                        out costSpecs, out bodySpecs, out afterSpecs);
                }
            }

            if (!ok)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
                return;
            }

            if (!omitCost && costSpecs != null && costSpecs.Count > 0)
            {
                bool prevCost = ctx.DefaultAsCost;
                ctx.DefaultAsCost = true;
                try
                {
                    var cs = EvaluateSpecList(costSpecs, ctx, depth + 1, out bool cq, out bool cunc);
                    MergeSummary(s, cs);
                    quantified |= cq;
                    hasUncovered |= cunc;
                }
                finally { ctx.DefaultAsCost = prevCost; }
            }
            if (bodySpecs != null && bodySpecs.Count > 0)
            {
                var bs = EvaluateSpecList(bodySpecs, ctx, depth + 1, out bool bq, out bool bunc);
                MergeSummary(s, bs);
                quantified |= bq;
                hasUncovered |= bunc;
            }
            if (!omitAfter && afterSpecs != null && afterSpecs.Count > 0)
            {
                var afs = EvaluateSpecList(afterSpecs, ctx, depth + 1, out bool aq, out bool aunc);
                MergeSummary(s, afs);
                quantified |= aq;
                hasUncovered |= aunc;
            }
            quantified = true;
        }

        private static bool TryResolveOwningSpecsFromView(
            EffectRegistry registry,
            GameState previewState,
            GameStateView view,
            string ownerEffectId,
            int playerId,
            out IList<EffectSpec> specs,
            out bool isCleanup)
        {
            specs = Array.Empty<EffectSpec>();
            isCleanup = false;
            if (registry == null || previewState == null || view?.Effects == null || string.IsNullOrEmpty(ownerEffectId))
                return false;

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var cur = view.Effects.FirstOrDefault(e => e != null && string.Equals(e.EffectId, ownerEffectId, StringComparison.Ordinal));
            while (cur != null && visited.Add(cur.EffectId))
            {
                string typeId = cur.EffectTypeId ?? string.Empty;
                var args = cur.NormalizedArguments;

                if (typeId == CharacterContentEffectExecutor.CleanupOfferTypeId)
                    isCleanup = true;

                // A. 角色模式激活节点
                if (typeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId ||
                    typeId == CharacterAbilityEffectExecutor.AbilityEffectTypeId)
                {
                    string abilityId = ReadString(args, "abilityId");
                    string cardId = ReadRefOrString(args, "cardInstanceId");
                    if (!string.IsNullOrEmpty(abilityId) &&
                        registry.TryPreviewCharacterModeSpecs(previewState, playerId, cardId, abilityId, out _, out var imm, out var cln))
                    {
                        specs = isCleanup ? cln : imm;
                        if (specs != null && specs.Count > 0) return true;
                    }
                }

                // B. 通用 AbilityAction 调用节点（含 effect.ability.action.invoke 的 optionId 溯源与直接 actionId/abilityId）
                string actionId = ReadString(args, "actionId");
                string abilityIdArg = ReadString(args, "abilityId");
                if (string.IsNullOrEmpty(actionId) &&
                    (typeId == AbilityActionExecutor.TypeId || typeId == AbilityActionExecutor.DirectTypeId))
                {
                    string optionId = ReadString(args, "optionId");
                    if (!string.IsNullOrEmpty(optionId))
                    {
                        var matchedOpt = view.AbilityActions?.FirstOrDefault(o => o != null && string.Equals(o.OptionId, optionId, StringComparison.Ordinal));
                        if (matchedOpt != null && matchedOpt.SourceRef != null && !string.IsNullOrEmpty(matchedOpt.ActionId))
                        {
                            var actionArgs = GetProp(args, "arguments");
                            if (registry.TryPreviewAbilityActionSpecs(previewState, matchedOpt.SourceRef, matchedOpt.ActionId, actionArgs, out var c, out var b, out var af))
                            {
                                var mergedOpt = new List<EffectSpec>();
                                if (c != null) mergedOpt.AddRange(c);
                                if (b != null) mergedOpt.AddRange(b);
                                if (af != null) mergedOpt.AddRange(af);
                                specs = mergedOpt;
                                if (specs.Count > 0) return true;
                            }
                        }

                        var decls = registry.GetAllAbilityDeclarationsSummary();
                        var declByAbility = decls
                            .Where(d => d != null && !string.IsNullOrEmpty(d.AbilityId))
                            .ToDictionary(d => d.AbilityId, d => d, StringComparer.Ordinal);
                        foreach (var src in registry.QuerySources(previewState, playerId))
                        {
                            if (src == null || !declByAbility.TryGetValue(src.AbilityId, out var d) || d.Actions == null)
                                continue;
                            foreach (var act in d.Actions)
                            {
                                if (act == null) continue;
                                if (string.Equals(StableIdFactory.Create("ability-action", src.SourceKey, act.ActionId), optionId, StringComparison.Ordinal))
                                {
                                    var actionArgs = GetProp(args, "arguments");
                                    if (registry.TryPreviewAbilityActionSpecs(previewState, src, act.ActionId, actionArgs, out var c, out var b, out var af))
                                    {
                                        var mergedOpt = new List<EffectSpec>();
                                        if (c != null) mergedOpt.AddRange(c);
                                        if (b != null) mergedOpt.AddRange(b);
                                        if (af != null) mergedOpt.AddRange(af);
                                        specs = mergedOpt;
                                        if (specs.Count > 0) return true;
                                    }
                                }
                            }
                        }
                    }
                }
                if (!string.IsNullOrEmpty(actionId))
                {
                    var decls = registry.GetAllAbilityDeclarationsSummary();
                    var ownerDecl = decls.FirstOrDefault(d => d != null && d.Actions != null && d.Actions.Any(a => a != null && a.ActionId == actionId));
                    if (ownerDecl != null)
                    {
                        var srcRef = new AbilitySourceRef
                        {
                            AbilityId = ownerDecl.AbilityId,
                            DefinitionId = ownerDecl.DefinitionId,
                            AuthorizedPlayerId = playerId
                        };
                        if (registry.TryPreviewAbilityActionSpecs(previewState, srcRef, actionId, args, out var cost, out var body, out var after))
                        {
                            var merged = new List<EffectSpec>();
                            if (cost != null) merged.AddRange(cost);
                            if (body != null) merged.AddRange(body);
                            if (after != null) merged.AddRange(after);
                            specs = merged;
                            if (specs.Count > 0) return true;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(abilityIdArg))
                {
                    string itemId = ReadString(args, "itemId");
                    if (registry.TryPreviewAbilitySourceHandlerSpecs(previewState, abilityIdArg, playerId, itemId, "", out specs) && specs.Count > 0)
                        return true;
                }

                // C. 事件卡节点
                if (typeId == EventCardEffectTypeIds.Resolve)
                {
                    string cardId = ReadString(args, "cardId");
                    string choiceId = ReadString(args, "choiceId");
                    string slotId = ReadString(args, "primaryInfluenceSlotId");
                    if (!string.IsNullOrEmpty(cardId) && registry.TryPreviewEventCardSpecs(previewState, playerId, cardId, choiceId, slotId, out specs) && specs.Count > 0)
                        return true;
                }

                // D. 设施入口节点
                if (typeId == FacilityEntryEffectTypeIds.Activate || typeId == FacilityEntryEffectTypeIds.Build)
                {
                    string facId = ReadString(args, "facilityId");
                    if (!string.IsNullOrEmpty(facId) && registry.TryPreviewFacilityEntrySpecs(previewState, playerId, facId, out specs) && specs.Count > 0)
                        return true;
                }

                // E. 企业特效节点（兼容 ActivateEnterpriseSpecial / UpgradeThenActivate / ActivateAll；从参数、激活事件或已答交互提取 selectedSpecialId）
                if (typeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial ||
                    typeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId ||
                    typeId == EnterpriseSpecialSelectionExecutor.ActivateAllTypeId)
                {
                    string specialId = ReadString(args, "specialId");
                    var entIds = GetProp(args, "enterpriseItemIds");
                    string entItemId = entIds?.Kind == NormalizedValueKind.Array && entIds.Items.Count > 0 ? entIds.Items[0]?.StringValue ?? string.Empty : string.Empty;

                    if (string.IsNullOrEmpty(specialId) && view.Events != null)
                    {
                        string expectedActivatedEvId = StableIdFactory.Create("event", cur.EffectId, "special_activated");
                        RuleEventView matchedEv = null;
                        for (int eIdx = view.Events.Count - 1; eIdx >= 0; eIdx--)
                        {
                            var ev = view.Events[eIdx];
                            if (ev == null || !string.Equals(ev.EventType, "EnterpriseSpecialEffectActivated", StringComparison.Ordinal))
                                continue;
                            if (string.Equals(ev.EventId, expectedActivatedEvId, StringComparison.Ordinal))
                            {
                                matchedEv = ev;
                                break;
                            }
                            if (matchedEv == null && ev.PlayerId == cur.PlayerId)
                            {
                                matchedEv = ev;
                            }
                        }
                        if (matchedEv != null)
                        {
                            specialId = ReadString(matchedEv.Payload, "specialId");
                            if (string.IsNullOrEmpty(specialId)) specialId = ReadString(matchedEv.Payload, "abilityId");
                            if (!string.IsNullOrEmpty(matchedEv.TargetEntityId)) entItemId = matchedEv.TargetEntityId;
                            else if (string.IsNullOrEmpty(entItemId)) entItemId = ReadString(matchedEv.Payload, "enterpriseItemId");
                        }
                    }

                    if (string.IsNullOrEmpty(specialId) && view.Interactions != null)
                    {
                        var spInter = view.Interactions.LastOrDefault(inter =>
                            inter != null &&
                            string.Equals(inter.OwnerEffectId, cur.EffectId, StringComparison.Ordinal) &&
                            string.Equals(inter.Kind, "enterprise.special", StringComparison.Ordinal) &&
                            inter.Answer != null);
                        if (spInter != null)
                        {
                            string ansCid = spInter.Answer.Kind == NormalizedValueKind.StableReference
                                ? spInter.Answer.ReferenceId
                                : spInter.Answer.StringValue;
                            if (string.IsNullOrEmpty(ansCid) && spInter.Answer.Kind == NormalizedValueKind.Array && spInter.Answer.Items?.Count > 0)
                            {
                                ansCid = spInter.Answer.Items[0]?.StringValue ?? string.Empty;
                            }
                            int ansIdx = !string.IsNullOrEmpty(ansCid) && spInter.CandidateIds != null
                                ? spInter.CandidateIds.IndexOf(ansCid)
                                : -1;
                            if (ansIdx >= 0)
                            {
                                var specArr = GetProp(spInter.PromptParameters, "candidateSpecialIds");
                                var entArr = GetProp(spInter.PromptParameters, "candidateEnterpriseItemIds");
                                if (specArr?.Kind == NormalizedValueKind.Array && ansIdx < specArr.Items.Count)
                                    specialId = specArr.Items[ansIdx]?.StringValue ?? string.Empty;
                                if (entArr?.Kind == NormalizedValueKind.Array && ansIdx < entArr.Items.Count)
                                    entItemId = entArr.Items[ansIdx]?.StringValue ?? string.Empty;
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(specialId) && registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, entItemId, specialId, out specs) && specs.Count > 0)
                        return true;
                }

                // F. 企业/科室升级到达奖励节点（EnterpriseEffectExecutor 通过 enterprise.level.changed 派发科室奖励 Condition）
                if ((typeId == LuaDomainEffectTypeIds.UpgradeEnterprise ||
                     typeId == EnterpriseEffectExecutor.ChangeLevelTypeId ||
                     typeId == EnterpriseEffectExecutor.UpgradeAllPlayersTypeId ||
                     typeId == EnterpriseDistinctUpgradeFlow.TypeId ||
                     typeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId) &&
                    view.Events != null)
                {
                    string deptEvId = StableIdFactory.Create("event", cur.EffectId, "department_changed");
                    string arrivalPrefix = StableIdFactory.Create("event", cur.EffectId, "arrival", string.Empty);
                    for (int eIdx = view.Events.Count - 1; eIdx >= 0; eIdx--)
                    {
                        var ev = view.Events[eIdx];
                        if (ev == null ||
                            (ev.EventType != EnterpriseEffectExecutor.LevelChangedEvent &&
                             ev.EventType != EnterpriseEffectExecutor.DepartmentChangedEvent))
                            continue;
                        bool sameSource = string.Equals(ev.EventId, deptEvId, StringComparison.Ordinal) ||
                                          (!string.IsNullOrEmpty(arrivalPrefix) &&
                                           !string.IsNullOrEmpty(ev.EventId) &&
                                           ev.EventId.StartsWith(arrivalPrefix, StringComparison.Ordinal)) ||
                                          ev.PlayerId == playerId;
                        if (!sameSource) continue;
                        string evAbilityId = ReadString(ev.Payload, "abilityId");
                        string evEntItemId = !string.IsNullOrEmpty(ev.TargetEntityId) ? ev.TargetEntityId : ReadString(ev.Payload, "enterpriseItemId");
                        if (!string.IsNullOrEmpty(evAbilityId) &&
                            registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, evEntItemId, evAbilityId, out specs) &&
                            specs != null && specs.Count > 0)
                        {
                            return true;
                        }
                    }
                }

                if (string.IsNullOrEmpty(cur.ParentEffectId)) break;
                cur = view.Effects.FirstOrDefault(e => e != null && string.Equals(e.EffectId, cur.ParentEffectId, StringComparison.Ordinal));
            }
            return false;
        }

        private static EffectSpec LocateSubSpecForRequest(IList<EffectSpec> specs, InteractionView request)
        {
            if (specs == null || specs.Count == 0 || request == null) return null;

            string targetType = request.Kind == AllocationEffects.InteractionType ? AllocationEffects.TypeId
                : (request.Kind == "action.decline_effect" || request.Kind == "effect.condition.confirm") ? EffectTypeIds.Condition
                : (request.Kind == LuaDomainEffectTypeIds.ChoiceExecutionInteraction || request.Kind == "lua.choice") ? LuaDomainEffectTypeIds.Choice
                : string.Empty;

            if (string.IsNullOrEmpty(targetType))
                return specs.Count == 1 ? specs[0] : null;

            EffectSpec Search(IList<EffectSpec> list, int d, bool strictConditionMatch)
            {
                if (list == null || d > MaxRecursionDepth) return null;
                foreach (var sp in list)
                {
                    if (sp == null) continue;
                    if (sp.EffectTypeId == targetType)
                    {
                        if (targetType == AllocationEffects.TypeId)
                        {
                            if (request.CandidateIds != null &&
                                sp.AllocationOptions != null &&
                                sp.AllocationOptions.Count == request.CandidateIds.Count)
                                return sp;
                        }
                        else if (targetType == EffectTypeIds.Condition && strictConditionMatch)
                        {
                            string declKey = ReadString(sp.NormalizedArguments, "declinePromptKey");
                            if (!string.IsNullOrEmpty(declKey) && string.Equals(declKey, request.PromptKey, StringComparison.Ordinal))
                                return sp;
                            var reqCostObj = GetProp(request.PromptParameters, "remainingCost") ?? GetProp(request.PromptParameters, "cost");
                            if (reqCostObj?.Kind == NormalizedValueKind.Object && ConditionLeftMatchesCost(sp, reqCostObj))
                                return sp;
                        }
                        else
                        {
                            return sp;
                        }
                    }
                    var found = Search(sp.Children, d + 1, strictConditionMatch);
                    if (found != null) return found;
                    if (sp.NestedEffectGroups != null)
                    {
                        foreach (var grp in sp.NestedEffectGroups)
                        {
                            found = Search(grp, d + 1, strictConditionMatch);
                            if (found != null) return found;
                        }
                    }
                }
                return null;
            }

            if (targetType == EffectTypeIds.Condition)
            {
                var exact = Search(specs, 0, strictConditionMatch: true);
                if (exact != null) return exact;
            }
            return Search(specs, 0, strictConditionMatch: false);
        }

        private static bool ConditionLeftMatchesCost(EffectSpec condSpec, NormalizedValue reqCostObj)
        {
            var left = condSpec?.NestedEffectGroups != null && condSpec.NestedEffectGroups.Count > 0
                ? condSpec.NestedEffectGroups[0]
                : null;
            if (left == null || left.Count == 0 || reqCostObj?.Properties == null) return false;

            var leftResources = new Dictionary<ResourceType, int>();
            foreach (var sp in left)
            {
                if (sp == null || sp.EffectTypeId != ResourceEffectTypeIds.Pay) continue;
                var args = sp.NormalizedArguments;
                var costNode = GetProp(args, "cost");
                if (costNode?.Kind == NormalizedValueKind.Object && costNode.Properties != null)
                {
                    foreach (var p in costNode.Properties)
                    {
                        if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                            leftResources[rt] = (leftResources.TryGetValue(rt, out int c) ? c : 0) + (int)p.Value.IntegerValue;
                    }
                }
                else if (TryParseResourceType(ReadString(args, "resourceType"), out var rt))
                {
                    int amt = ReadInt(args, "amount", 0);
                    if (amt > 0) leftResources[rt] = (leftResources.TryGetValue(rt, out int c) ? c : 0) + amt;
                }
            }
            if (leftResources.Count == 0) return false;

            var reqResources = new Dictionary<ResourceType, int>();
            foreach (var p in reqCostObj.Properties)
            {
                if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                    reqResources[rt] = (reqResources.TryGetValue(rt, out int c) ? c : 0) + (int)p.Value.IntegerValue;
            }
            if (reqResources.Count != leftResources.Count) return false;
            foreach (var kv in reqResources)
            {
                if (!leftResources.TryGetValue(kv.Key, out int lv) || lv != kv.Value) return false;
            }
            return true;
        }

        private static void ApplyFlexibleBasicCost(AssetDelta delta, int totalAmount, IList<NormalizedValue> allowedTypes, AnalysisContext ctx)
        {
            var candidates = new List<(ResourceType Type, double UnitCost, int Have)>();
            var res = ctx.SelfPlayer?.Resources;
            foreach (var item in allowedTypes)
            {
                string name = item?.Kind == NormalizedValueKind.String ? item.StringValue : string.Empty;
                if (!TryParseResourceType(name, out var rt)) continue;
                var kind = ValueProfile.ToAssetKind(rt);
                double price = ctx.ValueProfile.GetEffectiveUnitPrice(kind, ctx.Round);
                int have = Math.Max(0, (res?.Get(rt) ?? 0) + Math.Min(0, ctx.PendingCostDelta?.GetResource(rt) ?? 0));
                candidates.Add((rt, price, have));
            }
            if (candidates.Count == 0)
            {
                delta.Originium -= totalAmount;
                return;
            }

            int remaining = totalAmount;
            // 先从持有足量且单价最低的资源里扣减
            foreach (var c in candidates.OrderBy(x => x.UnitCost).ThenByDescending(x => x.Have))
            {
                if (remaining <= 0) break;
                int curHave = Math.Max(0, c.Have + delta.GetResource(c.Type));
                int take = Math.Min(remaining, curHave);
                if (take > 0)
                {
                    delta.AddResource(c.Type, -take);
                    remaining -= take;
                }
            }
            if (remaining > 0)
            {
                var cheapest = candidates.OrderBy(x => x.UnitCost).First();
                delta.AddResource(cheapest.Type, -remaining);
            }
        }

        private static ResourceType PickHighestValueAllowedResource(NormalizedValue args, AnalysisContext ctx)
        {
            var candidates = new List<ResourceType>();
            var prop = GetProp(args, "allowedResourceTypes") ?? GetProp(args, "resourceTypes") ?? GetProp(args, "options");
            if (prop?.Kind == NormalizedValueKind.Array && prop.Items != null)
            {
                foreach (var it in prop.Items)
                {
                    string s = it?.Kind == NormalizedValueKind.String ? it.StringValue : string.Empty;
                    if (TryParseResourceType(s, out var rt) && !candidates.Contains(rt))
                        candidates.Add(rt);
                }
            }
            if (candidates.Count == 0)
            {
                candidates.Add(ResourceType.Originium);
                candidates.Add(ResourceType.OriginiumShard);
                candidates.Add(ResourceType.Iron);
            }

            ResourceType best = candidates[0];
            double bestVal = double.NegativeInfinity;
            foreach (var rt in candidates)
            {
                double v = ctx.ValueProfile.GetEffectiveUnitPrice(ValueProfile.ToAssetKind(rt), ctx.Round);
                if (v > bestVal)
                {
                    bestVal = v;
                    best = rt;
                }
            }
            return best;
        }

        private static double EstimateBestResourceSaleGain(AnalysisContext ctx)
        {
            if (ctx.IgnoreCurrentAffordability) return 4.5;
            var res = ctx.SelfPlayer?.Resources;
            if (res == null) return 4.0;
            // 若玩家有富余非终局整份的零头资源，变现正净值更高
            int remO = res.Originium % 9;
            int remS = res.OriginiumShard % 8;
            int remI = res.Iron % 6;
            double surplusGain = remO * 2.0 + remS * 2.0 + remI * 2.5;
            if (ctx.Round >= 6 && surplusGain > 0.1) return Math.Min(12.0, surplusGain * 0.6);
            return res.Originium + res.OriginiumShard + res.Iron > 0 ? 3.5 : 0.0;
        }

        private static IMapQueryService ResolveMapQuery(AnalysisContext ctx)
        {
            if (ctx.MapQuery != null) return ctx.MapQuery;
            string mapId = ctx.View?.MapId ?? string.Empty;
            if (string.IsNullOrEmpty(mapId)) return null;
            return FallbackMapCache.GetOrAdd(mapId, id =>
            {
                try { return new MapQueryService(StaticMapDefinitions.Resolve(id)); }
                catch { return null; }
            });
        }

        private static bool CanAffordDeltaWithPending(ResourceSet resources, AssetDelta delta, AssetDelta pending)
        {
            if (delta == null) return true;
            if (resources == null) return CanAffordDelta(null, delta);
            int pOri = Math.Min(0, pending?.Originium ?? 0);
            int pSh = Math.Min(0, pending?.OriginiumShard ?? 0);
            int pIr = Math.Min(0, pending?.Iron ?? 0);
            int pPure = Math.Min(0, pending?.PureOriginium ?? 0);
            int pGold = Math.Min(0, pending?.GoldVoucher ?? 0);
            if (delta.GoldVoucher < 0 && resources.GoldVoucher + pGold < -delta.GoldVoucher) return false;
            if (delta.Originium < 0 && resources.Originium + pOri < -delta.Originium) return false;
            if (delta.OriginiumShard < 0 && resources.OriginiumShard + pSh < -delta.OriginiumShard) return false;
            if (delta.Iron < 0 && resources.Iron + pIr < -delta.Iron) return false;
            if (delta.PureOriginium < 0 && resources.PureOriginium + pPure < -delta.PureOriginium) return false;
            return true;
        }

        private static void EvaluateClearRouteRoadSpec(NormalizedValue args, AnalysisContext ctx, CandidateEffectSummary s)
        {
            int oppScore = ReadInt(args, "scoreRemovedPlayers", 1);
            int selfScore = ReadInt(args, "scoreExecutor", 1);
            s.SelfDelta.PlaceInfluenceCount += 1;
            s.SelfDelta.Score += selfScore;

            if (!ctx.IgnoreCurrentAffordability && ctx.View?.Map != null)
            {
                var effMap = ResolveMapQuery(ctx);
                if (effMap?.Map?.Routes != null)
                {
                    var roads = new HashSet<string>(ctx.View.Map.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);
                    var candidateRoutes = effMap.Map.Routes.Where(r => r != null && !roads.Contains(r.RouteId)).ToList();
                    if (candidateRoutes.Count == 0)
                    {
                        s.SelfDelta.PlaceInfluenceCount -= 1;
                        s.SelfDelta.Score -= selfScore;
                        return;
                    }
                    if (oppScore > 0)
                    {
                        HashSet<int> minOppSet = null;
                        foreach (var route in candidateRoutes)
                        {
                            var oppsOnRoute = new HashSet<int>();
                            if (ctx.View.Map.Influences != null)
                            {
                                foreach (var inf in ctx.View.Map.Influences)
                                {
                                    if (inf == null || inf.PlayerId <= 0 || inf.PlayerId == ctx.SelfPlayerId) continue;
                                    if (inf.OwnerSubject?.SubjectType == "company") continue;
                                    string rId = inf.RouteId;
                                    if (string.IsNullOrEmpty(rId) && !string.IsNullOrEmpty(inf.SlotId) && inf.SlotId.StartsWith("route:", StringComparison.Ordinal))
                                    {
                                        var parts = inf.SlotId.Split(':');
                                        if (parts.Length >= 2) rId = parts[1];
                                    }
                                    if (string.Equals(rId, route.RouteId, StringComparison.Ordinal))
                                        oppsOnRoute.Add(inf.PlayerId);
                                }
                            }
                            if (oppsOnRoute.Count == 0)
                            {
                                minOppSet = oppsOnRoute;
                                break;
                            }
                            if (minOppSet == null || oppsOnRoute.Count < minOppSet.Count)
                            {
                                minOppSet = oppsOnRoute;
                            }
                        }
                        if (minOppSet != null && minOppSet.Count > 0)
                        {
                            foreach (int pid in minOppSet)
                                AddOpponentDelta(s, pid, d => d.Score += oppScore);
                        }
                    }
                }
            }
            s.MechanismScoreBonus += 2.0;
        }

        private static bool HasFreeFacilityBuildSlot(AnalysisContext ctx)
        {
            if (ctx.IgnoreCurrentAffordability || ctx.View?.Map?.Facilities == null) return true;
            int occupied = ctx.View.Map.Facilities.Count(f => f != null && f.PlayerId == ctx.SelfPlayerId && f.CityBoardSlotIndex >= 0);
            if (occupied >= BuildFacilityService.CityBoardSlotCount)
            {
                return ctx.EffectRegistry?.FacilityBuildQueries != null;
            }
            return true;
        }

        private static void EvaluateUnfreeBuildSpec(NormalizedValue args, string payMode, bool consumeMain, AnalysisContext ctx, CandidateEffectSummary s)
        {
            int disc = Math.Max(0, ReadInt(args, "resourceDiscount", 0));
            if (ctx.IgnoreCurrentAffordability || ctx.SelfPlayer?.Resources == null)
            {
                s.SelfDelta.BuildFacilityCount += 1;
                if (disc > 0) s.MechanismScoreBonus += disc * 2.5;
                if (!consumeMain) s.ExtraActionCount += 1;
                return;
            }

            if (!HasFreeFacilityBuildSlot(ctx)) return;

            var res = ctx.SelfPlayer.Resources;
            int remOri = Math.Max(0, res.Originium + Math.Min(0, ctx.PendingCostDelta?.Originium ?? 0));
            int remShard = Math.Max(0, res.OriginiumShard + Math.Min(0, ctx.PendingCostDelta?.OriginiumShard ?? 0));
            int remIron = Math.Max(0, res.Iron + Math.Min(0, ctx.PendingCostDelta?.Iron ?? 0));
            int remPure = Math.Max(0, res.PureOriginium + Math.Min(0, ctx.PendingCostDelta?.PureOriginium ?? 0));
            int remGold = Math.Max(0, res.GoldVoucher + Math.Min(0, ctx.PendingCostDelta?.GoldVoucher ?? 0));

            string sourceKind = ReadString(args, "sourceKind", "supply");
            if (string.Equals(sourceKind, "deck", StringComparison.OrdinalIgnoreCase))
            {
                if (remGold >= 8 || remOri + remShard + remIron + remPure >= 3)
                {
                    s.SelfDelta.BuildFacilityCount += 1;
                    s.MechanismScoreBonus += disc > 0 ? disc * 2.5 : 1.5;
                    if (!consumeMain) s.ExtraActionCount += 1;
                }
                return;
            }

            IEnumerable<string> supplyIds = null;
            if (ctx.PreviewState != null && ItemZoneLegacyProjection.IsActive(ctx.PreviewState))
            {
                supplyIds = FacilityLayerQuery.Supply(ctx.PreviewState).Select(x => x.TopItemId).Where(id => !string.IsNullOrEmpty(id));
            }
            else if (ctx.View?.Decks?.PublicFacilitySupplyIds != null)
            {
                supplyIds = ctx.View.Decks.PublicFacilitySupplyIds;
            }

            if (supplyIds == null)
            {
                // 无供应区快照时的安全回退
                s.SelfDelta.BuildFacilityCount += 1;
                s.MechanismScoreBonus += disc > 0 ? disc * 2.5 : 1.0;
                if (!consumeMain) s.ExtraActionCount += 1;
                return;
            }

            bool allowGold = string.Equals(payMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(payMode, BuildFacilityService.PaymentModeGold, StringComparison.OrdinalIgnoreCase);
            bool allowRes = string.Equals(payMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(payMode, BuildFacilityService.PaymentModeResources, StringComparison.OrdinalIgnoreCase);

            bool anyAffordable = false;
            foreach (string facId in supplyIds)
            {
                FacilityCardDefinition def = null;
                if (ctx.PreviewState != null) def = FacilityCardDatabase.Get(ctx.PreviewState, facId);
                if (def == null)
                {
                    string defId = facId;
                    if (ctx.View?.ItemZones?.Items != null)
                    {
                        var item = ctx.View.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, facId, StringComparison.Ordinal));
                        if (item != null && !string.IsNullOrEmpty(item.DefinitionId)) defId = item.DefinitionId;
                    }
                    if (!FacilityCardDatabase.TryGet(defId, out def) && !FacilityCardDatabase.TryGet(facId, out def))
                        continue;
                }
                if (def == null) continue;

                if (allowGold && def.GoldVoucherCost > 0 && remGold >= def.GoldVoucherCost)
                {
                    anyAffordable = true;
                    break;
                }
                if (allowRes && def.ResourceCost != null)
                {
                    int shortfall = Math.Max(0, def.ResourceCost.Originium - remOri)
                                  + Math.Max(0, def.ResourceCost.OriginiumShard - remShard)
                                  + Math.Max(0, def.ResourceCost.Iron - remIron)
                                  + Math.Max(0, def.ResourceCost.PureOriginium - remPure);
                    if (shortfall <= disc)
                    {
                        anyAffordable = true;
                        break;
                    }
                }
            }

            if (!anyAffordable)
            {
                // 扣除外层左式代价后买不起供应区任何一座设施：净期望收益为 0
                return;
            }

            s.SelfDelta.BuildFacilityCount += 1;
            s.MechanismScoreBonus += disc > 0 ? disc * 2.5 : 1.5;
            if (!consumeMain) s.ExtraActionCount += 1;
        }

        private static void EvaluateImmediateBoardHarvest(AnalysisContext ctx, CandidateEffectSummary s)
        {
            var effMap = ResolveMapQuery(ctx);
            if (effMap?.Map?.Locations == null)
            {
                s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("location.harvest", ctx.Round);
                return;
            }

            // 1. 合法可采集有矿点与免连线地点集合（与正式 extra 采集同源）
            var selectable = new HashSet<string>(StringComparer.Ordinal);
            var freeLocs = new HashSet<string>(StringComparer.Ordinal);
            if (ctx.PreviewState != null)
            {
                try
                {
                    var rc = new ResourceCollectionService(effMap) { RuleRegistry = ctx.EffectRegistry };
                    foreach (string locId in rc.GetSelectableLocationIds(ctx.PreviewState, ctx.SelfPlayerId, extra: true))
                        selectable.Add(locId);
                }
                catch { }

                if (selectable.Count > 0 && ctx.EffectRegistry != null && ctx.SelfPlayer != null)
                {
                    try
                    {
                        var qCtx = new CollectionQueryContext(ctx.SelfPlayerId, "extra", string.Empty, "ai.harvest.preview",
                            ctx.SelfPlayer.CityLocationId ?? string.Empty, ctx.PreviewState.ContentPackHash ?? string.Empty, selectable.ToArray());
                        var freeRes = new CollectionFreeLocationQuery(ctx.EffectRegistry, effMap).Query(ctx.PreviewState, qCtx);
                        if (freeRes?.FreeLocationIds != null)
                        {
                            foreach (string fid in freeRes.FreeLocationIds)
                                freeLocs.Add(fid);
                        }
                    }
                    catch { }
                }
            }
            else if (ctx.View?.Map?.ResourceTokens != null)
            {
                string selfCity = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
                var ownLocs = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(selfCity)) ownLocs.Add(selfCity);
                if (ctx.View.Map.Influences != null)
                {
                    foreach (var inf in ctx.View.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId != ctx.SelfPlayerId || inf.OwnerSubject?.SubjectType == "company") continue;
                        if (!string.IsNullOrEmpty(inf.LocationId)) ownLocs.Add(inf.LocationId);
                    }
                }
                foreach (var tok in ctx.View.Map.ResourceTokens)
                {
                    if (tok != null && !string.IsNullOrEmpty(tok.LocationId) && ownLocs.Contains(tok.LocationId))
                        selectable.Add(tok.LocationId);
                }
            }

            if (selectable.Count == 0)
            {
                return;
            }

            // 2. 地块现有矿产映射
            var tokenDeltaByLoc = new Dictionary<string, AssetDelta>(StringComparer.Ordinal);
            if (ctx.View?.Map?.ResourceTokens != null)
            {
                foreach (var tok in ctx.View.Map.ResourceTokens)
                {
                    if (tok == null || tok.Amount <= 0 || string.IsNullOrEmpty(tok.LocationId) || !selectable.Contains(tok.LocationId))
                        continue;
                    if (!tokenDeltaByLoc.TryGetValue(tok.LocationId, out var ld))
                    {
                        ld = new AssetDelta();
                        tokenDeltaByLoc[tok.LocationId] = ld;
                    }
                    ld.AddResource(tok.ResourceType, tok.Amount);
                }
            }

            // 3. 航道费用与归属事实
            var roadRoutes = new HashSet<string>(ctx.View?.Map?.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);
            var ownInfRoutes = new HashSet<string>(StringComparer.Ordinal);
            var oppByRoute = new Dictionary<string, int>(StringComparer.Ordinal);
            var oppScores = new Dictionary<int, int>();
            if (ctx.View?.Players != null)
            {
                foreach (var p in ctx.View.Players)
                {
                    if (p != null && p.PlayerId > 0) oppScores[p.PlayerId] = p.Score;
                }
            }
            var routeOppSet = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            var routeHasBank = new HashSet<string>(StringComparer.Ordinal);
            if (ctx.View?.Map?.Influences != null)
            {
                foreach (var inf in ctx.View.Map.Influences)
                {
                    if (inf == null) continue;
                    string rId = inf.RouteId;
                    if (string.IsNullOrEmpty(rId) && !string.IsNullOrEmpty(inf.SlotId) && inf.SlotId.StartsWith("route:", StringComparison.Ordinal))
                    {
                        var parts = inf.SlotId.Split(':');
                        if (parts.Length >= 2) rId = parts[1];
                    }
                    if (string.IsNullOrEmpty(rId)) continue;
                    bool isCompany = inf.OwnerSubject?.SubjectType == "company";
                    if (!isCompany && inf.PlayerId == ctx.SelfPlayerId)
                    {
                        ownInfRoutes.Add(rId);
                    }
                    else if (isCompany || inf.PlayerId <= 0)
                    {
                        routeHasBank.Add(rId);
                    }
                    else
                    {
                        if (!routeOppSet.TryGetValue(rId, out var set))
                        {
                            set = new HashSet<int>();
                            routeOppSet[rId] = set;
                        }
                        set.Add(inf.PlayerId);
                    }
                }
            }
            foreach (var kv in routeOppSet)
            {
                if (routeHasBank.Contains(kv.Key)) continue;
                int bestOpp = -1;
                int minScore = int.MaxValue;
                foreach (int pid in kv.Value)
                {
                    int sc = oppScores.TryGetValue(pid, out int v) ? v : 0;
                    if (bestOpp < 0 || sc < minScore) { minScore = sc; bestOpp = pid; }
                }
                if (bestOpp > 0) oppByRoute[kv.Key] = bestOpp;
            }

            // 4. 构造免费航道连通分量并邻接图
            var allLocIds = effMap.Map.Locations.Where(l => l != null && !string.IsNullOrEmpty(l.LocationId)).Select(l => l.LocationId).ToList();
            var freeAdj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var paidEdges = new List<(string A, string B, string RouteId, int OppPid)>();
            foreach (string lid in allLocIds) freeAdj[lid] = new List<string>();
            if (effMap.Map.Routes != null)
            {
                foreach (var r in effMap.Map.Routes)
                {
                    if (r == null || string.IsNullOrEmpty(r.FromLocationId) || string.IsNullOrEmpty(r.ToLocationId)) continue;
                    if (roadRoutes.Contains(r.RouteId) || ownInfRoutes.Contains(r.RouteId))
                    {
                        if (freeAdj.TryGetValue(r.FromLocationId, out var l1)) l1.Add(r.ToLocationId);
                        if (freeAdj.TryGetValue(r.ToLocationId, out var l2)) l2.Add(r.FromLocationId);
                    }
                    else
                    {
                        int oppPid = oppByRoute.TryGetValue(r.RouteId, out int op) ? op : -1;
                        paidEdges.Add((r.FromLocationId, r.ToLocationId, r.RouteId, oppPid));
                    }
                }
            }

            var compOfLoc = new Dictionary<string, int>(StringComparer.Ordinal);
            var compDeltas = new List<AssetDelta>();
            var queue = new Queue<string>();
            foreach (string root in allLocIds)
            {
                if (compOfLoc.ContainsKey(root)) continue;
                int compId = compDeltas.Count;
                var compDelta = new AssetDelta();
                compOfLoc[root] = compId;
                queue.Enqueue(root);
                while (queue.Count > 0)
                {
                    string cur = queue.Dequeue();
                    if (tokenDeltaByLoc.TryGetValue(cur, out var ld)) AddAssetDelta(compDelta, ld);
                    if (freeAdj.TryGetValue(cur, out var nbrs))
                    {
                        for (int i = 0; i < nbrs.Count; i++)
                        {
                            string nxt = nbrs[i];
                            if (!compOfLoc.ContainsKey(nxt))
                            {
                                compOfLoc[nxt] = compId;
                                queue.Enqueue(nxt);
                            }
                        }
                    }
                }
                compDeltas.Add(compDelta);
            }

            int compCount = compDeltas.Count;
            var reachedComps = new bool[compCount];
            var harvestDelta = new AssetDelta();
            string startLoc = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
            if (!string.IsNullOrEmpty(startLoc) && compOfLoc.TryGetValue(startLoc, out int startComp))
            {
                reachedComps[startComp] = true;
                AddAssetDelta(harvestDelta, compDeltas[startComp]);
            }
            foreach (string fid in freeLocs)
            {
                if (compOfLoc.TryGetValue(fid, out int fComp) && !reachedComps[fComp])
                {
                    reachedComps[fComp] = true;
                    AddAssetDelta(harvestDelta, compDeltas[fComp]);
                }
            }

            // 5. 贪心付费航道扩展（扣除外层左式消耗后的真实起始金券预算，支持 R7/R8 累计库存取整，支持 1 跳空分量桥接）
            int availGold = Math.Max(0, (ctx.SelfPlayer?.Resources?.GoldVoucher ?? 0) + Math.Min(0, ctx.PendingCostDelta?.GoldVoucher ?? 0));
            double goldUnit = ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, ctx.Round);
            double oppCoeff = ctx.ValueProfile.Profile.OpponentHarmWeight * 0.6;
            ResourceSet runningInv = null;
            if (ctx.Round >= 7)
            {
                runningInv = ctx.SelfPlayer?.Resources != null ? ctx.SelfPlayer.Resources.Clone() : new ResourceSet();
                ApplyPendingToResourceSet(runningInv, ctx.PendingCostDelta);
                ApplyPendingToResourceSet(runningInv, harvestDelta);
            }

            var compPaidAdj = new List<(int ToComp, int OppPid)>[compCount];
            for (int i = 0; i < compCount; i++) compPaidAdj[i] = new List<(int, int)>();
            foreach (var e in paidEdges)
            {
                if (!compOfLoc.TryGetValue(e.A, out int ca) || !compOfLoc.TryGetValue(e.B, out int cb) || ca == cb) continue;
                compPaidAdj[ca].Add((cb, e.OppPid));
                compPaidAdj[cb].Add((ca, e.OppPid));
            }

            double EvalDeltaValue(AssetDelta d)
            {
                if (d == null || d.IsZero()) return 0.0;
                return ctx.Round >= 7 && runningInv != null
                    ? ctx.ValueProfile.EvaluateEndgameRoundingDelta(runningInv, d).TotalValue
                    : ctx.ValueProfile.EvaluateDelta(d, ctx.Round, isExchange: false).TotalValue;
            }

            for (int step = 0; step < 7 && availGold >= 2; step++)
            {
                int bestComp1 = -1;
                int bestOpp1 = -1;
                int bestComp2 = -1;
                int bestOpp2 = -1;
                double bestNet = 0.0;

                for (int c = 0; c < compCount; c++)
                {
                    if (!reachedComps[c]) continue;
                    foreach (var edge in compPaidAdj[c])
                    {
                        int c1 = edge.ToComp;
                        if (reachedComps[c1]) continue;
                        double v1 = EvalDeltaValue(compDeltas[c1]);
                        double toll1 = 2.0 * goldUnit * (edge.OppPid > 0 ? (1.0 + oppCoeff) : 1.0);
                        double net1 = v1 - toll1;
                        if (net1 > bestNet)
                        {
                            bestNet = net1;
                            bestComp1 = c1;
                            bestOpp1 = edge.OppPid;
                            bestComp2 = -1;
                            bestOpp2 = -1;
                        }
                        if (v1 <= 1e-6 && availGold >= 4)
                        {
                            foreach (var edge2 in compPaidAdj[c1])
                            {
                                int c2 = edge2.ToComp;
                                if (c2 == c || reachedComps[c2]) continue;
                                double v2 = EvalDeltaValue(compDeltas[c2]);
                                if (v2 <= 1e-6) continue;
                                double toll2 = 2.0 * goldUnit * (edge2.OppPid > 0 ? (1.0 + oppCoeff) : 1.0);
                                double net2 = v2 - toll1 - toll2;
                                if (net2 > bestNet)
                                {
                                    bestNet = net2;
                                    bestComp1 = c1;
                                    bestOpp1 = edge.OppPid;
                                    bestComp2 = c2;
                                    bestOpp2 = edge2.OppPid;
                                }
                            }
                        }
                    }
                }

                if (bestComp1 < 0 || bestNet <= 0.0) break;

                reachedComps[bestComp1] = true;
                AddAssetDelta(harvestDelta, compDeltas[bestComp1]);
                availGold -= 2;
                harvestDelta.GoldVoucher -= 2;
                if (bestOpp1 > 0) AddOpponentDelta(s, bestOpp1, d => d.GoldVoucher += 2);
                if (runningInv != null)
                {
                    ApplyPendingToResourceSet(runningInv, compDeltas[bestComp1]);
                    runningInv.GoldVoucher = Math.Max(0, runningInv.GoldVoucher - 2);
                }
                if (bestComp2 >= 0)
                {
                    reachedComps[bestComp2] = true;
                    AddAssetDelta(harvestDelta, compDeltas[bestComp2]);
                    availGold -= 2;
                    harvestDelta.GoldVoucher -= 2;
                    if (bestOpp2 > 0) AddOpponentDelta(s, bestOpp2, d => d.GoldVoucher += 2);
                    if (runningInv != null)
                    {
                        ApplyPendingToResourceSet(runningInv, compDeltas[bestComp2]);
                        runningInv.GoldVoucher = Math.Max(0, runningInv.GoldVoucher - 2);
                    }
                }
            }

            AddAssetDelta(s.SelfDelta, harvestDelta);
        }

        private static void ApplyPendingToResourceSet(ResourceSet rs, AssetDelta delta)
        {
            if (rs == null || delta == null) return;
            rs.Originium = Math.Max(0, rs.Originium + delta.Originium);
            rs.OriginiumShard = Math.Max(0, rs.OriginiumShard + delta.OriginiumShard);
            rs.Iron = Math.Max(0, rs.Iron + delta.Iron);
            rs.PureOriginium = Math.Max(0, rs.PureOriginium + delta.PureOriginium);
            rs.GoldVoucher = Math.Max(0, rs.GoldVoucher + delta.GoldVoucher);
        }

        private static string BuildFullCacheKey(GameStateView view, int playerId, string cacheKey)
        {
            return (view?.GameId ?? string.Empty) + "|" +
                   (view?.ContentPackHash ?? string.Empty) + "|" +
                   (view?.StateRevision ?? 0).ToString(CultureInfo.InvariantCulture) + "|" +
                   playerId.ToString(CultureInfo.InvariantCulture) + "|" +
                   cacheKey;
        }

        private static void AddOpponentDelta(CandidateEffectSummary summary, int oppPlayerId, Action<AssetDelta> mutator)
        {
            var imp = summary.DirectPlayerImpacts.FirstOrDefault(x => x.TargetPlayerId == oppPlayerId);
            if (imp == null)
            {
                imp = new DirectPlayerImpact { TargetPlayerId = oppPlayerId };
                summary.DirectPlayerImpacts.Add(imp);
            }
            mutator(imp.TargetDelta);
        }

        public static void MergeSummary(CandidateEffectSummary target, CandidateEffectSummary add)
        {
            if (target == null || add == null) return;
            AddAssetDelta(target.SelfDelta, add.SelfDelta);
            target.MechanismScoreBonus += add.MechanismScoreBonus;
            if (add.IsExchange) target.IsExchange = true;
            if (add.IncludesWholeActionBudget) target.IncludesWholeActionBudget = true;
            if (add.ConsumesMainAction) target.ConsumesMainAction = true;
            if (add.IsOverlayBuild) target.IsOverlayBuild = true;
            target.ExtraActionCount += add.ExtraActionCount;
            target.UnboundCityMoveCount += add.UnboundCityMoveCount;
            target.UnboundExploreCount += add.UnboundExploreCount;
            if (add.AllowedWrappedMainActions != null && add.AllowedWrappedMainActions.Count > 0)
            {
                foreach (var act in add.AllowedWrappedMainActions)
                {
                    if (!string.IsNullOrEmpty(act) && !target.AllowedWrappedMainActions.Contains(act))
                        target.AllowedWrappedMainActions.Add(act);
                }
            }
            if (add.DirectPlayerImpacts != null && add.DirectPlayerImpacts.Count > 0)
            {
                foreach (var imp in add.DirectPlayerImpacts)
                {
                    if (imp == null) continue;
                    var existing = target.DirectPlayerImpacts.FirstOrDefault(x => x.TargetPlayerId == imp.TargetPlayerId);
                    if (existing == null)
                    {
                        var copy = new DirectPlayerImpact
                        {
                            TargetPlayerId = imp.TargetPlayerId,
                            IsUnknownAmount = imp.IsUnknownAmount
                        };
                        AddAssetDelta(copy.TargetDelta, imp.TargetDelta);
                        target.DirectPlayerImpacts.Add(copy);
                    }
                    else
                    {
                        AddAssetDelta(existing.TargetDelta, imp.TargetDelta);
                        if (imp.IsUnknownAmount) existing.IsUnknownAmount = true;
                    }
                }
            }
            if (add.CoverageGaps != null && add.CoverageGaps.Count > 0)
            {
                foreach (var gap in add.CoverageGaps)
                {
                    if (!string.IsNullOrEmpty(gap) && !target.CoverageGaps.Contains(gap))
                        target.CoverageGaps.Add(gap);
                }
            }
        }

        private static void CopySummaryInto(CandidateEffectSummary source, CandidateEffectSummary dest)
        {
            if (source == null || dest == null) return;
            dest.SelfDelta = new AssetDelta();
            AddAssetDelta(dest.SelfDelta, source.SelfDelta);
            dest.IsExchange = source.IsExchange;
            dest.IncludesWholeActionBudget = source.IncludesWholeActionBudget;
            dest.ConsumesMainAction = source.ConsumesMainAction;
            dest.IsOverlayBuild = source.IsOverlayBuild;
            dest.ExtraActionCount = source.ExtraActionCount;
            dest.UnboundCityMoveCount = source.UnboundCityMoveCount;
            dest.UnboundExploreCount = source.UnboundExploreCount;
            dest.MechanismScoreBonus = source.MechanismScoreBonus;
            dest.AllowedWrappedMainActions.Clear();
            if (source.AllowedWrappedMainActions != null)
                dest.AllowedWrappedMainActions.AddRange(source.AllowedWrappedMainActions);
            dest.CoverageLevel = source.CoverageLevel;
            if (source.CoverageLevel == ValuationCoverageLevel.Full)
                dest.CoverageGaps.Clear();
            dest.DirectPlayerImpacts.Clear();
            if (source.DirectPlayerImpacts != null)
            {
                foreach (var imp in source.DirectPlayerImpacts)
                {
                    if (imp == null) continue;
                    var impCopy = new DirectPlayerImpact
                    {
                        TargetPlayerId = imp.TargetPlayerId,
                        IsUnknownAmount = imp.IsUnknownAmount
                    };
                    AddAssetDelta(impCopy.TargetDelta, imp.TargetDelta);
                    dest.DirectPlayerImpacts.Add(impCopy);
                }
            }
        }

        private static CandidateEffectSummary CloneSummary(CandidateEffectSummary src)
        {
            var copy = new CandidateEffectSummary
            {
                IsExchange = src.IsExchange,
                IncludesWholeActionBudget = src.IncludesWholeActionBudget,
                ConsumesMainAction = src.ConsumesMainAction,
                IsDeclineOrEnd = src.IsDeclineOrEnd,
                IsOptional = src.IsOptional,
                SourceCategory = src.SourceCategory,
                SourceDefinitionId = src.SourceDefinitionId,
                TargetLocationId = src.TargetLocationId,
                TargetRouteId = src.TargetRouteId,
                TargetSlotId = src.TargetSlotId,
                FacilityDefinitionId = src.FacilityDefinitionId,
                CityBoardSlotIndex = src.CityBoardSlotIndex,
                IsOverlayBuild = src.IsOverlayBuild,
                ExtraActionCount = src.ExtraActionCount,
                UnboundCityMoveCount = src.UnboundCityMoveCount,
                UnboundExploreCount = src.UnboundExploreCount,
                CityStyleId = src.CityStyleId,
                MechanismScoreBonus = src.MechanismScoreBonus,
                AllowedWrappedMainActions = new List<string>(src.AllowedWrappedMainActions ?? new List<string>()),
                CoverageLevel = src.CoverageLevel,
                CoverageGaps = new List<string>(src.CoverageGaps ?? new List<string>())
            };
            AddAssetDelta(copy.SelfDelta, src.SelfDelta);
            if (src.DirectPlayerImpacts != null)
            {
                foreach (var imp in src.DirectPlayerImpacts)
                {
                    if (imp == null) continue;
                    var impCopy = new DirectPlayerImpact
                    {
                        TargetPlayerId = imp.TargetPlayerId,
                        IsUnknownAmount = imp.IsUnknownAmount
                    };
                    AddAssetDelta(impCopy.TargetDelta, imp.TargetDelta);
                    copy.DirectPlayerImpacts.Add(impCopy);
                }
            }
            return copy;
        }

        public static void AddAssetDelta(AssetDelta target, AssetDelta add)
        {
            if (target == null || add == null) return;
            target.Originium += add.Originium;
            target.OriginiumShard += add.OriginiumShard;
            target.Iron += add.Iron;
            target.PureOriginium += add.PureOriginium;
            target.GoldVoucher += add.GoldVoucher;
            target.Score += add.Score;
            target.PlaceInfluenceCount += add.PlaceInfluenceCount;
            target.RemoveInfluenceCount += add.RemoveInfluenceCount;
            target.RemoveOwnInfluenceCount += add.RemoveOwnInfluenceCount;
            target.DelayedRemoveOwnInfluenceCount += add.DelayedRemoveOwnInfluenceCount;
            target.ReplaceInfluenceCount += add.ReplaceInfluenceCount;
            target.MoveInfluenceCount += add.MoveInfluenceCount;
            target.MainActionCount += add.MainActionCount;
            target.EnterpriseUpgradeCount += add.EnterpriseUpgradeCount;
            target.EnterpriseSpecialCount += add.EnterpriseSpecialCount;
            target.CoverCharacterCount += add.CoverCharacterCount;
            target.BuildFacilityCount += add.BuildFacilityCount;
        }

        private static NormalizedValue GetProp(NormalizedValue obj, string name)
        {
            if (obj?.Kind != NormalizedValueKind.Object || obj.Properties == null) return null;
            for (int i = 0; i < obj.Properties.Count; i++)
            {
                if (string.Equals(obj.Properties[i].Name, name, StringComparison.Ordinal))
                    return obj.Properties[i].Value;
            }
            return null;
        }

        private static string ReadString(NormalizedValue obj, string name, string fallback = "")
        {
            var v = GetProp(obj, name);
            if (v == null) return fallback;
            if (v.Kind == NormalizedValueKind.String) return v.StringValue ?? fallback;
            if (v.Kind == NormalizedValueKind.StableReference) return v.ReferenceId ?? fallback;
            return fallback;
        }

        private static string ReadRefOrString(NormalizedValue obj, string name)
        {
            return ReadString(obj, name, string.Empty);
        }

        private static int ReadInt(NormalizedValue obj, string name, int fallback = 0)
        {
            var v = GetProp(obj, name);
            if (v?.Kind == NormalizedValueKind.Integer)
                return unchecked((int)Math.Max(int.MinValue, Math.Min(int.MaxValue, v.IntegerValue)));
            return fallback;
        }

        private static bool ReadBool(NormalizedValue obj, string name, bool fallback = false)
        {
            var v = GetProp(obj, name);
            return v?.Kind == NormalizedValueKind.Boolean ? v.BooleanValue : fallback;
        }

        private static int ReadPlayerArg(NormalizedValue obj, string name, int fallback)
        {
            var v = GetProp(obj, name);
            if (v == null) return fallback;
            if (v.Kind == NormalizedValueKind.Integer) return (int)v.IntegerValue;
            string s = v.Kind == NormalizedValueKind.String ? v.StringValue :
                v.Kind == NormalizedValueKind.StableReference ? v.ReferenceId : string.Empty;
            if (string.IsNullOrEmpty(s)) return fallback;
            if (s.StartsWith("p", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ? pid : fallback;
        }

        public static bool TryParseResourceType(string raw, out ResourceType type)
        {
            type = ResourceType.Originium;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string key = raw.Trim().Replace("-", string.Empty).Replace("_", string.Empty).ToLowerInvariant();
            switch (key)
            {
                case "originium":
                case "orirock":
                    type = ResourceType.Originium;
                    return true;
                case "originiumshard":
                    type = ResourceType.OriginiumShard;
                    return true;
                case "iron":
                    type = ResourceType.Iron;
                    return true;
                case "pureoriginium":
                    type = ResourceType.PureOriginium;
                    return true;
                case "gold":
                case "goldvoucher":
                    type = ResourceType.GoldVoucher;
                    return true;
                default:
                    return false;
            }
        }
    }
}
