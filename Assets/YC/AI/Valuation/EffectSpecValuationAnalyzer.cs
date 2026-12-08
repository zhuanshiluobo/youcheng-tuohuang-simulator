using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;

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

        private readonly Dictionary<string, CandidateEffectSummary> cache =
            new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
        private readonly object cacheLock = new object();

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
            GameState previewState = null)
        {
            var vp = valueProfile ?? new ValueProfileService();
            int effRound = Math.Max(1, round);

            if (!string.IsNullOrEmpty(cacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, cacheKey);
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
                PreviewState = previewState
            };
            ctx.VirtualSupplyRemaining = ctx.SelfPlayer?.InfluenceSupply ?? 20;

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

            if (!string.IsNullOrEmpty(cacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, cacheKey);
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
            int round)
        {
            if (summary == null || valueProfile == null) return 0.0;
            int r = Math.Max(1, round);
            var self = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId);
            double assetVal = r >= 7
                ? valueProfile.EvaluateEndgameRoundingDelta(self?.Resources, summary.SelfDelta).TotalValue
                : valueProfile.EvaluateDelta(summary.SelfDelta, r, summary.IsExchange, summary.IncludesWholeActionBudget).TotalValue;

            // EvaluateDelta does not include MainAction/BuildFacility unless includeActionBudget=true;
            // Ensure free Build/MainAction specs retain full economic incentive when embedded inside cards/abilities.
            double extraBudgetVal = 0.0;
            if (!summary.IncludesWholeActionBudget && summary.SelfDelta != null)
            {
                if (summary.SelfDelta.MainActionCount > 0)
                    extraBudgetVal += summary.SelfDelta.MainActionCount * valueProfile.GetEffectValue("action.main", r);
                if (summary.SelfDelta.BuildFacilityCount > 0 && summary.SelfDelta.Score == 0 && !summary.ConsumesMainAction)
                    extraBudgetVal += summary.SelfDelta.BuildFacilityCount * Math.Max(10.0, valueProfile.GetEffectValue("facility.build", r) * 0.45);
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
                            previewState: previewState);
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

            // 2. 分支选择式（effect.flow.choice）
            if (typeId == LuaDomainEffectTypeIds.Choice)
            {
                return EvaluateChoiceSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 3. 有序次数分配（effect.flow.allocate_effects）
            if (typeId == AllocationEffects.TypeId)
            {
                return EvaluateAllocationSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 4. 收尾包装节点（effect.character.content.cleanup_offer）
            if (typeId == CharacterContentEffectExecutor.CleanupOfferTypeId)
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
            if (typeId == ResourceEffectTypeIds.Gain)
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
                    int stock = ctx.SelfPlayer?.Resources?.Get(fromType) ?? 1;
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
                        int usable = Math.Min(count, Math.Max(0, ctx.VirtualSupplyRemaining));
                        ctx.VirtualSupplyRemaining = Math.Max(0, ctx.VirtualSupplyRemaining - usable);
                        s.SelfDelta.PlaceInfluenceCount += usable;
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
                    int oppCount = ctx.View?.Map?.Influences != null
                        ? ctx.View.Map.Influences.Count(i => i != null && i.PlayerId > 0 && i.PlayerId != ctx.SelfPlayerId)
                        : count;
                    int ownCount = ctx.View?.Map?.Influences != null
                        ? ctx.View.Map.Influences.Count(i => i != null && i.PlayerId == ctx.SelfPlayerId)
                        : 0;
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
                int oppScore = ReadInt(args, "scoreRemovedPlayers", 1);
                int selfScore = ReadInt(args, "scoreExecutor", 1);
                s.SelfDelta.Score += selfScore;
                if (ctx.View?.Players != null && oppScore > 0)
                {
                    foreach (var pl in ctx.View.Players)
                    {
                        if (pl != null && pl.PlayerId != ctx.SelfPlayerId)
                        {
                            AddOpponentDelta(s, pl.PlayerId, d => d.Score += oppScore);
                        }
                    }
                }
                s.MechanismScoreBonus += 4.0;
                quantified = true;
            }

            // 7. 设施、城市移动、探索、收集、主行动
            else if (typeId == FacilityEntryEffectTypeIds.Build)
            {
                string payMode = ReadString(args, "paymentMode", "auto");
                bool consumeMain = ReadBool(args, "consumeMainAction", false);
                s.SelfDelta.BuildFacilityCount += 1;
                if (string.Equals(payMode, "free", StringComparison.OrdinalIgnoreCase))
                {
                    s.MechanismScoreBonus += 14.0;
                }
                else if (GetProp(args, "resourceDiscount") != null)
                {
                    int disc = ReadInt(args, "resourceDiscount", 0);
                    s.MechanismScoreBonus += Math.Max(2.0, disc * 2.5);
                }
                else
                {
                    s.MechanismScoreBonus += 6.0;
                }
                if (consumeMain) s.ConsumesMainAction = true;
                quantified = true;
            }
            else if (typeId == CityMoveEffectTypeIds.Move)
            {
                bool waive = ReadBool(args, "waiveBaseCost", false);
                if (ctx.VirtualSupplyRemaining > 0)
                {
                    ctx.VirtualSupplyRemaining--;
                    s.SelfDelta.PlaceInfluenceCount += 1;
                }
                if (!waive) s.SelfDelta.OriginiumShard -= 2;
                s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("city.move", ctx.Round);
                quantified = true;
            }
            else if (typeId == ExplorationEffectTypeIds.Explore)
            {
                if (ctx.VirtualSupplyRemaining > 0)
                {
                    ctx.VirtualSupplyRemaining--;
                    s.SelfDelta.PlaceInfluenceCount += 1;
                }
                s.MechanismScoreBonus += 10.0;
                quantified = true;
            }
            else if (typeId == ResourceCollectionEffectExecutor.TypeId)
            {
                s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("location.harvest", ctx.Round);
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
                s.SelfDelta.EnterpriseUpgradeCount += 1;
                if (ctx.View?.Players != null)
                {
                    foreach (var pl in ctx.View.Players)
                    {
                        if (pl != null && pl.PlayerId != ctx.SelfPlayerId)
                            AddOpponentDelta(s, pl.PlayerId, d => d.EnterpriseUpgradeCount += 1);
                    }
                }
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

            // 若 Spec 挂有动态 CompletionHandlerId（说明后续收益要在运行后二次展开），标注部分覆盖并叠加已知静态结构分
            if (hasContinuation)
            {
                hasUncovered = true;
                s.CoverageGaps.Add("completion_handler:" + spec.CompletionHandlerId);
                if (!quantified && TryGetBuiltinLuaSummary(spec.CompletionHandlerId, out var handlerLua))
                {
                    CopySummaryInto(handlerLua, s);
                    quantified = true;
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

            // 校验左式在当前可见状态下的可支付性
            bool leftPayable = CanAffordDelta(ctx.SelfPlayer?.Resources, leftSum.SelfDelta) &&
                               (leftSum.SelfDelta.Score >= 0 || (ctx.SelfPlayer?.Score ?? 0) >= -leftSum.SelfDelta.Score);
            if (leftPayable && leftSum.SelfDelta.RemoveOwnInfluenceCount > 0)
            {
                int ownOnBoard = ctx.View?.Map?.Influences?.Count(i => i != null && i.PlayerId == ctx.SelfPlayerId) ?? 0;
                if (ownOnBoard < leftSum.SelfDelta.RemoveOwnInfluenceCount) leftPayable = false;
            }

            // 右式（收益）
            var rightSum = EvaluateSpecList(groups[1], ctx, depth + 1, out bool rightQ, out bool rightUnc);

            if (!leftPayable)
            {
                ctx.VirtualSupplyRemaining = savedSupply;
                if (isOptional)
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
                // 强制条件不可支付：给出惩罚避免误触发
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
                // 可选且净负期望：理性对局默认可跳过不亏
                ctx.VirtualSupplyRemaining = savedSupply;
                quantified = true;
                return new CandidateEffectSummary
                {
                    IsOptional = true,
                    IsExchange = true,
                    CoverageLevel = ValuationCoverageLevel.Full
                };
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
            var rangeVal = GetProp(args, "amountRange");
            if (rangeVal?.Kind == NormalizedValueKind.Object)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
                return s;
            }

            var groups = spec.NestedEffectGroups;
            if (groups == null || groups.Count == 0)
            {
                var options = GetProp(args, "options");
                if (options?.Kind == NormalizedValueKind.Array && options.Items != null)
                {
                    // 若是资源/数值纯选项（例如多选 1 资源）按最佳选项估计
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
                bool afford = CanAffordDelta(ctx.SelfPlayer?.Resources, br.SelfDelta);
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
                    if (!CanAffordDelta(ctx.SelfPlayer?.Resources, trial))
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

                // B. 通用 AbilityAction 调用节点
                string actionId = ReadString(args, "actionId");
                string abilityIdArg = ReadString(args, "abilityId");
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

                // E. 企业特效节点
                if (typeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial)
                {
                    string specialId = ReadString(args, "specialId");
                    var entIds = GetProp(args, "enterpriseItemIds");
                    string entItemId = entIds?.Kind == NormalizedValueKind.Array && entIds.Items.Count > 0 ? entIds.Items[0]?.StringValue ?? string.Empty : string.Empty;
                    if (!string.IsNullOrEmpty(specialId) && registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, entItemId, specialId, out specs) && specs.Count > 0)
                        return true;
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

            EffectSpec Search(IList<EffectSpec> list, int d)
            {
                if (list == null || d > MaxRecursionDepth) return null;
                foreach (var sp in list)
                {
                    if (sp == null) continue;
                    if (sp.EffectTypeId == targetType)
                    {
                        if (targetType == AllocationEffects.TypeId &&
                            request.CandidateIds != null &&
                            sp.AllocationOptions != null &&
                            sp.AllocationOptions.Count == request.CandidateIds.Count)
                            return sp;
                        if (targetType != AllocationEffects.TypeId)
                            return sp;
                    }
                    var found = Search(sp.Children, d + 1);
                    if (found != null) return found;
                    if (sp.NestedEffectGroups != null)
                    {
                        foreach (var grp in sp.NestedEffectGroups)
                        {
                            found = Search(grp, d + 1);
                            if (found != null) return found;
                        }
                    }
                }
                return null;
            }

            return Search(specs, 0);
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
                int have = res?.Get(rt) ?? 0;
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

        private static string BuildFullCacheKey(GameStateView view, int playerId, string cacheKey)
        {
            return (view?.ContentPackHash ?? string.Empty) + "|" +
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
            dest.MechanismScoreBonus = source.MechanismScoreBonus;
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
                CityStyleId = src.CityStyleId,
                MechanismScoreBonus = src.MechanismScoreBonus,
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
