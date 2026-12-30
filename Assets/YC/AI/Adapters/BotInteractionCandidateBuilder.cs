using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using YC.AI.Contracts;
using YC.AI.Strategic;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Interactions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Economy;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Adapters
{
    /// <summary>
    /// 开放交互请求（OpenRequests）候选构建器（0 正则、0 中文散文解析、0 卡名硬编码）：
    /// 完整保留全部原生 GameCommand 协议（AnswerInteraction / PreparePaymentDraft / InvokeSettlementOption），
    /// 通过 EffectSpec 预览递归分析与结构化领域元数据估值。
    /// </summary>
    internal static class BotInteractionCandidateBuilder
    {
        public static void EnumerateSingleOpenRequest(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> result)
        {
            if (ctx.AllowOptionalInsertions && request.AnswerSchema != "boolean_accept")
            {
                bool isUnpayableSubstitutablePayment =
                    (request.Kind == "effect.resource.payment_confirmation" ||
                     request.Kind == ResourcePaymentChoiceEffectExecutor.InteractionTypeId ||
                     request.Kind == "action.decline_effect") &&
                    request.PromptParameters?.Properties?.Any(p => p.Name == "canPay" && p.Value?.Kind == NormalizedValueKind.Boolean && !p.Value.BooleanValue) == true &&
                    request.PromptParameters?.Properties?.Any(p => p.Name == "canSubstitute" && p.Value?.Kind == NormalizedValueKind.Boolean && p.Value.BooleanValue) == true;
                foreach (var ins in ctx.Observation.SettlementOptions.Where(o =>
                    o != null && o.EntryKind == "optional_insertion" && o.InteractionId == request.InteractionId))
                {
                    var cmd = EffectInteractionCommands.InvokeSettlementOption(ctx.PlayerId, ins.OptionId, ins.TargetUseId, ins.StateRevision);
                    var insSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "settlement_insertion",
                        SourceDefinitionId = ins.SourceDefinitionId ?? string.Empty,
                        IsOptional = true,
                        CoverageLevel = ValuationCoverageLevel.Partial,
                        CoverageGaps = { "settlement_insertion_option:" + ins.LocalId }
                    };
                    EnrichSettlementOptionSummary(ctx, ins, activeRequest: request, insSummary, isOptionalInsertion: true);
                    if (isUnpayableSubstitutablePayment)
                    {
                        insSummary.MechanismScoreBonus += 30.0;
                    }
                    result.Add(new BotCandidate
                    {
                        CandidateId = "insertion:" + ins.OptionId,
                        Category = "settlement.optional_insertion",
                        CommandKind = cmd.Kind,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        SourceId = ins.SourceDefinitionId ?? string.Empty,
                        EffectSummary = insSummary
                    });
                }
            }

            EnumerateLegacyPaymentDraftCandidates(ctx, request, result);
            EnumerateInteractionCandidates(ctx, request, result);
        }

        private static void EnumerateLegacyPaymentDraftCandidates(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            if (request == null || ctx?.PreviewStateOrNull == null || ctx.EffectRegistry == null) return;
            if (request.Kind != "effect.resource.payment_confirmation" &&
                request.Kind != "action.decline_effect" &&
                request.Kind != ResourcePaymentChoiceEffectExecutor.InteractionTypeId)
            {
                return;
            }

            bool canSubstitute = request.PromptParameters?.Properties?.Any(p =>
                p.Name == "canSubstitute" && p.Value?.Kind == NormalizedValueKind.Boolean && p.Value.BooleanValue) == true;
            if (!canSubstitute) return;

            bool canPay = request.PromptParameters?.Properties?.Any(p =>
                p.Name == "canPay" && p.Value?.Kind == NormalizedValueKind.Boolean && p.Value.BooleanValue) == true;

            var payOwner = ctx.PreviewStateOrNull.EffectRuntime?.EffectNodes?.Find(n => n.EffectId == request.OwnerEffectId);
            if (payOwner?.Payment == null || payOwner.Payment.PaymentProtocolVersion != 2 || !payOwner.Payment.BeforePaymentReady || payOwner.Payment.IsCommitted)
                return;

            PaymentSourceProjection srcView;
            try
            {
                srcView = ResourcePaymentDraftHost.QuerySources(ctx.PreviewStateOrNull, ctx.EffectRegistry, payOwner);
            }
            catch
            {
                return;
            }
            if (srcView?.Sources == null || srcView.Sources.Count == 0) return;

            var rem = ResourcePaymentPreparationService.Remaining(payOwner.Payment);
            var deficit = new Dictionary<ResourceType, int>();
            int totalDeficit = 0;
            foreach (var rt in PaymentResources.Types)
            {
                int have = ctx.Self?.Resources?.Get(rt) ?? 0;
                int def = Math.Max(0, rem.Get(rt) - have);
                deficit[rt] = def;
                totalDeficit += def;
            }

            if (srcView.Edit != null)
            {
                var cancelCmd = new GameCommand { PlayerId = ctx.PlayerId, Kind = GameCommandKind.PreparePaymentDraft };
                cancelCmd.Parameters["operation"] = "cancel_source_edit";
                cancelCmd.Parameters["ownerEffectId"] = payOwner.EffectId;
                cancelCmd.Parameters["interactionId"] = request.InteractionId;
                cancelCmd.Parameters["editId"] = srcView.Edit.EditId ?? string.Empty;
                cancelCmd.Parameters["paymentGeneration"] = srcView.PaymentGeneration.ToString(CultureInfo.InvariantCulture);
                cancelCmd.Parameters["expectedRevision"] = request.StateRevision.ToString(CultureInfo.InvariantCulture);
                output.Add(new BotCandidate
                {
                    CandidateId = "pay_src_cancel:" + srcView.Edit.EditId,
                    Category = "payment.source_edit_cancel",
                    CommandKind = GameCommandKind.PreparePaymentDraft,
                    Command = cancelCmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "payment.source_edit_cancel",
                        MechanismScoreBonus = !canPay ? 20.0 : -5.0,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
                return;
            }

            foreach (var row in srcView.Sources)
            {
                if (row?.Rule == null || !row.Eligible || row.MaxAmount <= 0 || row.Rule.Insertion != null) continue;
                if (string.Equals(row.DraftStatus, "valid", StringComparison.Ordinal)) continue;

                var alloc = new ResourceSet();
                int used = 0;
                // 先尽量补足玩家缺口，再视需要替换为最高价值资源
                foreach (var rt in row.Rule.AllowedResourceTypes.OrderByDescending(t => deficit.TryGetValue(t, out int d) ? d : 0))
                {
                    if (used >= row.MaxAmount) break;
                    int cap = Math.Min(row.MaxAmount - used, row.RowMaximums?.Get(rt) ?? 0);
                    int want = totalDeficit > 0 ? deficit[rt] : Math.Min(cap, rem.Get(rt));
                    if (want <= 0) continue;
                    int take = Math.Min(cap, want);
                    if (take > 0)
                    {
                        alloc.Set(rt, take);
                        used += take;
                    }
                }
                if (used == 0) continue;

                var itemIds = new List<string>();
                if (row.Rule.ItemCost != null)
                {
                    int reqItems = checked(used * row.Rule.ItemCost.CountPerUnit);
                    if (row.AvailableItems == null || row.AvailableItems.Count < reqItems) continue;
                    itemIds.AddRange(row.AvailableItems.Take(reqItems).Select(i => i.ItemId));
                }

                var cmd = new GameCommand { PlayerId = ctx.PlayerId, Kind = GameCommandKind.PreparePaymentDraft };
                cmd.Parameters["operation"] = "save_source";
                cmd.Parameters["ownerEffectId"] = payOwner.EffectId;
                cmd.Parameters["interactionId"] = request.InteractionId;
                cmd.Parameters["sourceKey"] = row.Rule.SourceRef?.SourceKey ?? string.Empty;
                cmd.Parameters["ruleId"] = row.Rule.RuleId ?? string.Empty;
                cmd.Parameters["paymentGeneration"] = srcView.PaymentGeneration.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters["draftRevision"] = row.DraftRevision.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters["allocation"] = string.Join(",", PaymentResources.Types.Select(t => $"{t}={alloc.Get(t)}"));
                if (itemIds.Count > 0)
                    cmd.Parameters["itemIds"] = JsonConvert.SerializeObject(itemIds);
                cmd.Parameters["expectedRevision"] = request.StateRevision.ToString(CultureInfo.InvariantCulture);

                var delta = new AssetDelta();
                int coveredDef = 0;
                foreach (var rt in PaymentResources.Types)
                {
                    int sub = alloc.Get(rt);
                    if (sub > 0)
                    {
                        delta.AddResource(rt, sub);
                        coveredDef += Math.Min(sub, deficit[rt]);
                    }
                    int sur = row.Rule.UnitResourceCost != null ? row.Rule.UnitResourceCost.Get(rt) * used : 0;
                    if (sur > 0) delta.AddResource(rt, -sur);
                }

                double bonus = 0.0;
                if (!canPay && coveredDef > 0)
                    bonus = coveredDef >= totalDeficit ? 45.0 : 20.0 * coveredDef;

                output.Add(new BotCandidate
                {
                    CandidateId = "pay_src_save:" + row.Rule.RuleId,
                    Category = "payment.source_draft",
                    CommandKind = GameCommandKind.PreparePaymentDraft,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    SourceId = row.Rule.SourceRef?.DefinitionId ?? string.Empty,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "payment.source_draft",
                        SelfDelta = delta,
                        MechanismScoreBonus = bonus,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        public static void EnrichSettlementOptionSummary(
            CandidateEvaluationContext ctx,
            CharacterSettlementOption opt,
            InteractionView activeRequest,
            CandidateEffectSummary summary,
            bool isOptionalInsertion)
        {
            if (opt == null || summary == null) return;
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            var vp = ctx.ValueProfile;

            if (opt.RequiredGoldVoucherAmount > 0)
            {
                summary.SelfDelta.GoldVoucher -= opt.RequiredGoldVoucherAmount;
            }

            // 1. 角色双发可选插入（已扣 GoldVoucher，边际收益仅计入第二模式 min(strat, tact)）
            if (isOptionalInsertion &&
                !string.IsNullOrEmpty(opt.OptionId) &&
                opt.OptionId.IndexOf(CharacterSettlementOptionQuery.DoubleUseActionId, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string activeCharDef = CandidateEvaluationContext.ResolveActiveCharacterDefinitionId(view, activeRequest, playerId, out string cardInstId);
                var preview = ctx.PreviewStateOrNull;
                double stratVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                    preview, view, playerId, activeCharDef, CharacterEffectModes.Strategy, vp, ctx.StrategicContext, cardInstId);
                double tactVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                    preview, view, playerId, activeCharDef, CharacterEffectModes.Tactic, vp, ctx.StrategicContext, cardInstId);
                double marginalSecondMode = Math.Max(0.0, Math.Min(stratVal, tactVal));
                // 若是无金券消耗的一次性自弃置双发持续牌（如阿米娅），早中期不为微弱第二面浪费宝贵的一次双发机会
                double selfConsumeThreshold = opt.RequiredGoldVoucherAmount <= 0
                    ? (ctx.Round <= 6 ? 3.5 : 1.0)
                    : 0.0;
                bool canAffordGold = (ctx.Self?.Resources?.GoldVoucher ?? 0) >= opt.RequiredGoldVoucherAmount;
                summary.MechanismScoreBonus = canAffordGold ? (marginalSecondMode - selfConsumeThreshold) : -30.0;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 2. 支付窗口可选插入标记：不盲目硬加固定分数，继续走结构化预览并与被替代资源的边际价值对比
            bool isPaymentInsertionWindow = isOptionalInsertion && activeRequest != null &&
                (activeRequest.Kind == "effect.resource.payment_confirmation" ||
                 activeRequest.Kind == ResourcePaymentChoiceEffectExecutor.InteractionTypeId ||
                 activeRequest.Kind == FacilitySelectionEffectExecutor.NormalBuildInteractionType);

            // 3. 结构化预览收尾 / 奖励来源 EffectSpec（优先消费结构化估值预览 valuationPreview.v1，并精准匹配 Option 对应的 AbilityId）
            var previewState = ctx.PreviewStateOrNull;
            if (ctx.EffectRegistry != null && previewState != null && !string.IsNullOrEmpty(opt.SourceDefinitionId))
            {
                string optAbilityId = string.Empty;
                if (!string.IsNullOrEmpty(opt.WindowId) && previewState.EffectRuntime?.EffectNodes != null)
                {
                    var win = previewState.EffectRuntime.EffectNodes
                        .Select(n => n?.SettlementWindow)
                        .FirstOrDefault(w => w != null && w.Context != null && string.Equals(w.Context.Id, opt.WindowId, StringComparison.Ordinal));
                    var matchedEntry = win?.Entries?.FirstOrDefault(e => e != null && string.Equals(e.OptionId, opt.OptionId, StringComparison.Ordinal));
                    if (matchedEntry != null && !string.IsNullOrEmpty(matchedEntry.AbilityId))
                        optAbilityId = matchedEntry.AbilityId;
                }
                if (string.IsNullOrEmpty(optAbilityId) && !string.IsNullOrEmpty(opt.LocalId))
                {
                    optAbilityId = opt.LocalId.EndsWith(".cleanup_order", StringComparison.Ordinal)
                        ? opt.LocalId.Substring(0, opt.LocalId.Length - ".cleanup_order".Length)
                        : opt.LocalId;
                }

                var decls = ctx.EffectRegistry.GetAbilityDeclarationsForDefinition(opt.SourceDefinitionId);
                var matchedByAbility = !string.IsNullOrEmpty(optAbilityId)
                    ? decls.Where(d => d != null && string.Equals(d.AbilityId, optAbilityId, StringComparison.Ordinal)).ToList()
                    : new List<AbilitySourceDeclaration>();
                var cleanupOrSourceDecls = matchedByAbility.Count > 0
                    ? matchedByAbility
                    : decls.Where(d => d != null &&
                        (isOptionalInsertion || d.Kind == "cleanup" ||
                         (d.ObservedEvents != null && d.ObservedEvents.Contains("PlayerCleanupStarted")))).ToList();
                if (cleanupOrSourceDecls.Count == 0 && decls.Count > 0)
                    cleanupOrSourceDecls = decls.ToList();

                double overflowVal = ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
                void FinalizeAndSynergizeSettlementSummary(CandidateEffectSummary analyzedSum)
                {
                    EffectSpecValuationAnalyzer.MergeSummary(summary, analyzedSum);
                    if (isPaymentInsertionWindow)
                    {
                        double savedUnitVal = EstimatePaymentInsertionSavedUnitValue(ctx, activeRequest, vp);
                        summary.MechanismScoreBonus += savedUnitVal;
                    }
                    if (!EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, summary.SelfDelta))
                    {
                        summary.MechanismScoreBonus -= 30.0;
                    }

                    // 第三层载体蓄能兑换节奏协同（D09 声望等减费/终局兑现；T09 收尾 3 标按终局目标兑纯源石或部署）
                    var entPlan = ctx.StrategicContext?.EntrepreneurPlan;
                    if (entPlan != null && entPlan.HasPrestigeEngine && summary.SelfDelta.Score > 0)
                    {
                        var ftPr = vp.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                        if (entPlan.HoldPrestigeForDiscount) summary.MechanismScoreBonus -= ftPr.EntrepreneurHoldPrestigePenalty;
                        else if (entPlan.HasPrestigeDiscount || ctx.Round >= 7) summary.MechanismScoreBonus += entPlan.HasPrestigeDiscount ? 8.0 : 4.0;
                    }
                    if (entPlan != null && entPlan.HasRemovalStorageEngine && entPlan.StoredRemovalTokenCount >= 3)
                    {
                        if (summary.SelfDelta.PureOriginium > 0 && entPlan.PreferPureOriginiumFromStorage)
                            summary.MechanismScoreBonus += 5.5;
                        if (summary.SelfDelta.PlaceInfluenceCount > 0 && entPlan.PreferDeployFromStorage)
                            summary.MechanismScoreBonus += 5.5;
                    }

                    if (analyzedSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                    {
                        summary.CoverageLevel = analyzedSum.CoverageLevel;
                        summary.CoverageGaps.Clear();
                        if (analyzedSum.CoverageGaps.Count > 0) summary.CoverageGaps.AddRange(analyzedSum.CoverageGaps);
                    }
                }

                // 3a. 优先消费精确绑定的结构化估值预览（PreviewValuation / valuationPreviews）
                if (!isPaymentInsertionWindow)
                {
                    var vpKeys = new List<string>();
                    if (!string.IsNullOrEmpty(optAbilityId)) vpKeys.Add(optAbilityId);
                    foreach (var d in cleanupOrSourceDecls)
                    {
                        if (!string.IsNullOrEmpty(d.AbilityId) && !vpKeys.Contains(d.AbilityId)) vpKeys.Add(d.AbilityId);
                        if (!string.IsNullOrEmpty(d.HandlerRef) && !vpKeys.Contains(d.HandlerRef)) vpKeys.Add(d.HandlerRef);
                    }
                    string firstFace = cleanupOrSourceDecls.FirstOrDefault()?.ActiveFaceId ?? string.Empty;
                    foreach (string vpKey in vpKeys)
                    {
                        if (ctx.EffectRegistry.TryPreviewStructuredValuation(
                                previewState, playerId, vpKey, out var vpNode,
                                sourceItemId: opt.SourceItemId ?? string.Empty,
                                activeFaceId: firstFace) &&
                            vpNode != null)
                        {
                            var vpSum = ctx.SpecAnalyzer.AnalyzePreviewNode(
                                vpNode,
                                view,
                                playerId,
                                ctx.Round,
                                vp,
                                isCleanupContext: !isOptionalInsertion,
                                cacheKey: "settle_vp:" + opt.OptionId + ":" + vpKey,
                                sourceCategory: summary.SourceCategory,
                                sourceDefinitionId: opt.SourceDefinitionId,
                                effectRegistry: ctx.EffectRegistry,
                                previewState: previewState,
                                overflowActionValue: overflowVal);
                            if (vpSum != null && vpSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                            {
                                FinalizeAndSynergizeSettlementSummary(vpSum);
                                return;
                            }
                        }
                    }
                }

                bool analyzedAny = false;
                var aggregatedSpecs = new List<EffectSpec>();
                foreach (var d in cleanupOrSourceDecls)
                {
                    if (isPaymentInsertionWindow && d.QueryKinds != null && d.QueryKinds.Contains(ResourcePaymentSourceService.QueryKind) &&
                        !string.IsNullOrEmpty(d.HandlerRef) &&
                        ctx.EffectRegistry.TryPreviewAbilitySourceHandlerSpecs(previewState, d.AbilityId, playerId, opt.SourceItemId ?? string.Empty, d.ActiveFaceId, out var paySpecs) &&
                        paySpecs != null && paySpecs.Count > 0)
                    {
                        aggregatedSpecs.AddRange(paySpecs);
                    }
                    else if (d.ObservedEvents != null && d.ObservedEvents.Contains("PlayerCleanupStarted") &&
                        d.AbilityId != null &&
                        ctx.EffectRegistry.TryPreviewCharacterModeSpecs(previewState, playerId, opt.SourceItemId ?? string.Empty,
                            CharacterAbilitySpecIdFromCleanup(d.AbilityId), out _, out _, out var clnSpecs) &&
                        clnSpecs != null && clnSpecs.Count > 0)
                    {
                        aggregatedSpecs.AddRange(clnSpecs);
                    }
                    else if (!string.IsNullOrEmpty(d.HandlerRef) &&
                             ctx.EffectRegistry.TryPreviewAbilitySourceHandlerSpecs(previewState, d.AbilityId, playerId, opt.SourceItemId ?? string.Empty, d.ActiveFaceId, out var hSpecs) &&
                             hSpecs != null && hSpecs.Count > 0)
                    {
                        aggregatedSpecs.AddRange(hSpecs);
                    }
                    else if (d.Actions != null)
                    {
                        foreach (var act in d.Actions)
                        {
                            var sref = new AbilitySourceRef { AbilityId = d.AbilityId, DefinitionId = d.DefinitionId, ItemId = opt.SourceItemId ?? string.Empty, AuthorizedPlayerId = playerId };
                            if (ctx.EffectRegistry.TryPreviewAbilityActionSpecs(previewState, sref, act.ActionId, null, out var c, out var b, out var a))
                            {
                                if (c != null) aggregatedSpecs.AddRange(c);
                                if (b != null) aggregatedSpecs.AddRange(b);
                                if (a != null) aggregatedSpecs.AddRange(a);
                            }
                        }
                    }
                }

                if (aggregatedSpecs.Count > 0)
                {
                    var specSum = ctx.SpecAnalyzer.AnalyzeSpecs(
                        aggregatedSpecs,
                        view,
                        playerId,
                        ctx.Round,
                        vp,
                        isCleanupContext: !isOptionalInsertion,
                        cacheKey: "settle_opt:" + opt.OptionId + ":" + opt.SourceDefinitionId,
                        sourceCategory: summary.SourceCategory,
                        sourceDefinitionId: opt.SourceDefinitionId,
                        effectRegistry: ctx.EffectRegistry,
                        previewState: previewState,
                        overflowActionValue: overflowVal);

                    FinalizeAndSynergizeSettlementSummary(specSum);
                    if (specSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        analyzedAny = true;
                }

                if (analyzedAny) return;
            }

            if (isPaymentInsertionWindow)
            {
                if (EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, summary.SelfDelta))
                {
                    double savedUnitVal = EstimatePaymentInsertionSavedUnitValue(ctx, activeRequest, vp);
                    summary.MechanismScoreBonus += savedUnitVal;
                }
                else
                {
                    summary.MechanismScoreBonus -= 30.0;
                }
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
        }

        private static double EstimatePaymentInsertionSavedUnitValue(
            CandidateEvaluationContext ctx,
            InteractionView activeRequest,
            ValueProfileService vp)
        {
            double defaultUnit = vp.GetEffectiveUnitPrice(AssetValueKind.Originium, ctx.Round);
            var paramsObj = activeRequest?.PromptParameters;
            if (paramsObj?.Kind != NormalizedValueKind.Object || paramsObj.Properties == null)
                return defaultUnit;

            var rem = paramsObj.Properties.FirstOrDefault(p => p.Name == "remainingCost")?.Value
                   ?? paramsObj.Properties.FirstOrDefault(p => p.Name == "cost")?.Value;
            if (rem?.Kind != NormalizedValueKind.Object || rem.Properties == null)
                return defaultUnit;

            double bestSaved = 0.0;
            foreach (var prop in rem.Properties)
            {
                if (prop.Value?.Kind != NormalizedValueKind.Integer || prop.Value.IntegerValue <= 0)
                    continue;
                if (!Enum.TryParse<ResourceType>(prop.Name, true, out var rt)) continue;
                double u = vp.GetEffectiveUnitPrice(ValueProfile.ToAssetKind(rt), ctx.Round);
                if (u > bestSaved) bestSaved = u;
            }
            return bestSaved > 0.0 ? bestSaved : defaultUnit;
        }

        private static string CharacterAbilitySpecIdFromCleanup(string cleanupAbilityId)
        {
            if (string.IsNullOrEmpty(cleanupAbilityId)) return string.Empty;
            const string suffix = ".cleanup";
            return cleanupAbilityId.EndsWith(suffix, StringComparison.Ordinal)
                ? cleanupAbilityId.Substring(0, cleanupAbilityId.Length - suffix.Length)
                : cleanupAbilityId;
        }

        private static void EnumerateInteractionCandidates(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;

            if (request.Kind == "route_resource.selection")
            {
                BotRouteCandidateBuilder.EnumerateRouteSelectionCandidates(ctx, request, output);
                return;
            }

            if (request.Kind == ResourcePaymentChoiceEffectExecutor.InteractionTypeId)
            {
                bool isV2TotalDraft = request.PromptParameters?.Properties != null &&
                                      request.PromptParameters.Properties.Any(p => p.Name == "paymentDemand");
                string currentDraftCandidateId = request.PromptParameters?.Properties
                    ?.FirstOrDefault(p => p.Name == "paymentDraft")?.Value?.Properties
                    ?.FirstOrDefault(p => p.Name == "candidateId")?.Value?.StringValue ?? string.Empty;

                foreach (string candidateId in request.CandidateIds)
                {
                    bool confirmDirectly = isV2TotalDraft ||
                                           (!string.IsNullOrEmpty(currentDraftCandidateId) &&
                                            string.Equals(currentDraftCandidateId, candidateId, StringComparison.Ordinal));
                    GameCommand cmd;
                    if (confirmDirectly)
                    {
                        cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                        cmd.OptionIds.Add(candidateId);
                    }
                    else
                    {
                        cmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.PreparePaymentDraft };
                        cmd.Parameters["operation"] = "select_cost";
                        cmd.Parameters["ownerEffectId"] = request.OwnerEffectId;
                        cmd.Parameters["interactionId"] = request.InteractionId;
                        cmd.Parameters["candidateId"] = candidateId;
                        cmd.Parameters["expectedRevision"] = request.StateRevision.ToString(CultureInfo.InvariantCulture);
                    }

                    var costDelta = TryParsePaymentChoiceDelta(candidateId);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "payment_choice:" + candidateId,
                        Category = "payment.choice",
                        CommandKind = cmd.Kind,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        OptionIds = new List<string> { candidateId },
                        KnownCost = costDelta,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "payment_choice",
                            SelfDelta = CandidateEvaluationContext.NegateDelta(costDelta),
                            CoverageLevel = costDelta.IsZero() ? ValuationCoverageLevel.Partial : ValuationCoverageLevel.Full
                        }
                    });
                }

                if (request.AllowDecline)
                    CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            if (request.Kind == FacilitySelectionEffectExecutor.NormalBuildInteractionType)
            {
                EnumerateNormalEffectBuildCandidates(ctx, request, output);
                return;
            }

            if (request.Kind == LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction)
            {
                EnumerateImmediateMainActionEntryCandidates(ctx, request, output);
                return;
            }

            if (request.AnswerSchema == "boolean" || request.AnswerSchema == "boolean_accept" || request.AnswerSchema == "bool")
            {
                CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "true", "accept", output);
                if (output.Count > 0 && ctx.SpecAnalyzer.TryAnalyzeOpenRequest(
                        ctx.EffectRegistry, ctx.PreviewStateOrNull, view, request, playerId, ctx.Round, ctx.ValueProfile, out var boolSum))
                {
                    var acceptCand = output[output.Count - 1];
                    EffectSpecValuationAnalyzer.MergeSummary(acceptCand.EffectSummary, boolSum);
                    acceptCand.EffectSummary.CoverageLevel = boolSum.CoverageLevel;
                    acceptCand.EffectSummary.CoverageGaps.Clear();
                    if (request.Kind == "effect.condition.confirm" &&
                        acceptCand.EffectSummary.CoverageLevel == ValuationCoverageLevel.Full &&
                        acceptCand.EffectSummary.SelfDelta.IsZero() &&
                        Math.Abs(acceptCand.EffectSummary.MechanismScoreBonus) < 1e-6)
                    {
                        acceptCand.EffectSummary.MechanismScoreBonus = -2.0;
                    }
                }

                if (request.AllowDecline)
                    CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);

                var entPlanBool = ctx.StrategicContext?.EntrepreneurPlan;
                if (entPlanBool != null && entPlanBool.HasRemovalStorageEngine &&
                    !string.IsNullOrEmpty(request.PromptKey) &&
                    request.PromptKey.IndexOf("store", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var acceptCand = output.FirstOrDefault(c => c?.EffectSummary != null && !c.EffectSummary.IsDeclineOrEnd);
                    var declineCand = output.FirstOrDefault(c => c?.EffectSummary != null && c.EffectSummary.IsDeclineOrEnd);
                    if ((ctx.Self?.InfluenceSupply ?? 0) >= 2)
                    {
                        if (acceptCand != null) acceptCand.EffectSummary.MechanismScoreBonus += 6.0;
                    }
                    else
                    {
                        if (declineCand != null) declineCand.EffectSummary.MechanismScoreBonus += 4.0;
                    }
                }
                return;
            }

            if (request.AnswerSchema == "bounded_amount")
            {
                long minVal = CandidateEvaluationContext.ReadParamInt(request, "minAmount", 0);
                long maxVal = CandidateEvaluationContext.ReadParamInt(request, "maxAmount", minVal);
                string amountKind = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "amountKind")?.Value?.StringValue ?? string.Empty;
                bool preferLower = amountKind.IndexOf("pay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   amountKind.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   amountKind.IndexOf("remove", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   amountKind.IndexOf("cost", StringComparison.OrdinalIgnoreCase) >= 0;

                var amounts = new HashSet<long> { minVal, maxVal };
                if (maxVal - minVal <= 6)
                {
                    for (long v = minVal; v <= maxVal; v++) amounts.Add(v);
                }
                else if (maxVal > minVal + 1)
                {
                    amounts.Add((minVal + maxVal) / 2);
                }

                foreach (long amount in amounts.OrderBy(a => a))
                {
                    var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                    cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = amount.ToString(CultureInfo.InvariantCulture);
                    double dirBonus = maxVal > minVal
                        ? (preferLower ? (maxVal - amount) * 1.5 : (amount - minVal) * 1.5)
                        : 0.0;
                    output.Add(new BotCandidate
                    {
                        CandidateId = $"amount:{amount}",
                        Category = "interaction.bounded_amount",
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = request.Kind,
                            MechanismScoreBonus = dirBonus,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "bounded_amount:" + request.Kind }
                        }
                    });
                }
                if (request.AllowDecline)
                    CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            if (request.AnswerSchema == AllocationEffects.AnswerSchema || request.Kind == AllocationEffects.InteractionType)
            {
                EnumerateAllocationSequenceCandidates(ctx, request, output);
                return;
            }

            if (request.AnswerSchema == ResourceAllocationAnswer.BoundedAnswerSchema)
            {
                EnumerateBoundedResourceAllocations(ctx, request, output);
                if (request.AllowDecline)
                    CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            if (request.AnswerSchema == "resource_allocation")
            {
                EnumerateFixedResourceAllocations(ctx, request, output);
                if (request.AllowDecline)
                    CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            if (request.AnswerSchema == "candidate_id" ||
                request.AnswerSchema == "candidate_ids" ||
                request.AnswerSchema == "candidate_id_array")
            {
                EnumerateCandidateIdSelections(ctx, request, output);
                return;
            }

            if (request.AllowDecline)
            {
                CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline_unknown", output);
                return;
            }

            throw new InvalidOperationException(
                $"未识别或未实现的交互请求: kind='{request.Kind}', answerSchema='{request.AnswerSchema}', interactionId='{request.InteractionId}'。");
        }

        private static void EnumerateCandidateIdSelections(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            var ids = request.CandidateIds ?? new List<string>();
            if (ids.Count == 0 && request.MinSelections == 0)
            {
                if (request.AllowDecline)
                    CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            string semantic = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "interactionSemantic")?.Value?.StringValue ?? string.Empty;
            if (request.PromptKey == "effect.resource.sell" ||
                semantic == ContentPrimitiveEffectExecutor.ResourceSaleSemantic ||
                ids.Any(id => id.StartsWith("sale|", StringComparison.Ordinal)))
            {
                EnumerateResourceSaleCandidates(ctx, request, output);
                return;
            }

            int minSel = Math.Max(0, request.MinSelections);
            int maxSel = Math.Max(minSel, request.MaxSelections);

            if (minSel == 1 && maxSel == 1)
            {
                foreach (string cid in ids)
                {
                    var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                    cmd.OptionIds.Add(cid);
                    string defId = CandidateEvaluationContext.ResolveCandidateDefinitionId(view, request, cid);
                    bool isSkip = cid == "choice.skip" || cid == "decline" ||
                                  (request.Kind == CharacterLifecycleService.ModeInteractionTypeId && cid == CharacterLifecycleService.CancelChoiceId) ||
                                  (request.Kind == CharacterLifecycleService.OrderInteractionTypeId && cid == CharacterLifecycleService.CancelChoiceId) ||
                                  (request.Kind == CharacterLifecycleService.SecondModeInteractionTypeId && cid == CharacterLifecycleService.FinishChoiceId);

                    var summary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SourceDefinitionId = defId,
                        TargetLocationId = CandidateEvaluationContext.LooksLikeLocationId(cid) ? cid : string.Empty,
                        TargetSlotId = (cid.StartsWith("location:", StringComparison.Ordinal) || cid.StartsWith("route:", StringComparison.Ordinal)) ? cid : string.Empty,
                        IsDeclineOrEnd = isSkip,
                        IsOptional = request.AllowDecline || isSkip,
                        CoverageLevel = isSkip ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial,
                        CoverageGaps = isSkip ? new List<string>() : new List<string> { "candidate:" + request.Kind + ":" + defId }
                    };

                    if (!isSkip)
                    {
                        EnrichSingleChoiceSummary(ctx, request, cid, defId, summary);
                        var epP = ctx.StrategicContext?.EntrepreneurPlan;
                        if (epP != null && epP.HasGangRecycleLoop &&
                            (epP.HasGangHarvestAction || epP.HasGangRegionScoringBonus) &&
                            !string.IsNullOrEmpty(summary.TargetSlotId) &&
                            view?.ItemZones?.Items != null && view?.Map?.Influences != null && ctx.MapQuery != null)
                        {
                            string locId = YC.AI.Tactical.SpatialValuationService.ExtractLocationIdFromSlotId(summary.TargetSlotId);
                            string regId = (!string.IsNullOrEmpty(locId) && CandidateEvaluationContext.LooksLikeLocationId(locId))
                                ? (ctx.MapQuery.GetLocation(locId)?.RegionId ?? string.Empty)
                                : string.Empty;
                            if (!string.IsNullOrEmpty(regId))
                            {
                                bool regionHasGang = false;
                                var customIds = new HashSet<string>(
                                    view.ItemZones.Items
                                        .Where(it => it != null &&
                                                     it.OwnerSubject?.PlayerId == playerId &&
                                                     !string.Equals(it.TypeId, "core.player_marker", StringComparison.Ordinal) &&
                                                     CandidateEvaluationContext.BuiltInItemTypes.HasOperationProfile(it.TypeId, "core.influence_cube"))
                                        .Select(it => it.ItemId),
                                    StringComparer.Ordinal);
                                foreach (var inf in view.Map.Influences)
                                {
                                    if (inf != null && inf.PlayerId == playerId && customIds.Contains(inf.InfluenceId) &&
                                        !string.IsNullOrEmpty(inf.LocationId) &&
                                        CandidateEvaluationContext.LooksLikeLocationId(inf.LocationId) &&
                                        string.Equals(ctx.MapQuery.GetLocation(inf.LocationId)?.RegionId, regId, StringComparison.Ordinal))
                                    {
                                        regionHasGang = true;
                                        break;
                                    }
                                }
                                if (!regionHasGang)
                                    summary.MechanismScoreBonus += 3.5;
                            }
                        }
                    }

                    output.Add(new BotCandidate
                    {
                        CandidateId = "answer:" + cid,
                        Category = "interaction." + request.Kind,
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        SourceId = defId,
                        TargetId = cid,
                        OptionIds = new List<string> { cid },
                        MinSelections = 1,
                        MaxSelections = 1,
                        EffectSummary = summary
                    });
                }
            }
            else
            {
                int minCount = Math.Min(ids.Count, Math.Max(1, minSel));
                int maxCount = Math.Min(ids.Count, Math.Max(minCount, maxSel));
                if (minCount == 0 || ids.Count == 0)
                {
                    if (!request.AllowDecline && ids.Count == 0 && request.MinSelections == 0 && request.MaxSelections == 0)
                    {
                        var emptyCmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                        emptyCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "false";
                        output.Add(new BotCandidate
                        {
                            CandidateId = "answer:empty",
                            Category = "interaction." + request.Kind,
                            CommandKind = GameCommandKind.AnswerInteraction,
                            Command = emptyCmd,
                            RequestId = request.InteractionId,
                            RequestKind = request.Kind,
                            EffectSummary = new CandidateEffectSummary
                            {
                                IsDeclineOrEnd = true,
                                IsOptional = true,
                                SourceCategory = request.Kind,
                                CoverageLevel = ValuationCoverageLevel.Full
                            }
                        });
                    }
                }
                else
                {
                    var selectable = ids.Where(id => id != "choice.skip" && id != "decline").ToList();
                    if (selectable.Count < minCount) selectable = new List<string>(ids);

                    bool isDiscardChoice = request.Kind == ExpansionSetupFlow.BasicCharacterInteraction ||
                                           request.Kind.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isSpecialOrderChoice = request.Kind == "enterprise.special.order";

                    var itemSummaries = new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
                    var itemScores = new Dictionary<string, double>(StringComparer.Ordinal);
                    if (isSpecialOrderChoice)
                    {
                        var specArr = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "candidateSpecialIds")?.Value;
                        var entItemArr = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "candidateEnterpriseItemIds")?.Value;
                        var prodFirst = new List<(string Cid, double OrderKey, CandidateEffectSummary Sum)>();
                        for (int idx = 0; idx < selectable.Count; idx++)
                        {
                            string itemCid = selectable[idx];
                            string specId = specArr?.Kind == NormalizedValueKind.Array && idx < specArr.Items.Count ? (specArr.Items[idx]?.StringValue ?? string.Empty) : string.Empty;
                            string entItemId = entItemArr?.Kind == NormalizedValueKind.Array && idx < entItemArr.Items.Count ? (entItemArr.Items[idx]?.StringValue ?? string.Empty) : string.Empty;
                            var tmp = new CandidateEffectSummary
                            {
                                SourceCategory = request.Kind,
                                SourceDefinitionId = specId,
                                CoverageLevel = ValuationCoverageLevel.Full
                            };
                            if (!string.IsNullOrEmpty(specId) &&
                                ctx.EntFacValuation.TryPreviewEnterpriseAbilitySummary(ctx.PreviewStateOrNull, view, playerId, ctx.Round, entItemId, specId, ctx.ValueProfile, out var spSum) &&
                                spSum != null)
                            {
                                EffectSpecValuationAnalyzer.MergeSummary(tmp, spSum);
                            }
                            int resGain = Math.Max(0, tmp.SelfDelta.Originium) + Math.Max(0, tmp.SelfDelta.OriginiumShard) +
                                          Math.Max(0, tmp.SelfDelta.Iron) + Math.Max(0, tmp.SelfDelta.GoldVoucher) +
                                          Math.Max(0, tmp.SelfDelta.EnterpriseUpgradeCount) * 4;
                            int resSpend = Math.Max(0, -tmp.SelfDelta.Originium) + Math.Max(0, -tmp.SelfDelta.OriginiumShard) +
                                           Math.Max(0, -tmp.SelfDelta.Iron) + Math.Max(0, -tmp.SelfDelta.GoldVoucher) +
                                           Math.Max(0, -tmp.SelfDelta.PureOriginium) * 3;
                            double orderScore = resGain * 3.0 - resSpend * 2.5 + EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(tmp, ctx.ValueProfile, view, playerId, ctx.Round) * 0.1;
                            prodFirst.Add((itemCid, orderScore, tmp));
                        }

                        var bestOrder = prodFirst.OrderByDescending(x => x.OrderKey).ThenBy(x => x.Cid, StringComparer.Ordinal).ToList();
                        var seqLists = new List<(string Label, List<string> Seq, double OrderBonus)>
                        {
                            ("prod_first", bestOrder.Select(x => x.Cid).ToList(), 8.0)
                        };
                        if (bestOrder.Count >= 2)
                        {
                            var rev = bestOrder.Select(x => x.Cid).Reverse().ToList();
                            if (!rev.SequenceEqual(seqLists[0].Seq))
                                seqLists.Add(("reverse", rev, 0.0));
                        }

                        foreach (var (lbl, seq, orderBonus) in seqLists)
                        {
                            var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                            cmd.OptionIds.AddRange(seq);
                            var comboSum = new CandidateEffectSummary
                            {
                                SourceCategory = request.Kind,
                                SourceDefinitionId = seq.Count > 0 ? seq[0] : string.Empty,
                                MechanismScoreBonus = orderBonus,
                                CoverageLevel = ValuationCoverageLevel.Full
                            };
                            foreach (var entry in bestOrder)
                                EffectSpecValuationAnalyzer.MergeSummary(comboSum, entry.Sum);
                            output.Add(new BotCandidate
                            {
                                CandidateId = $"order:{lbl}:" + string.Join(",", seq),
                                Category = "interaction." + request.Kind,
                                CommandKind = GameCommandKind.AnswerInteraction,
                                Command = cmd,
                                RequestId = request.InteractionId,
                                RequestKind = request.Kind,
                                TargetId = seq.Count > 0 ? seq[0] : string.Empty,
                                OptionIds = seq,
                                MinSelections = minSel,
                                MaxSelections = maxSel,
                                EffectSummary = comboSum
                            });
                        }
                        if (request.AllowDecline && !ids.Contains("decline"))
                            CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                        return;
                    }

                    var entFeaturesByCid = request.Kind == ExpansionSetupFlow.EnterpriseChoiceInteraction
                        ? new Dictionary<string, EnterpriseCapabilityFeatures>(StringComparer.Ordinal)
                        : null;
                    foreach (string itemCid in selectable)
                    {
                        string itemDef = CandidateEvaluationContext.ResolveCandidateDefinitionId(view, request, itemCid);
                        var tmp = new CandidateEffectSummary
                        {
                            SourceCategory = request.Kind,
                            SourceDefinitionId = itemDef,
                            CoverageLevel = ValuationCoverageLevel.Partial
                        };
                        EnrichSingleChoiceSummary(ctx, request, itemCid, itemDef, tmp);
                        if (entFeaturesByCid != null && !string.IsNullOrEmpty(itemDef))
                        {
                            double dispUnitT1 = ctx.ValueProfile.GetEffectValue("operator.dispatch", 1);
                            entFeaturesByCid[itemCid] = ctx.CapabilityInspector.InspectEnterprise(
                                ctx.PreviewStateOrNull, view, playerId, 1, itemCid, itemDef, 0, ctx.ValueProfile, dispUnitT1);
                        }
                        double itemVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(tmp, ctx.ValueProfile, view, playerId, ctx.Round);
                        itemSummaries[itemCid] = tmp;
                        itemScores[itemCid] = isDiscardChoice
                            ? (itemVal > 0.0 ? -itemVal : itemVal)
                            : itemVal;
                    }

                    // 弃牌（isDiscardChoice）的 itemScores 已为负损耗值，统一降序排列使损耗最小（最接近 0）的弱牌排在最前
                    var orderedPool = selectable.OrderByDescending(id => itemScores[id]).ThenBy(id => id, StringComparer.Ordinal).ToList();

                    var requiredIds = new List<string>();
                    if (request.Kind == ExpansionSetupFlow.EnterpriseChoiceInteraction)
                    {
                        var reqArr = request.PromptParameters?.Properties?.FirstOrDefault(p => p.Name == "requiredEnterpriseItemIds")?.Value;
                        if (reqArr?.Kind == NormalizedValueKind.Array && reqArr.Items != null)
                        {
                            var reqSet = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var it in reqArr.Items)
                            {
                                string rid = it?.Kind == NormalizedValueKind.StableReference ? it.ReferenceId : it?.StringValue;
                                if (!string.IsNullOrEmpty(rid) && selectable.Contains(rid) && reqSet.Add(rid))
                                    requiredIds.Add(rid);
                            }
                        }
                    }
                    var optionalPool = requiredIds.Count > 0
                        ? orderedPool.Where(id => !requiredIds.Contains(id)).ToList()
                        : orderedPool;

                    var countsToExplore = new List<int>();
                    int cappedMax = Math.Min(orderedPool.Count, maxCount);
                    if (cappedMax - minCount <= 4)
                    {
                        for (int k = minCount; k <= cappedMax; k++) countsToExplore.Add(k);
                    }
                    else
                    {
                        countsToExplore.Add(minCount);
                        countsToExplore.Add((minCount + cappedMax) / 2);
                        countsToExplore.Add(cappedMax);
                    }

                    var seenCombos = new HashSet<string>(StringComparer.Ordinal);
                    int emittedCombos = 0;
                    int perCountBudget = Math.Max(4, 24 / Math.Max(1, countsToExplore.Count));
                    foreach (int k in countsToExplore)
                    {
                        if (emittedCombos >= 24) break;
                        List<List<string>> combinations;
                        if (requiredIds.Count > 0)
                        {
                            if (k < requiredIds.Count) continue;
                            int remK = k - requiredIds.Count;
                            if (remK == 0)
                            {
                                combinations = new List<List<string>> { new List<string>(requiredIds) };
                            }
                            else
                            {
                                var subCombos = BuildRepresentativeCombinations(optionalPool, remK, maxCombinations: perCountBudget);
                                combinations = subCombos.Select(sc =>
                                {
                                    var mergedCombo = new List<string>(requiredIds.Count + sc.Count);
                                    mergedCombo.AddRange(requiredIds);
                                    mergedCombo.AddRange(sc);
                                    return mergedCombo;
                                }).ToList();
                            }
                        }
                        else
                        {
                            combinations = BuildRepresentativeCombinations(orderedPool, k, maxCombinations: perCountBudget);
                        }
                        foreach (var combo in combinations)
                        {
                            if (emittedCombos >= 24) break;
                            string comboKey = string.Join(",", combo);
                            if (!seenCombos.Add(comboKey)) continue;

                            var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                            cmd.OptionIds.AddRange(combo);
                            string firstDefId = CandidateEvaluationContext.ResolveCandidateDefinitionId(view, request, combo[0]);
                            bool allFull = true;
                            var comboSummary = new CandidateEffectSummary
                            {
                                SourceCategory = request.Kind,
                                SourceDefinitionId = firstDefId,
                                CoverageLevel = ValuationCoverageLevel.Partial
                            };
                            double totalBonus = 0.0;
                            foreach (string itemCid in combo)
                            {
                                var tmp = itemSummaries[itemCid];
                                if (tmp.CoverageLevel != ValuationCoverageLevel.Full) allFull = false;
                                if (isDiscardChoice)
                                {
                                    totalBonus += itemScores[itemCid];
                                }
                                else
                                {
                                    EffectSpecValuationAnalyzer.AddAssetDelta(comboSummary.SelfDelta, tmp.SelfDelta);
                                    totalBonus += tmp.MechanismScoreBonus;
                                    if (tmp.DirectPlayerImpacts != null && tmp.DirectPlayerImpacts.Count > 0)
                                        comboSummary.DirectPlayerImpacts.AddRange(tmp.DirectPlayerImpacts);
                                }
                            }
                            if (entFeaturesByCid != null && combo.Count >= 2)
                            {
                                var selectedFeats = new List<EnterpriseCapabilityFeatures>(combo.Count);
                                var selectedDefs = new List<string>(combo.Count);
                                foreach (string itemCid in combo)
                                {
                                    if (entFeaturesByCid.TryGetValue(itemCid, out var ef) && ef != null)
                                        selectedFeats.Add(ef);
                                    string cDef = CandidateEvaluationContext.ResolveCandidateDefinitionId(view, request, itemCid);
                                    if (!string.IsNullOrEmpty(cDef))
                                        selectedDefs.Add(cDef);
                                }
                                totalBonus += ContentCapabilityInspector.ScoreEnterpriseMultiKeepSynergy(
                                    selectedFeats, ctx.ValueProfile.Profile?.FormulaTuning);
                                var profForPairs = ctx.ValueProfile.Profile;
                                if (profForPairs != null && selectedDefs.Count >= 2)
                                {
                                    for (int pi = 0; pi < selectedDefs.Count; pi++)
                                    {
                                        for (int pj = pi + 1; pj < selectedDefs.Count; pj++)
                                        {
                                            totalBonus += profForPairs.ResolveEnterprisePairSynergy(selectedDefs[pi], selectedDefs[pj]);
                                        }
                                    }
                                }
                            }
                            comboSummary.MechanismScoreBonus = totalBonus;
                            if (allFull) comboSummary.CoverageLevel = ValuationCoverageLevel.Full;
                            else comboSummary.CoverageGaps.Add("multi_select:" + request.Kind);

                            output.Add(new BotCandidate
                            {
                                CandidateId = $"combo:{emittedCombos}:{comboKey}",
                                Category = "interaction." + request.Kind,
                                CommandKind = GameCommandKind.AnswerInteraction,
                                Command = cmd,
                                RequestId = request.InteractionId,
                                RequestKind = request.Kind,
                                TargetId = combo[0],
                                OptionIds = combo,
                                MinSelections = minSel,
                                MaxSelections = maxSel,
                                EffectSummary = comboSummary
                            });
                            emittedCombos++;
                        }
                    }
                }
            }

            if (request.AllowDecline && !ids.Contains("decline"))
            {
                CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                if (request.Kind == "operator.dispatch.choose" && output.Count > 0)
                {
                    var declineCand = output[output.Count - 1];
                    declineCand.EffectSummary.IsDeclineOrEnd = false;
                    declineCand.EffectSummary.SelfDelta.Score = 1;
                    declineCand.EffectSummary.CoverageLevel = ValuationCoverageLevel.Full;
                }
                else if (request.Kind == "operator.replace.choose" && output.Count > 0)
                {
                    var ownerNode = view?.Effects?.FirstOrDefault(n => n != null && n.EffectId == request.OwnerEffectId);
                    bool allowDeclineForScore = ownerNode?.NormalizedArguments?.Properties?.Any(p =>
                        p.Name == "allowDeclineForScore" && p.Value?.Kind == NormalizedValueKind.Boolean && p.Value.BooleanValue) == true;
                    if (allowDeclineForScore || ownerNode?.EffectTypeId == OperatorDispatchFlow.ReplaceTypeId)
                    {
                        var declineCand = output[output.Count - 1];
                        declineCand.EffectSummary.IsDeclineOrEnd = false;
                        declineCand.EffectSummary.SelfDelta.Score = 1;
                        declineCand.EffectSummary.CoverageLevel = ValuationCoverageLevel.Full;
                    }
                }
            }
        }

        private static void EnrichSingleChoiceSummary(
            CandidateEvaluationContext ctx,
            InteractionView request,
            string cid,
            string defId,
            CandidateEffectSummary summary)
        {
            if (summary == null || request == null) return;
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            var vp = ctx.ValueProfile;

            // 0b. 开局入场落点（entrance.location）：完整计入地图定义的初始入场资源奖励（如三人图 B-01 的 2源石+2铁+2碎石），空间优先级由 SpatialValuationService 统一评估
            if (request.Kind == PlayerEntranceEffectExecutor.InteractionTypeId && ctx.MapQuery != null)
            {
                try
                {
                    var entranceLoc = ctx.MapQuery.GetLocation(cid);
                    if (entranceLoc != null)
                    {
                        summary.TargetLocationId = entranceLoc.LocationId;
                        summary.SourceCategory = PlayerEntranceEffectExecutor.InteractionTypeId;
                        var rew = entranceLoc.InitialEntranceReward;
                        if (rew != null)
                        {
                            summary.SelfDelta.Originium += rew.Originium;
                            summary.SelfDelta.OriginiumShard += rew.OriginiumShard;
                            summary.SelfDelta.Iron += rew.Iron;
                            summary.SelfDelta.PureOriginium += rew.PureOriginium;
                            summary.SelfDelta.GoldVoucher += rew.GoldVoucher;
                        }
                        summary.CoverageLevel = ValuationCoverageLevel.Full;
                        summary.CoverageGaps.Clear();
                        return;
                    }
                }
                catch (ArgumentException) { }
            }

            // 0. 条件式 / 可选确认（action.decline_effect）：仅当实际完整解析（或量化到非零变化）后才置 Full；未量化零结果交 ConditionPairEvaluator
            if (request.Kind == "action.decline_effect" && cid == "continue")
            {
                if (ctx.SpecAnalyzer.TryAnalyzeOpenRequest(
                        ctx.EffectRegistry, ctx.PreviewStateOrNull, view, request, playerId, ctx.Round, vp, out var condSum) &&
                    condSum != null &&
                    condSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                {
                    if (condSum.SelfDelta.IsZero() && Math.Abs(condSum.MechanismScoreBonus) < 1e-6)
                    {
                        if (condSum.CoverageLevel != ValuationCoverageLevel.Full)
                            return;
                        EffectSpecValuationAnalyzer.MergeSummary(summary, condSum);
                        summary.CoverageLevel = ValuationCoverageLevel.Full;
                        summary.CoverageGaps.Clear();
                        summary.MechanismScoreBonus = -0.5;
                        return;
                    }
                    EffectSpecValuationAnalyzer.MergeSummary(summary, condSum);
                    if (summary.SelfDelta.EnterpriseUpgradeCount > 0)
                    {
                        summary.MechanismScoreBonus += ctx.GetEnterpriseUpgradeProgressionDeltaForSummary(summary, isExtraAcquisition: false, isImmediateExecution: true);
                    }
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
                return;
            }

            // 1. 事件卡选项（先查 EffectRegistry 事件 Spec 预览 + EventCardDefinition 结构化字段）
            if (request.Kind == "event_card.option")
            {
                TryPopulateEventOptionSummary(ctx, cid, summary);
                return;
            }

            // 1b. 非标准可分配影响力令牌循环优选（移除/替换己方影响力时优先选自定义指示物，触发回收循环）
            if ((request.Kind == "effect.influence.remove.target" || request.Kind == "effect.influence.replace.target") &&
                ctx.StrategicContext?.EntrepreneurPlan?.HasGangRecycleLoop == true &&
                view?.ItemZones?.Items != null)
            {
                var targetItem = view.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, cid, StringComparison.Ordinal));
                if (targetItem != null &&
                    targetItem.OwnerSubject?.PlayerId == playerId &&
                    !string.Equals(targetItem.TypeId, "core.player_marker", StringComparison.Ordinal) &&
                    CandidateEvaluationContext.BuiltInItemTypes.HasOperationProfile(targetItem.TypeId, "core.influence_cube"))
                {
                    summary.MechanismScoreBonus += (vp.Profile?.FormulaTuning?.EntrepreneurGangRecycleBonus ?? 14.0);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 2. 角色使用模式 / 顺序
            if (request.Kind == CharacterLifecycleService.ModeInteractionTypeId ||
                request.Kind == CharacterLifecycleService.SecondModeInteractionTypeId ||
                request.Kind == LuaDomainEffectTypeIds.CharacterCardModeInteraction)
            {
                string cardDefId = CandidateEvaluationContext.ResolveActiveCharacterDefinitionId(view, request, playerId, out string cardInstId);
                var preview = ctx.PreviewStateOrNull;
                double stratVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                    preview, view, playerId, cardDefId, CharacterEffectModes.Strategy, vp, ctx.StrategicContext, cardInstId);
                double tactVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                    preview, view, playerId, cardDefId, CharacterEffectModes.Tactic, vp, ctx.StrategicContext, cardInstId);
                if (cid == CharacterEffectModes.Both)
                    summary.MechanismScoreBonus = stratVal + tactVal + 4.0;
                else if (cid == CharacterEffectModes.Strategy)
                    summary.MechanismScoreBonus = stratVal;
                else if (cid == CharacterEffectModes.Tactic)
                    summary.MechanismScoreBonus = tactVal;
                else
                    summary.MechanismScoreBonus = 8.0;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            if (request.Kind == CharacterLifecycleService.OrderInteractionTypeId)
            {
                summary.MechanismScoreBonus = cid == CharacterEffectOrders.StrategyFirst ? 10.5 : 10.0;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 3. 设施落位
            if (request.Kind == FacilityBuildEffectExecutor.PlacementInteractionType)
            {
                string facDefId = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "facilityId")?.Value?.StringValue ?? string.Empty;
                if (!string.IsNullOrEmpty(facDefId) && int.TryParse(cid, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotIdx))
                {
                    summary.FacilityDefinitionId = facDefId;
                    summary.CityBoardSlotIndex = slotIdx;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 4. 设施选牌
            if (request.Kind == "facility.build.normal" ||
                request.Kind == "facility.entry.choice" ||
                request.Kind == "facility.supply.select")
            {
                string facId = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                if (!string.IsNullOrEmpty(facId) &&
                    OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, facId, out var facDef, ctx.PublicDefinitions) &&
                    facDef != null)
                {
                    summary.FacilityDefinitionId = facDef.FacilityId;
                    summary.CityBoardSlotIndex = -2;
                    summary.SelfDelta.Score += facDef.Score;
                    if (facDef.OnBuiltReward != null)
                    {
                        foreach (var kv in facDef.OnBuiltReward.Enumerate())
                            summary.SelfDelta.AddResource(kv.Key, kv.Value);
                    }

                    bool payingWithGold = false;
                    if (request.Kind == "facility.build.normal")
                    {
                        string reqMode = ResolveRequestedBuildPaymentMode(view, request);
                        bool allowRes = string.Equals(reqMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(reqMode, "resources", StringComparison.OrdinalIgnoreCase);
                        bool allowGold = string.Equals(reqMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(reqMode, "gold", StringComparison.OrdinalIgnoreCase);
                        var resCostDelta = ComputeEffectiveFacilityResourceCost(ctx, request, facDef, vp);
                        var goldCostDelta = new AssetDelta { GoldVoucher = -facDef.GoldVoucherCost };
                        bool canPayRes = allowRes && EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, resCostDelta);
                        bool canPayGold = allowGold && facDef.GoldVoucherCost >= 0 && EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, goldCostDelta);
                        if (canPayRes && canPayGold)
                        {
                            double rCost = -vp.EvaluateDelta(resCostDelta, ctx.Round, isExchange: false).TotalValue;
                            double gCost = -vp.EvaluateDelta(goldCostDelta, ctx.Round, isExchange: false).TotalValue;
                            payingWithGold = gCost < rCost;
                            EffectSpecValuationAnalyzer.AddAssetDelta(summary.SelfDelta, payingWithGold ? goldCostDelta : resCostDelta);
                        }
                        else if (canPayRes) EffectSpecValuationAnalyzer.AddAssetDelta(summary.SelfDelta, resCostDelta);
                        else if (canPayGold) { payingWithGold = true; EffectSpecValuationAnalyzer.AddAssetDelta(summary.SelfDelta, goldCostDelta); }
                        else if (!allowRes && allowGold) { payingWithGold = true; EffectSpecValuationAnalyzer.AddAssetDelta(summary.SelfDelta, goldCostDelta); }
                        else EffectSpecValuationAnalyzer.AddAssetDelta(summary.SelfDelta, resCostDelta);
                    }

                    ApplyBlueprintAndFacilityEntryBonus(ctx, request, facDef, summary, cid, payingWithGold);
                    return;
                }
            }

            // 4b. 供应区设施淘汰：优先清理自己不买/已拥有唯一/低直分滞销卡以翻新 6 格市场，严禁把 2~3 分高直分大房优先淘汰进垃圾桶导致市场长期淤积 0 分卡
            if (request.Kind == ExpansionSetupFlow.SupplyRetirementInteraction)
            {
                string facId = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                if (!string.IsNullOrEmpty(facId) &&
                    OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, facId, out var facDef, ctx.PublicDefinitions) &&
                    facDef != null)
                {
                    var ftRet = vp.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                    bool alreadyOwnedUnique = false;
                    if (facDef.Unique && view?.Map?.Facilities != null)
                    {
                        string uKey = string.IsNullOrEmpty(facDef.UniqueGroupId) ? facDef.FacilityId : facDef.UniqueGroupId;
                        foreach (var bf in view.Map.Facilities)
                        {
                            if (bf == null || bf.PlayerId != playerId || string.IsNullOrEmpty(bf.FacilityCardId)) continue;
                            if (OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, bf.FacilityCardId, out var bDef, ctx.PublicDefinitions) &&
                                bDef != null && bDef.Unique &&
                                string.Equals(string.IsNullOrEmpty(bDef.UniqueGroupId) ? bDef.FacilityId : bDef.UniqueGroupId, uKey, StringComparison.Ordinal))
                            {
                                alreadyOwnedUnique = true;
                                break;
                            }
                        }
                    }

                    double entryVal = 0.0;
                    if (facDef.HasEntryEffect)
                    {
                        ctx.EntFacValuation.TryEvaluateFacilityEntry(
                            ctx.PreviewStateOrNull, view, playerId, ctx.Round, facDef.FacilityId, vp,
                            out _, out entryVal,
                            overflowActionValue: ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0,
                            extraOccupiedBoardSlots: 1);
                    }
                    double scorePrice = vp.GetBaseUnitPrice(AssetValueKind.Score);
                    double resCost = facDef.ResourceCost != null
                        ? facDef.ResourceCost.Originium * vp.GetEffectiveUnitPrice(AssetValueKind.Originium, ctx.Round) +
                          facDef.ResourceCost.OriginiumShard * vp.GetEffectiveUnitPrice(AssetValueKind.OriginiumShard, ctx.Round) +
                          facDef.ResourceCost.Iron * vp.GetEffectiveUnitPrice(AssetValueKind.Iron, ctx.Round) +
                          facDef.ResourceCost.PureOriginium * vp.GetEffectiveUnitPrice(AssetValueKind.PureOriginium, ctx.Round)
                        : double.PositiveInfinity;
                    double goldCost = facDef.GoldVoucherCost > 0
                        ? facDef.GoldVoucherCost * vp.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, ctx.Round)
                        : double.PositiveInfinity;
                    double minCost = Math.Min(resCost, goldCost);
                    if (double.IsInfinity(minCost)) minCost = 0.0;

                    bool isRainbow = string.Equals((facDef.Color ?? string.Empty).Trim(), "rainbow", StringComparison.OrdinalIgnoreCase);
                    var selfStyleFit = ctx.StyleEvaluator.EvaluateBestSlotForFacility(
                        view, playerId, facDef.FacilityId,
                        ctx.StrategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty,
                        ctx.PublicDefinitions, ctx.StrategicContext?.StyleBoardPlan, ftRet);
                    // 万能色 0 分高价卡不能仅凭通用颜色匹配被误判为“必留卡”而永不淘汰
                    double styleDesire = (selfStyleFit?.BonusScore ?? 0.0) * ((isRainbow && facDef.Score <= 0) ? 0.25 : 0.75);
                    double selfIntrinsicValue = facDef.Score * (scorePrice + ftRet.FacilityDirectVpSlotBonus) + Math.Max(0.0, entryVal) + styleDesire - minCost;

                    double retireScore;
                    if (alreadyOwnedUnique)
                    {
                        // 自己已建过的唯一建筑自己无法再建：优先淘汰，既腾出市场格又卡对手
                        retireScore = ftRet.SupplyRetireOwnedUniqueBase + Math.Max(0, facDef.Score) * 3.0;
                    }
                    else
                    {
                        // 自己越不想买（负净值/0分负分滞销卡），淘汰优先级越高；高直分好房保留在市场供购买
                        retireScore = -selfIntrinsicValue;
                        if (facDef.Score <= 0 && entryVal < 10.0)
                            retireScore += ftRet.SupplyRetireWeakZeroVpBonus;
                    }

                    summary.MechanismScoreBonus = retireScore;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 4c. 面板设施选择（通过 PromptParameters.operationProfile 区分退休拆除 vs 增益复制）
            if (request.Kind == FacilityPanelSelectionRequest.InteractionType)
            {
                FacilityCardDefinition facDef = null;
                if (int.TryParse(cid, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotIdx))
                {
                    var built = view?.Map?.Facilities?.FirstOrDefault(f => f.PlayerId == playerId && f.CityBoardSlotIndex == slotIdx);
                    if (built != null && !string.IsNullOrEmpty(built.FacilityCardId))
                        OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, built.FacilityCardId, out facDef, ctx.PublicDefinitions);
                }
                if (facDef == null)
                {
                    string facId = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                    if (!string.IsNullOrEmpty(facId))
                        OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, facId, out facDef, ctx.PublicDefinitions);
                }
                if (facDef != null)
                {
                    string opProfile = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "operationProfile")?.Value?.StringValue ?? string.Empty;
                    bool isDestructive = string.Equals(opProfile, ContentLifecycleEffectExecutor.RetireFacilityTypeId, StringComparison.OrdinalIgnoreCase);
                    double facVal = facDef.Score * 3.0 + (facDef.HasEntryEffect ? 4.0 : 0.0);
                    if (isDestructive)
                    {
                        var feat = ctx.CapabilityInspector.ClassifyFacility(ctx.PreviewStateOrNull, view, playerId, ctx.Round, facDef.FacilityId, vp, out _);
                        // 万能可退环境设施拆除本身腾槽且得返还
                        summary.MechanismScoreBonus = feat.IsWildcardRetirable ? (vp.Profile?.FormulaTuning?.WildcardPanelRetireBonus ?? 6.0) : -facVal;
                    }
                    else
                    {
                        summary.MechanismScoreBonus = facVal;
                    }
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 4d. 授勋 / 奖励选择（结构化预览 EffectSpec）
            if (request.Kind == RewardAcquisitionFlow.InteractionTypeId)
            {
                string awardDefId = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                if (!string.IsNullOrEmpty(awardDefId) && ctx.EffectRegistry != null && ctx.PreviewStateOrNull != null)
                {
                    var decls = ctx.EffectRegistry.GetAbilityDeclarationsForDefinition(awardDefId);
                    var allSpecs = new List<EffectSpec>();
                    foreach (var d in decls)
                    {
                        if (d == null) continue;
                        if (!string.IsNullOrEmpty(d.HandlerRef) &&
                            ctx.EffectRegistry.TryPreviewAbilitySourceHandlerSpecs(ctx.PreviewStateOrNull, d.AbilityId, playerId, cid, d.ActiveFaceId, out var hs) &&
                            hs != null)
                        {
                            allSpecs.AddRange(hs);
                        }
                        if (d.Actions != null)
                        {
                            foreach (var act in d.Actions)
                            {
                                var sref = new AbilitySourceRef { AbilityId = d.AbilityId, DefinitionId = d.DefinitionId, ItemId = cid, AuthorizedPlayerId = playerId };
                                if (ctx.EffectRegistry.TryPreviewAbilityActionSpecs(ctx.PreviewStateOrNull, sref, act.ActionId, null, out var c, out var b, out var a))
                                {
                                    if (c != null) allSpecs.AddRange(c);
                                    if (b != null) allSpecs.AddRange(b);
                                    if (a != null) allSpecs.AddRange(a);
                                }
                            }
                        }
                    }
                    if (allSpecs.Count > 0)
                    {
                        var awardSum = ctx.SpecAnalyzer.AnalyzeSpecs(allSpecs, view, playerId, ctx.Round, vp, cacheKey: "award:" + awardDefId, sourceDefinitionId: awardDefId,
                            effectRegistry: ctx.EffectRegistry, previewState: ctx.PreviewStateOrNull);
                        EffectSpecValuationAnalyzer.MergeSummary(summary, awardSum);
                        if (awardSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            summary.CoverageLevel = awardSum.CoverageLevel;
                            summary.CoverageGaps.Clear();
                            return;
                        }
                    }
                }
            }

            // 5. 开局选企业、企业升级选择与科室选择
            if (request.Kind == ExpansionSetupFlow.EnterpriseChoiceInteraction)
            {
                string entDefId = !string.IsNullOrEmpty(defId)
                    ? defId
                    : CandidateEvaluationContext.ResolveCandidateDefinitionId(view, request, cid);
                if (!string.IsNullOrEmpty(entDefId))
                {
                    ValueProfile.RecordOverlayAccess("offer:", entDefId);
                    string currentEnt = view?.Entrepreneurs?.Players?.FirstOrDefault(p => p.PlayerId == playerId)?.DefinitionId
                                        ?? ctx.StrategicContext?.SelectedEntrepreneurId;
                    var entFeat = !string.IsNullOrEmpty(currentEnt)
                        ? ctx.CapabilityInspector.InspectEntrepreneur(ctx.PreviewStateOrNull, view, playerId, currentEnt, vp)
                        : null;
                    double overflowVal = ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
                    double dispRef = vp.GetEffectValue("operator.dispatch", 1);
                    summary.MechanismScoreBonus += ctx.CapabilityInspector.ScoreEnterpriseT1OpeningValue(
                        ctx.PreviewStateOrNull, view, playerId, cid, entDefId, vp, dispRef, entFeat, out _, overflowVal);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }
            if (request.Kind == "enterprise.department" || request.Kind == "setup.department.choose")
            {
                string deptDefId = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                if (!string.IsNullOrEmpty(deptDefId))
                {
                    bool isImmediateSwitch = string.Equals(request.Kind, "enterprise.department", StringComparison.Ordinal);
                    double deptScore = EvaluateDepartmentCandidateScore(ctx, deptDefId, cid, summary, isImmediateSwitch);
                    summary.MechanismScoreBonus += deptScore;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }
            if (request.Kind == "enterprise.upgrade" || request.Kind == "round.enterprise.upgrade")
            {
                int level = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseLevel(view, playerId, cid);
                if (level >= 0)
                {
                    string entDefId = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                    int forcedSteps = 1;
                    var ownerNode = view.Effects?.FirstOrDefault(e => e != null && string.Equals(e.EffectId, request.OwnerEffectId, StringComparison.Ordinal));
                    if (ownerNode?.NormalizedArguments != null)
                    {
                        var lvProp = ownerNode.NormalizedArguments.Properties?.FirstOrDefault(p => string.Equals(p.Name, "levels", StringComparison.Ordinal))?.Value;
                        if (lvProp?.Kind == NormalizedValueKind.Integer && lvProp.IntegerValue >= 2)
                            forcedSteps = (int)Math.Min(5, lvProp.IntegerValue);
                    }
                    summary.MechanismScoreBonus = EvaluateEnterpriseUpgradeTargetScore(ctx, cid, entDefId, level, forcedSteps);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 6. 企业特效选择（含多企业特效组选择）
            if (request.Kind == "enterprise.special.group")
            {
                double grpScore = ctx.EntFacValuation.EvaluateBestAffordableEnterpriseSpecialValue(
                    ctx.PreviewStateOrNull, view, playerId,
                    ctx.GetPlayerEnterpriseStates().Where(s => string.Equals(s.ItemId, cid, StringComparison.Ordinal)).ToList(),
                    vp, ctx.StrategicContext, out bool canUseGrp, topCount: 1);
                summary.MechanismScoreBonus = canUseGrp ? grpScore : -25.0;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == "enterprise.special")
            {
                int idx = request.CandidateIds.IndexOf(cid);
                var specArr = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "candidateSpecialIds")?.Value;
                string specId = idx >= 0 && specArr?.Kind == NormalizedValueKind.Array && idx < specArr.Items.Count && specArr.Items[idx]?.Kind == NormalizedValueKind.String
                    ? specArr.Items[idx].StringValue
                    : string.Empty;
                int specialLevel = EnterpriseAndFacilityValuationService.ExtractEnterpriseSpecialLevel(specId, cid);

                bool affordable = true;
                bool analyzed = false;
                double overflowVal = ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
                if (!string.IsNullOrEmpty(specId) &&
                    ctx.EntFacValuation.TryPreviewEnterpriseAbilitySummary(
                        ctx.PreviewStateOrNull, view, playerId, ctx.Round, cid, specId, vp, out var specSum,
                        ignoreCurrentAffordability: false, preserveDirectConditionNetValue: true,
                        overflowActionValue: overflowVal) &&
                    specSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                {
                    affordable = specSum.MechanismScoreBonus > -30.0 &&
                                 EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, specSum.SelfDelta) &&
                                 (specSum.SelfDelta.Score >= 0 || (ctx.Self?.Score ?? 0) >= -specSum.SelfDelta.Score);
                    EffectSpecValuationAnalyzer.MergeSummary(summary, specSum);
                    if (!string.IsNullOrEmpty(specId) && string.IsNullOrEmpty(summary.SourceDefinitionId))
                    {
                        summary.SourceDefinitionId = specId;
                    }
                    analyzed = true;
                }

                if (!analyzed)
                {
                    // 实时发动企业特效时若脚本返回空规格（如弃牌区为空等前置不满足的无效果空操作），严禁赋保底正分浪费发动机会
                    affordable = false;
                }

                if (!affordable)
                {
                    summary.MechanismScoreBonus = Math.Min(summary.MechanismScoreBonus, -35.0);
                }
                else
                {
                    // 已完整解析真实 EffectSpec 时仅保留极小同分破平 bias
                    summary.MechanismScoreBonus += specialLevel * 0.25;
                    if (summary.SelfDelta.EnterpriseUpgradeCount > 0)
                    {
                        summary.MechanismScoreBonus += ctx.GetEnterpriseUpgradeProgressionDeltaForSummary(summary, isExtraAcquisition: false, isImmediateExecution: true);
                        bool hasExplicitTarget = !string.IsNullOrEmpty(summary.TargetEnterpriseUpgradeId) ||
                                                 (summary.TargetedEnterpriseUpgradeSteps != null && summary.TargetedEnterpriseUpgradeSteps.Count > 0);
                        if (!hasExplicitTarget && ctx.Round <= 5 && ctx.GetPlayerEnterpriseStates().Count(s => s.Level < 5) >= 2)
                        {
                            summary.MechanismScoreBonus += (ctx.ValueProfile.Profile?.FormulaTuning?.EnterpriseEarlyGenericUpgradeBonus ?? 4.0);
                        }
                    }
                    var consSpec = ctx.StrategicContext?.Consumption;
                    if (consSpec != null && consSpec.ScoreConversionBoost > 0.0 &&
                        (summary.SelfDelta.Score > 0 || summary.SelfDelta.PureOriginium > 0) &&
                        (summary.SelfDelta.GoldVoucher < 0 || summary.SelfDelta.Originium < 0 || summary.SelfDelta.Iron < 0 || summary.SelfDelta.OriginiumShard < 0))
                    {
                        summary.MechanismScoreBonus += consSpec.ScoreConversionBoost;
                    }
                    string specEntDefId = CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                    var entOvPick = vp?.Profile?.ResolveEnterpriseOverlay(specEntDefId);
                    if (entOvPick != null && Math.Abs(entOvPick.SpecialPriorityMult - 1.0) > 1e-6)
                    {
                        double baseNet = Math.Max(0.0, EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(summary, vp, view, playerId, ctx.Round, overflowVal));
                        summary.MechanismScoreBonus += (entOvPick.SpecialPriorityMult - 1.0) * baseNet;
                    }
                }
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 6b. 企业家每回合抉择
            if (request.Kind == EntrepreneurFlow.FaceInteraction)
            {
                var candsArr = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "abilitySourceCandidates")?.Value;
                if (candsArr?.Kind == NormalizedValueKind.Array && candsArr.Items != null)
                {
                    foreach (var entry in candsArr.Items)
                    {
                        if (entry?.Kind != NormalizedValueKind.Object) continue;
                        string entryCid = entry.Properties.FirstOrDefault(p => p.Name == "candidateId")?.Value?.StringValue ?? string.Empty;
                        if (entryCid != cid) continue;
                        string faceId = entry.Properties.FirstOrDefault(p => p.Name == "faceId")?.Value?.StringValue ?? string.Empty;
                        string faceDefId = entry.Properties.FirstOrDefault(p => p.Name == "definitionId")?.Value?.StringValue ?? string.Empty;
                        double score = ctx.CapabilityInspector.EvaluateEntrepreneurFaceSynergyScore(
                            ctx.PreviewStateOrNull, view, playerId, ctx.Round, faceDefId, faceId, vp, out var faceSum);
                        EffectSpecValuationAnalyzer.MergeSummary(summary, faceSum);
                        if (faceSum.CoverageLevel == ValuationCoverageLevel.Full)
                        {
                            summary.CoverageLevel = ValuationCoverageLevel.Full;
                            summary.CoverageGaps.Clear();
                            return;
                        }
                    }
                }
            }

            // 7. 角色盖牌 / 干员特派选牌与退还 / 开局基础角色选择
            if (request.Kind == "character.cover.card")
            {
                string charDef = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                summary.MechanismScoreBonus = ctx.CapabilityInspector.EstimateCharacterDefinitionValue(
                    ctx.PreviewStateOrNull, view, playerId, charDef, vp, ctx.StrategicContext, checkCurrentAffordability: true);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == "operator.dispatch.choose" || request.Kind == "operator.replace.choose")
            {
                string charDef = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                double candVal = ctx.CapabilityInspector.EstimateCharacterDefinitionValue(
                    ctx.PreviewStateOrNull, view, playerId, charDef, vp, ctx.StrategicContext,
                    checkCurrentAffordability: false, isExtraUpgradeAcquisition: true);
                double minReturnVal = EstimateWeakestReturnableCharacterValue(ctx);
                int deckCount = ctx.StrategicContext?.CardTracker?.OwnTotalCharacterCount ?? 6;
                double expectedUses = StrategicContextService.GetOperatorDispatchExpectedUses(ctx.Round, view?.Phase ?? GamePhase.ActionRound1, deckCount);
                double dispScale = vp.Profile?.StrategicTuning?.DispatchExpectedUsesScale ?? 1.0;
                double dispEffRatio = vp.GetEffectConversionRatio("operator.dispatch", ctx.Round);
                double netUpgrade = Math.Max(0.0, candVal - minReturnVal);
                summary.MechanismScoreBonus = netUpgrade * expectedUses * dispScale * Math.Max(0.3, 1.0 + dispEffRatio);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == ExpansionSetupFlow.BasicCharacterInteraction)
            {
                string charDef = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                summary.MechanismScoreBonus = -ctx.CapabilityInspector.EstimateCharacterDefinitionValue(
                    ctx.PreviewStateOrNull, view, playerId, charDef, vp, ctx.StrategicContext,
                    checkCurrentAffordability: false, isExtraUpgradeAcquisition: false);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == "operator.dispatch.return" || request.Kind == "operator.replace.hand")
            {
                string charDef = !string.IsNullOrEmpty(defId) ? defId : CandidateEvaluationContext.ResolveItemDefinitionId(view, cid);
                summary.MechanismScoreBonus = -ctx.CapabilityInspector.EstimateCharacterDefinitionValue(
                    ctx.PreviewStateOrNull, view, playerId, charDef, vp, ctx.StrategicContext,
                    checkCurrentAffordability: false, isExtraUpgradeAcquisition: false);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == "character.card.destination")
            {
                summary.MechanismScoreBonus = EvaluateCharacterCardDestinationScore(view, cid);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == "effect.map.location.target")
            {
                summary.TargetLocationId = cid;
                summary.SourceCategory = "map.location";
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 8. 通用资源单选（如 ChooseResources 候选）
            if (TryApplyResourceCandidateDelta(cid, summary))
            {
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 9. 动态 Choice 分支执行预览（优先按 cid 逐分支展开活跃节点的 NestedEffectGroups，避免同一选择框所有分支得分相同）
            if (request.Kind == LuaDomainEffectTypeIds.ChoiceExecutionInteraction || request.Kind == "lua.choice")
            {
                double overflowVal = ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
                if (ctx.SpecAnalyzer.TryAnalyzeOpenChoiceBranch(
                        ctx.EffectRegistry, ctx.PreviewStateOrNull, view, request, cid, playerId, ctx.Round, vp, out var branchSum,
                        overflowActionValue: overflowVal))
                {
                    EffectSpecValuationAnalyzer.MergeSummary(summary, branchSum);
                    summary.CoverageLevel = branchSum.CoverageLevel;
                    if (branchSum.CoverageLevel == ValuationCoverageLevel.Full)
                        summary.CoverageGaps.Clear();
                }
                else if (ctx.SpecAnalyzer.TryAnalyzeOpenRequest(
                             ctx.EffectRegistry, ctx.PreviewStateOrNull, view, request, playerId, ctx.Round, vp, out var choiceSum))
                {
                    EffectSpecValuationAnalyzer.MergeSummary(summary, choiceSum);
                    if (choiceSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                    {
                        summary.CoverageLevel = choiceSum.CoverageLevel;
                        if (choiceSum.CoverageLevel == ValuationCoverageLevel.Full)
                            summary.CoverageGaps.Clear();
                    }
                }

                if (request.Kind == LuaDomainEffectTypeIds.ChoiceExecutionInteraction &&
                    string.Equals(cid, "gang", StringComparison.Ordinal) &&
                    ctx.StrategicContext?.EntrepreneurPlan?.HasGangRecycleLoop == true)
                {
                    summary.MechanismScoreBonus += 4.5;
                }
            }
        }

        private static void ApplyBlueprintAndFacilityEntryBonus(
            CandidateEvaluationContext ctx,
            InteractionView request,
            FacilityCardDefinition facDef,
            CandidateEffectSummary summary,
            string excludeFacilityItemId = "",
            bool payingWithGold = false)
        {
            bool isBlueprintStorageSelect = request.Kind == "facility.supply.select" &&
                !string.IsNullOrEmpty(request.PromptKey) &&
                request.PromptKey.IndexOf("blueprint.choose_supply", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!isBlueprintStorageSelect && facDef != null)
            {
                var ftFac = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                if (!summary.IsOverlayBuild)
                {
                    summary.MechanismScoreBonus += ctx.ValueProfile.Profile.BuildFacilityBoardProgressBonus;
                }
                var consFac = ctx.StrategicContext?.Consumption;
                var boardPlanFac = ctx.StrategicContext?.StyleBoardPlan;
                var facFeat = ctx.CapabilityInspector.ClassifyFacility(
                    ctx.PreviewStateOrNull, ctx.View, ctx.PlayerId, ctx.Round, facDef.FacilityId, ctx.ValueProfile, out _);
                int occupiedNow = ctx.View?.Map?.Facilities?
                    .Where(f => f != null && f.PlayerId == ctx.PlayerId && f.CityBoardSlotIndex >= 0)
                    .Select(f => f.CityBoardSlotIndex)
                    .Distinct()
                    .Count() ?? 0;

                if (facDef.Score > 0)
                {
                    summary.MechanismScoreBonus += facDef.Score * ftFac.FacilityDirectVpSlotBonus;
                }
                else if (!facDef.HasEntryEffect && !facFeat.IsWildcardRetirable)
                {
                    if (facDef.Score < 0)
                        summary.MechanismScoreBonus -= ftFac.NegativeVpFacilityPenalty;
                    if (occupiedNow >= 4)
                    {
                        var bestSlotCheck = ctx.StyleEvaluator.EvaluateBestSlotForFacility(
                            ctx.View, ctx.PlayerId, facDef.FacilityId,
                            ctx.StrategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty,
                            ctx.PublicDefinitions, boardPlanFac, ftFac);
                        bool finishesHighStyle = bestSlotCheck != null && bestSlotCheck.ImmediateDeclarationReady && bestSlotCheck.MatchedStyleScore >= 4;
                        if (!finishesHighStyle)
                        {
                            summary.MechanismScoreBonus -= ftFac.ZeroVpSlotScarcityPenalty * ((occupiedNow - 3) / 3.0);
                        }
                    }
                }

                if (consFac != null && consFac.ScoreConversionBoost > 0.0 && facDef.Score >= (ctx.Round >= 7 ? 1 : 2))
                {
                    summary.MechanismScoreBonus += consFac.ScoreConversionBoost * (payingWithGold ? ftFac.BuildScoreConvPrimaryMult : ftFac.BuildScoreConvSecondaryMult);
                }
                if (payingWithGold && facDef.GoldVoucherCost > 0 && (facDef.Score >= 1 || facDef.HasEntryEffect))
                {
                    int curGold = ctx.Self?.Resources?.GoldVoucher ?? 0;
                    summary.MechanismScoreBonus += YC.AI.Strategic.StrategicContextService.ComputeExcessBuildGoldLiquidationBonus(
                        consFac, ftFac, ctx.ValueProfile, ctx.Round, curGold, facDef.GoldVoucherCost, facDef.Score);
                }
            }

            var entPlanFac = ctx.StrategicContext?.EntrepreneurPlan;
            if (entPlanFac != null && entPlanFac.HasBlueprintStackPlan)
            {
                bool isRedOrBlue = string.Equals(facDef.Color, "red", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(facDef.Color, "blue", StringComparison.OrdinalIgnoreCase);
                bool hasResReward = facDef.OnBuiltReward != null && facDef.OnBuiltReward.Enumerate().Any(kv => kv.Value > 0);

                if (request.Kind == "facility.supply.select" &&
                    !string.IsNullOrEmpty(request.PromptKey) &&
                    request.PromptKey.IndexOf("blueprint.choose_supply", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    entPlanFac.PreferUrbanizationRedBlueInBlueprint)
                {
                    if (isRedOrBlue && facDef.Score >= 2) summary.MechanismScoreBonus += 9.5;
                    else if (isRedOrBlue || facDef.Score >= 2) summary.MechanismScoreBonus += 5.5;
                }
                else if (request.Kind == "facility.build.normal" && entPlanFac.PreferResourceFacilitiesForStackBase && ctx.Round <= 4 && hasResReward)
                {
                    summary.MechanismScoreBonus += 4.5;
                }
            }

            if (facDef.HasEntryEffect)
            {
                summary.SourceCategory = "facility.entry_effect";
                double overflowVal = ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
                var negPending = summary.SelfDelta == null
                    ? null
                    : new AssetDelta
                    {
                        GoldVoucher = Math.Min(0, summary.SelfDelta.GoldVoucher),
                        Originium = Math.Min(0, summary.SelfDelta.Originium),
                        OriginiumShard = Math.Min(0, summary.SelfDelta.OriginiumShard),
                        Iron = Math.Min(0, summary.SelfDelta.Iron),
                        PureOriginium = Math.Min(0, summary.SelfDelta.PureOriginium),
                        Score = Math.Min(0, summary.SelfDelta.Score)
                    };
                if (ctx.EntFacValuation.TryEvaluateFacilityEntry(
                        ctx.PreviewStateOrNull, ctx.View, ctx.PlayerId, ctx.Round, facDef.FacilityId, ctx.ValueProfile,
                        out var entrySum, out double entryVal,
                        overflowActionValue: overflowVal,
                        sourceSlotIndex: null,
                        pendingCostDelta: negPending,
                        extraOccupiedBoardSlots: summary.IsOverlayBuild ? 0 : 1,
                        excludeFacilityItemId: excludeFacilityItemId) &&
                    entrySum != null &&
                    (entrySum.CoverageLevel == ValuationCoverageLevel.Full || entryVal >= 8.0))
                {
                    EffectSpecValuationAnalyzer.MergeSummary(summary, entrySum);
                    summary.CoverageLevel = entrySum.CoverageLevel;
                    summary.CoverageGaps.Clear();
                }
                else
                {
                    summary.CoverageLevel = ValuationCoverageLevel.Partial;
                }
            }
            else
            {
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
            }
        }

        private static double EvaluateEnterpriseUpgradeTargetScore(
            CandidateEvaluationContext ctx,
            string entItemId,
            string entDefId,
            int curLevel,
            int forcedStepsThisChoice = 1)
        {
            if (curLevel < 0 || curLevel >= 5) return -5.0;
            var plan = ctx.GetEnterpriseTrackPlan();
            double estBudget = ctx.StrategicContext?.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0;
            if (estBudget < 0.0)
            {
                estBudget = EnterpriseAndFacilityValuationService.EstimateFallbackUpgradeBudgetByRound(ctx.Round);
            }
            // 当前正处于一次明确的升级决策中，预算下界至少覆盖本次升级步数
            double budgetIncludingThis = Math.Max(forcedStepsThisChoice, estBudget);
            double score = ctx.EntFacValuation.EvaluateUpgradeTargetScoreWithPlan(
                plan, entItemId, budgetIncludingThis, ctx.ValueProfile, forcedStepsThisChoice);

            var focus = ctx.StrategicContext?.EnterpriseFocus;
            if (focus != null && !string.IsNullOrEmpty(entDefId))
            {
                var ftUpg = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                // 仅在中前期预算充裕时给予温和的主副攻一致性微调；尾盘 R7-R8 由 DP 预算精确收割直分，绝不强压立即奖励
                if (ctx.Round <= 6 && budgetIncludingThis > 1.5)
                {
                    if (string.Equals(entDefId, focus.PrimaryEnterpriseDefId, StringComparison.Ordinal))
                        score += ftUpg.EnterpriseUpgradePrimaryFocusBonus;
                    else if (string.Equals(entDefId, focus.SecondaryEnterpriseDefId, StringComparison.Ordinal))
                        score += ftUpg.EnterpriseUpgradeSecondaryFocusBonus;
                }

                if (!string.IsNullOrEmpty(focus.OpeningAcceleratorDefId) &&
                    string.Equals(entDefId, focus.OpeningAcceleratorDefId, StringComparison.Ordinal) &&
                    curLevel < focus.AcceleratorTargetLevel &&
                    ctx.Round <= 5)
                {
                    var allStates = ctx.GetPlayerEnterpriseStates();
                    if (allStates.Any(s => !string.Equals(s.DefId, entDefId, StringComparison.Ordinal) && s.Level < 5))
                    {
                        double unlockBonus = focus.AcceleratorTargetLevel == 1 ? ftUpg.EnterpriseAccelLv1UnlockBonus : ftUpg.EnterpriseAccelLv2UnlockBonus;
                        if (ctx.HasEnterpriseSpecialTriggerInHandOrCovered())
                            unlockBonus += ftUpg.EnterpriseHandSpecialAccelBonus;
                        score += unlockBonus;
                    }
                }
            }

            return score;
        }

        private static double EstimateWeakestReturnableCharacterValue(CandidateEvaluationContext ctx)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0)
                return 14.0;

            var returnableZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null && z.Zone.OwnerPlayerId == playerId &&
                                (z.Zone.TemplateId == "core.zone.character_hand" ||
                                 z.Zone.TemplateId == "core.zone.character_discard" ||
                                 z.Zone.LocalZoneId == "hand" ||
                                 z.Zone.LocalZoneId == "discard" ||
                                 z.Zone.LocalZoneId == "character_hand" ||
                                 z.Zone.LocalZoneId == "character_discard"))
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (returnableZones.Count == 0) return 14.0;

            double minVal = double.PositiveInfinity;
            var preview = ctx.PreviewStateOrNull;
            foreach (var it in view.ItemZones.Items)
            {
                if (it == null || !returnableZones.Contains(it.ZoneId) || string.IsNullOrEmpty(it.DefinitionId))
                    continue;
                if (!CandidateEvaluationContext.BuiltInItemTypes.HasOperationProfile(it.TypeId, "core.character_card_use"))
                    continue;
                double v = ctx.CapabilityInspector.EstimateCharacterDefinitionValue(
                    preview, view, playerId, it.DefinitionId, ctx.ValueProfile, ctx.StrategicContext,
                    checkCurrentAffordability: false, isExtraUpgradeAcquisition: false);
                if (v < minVal) minVal = v;
            }
            return double.IsPositiveInfinity(minVal) ? 14.0 : minVal;
        }

        private static void TryPopulateEventOptionSummary(
            CandidateEvaluationContext ctx,
            string candidateId,
            CandidateEffectSummary summary)
        {
            if (string.IsNullOrEmpty(candidateId) || summary == null) return;
            if (!ctx.EventOptionIndex.TryGetValue(candidateId, out var entry)) return;

            var card = entry.Card;
            var choice = entry.Choice;
            int idx = entry.Index;
            bool extractedAny = false;

            // 1. 优先通过 EffectRegistry 预览事件选项的完整 EffectSpec 树
            string choiceId = choice?.ChoiceId ?? string.Empty;
            var preview = ctx.PreviewStateOrNull;
            if (ctx.EffectRegistry != null && preview != null &&
                ctx.EffectRegistry.TryPreviewEventCardSpecs(preview, ctx.PlayerId, card.CardId, choiceId, string.Empty, out var evSpecs) &&
                evSpecs != null && evSpecs.Count > 0)
            {
                var evSum = ctx.SpecAnalyzer.AnalyzeSpecs(
                    evSpecs,
                    ctx.View,
                    ctx.PlayerId,
                    ctx.Round,
                    ctx.ValueProfile,
                    cacheKey: "event_opt:" + candidateId,
                    sourceCategory: "event_card.option",
                    sourceDefinitionId: card.CardId,
                    effectRegistry: ctx.EffectRegistry,
                    previewState: preview);
                EffectSpecValuationAnalyzer.MergeSummary(summary, evSum);
                if (evSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                {
                    extractedAny = true;
                }
            }

            // 2. 回退读取 EventCardDefinition 内建结构化 ChoiceRewards / ChoicePendingEffects
            if (!extractedAny)
            {
                if (card.ChoiceRewards != null && idx >= 0 && idx < card.ChoiceRewards.Count && card.ChoiceRewards[idx] != null)
                {
                    foreach (var kv in card.ChoiceRewards[idx].Enumerate())
                    {
                        if (kv.Value != 0)
                        {
                            summary.SelfDelta.AddResource(kv.Key, kv.Value);
                            extractedAny = true;
                        }
                    }
                }
                if (card.ChoicePendingEffects != null && idx >= 0 && idx < card.ChoicePendingEffects.Count && card.ChoicePendingEffects[idx] != null)
                {
                    foreach (var eff in card.ChoicePendingEffects[idx])
                    {
                        if (eff == null) continue;
                        if (eff.Kind == EventEffectKind.GainScore && eff.TargetScope == EventEffectTargetScope.Self)
                        {
                            summary.SelfDelta.Score += eff.Amount;
                            extractedAny = true;
                        }
                        else if (eff.Kind == EventEffectKind.GrantResource && eff.TargetScope == EventEffectTargetScope.Self)
                        {
                            summary.SelfDelta.AddResource(eff.ResourceType, eff.Amount);
                            extractedAny = true;
                        }
                        else if (eff.Kind == EventEffectKind.PlaceInfluence)
                        {
                            summary.SelfDelta.PlaceInfluenceCount += Math.Max(1, eff.Amount);
                            if (eff.CostAmount > 0) summary.SelfDelta.AddResource(eff.CostResourceType, -eff.CostAmount);
                            extractedAny = true;
                        }
                    }
                }
            }

            if (extractedAny)
            {
                if (summary.SelfDelta.EnterpriseUpgradeCount > 0)
                {
                    summary.MechanismScoreBonus += ctx.GetEnterpriseUpgradeProgressionDelta(summary.SelfDelta.EnterpriseUpgradeCount);
                }
                summary.SourceDefinitionId = card.CardId;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
            }
        }

        private static void EnumerateAllocationSequenceCandidates(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            int total = Math.Max(1, (int)CandidateEvaluationContext.ReadParamInt(request, "totalExecutions", 1));
            var allowEndVal = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "allowEndAction")?.Value;
            bool allowEnd = allowEndVal?.Kind == NormalizedValueKind.Boolean && allowEndVal.BooleanValue;
            var rowsVal = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "rowMaximums")?.Value;

            var rowMax = new Dictionary<string, int>(StringComparer.Ordinal);
            if (rowsVal?.Kind == NormalizedValueKind.Object && rowsVal.Properties != null)
            {
                foreach (var p in rowsVal.Properties)
                {
                    if (p.Value?.Kind == NormalizedValueKind.Integer)
                        rowMax[p.Name] = Math.Max(0, checked((int)p.Value.IntegerValue));
                }
            }

            var optionIds = request.CandidateIds ?? new List<string>();
            var vp = ctx.ValueProfile;

            // 结构化评估每个 Allocation row 选项的单步净值（零中文文本解析）
            var optSummaries = new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
            var optUpfrontCosts = new Dictionary<string, AssetDelta>(StringComparer.Ordinal);
            var optStepScores = new Dictionary<string, double>(StringComparer.Ordinal);
            var optDirectPayable = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool resolvedAllRows = ctx.SpecAnalyzer.TryResolveAllocationOptionSpecs(
                ctx.EffectRegistry, ctx.PreviewStateOrNull, view, request, playerId, out var optionSpecsById);
            if (!resolvedAllRows || optionSpecsById == null)
                optionSpecsById = new Dictionary<string, List<EffectSpec>>(StringComparer.Ordinal);

            CandidateEffectSummary allocOverall = null;
            if (!resolvedAllRows && !allowEnd)
            {
                // allowEnd=true 且行身份未通过原子校验时，禁止用整体摘要把未验证候选强行升级为 Full
                ctx.SpecAnalyzer.TryAnalyzeOpenRequest(
                    ctx.EffectRegistry, ctx.PreviewStateOrNull, view, request, playerId, ctx.Round, vp, out allocOverall);
            }

            double allocOverflowVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(ctx.StrategicContext, vp);
            double allocLostVal = EffectSpecValuationAnalyzer.ResolveLostActionValue(ctx.StrategicContext, vp);
            int selfScore = ctx.Self?.Score ?? 0;
            bool isCleanupPhase = view.Phase == GamePhase.Cleanup;
            foreach (string optId in optionIds)
            {
                CandidateEffectSummary stepSum;
                var upfrontCost = new AssetDelta();
                if (resolvedAllRows && optionSpecsById.TryGetValue(optId, out var optSpecs) && optSpecs.Count > 0)
                {
                    stepSum = ctx.SpecAnalyzer.AnalyzeSpecs(
                        optSpecs,
                        view,
                        playerId,
                        ctx.Round,
                        vp,
                        isCleanupContext: isCleanupPhase,
                        defaultAsCost: false,
                        cacheKey: string.Empty,
                        sourceCategory: request.Kind,
                        sourceDefinitionId: optId,
                        effectRegistry: ctx.EffectRegistry,
                        previewState: ctx.PreviewStateOrNull,
                        ignoreCurrentAffordability: true,
                        preserveDirectConditionNetValue: true,
                        overflowActionValue: allocOverflowVal);

                    // 按真实执行顺序递归求嵌套 Condition / 子效果的最深前缀峰值成本（防止先付 5 金后返 5 金在 0 金下误通过）
                    upfrontCost = ctx.SpecAnalyzer.ComputeRecursiveUpfrontCost(
                        optSpecs,
                        view,
                        playerId,
                        ctx.Round,
                        vp,
                        isCleanupContext: isCleanupPhase,
                        effectRegistry: ctx.EffectRegistry,
                        previewState: ctx.PreviewStateOrNull,
                        overflowActionValue: allocOverflowVal);
                }
                else
                {
                    stepSum = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SourceDefinitionId = optId,
                        CoverageLevel = ValuationCoverageLevel.Uncovered
                    };
                    if (!allowEnd && allocOverall != null && allocOverall.CoverageLevel == ValuationCoverageLevel.Full && optionIds.Count == 1)
                    {
                        EffectSpecValuationAnalyzer.MergeSummary(stepSum, allocOverall);
                        stepSum.CoverageLevel = ValuationCoverageLevel.Full;
                    }
                }
                optSummaries[optId] = stepSum;
                optUpfrontCosts[optId] = upfrontCost;
                double v = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(stepSum, vp, view, playerId, ctx.Round, allocOverflowVal, allocLostVal);
                // 若允许提前结束且该行费用未完全覆盖（Uncovered/Partial），禁止当作零费用直接放行
                bool costVerified = !allowEnd || (resolvedAllRows && stepSum.CoverageLevel == ValuationCoverageLevel.Full);
                bool canPayNow = costVerified &&
                                 EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, upfrontCost, selfScore) &&
                                 EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, stepSum.SelfDelta, selfScore) &&
                                 stepSum.MechanismScoreBonus > -30.0;
                optDirectPayable[optId] = canPayNow;
                optStepScores[optId] = v;
            }

            var sortedOptionIds = optionIds
                .OrderByDescending(id => optStepScores[id] + (optDirectPayable[id] ? 0.0 : -40.0))
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToList();
            var emittedJson = new HashSet<string>(StringComparer.Ordinal);

            bool CanStepPay(AssetDelta runningDelta, string stepId, out AssetDelta nextDelta)
            {
                nextDelta = null;
                if (!optSummaries.TryGetValue(stepId, out var ss)) return false;
                if (allowEnd && (!resolvedAllRows || ss.CoverageLevel != ValuationCoverageLevel.Full)) return false;
                if (ss.MechanismScoreBonus <= -30.0) return false;
                if (optUpfrontCosts.TryGetValue(stepId, out var upfront) && !upfront.IsZero())
                {
                    var peakTrial = new AssetDelta();
                    EffectSpecValuationAnalyzer.AddAssetDelta(peakTrial, runningDelta);
                    EffectSpecValuationAnalyzer.AddAssetDelta(peakTrial, upfront);
                    if (!EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, peakTrial, selfScore))
                        return false;
                }
                var trial = new AssetDelta();
                EffectSpecValuationAnalyzer.AddAssetDelta(trial, runningDelta);
                EffectSpecValuationAnalyzer.AddAssetDelta(trial, ss.SelfDelta);
                if (!EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, trial, selfScore))
                    return false;
                nextDelta = trial;
                return true;
            }

            bool IsSequenceAffordable(IReadOnlyList<string> seq, out List<string> affordablePrefix)
            {
                affordablePrefix = new List<string>(seq.Count);
                var runningDelta = new AssetDelta();
                bool allOk = true;
                for (int i = 0; i < seq.Count; i++)
                {
                    if (!CanStepPay(runningDelta, seq[i], out var trial))
                    {
                        allOk = false;
                        break;
                    }
                    runningDelta = trial;
                    affordablePrefix.Add(seq[i]);
                }
                return allOk;
            }

            void TryEmit(List<string> seq, string submitKind, string label)
            {
                var nv = ItemTransferEffectExecutor.Object(
                    "sequence", ItemTransferEffectExecutor.Strings(seq),
                    "submitKind", NormalizedValue.CreateString(submitKind),
                    "candidateSetId", NormalizedValue.CreateString(request.CandidateSetId ?? string.Empty),
                    "candidateSetVersion", NormalizedValue.CreateInteger(Math.Max(1, request.CandidateSetVersion)));
                string json = AllocationSequenceAnswerJson.Encode(nv);
                if (!emittedJson.Add(json)) return;

                var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                cmd.Parameters[AllocationSequenceAnswerJson.Parameter] = json;
                bool isEnd = submitKind == "end_action" && seq.Count == 0;
                var summary = new CandidateEffectSummary
                {
                    SourceCategory = request.Kind,
                    SourceDefinitionId = seq.Count > 0 ? seq[0] : string.Empty,
                    IsDeclineOrEnd = isEnd,
                    IsOptional = allowEnd,
                    CoverageLevel = isEnd ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial
                };

                if (!isEnd)
                {
                    bool allFull = seq.Count > 0;
                    var runningDelta = new AssetDelta();
                    bool sequentialAffordable = true;
                    foreach (string stepId in seq)
                    {
                        if (optSummaries.TryGetValue(stepId, out var ss))
                        {
                            EffectSpecValuationAnalyzer.MergeSummary(summary, ss);
                            var trial = new AssetDelta();
                            EffectSpecValuationAnalyzer.AddAssetDelta(trial, runningDelta);
                            EffectSpecValuationAnalyzer.AddAssetDelta(trial, ss.SelfDelta);
                            if (!EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, trial))
                                sequentialAffordable = false;
                            else
                                runningDelta = trial;
                            if (ss.CoverageLevel != ValuationCoverageLevel.Full) allFull = false;
                        }
                        else
                        {
                            allFull = false;
                        }
                    }
                    if (!sequentialAffordable || !EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, summary.SelfDelta))
                        summary.MechanismScoreBonus -= 50.0;

                    if (allFull) summary.CoverageLevel = ValuationCoverageLevel.Full;
                    else summary.CoverageGaps.Add("alloc_seq:" + string.Join(",", seq));
                }

                output.Add(new BotCandidate
                {
                    CandidateId = "alloc_seq:" + label,
                    Category = isEnd ? "interaction.decline" : "interaction." + request.Kind,
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    TargetId = seq.Count > 0 ? seq[0] : string.Empty,
                    EffectSummary = summary
                });
            }

            foreach (string primary in sortedOptionIds)
            {
                int primaryCap = rowMax.TryGetValue(primary, out int pc) ? pc : total;
                if (primaryCap <= 0) continue;

                var seq = new List<string>(total);
                for (int k = 0; k < primaryCap && seq.Count < total; k++) seq.Add(primary);
                foreach (string other in sortedOptionIds)
                {
                    if (other == primary || seq.Count >= total) continue;
                    int otherCap = rowMax.TryGetValue(other, out int oc) ? oc : total;
                    for (int k = 0; k < otherCap && seq.Count < total; k++) seq.Add(other);
                }

                if (allowEnd)
                {
                    bool fullyAffordable = IsSequenceAffordable(seq, out var affSeq);
                    if (fullyAffordable && affSeq.Count == total)
                        TryEmit(affSeq, "confirm", "confirm_" + primary);
                    else if (affSeq.Count > 0)
                        TryEmit(affSeq, "end_action", "partial_end_" + primary);
                }
                else
                {
                    if (seq.Count == total) TryEmit(seq, "confirm", "confirm_" + primary);
                }
            }

            if (allowEnd)
            {
                // 逐轮模拟当前持仓：支持“先卖换金再买”的多步组合，只保留正净值且每步可支付的序列，并以 end_action 安全收口
                var positivePrefix = new List<string>(total);
                var runningDelta = new AssetDelta();
                var usedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                var byPureValue = optionIds
                    .OrderByDescending(id => optStepScores[id])
                    .ThenBy(id => id, StringComparer.Ordinal)
                    .ToList();

                for (int stepIdx = 0; stepIdx < total; stepIdx++)
                {
                    string bestOpt = null;
                    double bestScore = 0.0;
                    AssetDelta bestNextDelta = null;
                    foreach (string opt in byPureValue)
                    {
                        double sc = optStepScores[opt];
                        if (sc <= bestScore) continue;
                        int cap = rowMax.TryGetValue(opt, out int c) ? c : total;
                        usedCounts.TryGetValue(opt, out int cur);
                        if (cur >= cap) continue;
                        if (!CanStepPay(runningDelta, opt, out var trial)) continue;
                        bestOpt = opt;
                        bestScore = sc;
                        bestNextDelta = trial;
                    }
                    if (bestOpt == null) break;
                    runningDelta = bestNextDelta;
                    usedCounts[bestOpt] = usedCounts.TryGetValue(bestOpt, out int prev) ? prev + 1 : 1;
                    positivePrefix.Add(bestOpt);
                }

                // 满额序列统一使用 confirm（不得与 end_action 重复并绕过防循环断路器）；仅真前缀使用 end_action 收口
                if (positivePrefix.Count == total)
                    TryEmit(positivePrefix, "confirm", "best_affordable_full");
                else if (positivePrefix.Count > 0)
                    TryEmit(positivePrefix, "end_action", "best_affordable_prefix");
            }

            if (sortedOptionIds.Count > 1)
            {
                var used = new Dictionary<string, int>(StringComparer.Ordinal);
                var alt = new List<string>(total);
                bool added = true;
                while (alt.Count < total && added)
                {
                    added = false;
                    foreach (string opt in sortedOptionIds)
                    {
                        if (alt.Count >= total) break;
                        int cap = rowMax.TryGetValue(opt, out int c) ? c : total;
                        used.TryGetValue(opt, out int cur);
                        if (cur < cap)
                        {
                            alt.Add(opt);
                            used[opt] = cur + 1;
                            added = true;
                        }
                    }
                }
                if (allowEnd)
                {
                    bool fullyAffordable = IsSequenceAffordable(alt, out var affAlt);
                    if (fullyAffordable && affAlt.Count == total)
                        TryEmit(affAlt, "confirm", "confirm_interleaved");
                    else if (affAlt.Count > 0)
                        TryEmit(affAlt, "end_action", "partial_end_interleaved");
                }
                else
                {
                    if (alt.Count == total) TryEmit(alt, "confirm", "confirm_interleaved");
                }
            }

            if (allowEnd) TryEmit(new List<string>(), "end_action", "end_empty");
        }

        private static void EnumerateBoundedResourceAllocations(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            var min = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "minAmount")?.Value;
            var max = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "maxAmount")?.Value;
            var rows = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "rowMaximums")?.Value;
            if (min?.Kind != NormalizedValueKind.Integer || max?.Kind != NormalizedValueKind.Integer || rows?.Kind != NormalizedValueKind.Object)
                return;

            var limits = rows.Properties
                .Where(p => p.Value?.Kind == NormalizedValueKind.Integer)
                .ToDictionary(p => p.Name, p => checked((int)p.Value.IntegerValue), StringComparer.Ordinal);

            int minAmt = checked((int)min.IntegerValue);
            int maxAmt = checked((int)max.IntegerValue);
            bool isSubstitution = string.Equals(request.Kind, ResourcePaymentSubstitutionEffectExecutor.InteractionTypeId, StringComparison.Ordinal);

            var deficit = new Dictionary<ResourceType, int>();
            int totalDeficit = 0;
            bool canPayNow = true;
            ResourceSet rem = null;
            ResourceSet origCost = null;
            ResourceSet unitSurcharge = null;
            if (isSubstitution)
            {
                string paymentId = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "paymentId")?.Value?.StringValue ?? string.Empty;
                var payOwner = !string.IsNullOrEmpty(paymentId)
                    ? ctx.PreviewStateOrNull?.EffectRuntime?.EffectNodes?.Find(n => n.EffectId == paymentId)
                    : null;
                if (payOwner?.Payment != null)
                {
                    rem = ResourcePaymentPreparationService.Remaining(payOwner.Payment);
                    origCost = payOwner.Payment.PaymentCost?.Clone();
                }
                else
                {
                    TryResolvePaymentRemainingCost(ctx, paymentId, out rem, out origCost, out _);
                }

                if (payOwner != null && ctx.EffectRegistry != null && ctx.PreviewStateOrNull != null)
                {
                    try
                    {
                        var reqOwner = ctx.PreviewStateOrNull.EffectRuntime?.EffectNodes?.Find(n => n.EffectId == request.OwnerEffectId);
                        string sk = reqOwner?.NormalizedArguments?.Properties?.FirstOrDefault(p => p.Name == "sourceKey")?.Value?.StringValue ?? string.Empty;
                        string rid = reqOwner?.NormalizedArguments?.Properties?.FirstOrDefault(p => p.Name == "ruleId")?.Value?.StringValue ?? string.Empty;
                        if (payOwner.Payment != null)
                        {
                            var srcView = ResourcePaymentDraftHost.QuerySources(ctx.PreviewStateOrNull, ctx.EffectRegistry, payOwner);
                            var row = srcView?.Sources?.FirstOrDefault(s =>
                                string.Equals(s?.Rule?.SourceRef?.SourceKey, sk, StringComparison.Ordinal) &&
                                string.Equals(s?.Rule?.RuleId, rid, StringComparison.Ordinal));
                            unitSurcharge = row?.Rule?.UnitResourceCost;
                        }
                        else if (origCost != null || rem != null)
                        {
                            var rules = ResourcePaymentSourceService.Query(ctx.PreviewStateOrNull, ctx.EffectRegistry, payOwner, origCost ?? rem);
                            var matched = rules?.FirstOrDefault(r =>
                                (string.IsNullOrEmpty(sk) || string.Equals(r?.SourceRef?.SourceKey, sk, StringComparison.Ordinal)) &&
                                (string.IsNullOrEmpty(rid) || string.Equals(r?.RuleId, rid, StringComparison.Ordinal)));
                            unitSurcharge = matched?.UnitResourceCost;
                        }
                    }
                    catch { }
                }

                if (rem != null)
                {
                    foreach (var rt in PaymentResources.Types)
                    {
                        int have = ctx.Self?.Resources?.Get(rt) ?? 0;
                        int def = Math.Max(0, rem.Get(rt) - have);
                        deficit[rt] = def;
                        totalDeficit += def;
                    }
                    canPayNow = totalDeficit == 0;
                }
            }
            bool draftCausedUnaffordableSurcharge = isSubstitution && !canPayNow && rem != null && origCost != null &&
                PaymentResources.Types.Any(rt =>
                    rem.Get(rt) > origCost.Get(rt) &&
                    rem.Get(rt) > (ctx.Self?.Resources?.Get(rt) ?? 0) &&
                    !request.CandidateIds.Contains(rt.ToString()));

            double UnitPayCost(string resName)
            {
                if (!Enum.TryParse(resName, out ResourceType rt))
                    throw new InvalidOperationException($"未知的支付资源名称 '{resName}'。");
                var d = new AssetDelta();
                d.AddResource(rt, -1);
                return -ctx.ValueProfile.EvaluateDelta(d, ctx.Round, isExchange: false).TotalValue;
            }

            var orders = new List<IEnumerable<string>>();
            if (isSubstitution)
            {
                var deficitThenValuable = request.CandidateIds
                    .OrderByDescending(id => Enum.TryParse(id, out ResourceType rt) && deficit.TryGetValue(rt, out int def) ? def : 0)
                    .ThenByDescending(UnitPayCost)
                    .ThenBy(id => id, StringComparer.Ordinal)
                    .ToList();
                var mostValuable = request.CandidateIds
                    .OrderByDescending(UnitPayCost)
                    .ThenBy(id => id, StringComparer.Ordinal)
                    .ToList();
                orders.Add(deficitThenValuable);
                orders.Add(mostValuable);
                orders.Add(request.CandidateIds);
                orders.Add(request.CandidateIds.AsEnumerable().Reverse());
            }
            else
            {
                var cheapestOrder = request.CandidateIds.OrderBy(UnitPayCost).ThenBy(id => id, StringComparer.Ordinal).ToList();
                orders.Add(cheapestOrder);
                orders.Add(request.CandidateIds);
                orders.Add(request.CandidateIds.AsEnumerable().Reverse());
            }

            var targets = new HashSet<int> { minAmt, maxAmt };
            if (isSubstitution)
            {
                if (maxAmt - minAmt <= 4)
                {
                    for (int t = minAmt; t <= maxAmt; t++) targets.Add(t);
                }
                else if (totalDeficit > minAmt && totalDeficit < maxAmt)
                {
                    targets.Add(totalDeficit);
                }
            }

            foreach (int total in targets.OrderBy(t => t))
            {
                foreach (var order in orders)
                {
                    int remaining = total;
                    var parts = new Dictionary<string, int>(StringComparer.Ordinal);
                    var cost = new AssetDelta();
                    int coveredDef = 0;
                    foreach (string id in order)
                    {
                        int limit = limits.TryGetValue(id, out int l) ? l : 0;
                        int take = Math.Min(remaining, limit);
                        remaining -= take;
                        parts[id] = take;
                        if (Enum.TryParse(id, out ResourceType rt))
                        {
                            cost.AddResource(rt, take);
                            if (isSubstitution && deficit.TryGetValue(rt, out int def))
                                coveredDef += Math.Min(take, def);
                        }
                    }
                    if (remaining != 0) continue;

                    string encoded = string.Join(",", request.CandidateIds.Select(id => id + "=" + (parts.TryGetValue(id, out int v) ? v : 0).ToString(CultureInfo.InvariantCulture)));
                    if (!ResourceAllocationAnswer.TryParseBounded(encoded, request.CandidateIds, minAmt, maxAmt, limits, out _, out _))
                        continue;

                    if (output.Any(c => c.CandidateId == "alloc:" + encoded)) continue;
                    var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                    cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = encoded;

                    AssetDelta selfDelta;
                    double bonus = 0.0;
                    if (isSubstitution)
                    {
                        // 替代配比分配的是省下来的资源（正收益），扣除单位额外附加资源成本
                        selfDelta = new AssetDelta();
                        EffectSpecValuationAnalyzer.AddAssetDelta(selfDelta, cost);
                        if (unitSurcharge != null && total > 0)
                        {
                            foreach (var rt in PaymentResources.Types)
                            {
                                int sur = unitSurcharge.Get(rt) * total;
                                if (sur > 0) selfDelta.AddResource(rt, -sur);
                            }
                        }
                        bool surchargeUnaffordable = total > 0 && unitSurcharge != null && PaymentResources.Types.Any(rt =>
                        {
                            int sur = unitSurcharge.Get(rt) * total;
                            if (sur <= 0) return false;
                            int baseNeed = (origCost ?? rem)?.Get(rt) ?? 0;
                            int subHere = parts.TryGetValue(rt.ToString(), out int pAmt) ? pAmt : 0;
                            int have = ctx.Self?.Resources?.Get(rt) ?? 0;
                            return baseNeed - subHere + sur > have;
                        });
                        if (draftCausedUnaffordableSurcharge && total == 0)
                        {
                            bonus = 60.0;
                        }
                        else if (surchargeUnaffordable)
                        {
                            bonus = -60.0;
                        }
                        else if (!canPayNow && totalDeficit > 0)
                        {
                            if (coveredDef >= totalDeficit) bonus = 45.0;
                            else if (coveredDef > 0) bonus = 20.0 * coveredDef;
                            else bonus = -30.0;
                        }
                    }
                    else
                    {
                        selfDelta = CandidateEvaluationContext.NegateDelta(cost);
                    }

                    output.Add(new BotCandidate
                    {
                        CandidateId = "alloc:" + encoded,
                        Category = "interaction.bounded_resource_allocation",
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        KnownCost = isSubstitution ? new AssetDelta() : cost,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = request.Kind,
                            SelfDelta = selfDelta,
                            MechanismScoreBonus = bonus,
                            CoverageLevel = ValuationCoverageLevel.Full
                        }
                    });
                }
            }
        }

        private static bool TryResolvePaymentRemainingCost(
            CandidateEvaluationContext ctx,
            string paymentId,
            out ResourceSet remainingCost,
            out ResourceSet originalCost,
            out bool canPayNow)
        {
            remainingCost = null;
            originalCost = null;
            canPayNow = true;
            if (ctx?.View == null || string.IsNullOrEmpty(paymentId))
                return false;

            static bool HasAnyPaymentResource(ResourceSet rs) => rs != null && PaymentResources.Types.Any(rt => rs.Get(rt) > 0);
            static ResourceSet ParseResourceObj(NormalizedValue val)
            {
                if (val?.Kind != NormalizedValueKind.Object || val.Properties == null) return null;
                var rs = new ResourceSet();
                bool any = false;
                foreach (var p in val.Properties)
                {
                    if (p.Value?.Kind == NormalizedValueKind.Integer &&
                        Enum.TryParse(p.Name, true, out ResourceType rt) &&
                        p.Value.IntegerValue > 0)
                    {
                        rs.Set(rt, checked((int)p.Value.IntegerValue));
                        any = true;
                    }
                }
                return any ? rs : null;
            }

            // 1. PreparedActionPayments（主机严格为玩家本人投影的剩余应付额与原始应付额）
            var prep = ctx.View.PreparedActionPayments?.LastOrDefault(p =>
                p != null &&
                (string.Equals(p.PaymentId, paymentId, StringComparison.Ordinal) ||
                 string.Equals(p.PaymentOwnerEffectId, paymentId, StringComparison.Ordinal)));
            if (prep != null)
            {
                if (HasAnyPaymentResource(prep.OriginalCost))
                    originalCost = prep.OriginalCost.Clone();
                remainingCost = HasAnyPaymentResource(prep.RemainingCost)
                    ? prep.RemainingCost.Clone()
                    : (originalCost != null ? originalCost.Clone() : null);
            }

            // 2. View.Interactions 中开放的支付确认/拒绝请求的 PromptParameters（remainingCost / originalCost / cost）
            if ((remainingCost == null || originalCost == null) && ctx.View.Interactions != null)
            {
                var payReq = ctx.View.Interactions.LastOrDefault(r =>
                    r != null &&
                    string.Equals(r.OwnerEffectId, paymentId, StringComparison.Ordinal) &&
                    (r.Kind == "effect.resource.payment_confirmation" ||
                     r.Kind == "action.decline_effect" ||
                     r.Kind == ResourcePaymentChoiceEffectExecutor.InteractionTypeId));
                if (payReq?.PromptParameters?.Properties != null)
                {
                    if (originalCost == null)
                    {
                        foreach (string key in new[] { "originalCost", "cost" })
                        {
                            var val = payReq.PromptParameters.Properties.FirstOrDefault(p => p.Name == key)?.Value;
                            var parsed = ParseResourceObj(val);
                            if (parsed != null)
                            {
                                originalCost = parsed;
                                break;
                            }
                        }
                    }
                    if (remainingCost == null)
                    {
                        foreach (string key in new[] { "remainingCost", "cost", "originalCost" })
                        {
                            var val = payReq.PromptParameters.Properties.FirstOrDefault(p => p.Name == key)?.Value;
                            var parsed = ParseResourceObj(val);
                            if (parsed != null)
                            {
                                remainingCost = parsed;
                                break;
                            }
                        }
                    }
                }
            }

            // 3. View.Effects 节点参数中的 cost 对象
            if ((remainingCost == null || originalCost == null) && ctx.View.Effects != null)
            {
                var effNode = ctx.View.Effects.FirstOrDefault(e => e != null && string.Equals(e.EffectId, paymentId, StringComparison.Ordinal));
                var costProp = effNode?.NormalizedArguments?.Properties?.FirstOrDefault(p => p.Name == "cost")?.Value;
                var parsed = ParseResourceObj(costProp) ?? ParseResourceObj(effNode?.NormalizedArguments);
                if (originalCost == null) originalCost = parsed?.Clone();
                if (remainingCost == null) remainingCost = parsed;
            }

            if (remainingCost == null) return false;
            int deficit = 0;
            foreach (var rt in PaymentResources.Types)
            {
                int have = ctx.Self?.Resources?.Get(rt) ?? 0;
                deficit += Math.Max(0, remainingCost.Get(rt) - have);
            }
            canPayNow = deficit == 0;
            return true;
        }

        private static void EnumerateFixedResourceAllocations(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            string totalEntry = request.CandidateIds.FirstOrDefault(id => id.StartsWith("total:", StringComparison.Ordinal));
            if (totalEntry == null || !int.TryParse(totalEntry.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int total))
                return;
            var resourceNames = request.CandidateIds.Where(id => !id.StartsWith("total:", StringComparison.Ordinal)).ToList();
            var emitted = new HashSet<string>(StringComparer.Ordinal);

            void TryEmitAllocation(Dictionary<string, int> alloc)
            {
                string encoded = string.Join(",", alloc.Where(kv => kv.Value > 0).Select(kv => kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture)));
                if (string.IsNullOrEmpty(encoded) || !emitted.Add(encoded)) return;
                if (!ResourceAllocationAnswer.TryParse(encoded, resourceNames, total, out _, out _)) return;

                var delta = new AssetDelta();
                foreach (var kv in alloc)
                {
                    if (kv.Value > 0 && Enum.TryParse(kv.Key, out ResourceType rt))
                        delta.AddResource(rt, kv.Value);
                }
                var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = encoded;
                output.Add(new BotCandidate
                {
                    CandidateId = "gain_alloc:" + encoded,
                    Category = "interaction.resource_allocation",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SelfDelta = delta,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }

            foreach (string res in resourceNames)
            {
                TryEmitAllocation(new Dictionary<string, int>(StringComparer.Ordinal) { [res] = total });
            }

            if (total >= 2 && resourceNames.Count >= 2)
            {
                var selfRes = ctx.Self?.Resources;
                if (selfRes != null)
                {
                    var thresholds = new List<(string Name, int Need, double GainPerUnit)>();
                    foreach (string res in resourceNames)
                    {
                        if (!Enum.TryParse(res, out ResourceType rt)) continue;
                        int step = rt == ResourceType.Originium ? 9 : rt == ResourceType.OriginiumShard ? 8 : rt == ResourceType.Iron ? 6 : 0;
                        if (step <= 0) continue;
                        int have = rt == ResourceType.Originium ? selfRes.Originium : rt == ResourceType.OriginiumShard ? selfRes.OriginiumShard : selfRes.Iron;
                        int rem = have % step;
                        int need = rem == 0 ? step : (step - rem);
                        if (need > 0 && need <= total)
                            thresholds.Add((res, need, 1.0 / need));
                    }
                    if (thresholds.Count > 0)
                    {
                        var mix = new Dictionary<string, int>(StringComparer.Ordinal);
                        int left = total;
                        foreach (var th in thresholds.OrderByDescending(x => x.GainPerUnit))
                        {
                            if (left >= th.Need)
                            {
                                mix[th.Name] = (mix.TryGetValue(th.Name, out int prev) ? prev : 0) + th.Need;
                                left -= th.Need;
                            }
                        }
                        if (left > 0)
                        {
                            string bestRes = resourceNames.OrderByDescending(r =>
                            {
                                if (!Enum.TryParse(r, out ResourceType rt)) return 0.0;
                                var d = new AssetDelta();
                                d.AddResource(rt, 1);
                                return ctx.ValueProfile.EvaluateDelta(d, ctx.Round, isExchange: false).TotalValue;
                            }).First();
                            mix[bestRes] = (mix.TryGetValue(bestRes, out int prev) ? prev : 0) + left;
                        }
                        TryEmitAllocation(mix);
                    }
                }

                var topRes = resourceNames.Take(3).ToList();
                int half = total / 2;
                for (int i = 0; i < topRes.Count; i++)
                {
                    for (int j = i + 1; j < topRes.Count; j++)
                    {
                        TryEmitAllocation(new Dictionary<string, int>(StringComparer.Ordinal)
                        {
                            [topRes[i]] = half,
                            [topRes[j]] = total - half
                        });
                    }
                }
            }
        }

        private static void EnumerateResourceSaleCandidates(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            var ids = request.CandidateIds ?? new List<string>();
            var idSet = new HashSet<string>(ids, StringComparer.Ordinal);
            string[] resKeys = { "originium", "originium-shard", "iron", "pure-originium" };
            var maxByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string key in resKeys) maxByKey[key] = 0;

            foreach (string cid in ids)
            {
                var parts = cid.Split('|');
                if (parts.Length == 3 && parts[0] == "sale" && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int amt))
                {
                    if (maxByKey.TryGetValue(parts[1], out int prev) && amt > prev)
                        maxByKey[parts[1]] = amt;
                }
            }

            var emitted = new HashSet<string>(StringComparer.Ordinal);
            void TryEmitSale(int o, int s, int i, int p, string tag)
            {
                var chosen = new List<string>();
                if (o > 0) chosen.Add("sale|originium|" + o.ToString(CultureInfo.InvariantCulture));
                if (s > 0) chosen.Add("sale|originium-shard|" + s.ToString(CultureInfo.InvariantCulture));
                if (i > 0) chosen.Add("sale|iron|" + i.ToString(CultureInfo.InvariantCulture));
                if (p > 0) chosen.Add("sale|pure-originium|" + p.ToString(CultureInfo.InvariantCulture));
                if (chosen.Count == 0)
                {
                    if (!idSet.Contains("sale|originium|0")) return;
                    chosen.Add("sale|originium|0");
                }
                if (chosen.Count < request.MinSelections || chosen.Count > request.MaxSelections) return;
                if (chosen.Any(c => !idSet.Contains(c))) return;

                string key = string.Join(",", chosen);
                if (!emitted.Add(key)) return;

                int revenue = o * ResourceSaleService.OriginiumUnitPrice
                            + s * ResourceSaleService.OriginiumShardUnitPrice
                            + i * ResourceSaleService.IronUnitPrice
                            + p * ResourceSaleService.PureOriginiumUnitPrice;
                var delta = new AssetDelta
                {
                    Originium = -o,
                    OriginiumShard = -s,
                    Iron = -i,
                    PureOriginium = -p,
                    GoldVoucher = revenue
                };

                var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                cmd.OptionIds.AddRange(chosen);
                double saleLiqBonus = 0.0;
                var cons = ctx.StrategicContext?.Consumption;
                var selfResNow = ctx.Self?.Resources;
                var ft = ctx.ValueProfile.Profile?.FormulaTuning;
                int curGold = selfResNow?.GoldVoucher ?? 0;
                if (ctx.Round >= 6 && revenue > 0)
                {
                    bool alreadyActedThisTurn = (ctx.Self?.CompletedMainActionsThisTurn ?? 0) > 0 || (ctx.Self?.ActedMainActionThisTurn ?? false);
                    int remMainTurns = Math.Max(0, (8 - ctx.Round) * 2 + (ctx.View?.Phase == GamePhase.ActionRound1 ? 2 : 1) - (alreadyActedThisTurn ? 1 : 0));
                    int outletCap = cons?.HasGoldToScoreOutlet == true ? Math.Max(6, cons.GoldReserveTarget) : 6;
                    int maxSpendableGold = remMainTurns * 24 + outletCap;
                    int unspendableGold = Math.Max(0, (curGold + revenue) - maxSpendableGold);
                    if (unspendableGold > 0)
                    {
                        int deadRevenue = Math.Min(revenue, unspendableGold);
                        double effGoldPrice = Math.Max(0.0, ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, ctx.Round));
                        // 超出剩余回合最大可消费上限的终局溢出金券实际价值为 0，扣除其虚高账面估值，杜绝 R8 倾销计分矿产换 100+ 废金券
                        saleLiqBonus -= deadRevenue * effGoldPrice * (ft?.SaleDeadGoldMult ?? 1.05);
                    }
                    if (cons != null && cons.ExcessBasicLiquidationPressure > 0.1 && p == 0 && (o + s + i) > 0 && unspendableGold == 0)
                    {
                        if (cons.HasGoldToScoreOutlet && curGold < cons.GoldReserveTarget)
                            saleLiqBonus += cons.ExcessBasicLiquidationPressure * Math.Min(ft?.SaleLiqWithOutletCap ?? 10.0, revenue * (ft?.SaleLiqWithOutletRate ?? 0.28));
                        else if (remMainTurns >= 1 && curGold < 24)
                            saleLiqBonus += cons.ExcessBasicLiquidationPressure * Math.Min(ft?.SaleLiqNoOutletCap ?? 6.0, revenue * (ft?.SaleLiqNoOutletRate ?? 0.16));
                    }
                }
                else if (cons != null && cons.ExcessBasicLiquidationPressure > 0.1 && p == 0 && (o + s + i) > 0 && revenue > 0)
                {
                    if (cons.HasGoldToScoreOutlet && curGold < cons.GoldReserveTarget)
                        saleLiqBonus = cons.ExcessBasicLiquidationPressure * Math.Min(ft?.SaleLiqWithOutletCap ?? 10.0, revenue * (ft?.SaleLiqWithOutletRate ?? 0.28));
                    else if (curGold < 28)
                        saleLiqBonus = cons.ExcessBasicLiquidationPressure * Math.Min(ft?.SaleLiqNoOutletCap ?? 6.0, revenue * (ft?.SaleLiqNoOutletRate ?? 0.16));
                }
                if (cons != null && selfResNow != null && ctx.Round <= 7 && (o + s + i) > 0)
                {
                    int breach = 0;
                    if (o > 0 && cons.ReservedOriginium > 0 && selfResNow.Originium - o < cons.ReservedOriginium)
                        breach += Math.Min(o, cons.ReservedOriginium - (selfResNow.Originium - o));
                    if (s > 0 && cons.ReservedShard > 0 && selfResNow.OriginiumShard - s < cons.ReservedShard)
                        breach += Math.Min(s, cons.ReservedShard - (selfResNow.OriginiumShard - s));
                    if (i > 0 && cons.ReservedIron > 0 && selfResNow.Iron - i < cons.ReservedIron)
                        breach += Math.Min(i, cons.ReservedIron - (selfResNow.Iron - i));
                    if (breach > 0)
                    {
                        double resScale = ctx.ValueProfile.Profile?.StrategicTuning?.ReservationWeightScale ?? 1.0;
                        double breachUnit = ft?.ReservationBreachUnitPenalty ?? 4.5;
                        saleLiqBonus -= breach * breachUnit * resScale;
                    }
                }
                output.Add(new BotCandidate
                {
                    CandidateId = "sell:" + tag,
                    Category = "interaction.resource_sell",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    OptionIds = chosen,
                    MinSelections = request.MinSelections,
                    MaxSelections = request.MaxSelections,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "resource_sell",
                        SelfDelta = delta,
                        MechanismScoreBonus = saleLiqBonus,
                        IsExchange = true,
                        IsDeclineOrEnd = (o == 0 && s == 0 && i == 0 && p == 0),
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }

            int maxO = maxByKey["originium"];
            int maxS = maxByKey["originium-shard"];
            int maxI = maxByKey["iron"];
            int maxP = maxByKey["pure-originium"];

            TryEmitSale(0, 0, 0, 0, "none");
            foreach (int v in new[] { 1, maxO % 9, maxO / 2, maxO })
                if (v > 0 && v <= maxO) TryEmitSale(v, 0, 0, 0, "o_" + v);
            foreach (int v in new[] { 1, maxS % 8, maxS / 2, maxS })
                if (v > 0 && v <= maxS) TryEmitSale(0, v, 0, 0, "s_" + v);
            foreach (int v in new[] { 1, maxI % 6, maxI / 2, maxI })
                if (v > 0 && v <= maxI) TryEmitSale(0, 0, v, 0, "i_" + v);
            if (maxP > 0) TryEmitSale(0, 0, 0, 1, "p_1");

            int remO = maxO % 9, remS = maxS % 8, remI = maxI % 6;
            if (remO + remS + remI > 0) TryEmitSale(remO, remS, remI, 0, "remainders");

            int surO = Math.Max(0, maxO - 2), surS = Math.Max(0, maxS - 2), surI = Math.Max(0, maxI - 2);
            if (surO + surS + surI > 0) TryEmitSale(surO, surS, surI, 0, "surplus_keep2");

            if (maxO + maxS + maxI > 0) TryEmitSale(maxO, maxS, maxI, 0, "all_basic");
        }

        private static void EnumerateImmediateMainActionEntryCandidates(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            int playerId = ctx.PlayerId;
            var cancelled = new HashSet<string>(StringComparer.Ordinal);
            var cancelledProp = request.PromptParameters?.Properties
                ?.FirstOrDefault(p => p.Name == "recentCancelledActionTypes")?.Value;
            if (cancelledProp?.Kind == NormalizedValueKind.Array && cancelledProp.Items != null)
            {
                foreach (var item in cancelledProp.Items)
                {
                    if (item?.Kind == NormalizedValueKind.String && !string.IsNullOrEmpty(item.StringValue))
                        cancelled.Add(item.StringValue);
                }
            }

            ctx.EnsureDynamicPricingBound();
            var self = ctx.Self;
            int supply = self?.InfluenceSupply ?? 0;
            int totalResources = self?.Resources == null
                ? 0
                : PaymentResources.Types.Sum(rt => self.Resources.Get(rt));

            // 若外部仅注入未叠加路线姿态的基础 ValueProfileService，同步补齐 RedZone/Camp 路线叠加，确保 R1–R3 红区咽喉格路径亏动惩罚必生效
            ValueProfileService effVp = ctx.ValueProfile;
            if (effVp?.Profile != null &&
                ctx.StrategicContext != null &&
                ctx.StrategicContext.RouteStance != StrategicRouteStance.Undecided &&
                ctx.StrategicContext.RouteStance == StrategicRouteStance.RedZone &&
                effVp.Profile.RedZoneApproachPotential <= 0.0)
            {
                string envKey = ValueProfileFactory.ResolveRuleEnvironmentKey(ctx.View);
                string entId = string.Equals(envKey, "entrepreneur", StringComparison.OrdinalIgnoreCase)
                    ? ValueProfileFactory.ResolveEntrepreneurId(ctx.View, playerId, ctx.StrategicContext)
                    : string.Empty;
                var composed = ValueProfileFactory.ComposeEffectiveProfile(
                    effVp.Profile,
                    envKey,
                    entId,
                    useRouteOverlay: true,
                    useCampOverlay: false,
                    primaryEnterpriseId: ctx.StrategicContext.EnterpriseFocus?.PrimaryEnterpriseDefId ?? string.Empty,
                    secondaryEnterpriseId: ctx.StrategicContext.EnterpriseFocus?.SecondaryEnterpriseDefId ?? string.Empty,
                    primaryCityStyleId: ctx.StrategicContext.PrimaryStyleDirection?.CityStyleId ?? string.Empty);
                effVp = DynamicMarginalPricingService.BindObservation(new ValueProfileService(composed), ctx.Observation, ctx.StrategicContext, ctx.MapQuery);
            }

            double overflowVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(ctx.StrategicContext, effVp);
            double lostVal = EffectSpecValuationAnalyzer.ResolveLostActionValue(ctx.StrategicContext, effVp);
            var spatial = ctx.MapQuery != null ? new SpatialValuationService(ctx.MapQuery) : null;
            var ft = effVp?.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            int estRemainingBuildOpps = TacticalDecisionService.EstimateRemainingBuildOpportunities(ctx.Observation);
            string preferredStyle = ctx.StrategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty;
            var boardPlan = ctx.StrategicContext?.StyleBoardPlan;

            GameState clientState = null;
            try { clientState = ctx.ClientState; }
            catch { clientState = null; }
            bool hasBoardFacts = clientState != null && ctx.MapQuery?.Map != null && self != null && effVp != null;

            double EvaluateSubCandidateGross(BotCandidate sub)
            {
                var s = sub?.EffectSummary ?? new CandidateEffectSummary();
                var core = EffectSpecValuationAnalyzer.EvaluateSummaryCore(
                    s,
                    effVp,
                    ctx.View,
                    playerId,
                    ctx.Round,
                    overflowActionValue: overflowVal,
                    useEndgameRounding: false,
                    useConversionCurve: true,
                    lostActionValue: lostVal);
                double score = core.TotalValue;
                if (spatial != null && ctx.Observation != null)
                {
                    score += spatial.EvaluateCandidateSpatialDelta(ctx.Observation, sub, effVp, ctx.StrategicContext);
                }

                if (sub.Category == "build_facility")
                {
                    if (!s.IsOverlayBuild)
                        score += effVp.Profile.BuildFacilityBoardProgressBonus;
                    if (!string.IsNullOrEmpty(s.FacilityDefinitionId) && ctx.StyleEvaluator != null)
                    {
                        var styleRes = s.CityBoardSlotIndex >= 0
                            ? ctx.StyleEvaluator.EvaluatePlacement(ctx.View, playerId, s.FacilityDefinitionId, s.CityBoardSlotIndex, preferredStyle, ctx.PublicDefinitions, boardPlan, ft)
                            : s.CityBoardSlotIndex == -2
                                ? ctx.StyleEvaluator.EvaluateBestSlotForFacility(ctx.View, playerId, s.FacilityDefinitionId, preferredStyle, ctx.PublicDefinitions, boardPlan, ft)
                                : null;
                        if (styleRes != null)
                        {
                            int buildsAfterThis = Math.Max(0, estRemainingBuildOpps - 1);
                            if (styleRes.ImmediateDeclarationReady || buildsAfterThis > 0)
                            {
                                double styleScale = styleRes.ImmediateDeclarationReady ? 1.0 : effVp.Profile.CityStyleGapScale;
                                score += styleRes.BonusScore * styleScale;
                            }
                        }
                    }
                }
                else if (sub.Category == "move_city")
                {
                    double moveEffRatio = effVp.GetEffectConversionRatio("city.move", ctx.Round);
                    if (Math.Abs(moveEffRatio) > 1e-6)
                        score += effVp.GetEffectReferenceValue("city.move") * moveEffRatio;
                }
                else if ((sub.Category == "ability_action" || sub.Category == "use_special_action") &&
                         s.ConsumesMainAction &&
                         Math.Abs(effVp.Profile.SpecialActionScale - 1.0) > 1e-6)
                {
                    double scale = effVp.Profile.SpecialActionScale;
                    bool hasEmb = s.SelfDelta != null && s.SelfDelta.MainActionCount > 0 &&
                                  (s.IncludesWholeActionBudget || s.ExtraActionCount <= 0 || s.SelfDelta.MainActionCount > s.ExtraActionCount);
                    if (hasEmb)
                    {
                        double emb = effVp.GetEffectValue("action.main", ctx.Round);
                        double nonConv = core.TotalValue - core.ConversionDelta;
                        score += (emb + (nonConv - emb) * scale + core.ConversionDelta * scale) - core.TotalValue;
                    }
                    else
                    {
                        score += core.TotalValue * (scale - 1.0);
                    }
                }
                return score;
            }

            const double UnplayableEntryScore = -25.0;
            var cachedBasicGross = new Dictionary<string, double>(StringComparer.Ordinal);

            double EvaluateBasicActionTypeGross(string actType)
            {
                if (cachedBasicGross.TryGetValue(actType, out double cached))
                    return cached;

                var cands = new List<BotCandidate>();
                switch (actType)
                {
                    case "build":
                        BotActionRoundCandidateBuilder.EnumerateBuildFacilityCandidates(ctx, clientState, cands);
                        break;
                    case "move_city":
                        BotRouteCandidateBuilder.EnumerateMoveCityCandidates(ctx, clientState, cands, ignoreMovedThisRound: true);
                        break;
                    case "explore":
                        BotRouteCandidateBuilder.EnumerateExploreCandidates(ctx, clientState, cands, ignoreMainActionBudget: true);
                        break;
                    case "deploy":
                        BotActionRoundCandidateBuilder.EnumerateDeployInfluenceCandidates(ctx, clientState, cands);
                        break;
                    case "dispatch":
                        BotActionRoundCandidateBuilder.EnumerateDispatchInfluenceCandidates(ctx, clientState, cands);
                        break;
                }

                double best = UnplayableEntryScore;
                for (int i = 0; i < cands.Count; i++)
                {
                    double v = EvaluateSubCandidateGross(cands[i]);
                    if (v > best) best = v;
                }

                cachedBasicGross[actType] = best;
                return best;
            }

            double EvaluateActionTypeGross(string actionType)
            {
                if (!hasBoardFacts)
                {
                    switch (actionType)
                    {
                        case "build": return totalResources >= 2 ? 14.0 : 4.0;
                        case "deploy": return supply > 0 ? 12.0 : 1.0;
                        case "explore": return 10.0;
                        case "special": return 9.0;
                        case "move_city": return totalResources >= 1 ? 7.0 : 2.0;
                        case "dispatch": return 5.0;
                        default: return 3.0;
                    }
                }

                if (actionType != "special")
                    return EvaluateBasicActionTypeGross(actionType);

                double bestSpecial = UnplayableEntryScore;
                var preview = ctx.PreviewStateOrNull;
                IReadOnlyList<AbilityActionOption> specialOptions = null;
                if (ctx.EffectRegistry != null && preview != null && ctx.EffectRegistry.HasAbilityCatalog)
                {
                    try
                    {
                        specialOptions = ctx.EffectRegistry.QuerySpecialActionSources(preview, playerId, true)
                            .Where(o => o != null && o.Enabled)
                            .ToList();
                    }
                    catch { specialOptions = null; }
                }
                if (specialOptions == null)
                {
                    specialOptions = ctx.Observation?.AbilityActions?
                        .Where(o => o != null && string.Equals(o.EntryKind, "special", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                if (specialOptions != null && specialOptions.Count > 0)
                {
                    string ownerEffectId = request.OwnerEffectId ?? string.Empty;
                    string ownerSourceId = !string.IsNullOrEmpty(ownerEffectId)
                        ? (preview?.EffectRuntime?.EffectNodes?.FirstOrDefault(e => e != null && string.Equals(e.EffectId, ownerEffectId, StringComparison.Ordinal))?.SourceId ?? string.Empty)
                        : string.Empty;
                    var spCands = new List<BotCandidate>();
                    BotActionRoundCandidateBuilder.EnumerateAbilityActionCandidates(ctx, quickOnly: false, spCands, abilityOptionsOverride: specialOptions);
                    for (int i = 0; i < spCands.Count; i++)
                    {
                        var sp = spCands[i];
                        var sum = sp?.EffectSummary;
                        if (sum == null || !sum.ConsumesMainAction) continue;
                        if (!string.IsNullOrEmpty(ownerSourceId) &&
                            (string.Equals(sp.SourceId, ownerSourceId, StringComparison.Ordinal) ||
                             sp.CandidateId.EndsWith(ownerSourceId, StringComparison.Ordinal)))
                        {
                            continue;
                        }
                        double v = EvaluateSubCandidateGross(sp);
                        bool hasEmb = sum.SelfDelta != null && sum.SelfDelta.MainActionCount > 0 &&
                                      (sum.IncludesWholeActionBudget || sum.ExtraActionCount <= 0 || sum.SelfDelta.MainActionCount > sum.ExtraActionCount);
                        if (hasEmb)
                        {
                            double bestBasic = UnplayableEntryScore;
                            var allowedTypes = (sum.AllowedWrappedMainActions != null && sum.AllowedWrappedMainActions.Count > 0)
                                ? sum.AllowedWrappedMainActions
                                : (IReadOnlyList<string>)new[] { "build", "explore", "move_city", "deploy", "dispatch" };
                            for (int ai = 0; ai < allowedTypes.Count; ai++)
                            {
                                string at = (allowedTypes[ai] ?? string.Empty).Trim().ToLowerInvariant();
                                if (at.Length == 0 || at == "special") continue;
                                double bv = EvaluateBasicActionTypeGross(at);
                                if (bv > bestBasic) bestBasic = bv;
                            }
                            if (bestBasic > UnplayableEntryScore)
                            {
                                v += (bestBasic - effVp.GetEffectValue("action.main", ctx.Round));
                            }
                        }
                        if (v > bestSpecial) bestSpecial = v;
                    }
                }
                return bestSpecial;
            }

            foreach (string actionType in request.CandidateIds)
            {
                if (string.IsNullOrEmpty(actionType) || cancelled.Contains(actionType)) continue;
                var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, playerId);
                cmd.OptionIds.Add(actionType);
                double bonus = EvaluateActionTypeGross(actionType.Trim().ToLowerInvariant());
                output.Add(new BotCandidate
                {
                    CandidateId = "immediate_main_action:" + actionType,
                    Category = "main_action.immediate_entry",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    TargetId = actionType,
                    OptionIds = new List<string> { actionType },
                    MinSelections = 1,
                    MaxSelections = 1,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "main_action.immediate_entry",
                        SourceDefinitionId = actionType,
                        IsOptional = request.AllowDecline,
                        MechanismScoreBonus = bonus,
                        CoverageLevel = hasBoardFacts ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial
                    }
                });
            }

            if (request.AllowDecline)
            {
                CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
            }
        }

        private static void EnumerateNormalEffectBuildCandidates(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            string promptExpectedZone = request.PromptParameters?.Properties
                ?.FirstOrDefault(p => p.Name == "expectedSourceZoneId")?.Value?.StringValue ?? string.Empty;
            bool hasPaymentSub = ctx.CapabilityInspector.HasActivePaymentSubstitution(view, playerId);

            var builtUniqueGroups = new HashSet<string>(StringComparer.Ordinal);
            var occupiedSlots = new HashSet<int>();
            if (view?.Map?.Facilities != null)
            {
                foreach (var bf in view.Map.Facilities)
                {
                    if (bf == null || bf.PlayerId != playerId) continue;
                    if (bf.CityBoardSlotIndex >= 0) occupiedSlots.Add(bf.CityBoardSlotIndex);
                    if (!string.IsNullOrEmpty(bf.FacilityCardId) &&
                        OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, bf.FacilityCardId, out var builtDef, ctx.PublicDefinitions) &&
                        builtDef != null && builtDef.Unique)
                    {
                        builtUniqueGroups.Add(string.IsNullOrEmpty(builtDef.UniqueGroupId) ? builtDef.FacilityId : builtDef.UniqueGroupId);
                    }
                }
            }
            bool boardFull = occupiedSlots.Count >= BuildFacilityService.CityBoardSlotCount;
            bool hasFormalSlotQueries = ctx.EffectRegistry?.FacilityBuildQueries != null && ctx.PreviewStateOrNull != null;
            string requestedPaymentMode = ResolveRequestedBuildPaymentMode(view, request);
            bool allowResMode = string.Equals(requestedPaymentMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(requestedPaymentMode, "resources", StringComparison.OrdinalIgnoreCase);
            bool allowGoldMode = string.Equals(requestedPaymentMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(requestedPaymentMode, "gold", StringComparison.OrdinalIgnoreCase);

            int addedPayable = 0;
            foreach (string cid in request.CandidateIds)
            {
                if (string.IsNullOrEmpty(cid) || cid == "choice.skip" || cid == "decline") continue;
                var item = view?.ItemZones?.Items?.FirstOrDefault(i => i != null && string.Equals(i.ItemId, cid, StringComparison.Ordinal));
                string sourceZoneId = !string.IsNullOrEmpty(promptExpectedZone) ? promptExpectedZone : (item?.ZoneId ?? string.Empty);
                if (string.IsNullOrEmpty(sourceZoneId)) continue;

                string defId = !string.IsNullOrEmpty(item?.DefinitionId) ? item.DefinitionId : CandidateEvaluationContext.ResolveCandidateDefinitionId(view, request, cid);
                FacilityCardDefinition facDef = null;
                if (!string.IsNullOrEmpty(defId))
                    OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, defId, out facDef, ctx.PublicDefinitions);
                if (facDef != null && facDef.Unique && builtUniqueGroups.Contains(string.IsNullOrEmpty(facDef.UniqueGroupId) ? facDef.FacilityId : facDef.UniqueGroupId))
                    continue;

                bool overlayOnlyForCid = false;
                int overlayRemoveOwnCount = 0;
                if (hasFormalSlotQueries)
                {
                    try
                    {
                        var resolvedSlots = ctx.EffectRegistry.FacilityBuildQueries.ResolveSlots(
                            ctx.PreviewStateOrNull, playerId, cid, request.OwnerEffectId ?? string.Empty);
                        if (resolvedSlots == null || resolvedSlots.Count == 0) continue;
                        if (resolvedSlots.All(s => s.IsOverlay))
                        {
                            overlayOnlyForCid = true;
                            overlayRemoveOwnCount = ComputeMinimumOverlayOwnRemovalCount(ctx, resolvedSlots);
                        }
                    }
                    catch
                    {
                        if (boardFull) continue;
                    }
                }
                else if (boardFull)
                {
                    continue;
                }

                var resCostDelta = facDef != null
                    ? ComputeEffectiveFacilityResourceCost(ctx, request, facDef, ctx.ValueProfile)
                    : new AssetDelta();
                var goldCostDelta = new AssetDelta { GoldVoucher = -(facDef?.GoldVoucherCost ?? 0) };
                bool canPayRes = allowResMode && facDef != null && EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, resCostDelta);
                bool canPayGold = allowGoldMode && facDef != null && facDef.GoldVoucherCost >= 0 && EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, goldCostDelta);

                var modesToEmit = new List<(string Mode, AssetDelta CostDelta)>();
                if (canPayRes) modesToEmit.Add(("resources", resCostDelta));
                if (canPayGold) modesToEmit.Add(("gold", goldCostDelta));
                if (modesToEmit.Count == 0 && hasPaymentSub && facDef != null)
                {
                    if (allowResMode) modesToEmit.Add(("resources", resCostDelta));
                    else if (allowGoldMode) modesToEmit.Add(("gold", goldCostDelta));
                }

                foreach (var (mode, costDelta) in modesToEmit)
                {
                    var cmd = new GameCommand
                    {
                        PlayerId = playerId,
                        Kind = GameCommandKind.PreparePaymentDraft,
                        TargetId = cid
                    };
                    cmd.Parameters["operation"] = "prepare_effect_build";
                    cmd.Parameters["selectionOwnerEffectId"] = request.OwnerEffectId;
                    cmd.Parameters["selectionInteractionId"] = request.InteractionId;
                    cmd.Parameters["selectionCandidateSetId"] = request.CandidateSetId ?? string.Empty;
                    cmd.Parameters["selectionCandidateSetVersion"] = Math.Max(1, request.CandidateSetVersion).ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters["expectedRevision"] = request.StateRevision.ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters["paymentMode"] = mode;
                    cmd.Parameters["expectedSourceZoneId"] = sourceZoneId;

                    var summary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SourceDefinitionId = defId ?? string.Empty,
                        IsOverlayBuild = overlayOnlyForCid,
                        CoverageLevel = ValuationCoverageLevel.Partial
                    };
                    if (facDef != null)
                    {
                        summary.FacilityDefinitionId = facDef.FacilityId;
                        summary.CityBoardSlotIndex = -2;
                        summary.SelfDelta = new AssetDelta
                        {
                            Score = facDef.Score,
                            RemoveOwnInfluenceCount = overlayRemoveOwnCount
                        };
                        if (facDef.OnBuiltReward != null)
                        {
                            foreach (var kv in facDef.OnBuiltReward.Enumerate())
                                summary.SelfDelta.AddResource(kv.Key, kv.Value);
                        }
                        EffectSpecValuationAnalyzer.AddAssetDelta(summary.SelfDelta, costDelta);
                        ApplyBlueprintAndFacilityEntryBonus(ctx, request, facDef, summary, cid, string.Equals(mode, "gold", StringComparison.OrdinalIgnoreCase));
                    }

                    var candidate = new BotCandidate
                    {
                        CandidateId = $"effect_build:{cid}:{mode}",
                        Category = "interaction." + request.Kind,
                        CommandKind = GameCommandKind.PreparePaymentDraft,
                        Command = cmd,
                        TargetId = cid,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        SourceId = defId ?? string.Empty,
                        OptionIds = new List<string> { cid },
                        KnownCost = CandidateEvaluationContext.NegateDelta(costDelta),
                        EffectSummary = summary
                    };

                    if (canPayRes || canPayGold || hasPaymentSub)
                    {
                        output.Add(candidate);
                        addedPayable++;
                    }
                }
            }

            if (request.AllowDecline)
                CandidateEvaluationContext.AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
            else if (addedPayable == 0)
                throw new InvalidOperationException($"强制建设交互 '{request.InteractionId}' ({request.Kind}) 无任何可支付候选，禁止盲塞不可付兜底项。");
        }

        private static string ResolveRequestedBuildPaymentMode(GameStateView view, InteractionView request)
        {
            string pMode = request?.PromptParameters?.Properties?.FirstOrDefault(p => p.Name == "paymentMode")?.Value?.StringValue;
            if (!string.IsNullOrEmpty(pMode)) return pMode;

            if (!string.IsNullOrEmpty(request?.OwnerEffectId) && view?.Effects != null)
            {
                var ownerNode = view.Effects.FirstOrDefault(n => n != null && n.EffectId == request.OwnerEffectId);
                string nMode = ownerNode?.NormalizedArguments?.Properties?.FirstOrDefault(p => p.Name == "paymentMode")?.Value?.StringValue;
                if (!string.IsNullOrEmpty(nMode)) return nMode;
            }
            return "auto";
        }

        private static int ComputeMinimumOverlayOwnRemovalCount(
            CandidateEvaluationContext ctx,
            IReadOnlyList<FacilityBuildSlotCandidate> resolvedSlots)
        {
            if (resolvedSlots == null || resolvedSlots.Count == 0) return 0;
            int minReq = int.MaxValue;
            foreach (var slot in resolvedSlots)
            {
                if (slot == null || !slot.IsOverlay || slot.RemovalPrecondition == null) continue;
                string filter = slot.RemovalPrecondition.Properties?.FirstOrDefault(p => p.Name == "ownerFilter")?.Value?.StringValue ?? "self";
                int req = checked((int)(slot.RemovalPrecondition.Properties?.FirstOrDefault(p => p.Name == "requiredCount")?.Value?.IntegerValue ?? 1));
                if (string.Equals(filter, "self", StringComparison.OrdinalIgnoreCase))
                {
                    if (req < minReq) minReq = req;
                }
                else if (string.Equals(filter, "any", StringComparison.OrdinalIgnoreCase))
                {
                    int oppCnt = ctx.View?.Map?.Influences?.Count(i => i != null && i.PlayerId > 0 && i.PlayerId != ctx.PlayerId) ?? 0;
                    int ownReq = oppCnt >= req ? 0 : (req - oppCnt);
                    if (ownReq < minReq) minReq = ownReq;
                }
                else
                {
                    if (0 < minReq) minReq = 0;
                }
            }
            return minReq == int.MaxValue ? 0 : Math.Max(0, minReq);
        }

        private static AssetDelta ComputeEffectiveFacilityResourceCost(
            CandidateEvaluationContext ctx,
            InteractionView request,
            FacilityCardDefinition facDef,
            ValueProfileService vp)
        {
            var delta = new AssetDelta();
            if (facDef == null) return delta;

            ResourceSet baseCost = null;
            var preview = ctx.PreviewStateOrNull;
            var previewPlayer = preview?.FindPlayer(ctx.PlayerId);
            if (preview != null && previewPlayer != null)
            {
                try
                {
                    baseCost = new FacilityBuildCostService().GetEffectiveResourceCost(preview, previewPlayer, facDef);
                }
                catch
                {
                    baseCost = null;
                }
            }
            baseCost ??= facDef.ResourceCost;

            int ori = baseCost?.Get(ResourceType.Originium) ?? 0;
            int shard = baseCost?.Get(ResourceType.OriginiumShard) ?? 0;
            int iron = baseCost?.Get(ResourceType.Iron) ?? 0;
            int pure = baseCost?.Get(ResourceType.PureOriginium) ?? 0;
            int gold = baseCost?.Get(ResourceType.GoldVoucher) ?? 0;

            int genericDiscount = 0;
            void ApplyDiscountVal(NormalizedValue val)
            {
                if (val == null) return;
                if (val.Kind == NormalizedValueKind.Integer)
                {
                    genericDiscount += Math.Max(0, checked((int)val.IntegerValue));
                }
                else if (val.Kind == NormalizedValueKind.Object && val.Properties != null)
                {
                    foreach (var p in val.Properties)
                    {
                        if (p.Value?.Kind != NormalizedValueKind.Integer) continue;
                        int amt = Math.Max(0, checked((int)p.Value.IntegerValue));
                        if (Enum.TryParse<ResourceType>(p.Name, true, out var rt))
                        {
                            switch (rt)
                            {
                                case ResourceType.Originium: ori = Math.Max(0, ori - amt); break;
                                case ResourceType.OriginiumShard: shard = Math.Max(0, shard - amt); break;
                                case ResourceType.Iron: iron = Math.Max(0, iron - amt); break;
                                case ResourceType.PureOriginium: pure = Math.Max(0, pure - amt); break;
                                case ResourceType.GoldVoucher: gold = Math.Max(0, gold - amt); break;
                            }
                        }
                    }
                }
            }

            if (request?.PromptParameters?.Properties != null)
            {
                var pDisc = request.PromptParameters.Properties.FirstOrDefault(p => p.Name == "resourceDiscount")?.Value;
                ApplyDiscountVal(pDisc);
            }
            if (!string.IsNullOrEmpty(request?.OwnerEffectId) && ctx.View?.Effects != null)
            {
                var ownerNode = ctx.View.Effects.FirstOrDefault(n => n != null && n.EffectId == request.OwnerEffectId);
                var nDisc = ownerNode?.NormalizedArguments?.Properties?.FirstOrDefault(p => p.Name == "resourceDiscount")?.Value;
                if (nDisc != null && (request?.PromptParameters?.Properties?.Any(p => p.Name == "resourceDiscount") != true))
                    ApplyDiscountVal(nDisc);
            }

            if (genericDiscount > 0)
            {
                var inv = ctx.Self?.Resources;
                int dIronDeficit = Math.Min(genericDiscount, Math.Max(0, iron - (inv?.Iron ?? 0)));
                iron -= dIronDeficit;
                genericDiscount -= dIronDeficit;

                int dShardDeficit = Math.Min(genericDiscount, Math.Max(0, shard - (inv?.OriginiumShard ?? 0)));
                shard -= dShardDeficit;
                genericDiscount -= dShardDeficit;

                int dOriDeficit = Math.Min(genericDiscount, Math.Max(0, ori - (inv?.Originium ?? 0)));
                ori -= dOriDeficit;
                genericDiscount -= dOriDeficit;

                if (genericDiscount > 0)
                {
                    int dIron = Math.Min(genericDiscount, iron);
                    iron -= dIron;
                    genericDiscount -= dIron;
                }
                if (genericDiscount > 0)
                {
                    int dShard = Math.Min(genericDiscount, shard);
                    shard -= dShard;
                    genericDiscount -= dShard;
                }
                if (genericDiscount > 0)
                {
                    int dOri = Math.Min(genericDiscount, ori);
                    ori -= dOri;
                    genericDiscount -= dOri;
                }
            }

            delta.Originium = -ori;
            delta.OriginiumShard = -shard;
            delta.Iron = -iron;
            delta.PureOriginium = -pure;
            delta.GoldVoucher = -gold;
            return delta;
        }

        private static double EvaluateDepartmentCandidateScore(
            CandidateEvaluationContext ctx,
            string deptDefId,
            string deptItemId,
            CandidateEffectSummary summary,
            bool isImmediateSwitch = false)
        {
            if (ctx.EffectRegistry == null || ctx.PreviewStateOrNull == null)
                return 0.0;

            var preview = ctx.PreviewStateOrNull;
            var deptDef = ctx.EffectRegistry.EnterpriseDefinitions?.FindDepartment(deptDefId);
            if (deptDef?.Rewards != null && deptDef.Rewards.Count > 0)
            {
                int curLevel = 0;
                string parentEntItemId = string.Empty;
                foreach (var st in ctx.GetPlayerEnterpriseStates())
                {
                    var ed = ctx.EffectRegistry.EnterpriseDefinitions?.FindEnterprise(st.DefId);
                    if (ed != null && string.Equals(ed.RuntimeId, deptDef.EnterpriseRuntimeId, StringComparison.Ordinal))
                    {
                        curLevel = Math.Max(0, st.Level);
                        parentEntItemId = st.ItemId ?? string.Empty;
                        break;
                    }
                }

                double overflowVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(ctx.StrategicContext, ctx.ValueProfile);
                double lostVal = EffectSpecValuationAnalyzer.ResolveLostActionValue(ctx.StrategicContext, ctx.ValueProfile);
                var ftDept = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                var consDept = ctx.StrategicContext?.Consumption;
                double totalRewardScore = 0.0;
                int futureBaseLv = Math.Max(1, curLevel);

                foreach (var rew in deptDef.Rewards)
                {
                    if (rew == null || string.IsNullOrEmpty(rew.AbilityId)) continue;

                    // 1) 实战切换科室（enterprise.department）且当前等级 >= 2：rew.Level == curLevel 会立即按到达规则发放并执行！
                    if (isImmediateSwitch && curLevel >= 2 && rew.Level == curLevel)
                    {
                        if (EffectSpecValuationAnalyzer.TryPreviewCachedDepartmentOrSwitchSpecs(ctx.EffectRegistry, preview, ctx.PlayerId, parentEntItemId, rew.AbilityId, out var immSpecs) &&
                            immSpecs != null && immSpecs.Count > 0)
                        {
                            var immSum = ctx.SpecAnalyzer.AnalyzeSpecs(
                                immSpecs, ctx.View, ctx.PlayerId, ctx.Round, ctx.ValueProfile,
                                cacheKey: "dept_imm:" + rew.AbilityId + ":" + ctx.Round,
                                sourceCategory: "enterprise.department",
                                sourceDefinitionId: rew.AbilityId,
                                effectRegistry: ctx.EffectRegistry,
                                previewState: preview,
                                ignoreCurrentAffordability: false,
                                preserveDirectConditionNetValue: false,
                                overflowActionValue: overflowVal);
                            if (immSum != null && immSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                            {
                                int selfScore = ctx.Self?.Score ?? 0;
                                bool canPayImm = immSum.MechanismScoreBonus > -30.0 &&
                                                 EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, immSum.SelfDelta, selfScore);
                                if (canPayImm)
                                {
                                    double immVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                                        immSum, ctx.ValueProfile, ctx.View, ctx.PlayerId, ctx.Round, overflowVal, lostVal);
                                    if (consDept != null && consDept.ScoreConversionBoost > 0.0 &&
                                        (immSum.SelfDelta.Score > 0 || immSum.SelfDelta.PureOriginium > 0) &&
                                        (immSum.SelfDelta.GoldVoucher < 0 || immSum.SelfDelta.Originium < 0 || immSum.SelfDelta.Iron < 0 || immSum.SelfDelta.OriginiumShard < 0))
                                    {
                                        immVal += consDept.ScoreConversionBoost;
                                    }
                                    totalRewardScore += immVal;
                                }
                            }
                        }
                        continue;
                    }

                    // 已严格越过的低等级奖励不会在切换或后续升级中触发
                    if (rew.Level <= curLevel)
                    {
                        continue;
                    }

                    int dist = rew.Level - futureBaseLv;
                    int estRound = Math.Min(8, ctx.Round + Math.Max(0, dist - 1));
                    if (EffectSpecValuationAnalyzer.TryPreviewCachedDepartmentOrSwitchSpecs(ctx.EffectRegistry, preview, ctx.PlayerId, parentEntItemId, rew.AbilityId, out var rSpecs) &&
                        rSpecs != null && rSpecs.Count > 0)
                    {
                        var rSum = ctx.SpecAnalyzer.AnalyzeSpecs(
                            rSpecs, ctx.View, ctx.PlayerId, estRound, ctx.ValueProfile,
                            cacheKey: "dept_rew:" + rew.AbilityId + ":" + estRound,
                            sourceCategory: "enterprise.department",
                            sourceDefinitionId: rew.AbilityId,
                            effectRegistry: ctx.EffectRegistry,
                            previewState: preview,
                            ignoreCurrentAffordability: true,
                            preserveDirectConditionNetValue: true,
                            overflowActionValue: overflowVal);
                        if (rSum != null && rSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            double rv = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                                rSum, ctx.ValueProfile, ctx.View, ctx.PlayerId, estRound, overflowVal, lostVal);
                            double w = dist == 1 ? 1.00 : dist == 2 ? ftDept.RhineDeptRank2Discount : dist == 3 ? ftDept.RhineDeptRank3Discount : 0.30;
                            if (isImmediateSwitch && curLevel >= 2)
                            {
                                // 实战切换以当级立即奖励为主导，后续等级可能再次切换，未来项温和折算作为同级择优与路线衔接依据
                                w *= 0.35;
                            }
                            totalRewardScore += Math.Max(0.0, rv) * w;
                        }
                    }
                }
                return totalRewardScore;
            }

            var decls = ctx.EffectRegistry.GetAbilityDeclarationsForDefinition(deptDefId);
            if (decls == null || decls.Count == 0)
                return 0.0;

            var allSpecs = new List<EffectSpec>();
            foreach (var d in decls)
            {
                if (d == null) continue;
                if (!string.IsNullOrEmpty(d.HandlerRef) &&
                    ctx.EffectRegistry.TryPreviewAbilitySourceHandlerSpecs(preview, d.AbilityId, ctx.PlayerId, deptItemId ?? string.Empty, d.ActiveFaceId, out var hs) &&
                    hs != null)
                {
                    allSpecs.AddRange(hs);
                }
                if (d.Actions != null)
                {
                    foreach (var act in d.Actions)
                    {
                        if (act == null) continue;
                        var sref = new AbilitySourceRef
                        {
                            AbilityId = d.AbilityId,
                            DefinitionId = d.DefinitionId,
                            ItemId = deptItemId ?? string.Empty,
                            AuthorizedPlayerId = ctx.PlayerId
                        };
                        if (ctx.EffectRegistry.TryPreviewAbilityActionSpecs(preview, sref, act.ActionId, null, out var c, out var b, out var a))
                        {
                            if (c != null) allSpecs.AddRange(c);
                            if (b != null) allSpecs.AddRange(b);
                            if (a != null) allSpecs.AddRange(a);
                        }
                    }
                }
            }

            if (allSpecs.Count > 0)
            {
                var deptSum = ctx.SpecAnalyzer.AnalyzeSpecs(allSpecs, ctx.View, ctx.PlayerId, ctx.Round, ctx.ValueProfile,
                    cacheKey: "dept:" + deptDefId, sourceCategory: "enterprise.department", sourceDefinitionId: deptDefId,
                    effectRegistry: ctx.EffectRegistry, previewState: preview);
                EffectSpecValuationAnalyzer.MergeSummary(summary, deptSum);
                return EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(deptSum, ctx.ValueProfile, ctx.View, ctx.PlayerId, ctx.Round);
            }
            return 0.0;
        }

        private static double EvaluateCharacterCardDestinationScore(GameStateView view, string cid)
        {
            string zoneToken = cid ?? string.Empty;
            var zone = view?.ItemZones?.Zones?.FirstOrDefault(z => z?.Zone != null && string.Equals(z.Zone.ZoneId, cid, StringComparison.Ordinal))?.Zone;
            string loc = zone?.LocalZoneId ?? string.Empty;
            string tpl = zone?.TemplateId ?? string.Empty;
            if (string.Equals(tpl, "core.zone.character_hand", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "hand", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "character_hand", StringComparison.OrdinalIgnoreCase) ||
                zoneToken.IndexOf("hand", StringComparison.OrdinalIgnoreCase) >= 0) return 8.0;
            if (string.Equals(tpl, "core.zone.character_persistent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "persistent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "character_persistent", StringComparison.OrdinalIgnoreCase) ||
                zoneToken.IndexOf("persistent", StringComparison.OrdinalIgnoreCase) >= 0) return 6.0;
            if (string.Equals(tpl, "core.zone.character_discard", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "discard", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "character_discard", StringComparison.OrdinalIgnoreCase) ||
                zoneToken.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0) return 2.0;
            if (string.Equals(tpl, "core.zone.character_covered", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "character_covered", StringComparison.OrdinalIgnoreCase) ||
                zoneToken.IndexOf("covered", StringComparison.OrdinalIgnoreCase) >= 0) return 0.0;
            if (zoneToken.IndexOf("retired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tpl.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0) return -8.0;
            return 1.0;
        }

        private static bool TryApplyResourceCandidateDelta(string cid, CandidateEffectSummary summary)
        {
            if (string.IsNullOrEmpty(cid) || summary == null) return false;
            string low = cid.Trim().ToLowerInvariant();
            if (low == "originium" || low.EndsWith(".originium", StringComparison.Ordinal)) { summary.SelfDelta.Originium += 1; return true; }
            if (low == "originium-shard" || low == "originium_shard" || low == "originiumshard" || low.EndsWith(".originium-shard", StringComparison.Ordinal)) { summary.SelfDelta.OriginiumShard += 1; return true; }
            if (low == "iron" || low.EndsWith(".iron", StringComparison.Ordinal)) { summary.SelfDelta.Iron += 1; return true; }
            if (low == "pure-originium" || low == "pure_originium" || low == "pureoriginium" || low.EndsWith(".pure-originium", StringComparison.Ordinal)) { summary.SelfDelta.PureOriginium += 1; return true; }
            if (low == "gold" || low == "gold-voucher" || low == "gold_voucher" || low == "goldvoucher") { summary.SelfDelta.GoldVoucher += 1; return true; }
            return false;
        }

        private static AssetDelta TryParsePaymentChoiceDelta(string candidateId)
        {
            var delta = new AssetDelta();
            if (string.IsNullOrEmpty(candidateId) || !candidateId.StartsWith("pay|", StringComparison.Ordinal))
                return delta;
            var parts = candidateId.Split('|');
            if (parts.Length >= 6 &&
                int.TryParse(parts[1], out int originium) &&
                int.TryParse(parts[2], out int iron) &&
                int.TryParse(parts[3], out int shard) &&
                int.TryParse(parts[4], out int gold) &&
                int.TryParse(parts[5], out int pure))
            {
                delta.Originium = originium;
                delta.Iron = iron;
                delta.OriginiumShard = shard;
                delta.GoldVoucher = gold;
                delta.PureOriginium = pure;
            }
            return delta;
        }

        private static List<List<string>> BuildRepresentativeCombinations(IReadOnlyList<string> pool, int count, int maxCombinations)
        {
            var combos = new List<List<string>>();
            if (count <= 0 || pool.Count < count) return combos;
            if (count == 1)
            {
                foreach (var id in pool.Take(maxCombinations))
                    combos.Add(new List<string> { id });
                return combos;
            }

            void Search(int start, List<string> current)
            {
                if (combos.Count >= maxCombinations) return;
                if (current.Count == count)
                {
                    combos.Add(new List<string>(current));
                    return;
                }
                for (int i = start; i < pool.Count && combos.Count < maxCombinations; i++)
                {
                    current.Add(pool[i]);
                    Search(i + 1, current);
                    current.RemoveAt(current.Count - 1);
                }
            }

            Search(0, new List<string>());
            return combos;
        }
    }
}
