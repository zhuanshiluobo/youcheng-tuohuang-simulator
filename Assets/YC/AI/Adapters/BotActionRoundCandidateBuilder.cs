using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.SpecialActions;
using YC.Domain.State;

namespace YC.AI.Adapters
{
    /// <summary>
    /// 回合常规行动候选构建器（ResourceCollection / SettlementWindow / Entrance / ActionRound1-2）。
    /// 0 正则、0 中文散文解析、0 卡名硬编码；严格保留所有原生 GameCommand 载荷。
    /// </summary>
    internal static class BotActionRoundCandidateBuilder
    {
        public static void EnumerateResourceCollection(CandidateEvaluationContext ctx, List<BotCandidate> output)
        {
            if (ctx.Self == null || ctx.Self.HasCollectedResourcesThisRound) return;
            var cmd = new GameCommand { PlayerId = ctx.PlayerId, Kind = GameCommandKind.CollectResource };
            if (!string.IsNullOrEmpty(ctx.Self.CityLocationId))
            {
                cmd.OptionIds.Add(ctx.Self.CityLocationId);
            }
            output.Add(new BotCandidate
            {
                CandidateId = "collect:" + ctx.Self.CityLocationId,
                Category = "collect_resource",
                CommandKind = GameCommandKind.CollectResource,
                Command = cmd,
                TargetId = ctx.Self.CityLocationId,
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "collect_resource",
                    TargetLocationId = ctx.Self.CityLocationId,
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            });
        }

        public static void EnumerateSettlementWindow(CandidateEvaluationContext ctx, List<BotCandidate> output)
        {
            foreach (var opt in ctx.Observation.SettlementOptions.Where(o => o != null && o.EntryKind != "optional_insertion"))
            {
                var cmd = opt.CleanupRequest != null
                    ? CleanupSourceCommand.Create(ctx.PlayerId, "pending", opt.CleanupRequest, opt.StateRevision)
                    : EffectInteractionCommands.InvokeSettlementOption(ctx.PlayerId, opt.OptionId, opt.TargetUseId, opt.StateRevision);
                var optSummary = new CandidateEffectSummary
                {
                    SourceCategory = "settlement_option",
                    SourceDefinitionId = opt.SourceDefinitionId ?? string.Empty,
                    IsOptional = opt.CanDeclineWholeEffect,
                    CoverageLevel = ValuationCoverageLevel.Partial,
                    CoverageGaps = { "settlement_option:" + opt.LocalId }
                };
                BotInteractionCandidateBuilder.EnrichSettlementOptionSummary(ctx, opt, activeRequest: null, optSummary, isOptionalInsertion: false);
                output.Add(new BotCandidate
                {
                    CandidateId = "settlement:" + opt.OptionId,
                    Category = "settlement.option",
                    CommandKind = cmd.Kind,
                    Command = cmd,
                    SourceId = opt.SourceDefinitionId ?? string.Empty,
                    EffectSummary = optSummary
                });
            }

            var ending = ctx.View.SettlementEndAction;
            if (ending != null && ending.WindowId == ctx.View.ActiveSettlementWindowId && ending.StateRevision == ctx.View.StateRevision)
            {
                bool hasCurrentNode = !string.IsNullOrEmpty(ending.CurrentNodeEffectId);
                if (hasCurrentNode ? ending.CanStopCurrentNode : ending.CanCloseCleanupWindow)
                {
                    var cmd = new GameCommand { PlayerId = ctx.PlayerId, Kind = GameCommandKind.EndAction };
                    cmd.Parameters["windowId"] = ending.WindowId;
                    cmd.Parameters["currentNodeEffectId"] = ending.CurrentNodeEffectId ?? string.Empty;
                    cmd.Parameters["interactionId"] = ending.InteractionId ?? string.Empty;
                    cmd.Parameters["expectedRevision"] = ending.StateRevision.ToString(CultureInfo.InvariantCulture);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "end_action:settlement_window",
                        Category = "end_action",
                        CommandKind = GameCommandKind.EndAction,
                        Command = cmd,
                        EffectSummary = new CandidateEffectSummary
                        {
                            IsDeclineOrEnd = true,
                            SourceCategory = "settlement_end",
                            CoverageLevel = ValuationCoverageLevel.Full
                        }
                    });
                }
            }
        }

        public static void EnumerateEntranceEnd(CandidateEvaluationContext ctx, List<BotCandidate> output)
        {
            var endCmd = new GameCommand { PlayerId = ctx.PlayerId, Kind = GameCommandKind.EndAction };
            output.Add(new BotCandidate
            {
                CandidateId = "end_action:entrance",
                Category = "end_action",
                CommandKind = GameCommandKind.EndAction,
                Command = endCmd,
                EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true, SourceCategory = "end_action" }
            });
        }

        public static void EnumeratePostMainActionCandidates(CandidateEvaluationContext ctx, List<BotCandidate> output)
        {
            EnumerateDeclareCityStyleCandidates(ctx, ctx.ClientState, output);
            EnumerateAbilityActionCandidates(ctx, quickOnly: true, output);

            var endCmd = new GameCommand { PlayerId = ctx.PlayerId, Kind = GameCommandKind.EndAction };
            output.Add(new BotCandidate
            {
                CandidateId = "end_action:turn",
                Category = "end_action",
                CommandKind = GameCommandKind.EndAction,
                Command = endCmd,
                EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true, SourceCategory = "end_action", CoverageLevel = ValuationCoverageLevel.Full }
            });
        }

        public static void EnumerateActionRoundCandidates(CandidateEvaluationContext ctx, List<BotCandidate> output)
        {
            var clientState = ctx.ClientState;
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            var budgetService = new MainActionBudgetService();
            bool canSpecial = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Special);
            bool canBuild = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Build);
            bool canMove = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.MoveCity);
            bool canExplore = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Explore);
            bool canDispatch = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Dispatch);
            bool canDeploy = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Deploy);

            // A. 免费宣告城市样式
            EnumerateDeclareCityStyleCandidates(ctx, clientState, output);

            // B. 旧目录兼容特殊行动
            if (!view.HasAbilityActionCatalog && canSpecial)
            {
                var movementQuery = new CityMovementService(ctx.MapQuery, ctx.InfluenceQuery, ctx.TravelCost);
                var specialQuery = new SpecialActionOptionQueryService(ctx.MapQuery, ctx.InfluenceQuery, movementQuery, new SpecialActionLifecycleService());
                foreach (var sp in specialQuery.Query(clientState, playerId).Options.Where(o => o.CanUse))
                {
                    var cmd = new GameCommand
                    {
                        PlayerId = playerId,
                        Kind = GameCommandKind.UseSpecialAction,
                        Parameters = new Dictionary<string, string>
                        {
                            ["specialActionId"] = sp.SpecialActionId,
                            ["declarationMarkerId"] = sp.DeclarationMarkerId
                        }
                    };
                    output.Add(new BotCandidate
                    {
                        CandidateId = "special_action:" + sp.SpecialActionId,
                        Category = "use_special_action",
                        CommandKind = GameCommandKind.UseSpecialAction,
                        Command = cmd,
                        SourceId = sp.SpecialActionId,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "special_action",
                            SourceDefinitionId = sp.SpecialActionId,
                            ConsumesMainAction = true,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "special_action:" + sp.SpecialActionId }
                        }
                    });
                }
            }

            // C. 建设设施
            var nearAffordableBuilds = canBuild ? new List<UnlockFacilityShortfall>() : null;
            if (canBuild)
            {
                EnumerateBuildFacilityCandidates(ctx, clientState, output, nearAffordableBuilds);
            }

            // D. 旧目录兼容使用角色牌
            int actionSeq = CharacterLifecycleService.GetActionRoundSequence(clientState);
            if (!view.HasAbilityActionCatalog)
            {
                var cancelled = new HashSet<string>(
                    view.CharacterUses
                        .Where(u => u.ExecutingPlayerId == playerId && u.ActionRoundSequence == actionSeq && u.SelectionCancelled && !u.SourceConsumed && u.CompletedModes.Count == 0)
                        .Select(u => u.CardInstanceId),
                    StringComparer.Ordinal);
                foreach (var c in view.Characters.Where(c => c.ControllerPlayerId == playerId && c.CanUse && !cancelled.Contains(c.ItemId)))
                {
                    string defId = CandidateEvaluationContext.ResolveItemDefinitionId(view, c.ItemId);
                    var cmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.UseCharacterCard };
                    cmd.Parameters["cardId"] = c.ItemId;
                    output.Add(new BotCandidate
                    {
                        CandidateId = "character:" + c.ItemId,
                        Category = "use_character",
                        CommandKind = GameCommandKind.UseCharacterCard,
                        Command = cmd,
                        SourceId = c.ItemId,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "use_character",
                            SourceDefinitionId = defId,
                            ConsumesMainAction = true,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "character_card:" + defId }
                        }
                    });
                }
            }

            // E. 通用能力动作（AbilityActions）
            EnumerateAbilityActionCandidates(ctx, quickOnly: !canSpecial, output);

            // F. 移动城市
            if (canMove)
            {
                BotRouteCandidateBuilder.EnumerateMoveCityCandidates(ctx, clientState, output);
            }

            // G. 探索地点
            if (canExplore)
            {
                BotRouteCandidateBuilder.EnumerateExploreCandidates(ctx, clientState, output);
            }

            // H. 调度影响力（过滤企业棋子，并按同物理类型共享合法目标或逐枚查询以兼容混合专属指示物）
            if (canDispatch)
            {
                EnumerateDispatchInfluenceCandidates(ctx, clientState, output);
            }

            // I. 部署影响力
            if (canDeploy)
            {
                EnumerateDeployInfluenceCandidates(ctx, clientState, output);
            }

            // J. 已完成至少一次主行动后的可选额外主行动结束，或极端零候选兜底 EndAction
            bool canEndActionTurn = ctx.Self.CompletedMainActionsThisTurn > 0 || ctx.Self.ActedMainActionThisTurn;
            if (canEndActionTurn || output.Count == 0)
            {
                var endCmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.EndAction };
                output.Add(new BotCandidate
                {
                    CandidateId = "end_action:turn",
                    Category = "end_action",
                    CommandKind = GameCommandKind.EndAction,
                    Command = endCmd,
                    EffectSummary = new CandidateEffectSummary
                    {
                        IsDeclineOrEnd = true,
                        IsOptional = true,
                        SourceCategory = "end_action",
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }

            // K. 同回合一阶资源解锁前瞻：先开不耗主行动的快速行动/角色牌补齐 1~3 基础资源或金券缺口以解锁高价值建设/移城
            ApplySameTurnResourceUnlockLookahead(ctx, clientState, nearAffordableBuilds, canMove, output);
        }

        internal static void EnumerateDispatchInfluenceCandidates(
            CandidateEvaluationContext ctx,
            GameState clientState,
            List<BotCandidate> output)
        {
            if (clientState?.Map?.Influences == null || ctx.InfluenceQuery == null) return;
            int playerId = ctx.PlayerId;
            var ownInfluences = clientState.Map.Influences
                .Where(i => i != null && i.PlayerId == playerId && i.OwnerSubject?.SubjectType != "company")
                .ToList();
            if (ownInfluences.Count == 0) return;

            bool legacyProjectionActive = ItemZoneLegacyProjection.IsActive(clientState);
            var sharedMoveTargetsByType = legacyProjectionActive
                ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                : null;
            Dictionary<string, string> itemTypeById = null;
            if (sharedMoveTargetsByType != null && clientState.ItemZones?.Items != null)
            {
                itemTypeById = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var it in clientState.ItemZones.Items)
                {
                    if (it != null && !string.IsNullOrEmpty(it.ItemId))
                        itemTypeById[it.ItemId] = it.TypeId ?? string.Empty;
                }
            }

            foreach (var inf in ownInfluences)
            {
                string stableId = InfluenceIdentity.GetStableId(clientState, inf);
                IReadOnlyList<string> moveTargets;
                if (sharedMoveTargetsByType != null)
                {
                    string typeKey = itemTypeById != null && itemTypeById.TryGetValue(stableId, out string tId)
                        ? tId
                        : string.Empty;
                    if (!sharedMoveTargetsByType.TryGetValue(typeKey, out moveTargets))
                    {
                        moveTargets = ctx.InfluenceQuery.GetLegalMovementSlotIds(clientState, stableId);
                        sharedMoveTargetsByType[typeKey] = moveTargets;
                    }
                }
                else
                {
                    moveTargets = ctx.InfluenceQuery.GetLegalMovementSlotIds(clientState, stableId);
                }
                foreach (string targetSlot in moveTargets)
                {
                    if (string.Equals(targetSlot, inf.SlotId, StringComparison.Ordinal)) continue;
                    if (!ctx.InfluenceQuery.CanMove(clientState, playerId, stableId, targetSlot).IsValid) continue;
                    var cmd = new GameCommand
                    {
                        PlayerId = playerId,
                        Kind = GameCommandKind.DispatchInfluence,
                        SourceId = stableId,
                        TargetId = targetSlot
                    };
                    output.Add(new BotCandidate
                    {
                        CandidateId = $"dispatch:{stableId}->{targetSlot}",
                        Category = "dispatch_influence",
                        CommandKind = GameCommandKind.DispatchInfluence,
                        Command = cmd,
                        SourceId = stableId,
                        TargetId = targetSlot,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "dispatch_influence",
                            TargetSlotId = targetSlot,
                            SelfDelta = new AssetDelta { MoveInfluenceCount = 1 },
                            ConsumesMainAction = true,
                            CoverageLevel = ValuationCoverageLevel.Full
                        }
                    });
                }
            }
        }

        internal static void EnumerateDeployInfluenceCandidates(
            CandidateEvaluationContext ctx,
            GameState clientState,
            List<BotCandidate> output)
        {
            if (clientState == null || ctx.InfluenceQuery == null || (ctx.Self?.InfluenceSupply ?? 0) <= 0) return;
            int playerId = ctx.PlayerId;
            foreach (string slot in ctx.InfluenceQuery.GetLegalPlacementSlotIds(clientState, playerId))
            {
                var cmd = new GameCommand
                {
                    PlayerId = playerId,
                    Kind = GameCommandKind.DeployInfluence,
                    TargetId = slot
                };
                output.Add(new BotCandidate
                {
                    CandidateId = "deploy:" + slot,
                    Category = "deploy_influence",
                    CommandKind = GameCommandKind.DeployInfluence,
                    Command = cmd,
                    TargetId = slot,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "deploy_influence",
                        TargetSlotId = slot,
                        SelfDelta = new AssetDelta { PlaceInfluenceCount = 1 },
                        ConsumesMainAction = true,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        internal struct UnlockFacilityShortfall
        {
            public int NeedOri;
            public int NeedShard;
            public int NeedIron;
            public int NeedPure;
            public int NeedGold;
            public double ProspectiveValue;
        }

        private static void ApplySameTurnResourceUnlockLookahead(
            CandidateEvaluationContext ctx,
            GameState clientState,
            List<UnlockFacilityShortfall> nearAffordableBuilds,
            bool canMove,
            List<BotCandidate> output)
        {
            bool hasBuildCandidates = nearAffordableBuilds != null && nearAffordableBuilds.Count > 0;
            if ((!hasBuildCandidates && !canMove) || ctx.Self?.Resources == null || output == null || output.Count < 2)
                return;

            var ftUnlock = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            var quickProducers = new List<BotCandidate>();
            double currentAffordableBest = ftUnlock.SameTurnUnlockHurdle;
            for (int i = 0; i < output.Count; i++)
            {
                var c = output[i];
                if (c?.EffectSummary == null || c.EffectSummary.IsDeclineOrEnd) continue;
                var d = c.EffectSummary.SelfDelta;
                if (!c.EffectSummary.ConsumesMainAction)
                {
                    if (d != null && (d.Originium > 0 || d.OriginiumShard > 0 || d.Iron > 0 || d.PureOriginium > 0 || d.GoldVoucher > 0))
                        quickProducers.Add(c);
                }
                else if (c.Category == "build_facility" || c.Category == "move_city" || c.Category == "deploy_influence" || c.Category == "explore_location")
                {
                    double approx = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(c.EffectSummary, ctx.ValueProfile, ctx.View, ctx.PlayerId, ctx.Round);
                    if (c.Category == "build_facility" && !c.EffectSummary.IsOverlayBuild)
                    {
                        approx += ctx.ValueProfile.Profile.BuildFacilityBoardProgressBonus;
                        var stMatch = ctx.StyleEvaluator.EvaluateBestSlotForFacility(
                            ctx.View, ctx.PlayerId, c.EffectSummary.FacilityDefinitionId,
                            ctx.StrategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty,
                            ctx.PublicDefinitions, ctx.StrategicContext?.StyleBoardPlan, ctx.ValueProfile.Profile?.FormulaTuning);
                        if (stMatch != null) approx += stMatch.BonusScore * (stMatch.ImmediateDeclarationReady ? 1.0 : ctx.ValueProfile.Profile.CityStyleGapScale);
                    }
                    if (approx > currentAffordableBest) currentAffordableBest = approx;
                }
            }
            if (quickProducers.Count == 0) return;

            var inv = ctx.Self.Resources;
            var unlockTargets = new List<(int NeedOri, int NeedShard, int NeedIron, int NeedPure, int NeedGold, double ProspectiveGain)>();

            if (hasBuildCandidates)
            {
                for (int i = 0; i < nearAffordableBuilds.Count; i++)
                {
                    var b = nearAffordableBuilds[i];
                    if (b.ProspectiveValue > currentAffordableBest + 3.0)
                    {
                        unlockTargets.Add((b.NeedOri, b.NeedShard, b.NeedIron, b.NeedPure, b.NeedGold, b.ProspectiveValue - currentAffordableBest));
                    }
                }
            }

            if (canMove && ctx.Self != null && !ctx.Self.HasMovedCityThisRound && !string.IsNullOrEmpty(ctx.Self.CityLocationId))
            {
                int moveBaseCost = ctx.TravelCost.GetCityMoveBaseCost().OriginiumShard;
                int shardGap = moveBaseCost - inv.OriginiumShard;
                if (shardGap >= 1 && shardGap <= 2)
                {
                    bool hasHighValueAdj = false;
                    try
                    {
                        foreach (var adj in ctx.MapQuery.GetAdjacentLocations(ctx.Self.CityLocationId))
                        {
                            if (!adj.CanDockCity || RedZoneAccessRule.IsClosed(clientState, ctx.MapQuery.Map, adj)) continue;
                            bool unrev = ctx.View?.Map?.ResourceTokens?.Any(t => t != null && t.LocationId == adj.LocationId) != true;
                            if (adj.IsRedZone || unrev) { hasHighValueAdj = true; break; }
                        }
                    }
                    catch { }
                    if (hasHighValueAdj)
                    {
                        double moveProsp = ctx.ValueProfile.GetEffectValue("city.move", ctx.Round) + ctx.ValueProfile.Profile.CityMoveBaseBonus + 6.0;
                        if (moveProsp > currentAffordableBest + 3.0)
                            unlockTargets.Add((0, shardGap, 0, 0, 0, moveProsp - currentAffordableBest));
                    }
                }
            }

            if (unlockTargets.Count == 0) return;

            foreach (var qp in quickProducers)
            {
                var d = qp.EffectSummary.SelfDelta;
                double bestUnlockBonus = 0.0;
                foreach (var ut in unlockTargets)
                {
                    int totalNeed = ut.NeedOri + ut.NeedShard + ut.NeedIron + ut.NeedPure + ut.NeedGold;
                    if (totalNeed <= 0) continue;
                    int covered = Math.Min(ut.NeedOri, Math.Max(0, d.Originium))
                                + Math.Min(ut.NeedShard, Math.Max(0, d.OriginiumShard))
                                + Math.Min(ut.NeedIron, Math.Max(0, d.Iron))
                                + Math.Min(ut.NeedPure, Math.Max(0, d.PureOriginium))
                                + Math.Min(ut.NeedGold, Math.Max(0, d.GoldVoucher));
                    if (covered <= 0) continue;
                    double ratio = Math.Min(1.0, (double)covered / totalNeed);
                    double bonus = ratio * Math.Min(16.0, ut.ProspectiveGain * ftUnlock.SameTurnUnlockGainDiscount);
                    if (bonus > bestUnlockBonus) bestUnlockBonus = bonus;
                }
                if (bestUnlockBonus > 0.0)
                {
                    qp.EffectSummary.MechanismScoreBonus += bestUnlockBonus;
                }
            }
        }

        private static void EnumerateDeclareCityStyleCandidates(
            CandidateEvaluationContext ctx,
            GameState clientState,
            List<BotCandidate> output)
        {
            var matcher = new CityStylePatternMatcher();
            var declarationService = new DeclareCityStyleService();
            var boardPlanOuter = ctx.StrategicContext?.StyleBoardPlan;
            var ftDecl = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            int remBuildOpps = YC.AI.Tactical.TacticalDecisionService.EstimateRemainingBuildOpportunities(ctx.Observation);
            int maxFeasibleLargeMissing = YC.AI.Tactical.TacticalDecisionService.GetMaxFeasibleLargeStyleMissingForRound(ctx.Round);

            Dictionary<string, double> firstUnlockEngineBonuses = null;
            if (ctx.Round <= 6 && clientState.Decks?.CityStyleSupply != null && ctx.CapabilityInspector != null)
            {
                firstUnlockEngineBonuses = new Dictionary<string, double>(StringComparer.Ordinal);
                double overflowEst = ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
                foreach (string sItemId in clientState.Decks.CityStyleSupply)
                {
                    var sDef = CityStyleDatabase.Get(clientState, sItemId);
                    if (sDef == null || string.IsNullOrEmpty(sDef.CityStyleId) || firstUnlockEngineBonuses.ContainsKey(sDef.CityStyleId))
                        continue;
                    if (YC.AI.Tactical.OneStepCityStyleEvaluator.CountPlayerDeclarations(ctx.View, ctx.Self, sDef) > 0)
                        continue;
                    var stFeat = ctx.CapabilityInspector.InspectCityStyle(
                        ctx.PreviewStateOrNull, ctx.View, ctx.PlayerId, ctx.Round, sDef.CityStyleId, ctx.ValueProfile, overflowEst);
                    if (stFeat != null && stFeat.IsEngineStyle && stFeat.EstimatedSpecialNetValue > 0.0)
                    {
                        int remRnds = stFeat.HasFiniteUsageTrack
                            ? Math.Min(Math.Max(1, stFeat.InitialUsageCharges), Math.Max(0, 8 - ctx.Round))
                            : Math.Max(0, 8 - ctx.Round);
                        double eb = Math.Min(ftDecl.StyleDeclareEngineCap, stFeat.EstimatedSpecialNetValue * ftDecl.StyleDeclareEngineRate * remRnds);
                        if (eb > 0.0)
                            firstUnlockEngineBonuses[sDef.CityStyleId] = eb;
                    }
                }
            }

            foreach (string styleItemId in clientState.Decks.CityStyleSupply)
            {
                var def = CityStyleDatabase.Get(clientState, styleItemId);
                if (def == null) continue;
                var match = matcher.Match(clientState, ctx.PlayerId, def);
                if (!match.Succeeded || !declarationService.Validate(clientState, ctx.PlayerId, styleItemId, match.UsedCityBoardSlotIndexes).IsValid)
                    continue;

                int alreadyDeclared = YC.AI.Tactical.OneStepCityStyleEvaluator.CountPlayerDeclarations(ctx.View, ctx.Self, def);
                int plannedRepeatTarget = 0;
                bool hasPlannedRepeat = boardPlanOuter?.TargetDeclareCounts != null &&
                                        boardPlanOuter.TargetDeclareCounts.TryGetValue(def.CityStyleId, out plannedRepeatTarget) &&
                                        alreadyDeclared < plannedRepeatTarget;
                bool cannibalizesProtectedPrimary = false;
                if (boardPlanOuter != null &&
                    boardPlanOuter.ProtectBoardFromSmallConsume &&
                    boardPlanOuter.ReservedPrimarySlots != null &&
                    boardPlanOuter.ReservedPrimarySlots.Count > 0 &&
                    !string.Equals(def.CityStyleId, boardPlanOuter.PrimaryPlannedStyleId, StringComparison.Ordinal) &&
                    !string.Equals(def.CityStyleId, boardPlanOuter.TargetLevel2StyleId, StringComparison.Ordinal) &&
                    match.UsedCityBoardSlotIndexes != null &&
                    match.UsedCityBoardSlotIndexes.Any(s => boardPlanOuter.ReservedPrimarySlots.Contains(s)))
                {
                    var nonReservedProbe = BuildNonReservedFacilityProbe(clientState, ctx.PlayerId, boardPlanOuter.ReservedPrimarySlots);
                    var altMatch = matcher.Match(nonReservedProbe, ctx.PlayerId, def);
                    if (altMatch.Succeeded &&
                        altMatch.UsedCityBoardSlotIndexes != null &&
                        declarationService.Validate(clientState, ctx.PlayerId, styleItemId, altMatch.UsedCityBoardSlotIndexes).IsValid)
                    {
                        match = altMatch;
                    }
                    else if (!hasPlannedRepeat && def.Score <= 3)
                    {
                        cannibalizesProtectedPrimary = true;
                    }
                }

                var cmd = new GameCommand
                {
                    PlayerId = ctx.PlayerId,
                    Kind = GameCommandKind.DeclareCityStyle,
                    Parameters = new Dictionary<string, string>
                    {
                        ["cityStyleId"] = styleItemId,
                        ["usedCityBoardSlotIndexes"] = string.Join(",", match.UsedCityBoardSlotIndexes)
                    }
                };
                var styleDelta = new AssetDelta { Score = def.Score };
                if (def.DeclarationReward != null)
                {
                    foreach (var kv in def.DeclarationReward.Enumerate())
                    {
                        if (kv.Value > 0) styleDelta.AddResource(kv.Key, kv.Value);
                    }
                }
                double declStratBonus = 0.0;
                var boardPlan = boardPlanOuter;

                // 1) 首次解锁发动机样式（含 4~7 分 II 级强力特动样式与早中期起步特动）计入未来特动生命周期固有价值
                // 注：设施互斥机会成本、目标规划对齐（ActiveGoals）与主攻样式加分统一由 TacticalDecisionService 在单源评分中核算，
                // 不再在此处重复叠加 +4/+8/+2.5 等固定战略分或手工蚕食罚分。
                if (alreadyDeclared == 0 && ctx.Round <= 6 &&
                    firstUnlockEngineBonuses != null &&
                    firstUnlockEngineBonuses.TryGetValue(def.CityStyleId, out double selfEngineBonus))
                {
                    declStratBonus += selfEngineBonus;
                }

                if (boardPlan?.PreferDeclareBeforeOverlay == true)
                {
                    declStratBonus += ftDecl.StyleDeclareBeforeOverlayBonus;
                }

                if (cannibalizesProtectedPrimary && remBuildOpps > 0)
                {
                    declStratBonus -= ftDecl.StyleReservedSlotProtectPenalty;
                }

                // 2) 通过统一设施互斥求解器核算消耗共享设施对竞争样式造成的精确机会成本（单源求解，评分器侧不再重复扣减）
                bool styleExclEvaluated = false;
                string foregoneStyleId = string.Empty;
                double exclOppPenalty = 0.0;
                List<string> remainingReachableStyles = new List<string>();
                var competingStyleIds = YC.AI.Tactical.TacticalDecisionService.CollectCompetingCityStyleIds(
                    ctx.Observation, ctx.StrategicContext, def.CityStyleId);
                if (competingStyleIds.Count > 1)
                {
                    double scoreUnitVal = ctx.ValueProfile.GetBaseUnitPrice(AssetValueKind.Score);
                    double estBuildNetCost = YC.AI.Tactical.TacticalDecisionService.ComputeStyleExclusivitySlotFrictionCost(ctx.ValueProfile, ftDecl);
                    bool allowOverlay = boardPlan?.PreferDeclareBeforeOverlay == true;
                    var explicitSlotsMap = match.UsedCityBoardSlotIndexes != null && match.UsedCityBoardSlotIndexes.Count > 0
                        ? new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal) { [def.CityStyleId] = match.UsedCityBoardSlotIndexes }
                        : null;
                    var exclusives = ctx.StyleEvaluator.EvaluateMutuallyExclusiveStyleChoices(
                        ctx.View, ctx.PlayerId, competingStyleIds, scoreUnitVal, remBuildOpps, estBuildNetCost,
                        ctx.PublicDefinitions, allowOverlay, explicitSlotsMap,
                        firstUnlockEngineBonuses, maxFeasibleLargeMissing);
                    var selfEval = exclusives.FirstOrDefault(e =>
                        e != null && string.Equals(e.StyleId, def.CityStyleId, StringComparison.Ordinal));
                    if (selfEval != null && selfEval.ImmediateReady)
                    {
                        styleExclEvaluated = true;
                        if (selfEval.ForegoneAlternativeValue > 1e-6)
                        {
                            exclOppPenalty = Math.Max(0.0, selfEval.ForegoneAlternativeValue - selfEval.RemainingAlternativeValue);
                            foregoneStyleId = selfEval.ForegoneAlternativeStyleId ?? string.Empty;
                            declStratBonus -= exclOppPenalty;
                        }
                        if (selfEval.RemainingReachableStyleIds != null && selfEval.RemainingReachableStyleIds.Count > 0)
                        {
                            remainingReachableStyles = new List<string>(selfEval.RemainingReachableStyleIds);
                        }
                    }
                }

                var styleOvDecl = ctx.ValueProfile.Profile?.ResolveCityStyleOverlay(def.CityStyleId);
                if (styleOvDecl != null && Math.Abs(styleOvDecl.DeclarationUrgencyMult - 1.0) > 1e-6)
                {
                    double baseDeclVal = def.Score * ctx.ValueProfile.GetBaseUnitPrice(AssetValueKind.Score) + Math.Max(0.0, declStratBonus);
                    declStratBonus += (Math.Max(0.20, styleOvDecl.DeclarationUrgencyMult) - 1.0) * baseDeclVal;
                }

                output.Add(new BotCandidate
                {
                    CandidateId = "declare_style:" + styleItemId,
                    Category = "declare_city_style",
                    CommandKind = GameCommandKind.DeclareCityStyle,
                    Command = cmd,
                    TargetId = styleItemId,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "declare_city_style",
                        CityStyleId = styleItemId,
                        SelfDelta = styleDelta,
                        MechanismScoreBonus = declStratBonus,
                        StyleExclusivityEvaluated = styleExclEvaluated,
                        StyleExclusivityForegoneId = foregoneStyleId,
                        StyleExclusivityOpportunityPenalty = exclOppPenalty,
                        StyleExclusivityRemainingStyles = remainingReachableStyles,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        private static GameState BuildNonReservedFacilityProbe(GameState clientState, int playerId, List<int> reservedSlots)
        {
            var probe = new GameState
            {
                GameId = clientState.GameId,
                MapId = clientState.MapId,
                ContentDefinitions = clientState.ContentDefinitions
            };
            probe.Players.Add(new PlayerState { PlayerId = playerId });

            var reservedSet = new HashSet<int>(reservedSlots);
            var player = clientState.FindPlayer(playerId);
            var usedSlots = new HashSet<int>();
            if (player?.DeclaredCityStyles != null)
            {
                foreach (var decl in player.DeclaredCityStyles)
                {
                    if (decl?.UsedCityBoardSlotIndexes == null) continue;
                    foreach (int s in decl.UsedCityBoardSlotIndexes) usedSlots.Add(s);
                }
            }
            bool entityState = ItemZoneLegacyProjection.IsActive(clientState);
            var usedInstances = entityState ? FacilityLayerQuery.DeclaredItemIds(clientState, playerId) : null;

            // 与 OneStepCityStyleEvaluator 统一顶层设施口径：按合法槽位 [0, CityBoardSlotCount) 仅保留每格顶层设施
            var topBySlot = new Dictionary<int, FacilityPlacement>();
            foreach (var f in clientState.Map.Facilities)
            {
                if (f == null || f.PlayerId != playerId ||
                    f.CityBoardSlotIndex < 0 || f.CityBoardSlotIndex >= BuildFacilityService.CityBoardSlotCount)
                {
                    continue;
                }
                topBySlot[f.CityBoardSlotIndex] = f;
            }
            foreach (var kv in topBySlot)
            {
                var f = kv.Value;
                if (reservedSet.Contains(f.CityBoardSlotIndex)) continue;
                bool alreadyDeclared = entityState
                    ? (!string.IsNullOrEmpty(f.ContentInstanceId) && usedInstances != null && usedInstances.Contains(f.ContentInstanceId))
                    : usedSlots.Contains(f.CityBoardSlotIndex);
                if (alreadyDeclared) continue;
                probe.Map.Facilities.Add(new FacilityPlacement
                {
                    PlayerId = playerId,
                    FacilityCardId = f.FacilityCardId,
                    ContentInstanceId = f.ContentInstanceId,
                    CityBoardSlotIndex = f.CityBoardSlotIndex
                });
            }
            return probe;
        }

        internal static void EnumerateBuildFacilityCandidates(
            CandidateEvaluationContext ctx,
            GameState clientState,
            List<BotCandidate> output,
            List<UnlockFacilityShortfall> unaffordableOut = null)
        {
            var buildService = new BuildFacilityService();
            if (ctx.EffectRegistry != null)
                buildService.UseQueries(ctx.EffectRegistry.FacilityBuildQueries ?? new FacilityBuildQueryService(ctx.EffectRegistry));

            var supplyIds = ItemZoneLegacyProjection.IsActive(clientState)
                ? FacilityLayerQuery.Supply(clientState).Select(s => s.TopItemId).Where(id => !string.IsNullOrEmpty(id)).ToList()
                : clientState.Decks.FacilitySupply.ToList();
            var candidateFacilityIds = new List<string>(supplyIds);
            var candidateIdSet = new HashSet<string>(supplyIds, StringComparer.Ordinal);

            var previewState = ctx.PreviewStateOrNull;
            bool useFormalBuildQueries = ctx.EffectRegistry != null && ItemZoneLegacyProjection.IsActive(clientState);
            Dictionary<string, string> expectedSourceZoneByItemId = null;
            if (useFormalBuildQueries && ctx.EffectRegistry.FacilityBuildCandidates != null)
            {
                try
                {
                    var buildSnap = ctx.EffectRegistry.FacilityBuildCandidates.Resolve(
                        clientState,
                        ctx.PlayerId,
                        stateRevision: clientState.EffectRuntime?.StateRevision ?? ctx.View.StateRevision);
                    if (buildSnap?.Candidates != null)
                    {
                        expectedSourceZoneByItemId = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var cand in buildSnap.Candidates)
                        {
                            if (cand == null || string.IsNullOrEmpty(cand.ItemId)) continue;
                            if (!expectedSourceZoneByItemId.ContainsKey(cand.ItemId))
                            {
                                expectedSourceZoneByItemId[cand.ItemId] = cand.SourceZoneId ?? string.Empty;
                            }
                            if (candidateIdSet.Add(cand.ItemId))
                            {
                                candidateFacilityIds.Add(cand.ItemId);
                            }
                        }
                    }
                    if (buildSnap?.FinalItemIds != null)
                    {
                        foreach (string fid in buildSnap.FinalItemIds)
                        {
                            if (!string.IsNullOrEmpty(fid) && candidateIdSet.Add(fid))
                            {
                                candidateFacilityIds.Add(fid);
                            }
                        }
                    }
                }
                catch
                {
                    expectedSourceZoneByItemId = null;
                }
            }

            var boardPlanBuild = ctx.StrategicContext?.StyleBoardPlan;
            HashSet<int> readyDeclarableSlots = null;
            HashSet<string> blueprintZoneIds = null;
            if (boardPlanBuild?.PreferDeclareBeforeOverlay == true)
            {
                readyDeclarableSlots = new HashSet<int>();
                var readyPlayer = clientState.FindPlayer(ctx.PlayerId);
                if (readyPlayer != null && readyPlayer.InfluenceSupply > 0)
                {
                    bool entityActive = ItemZoneLegacyProjection.IsActive(clientState);
                    var readyMatcher = new CityStylePatternMatcher();
                    foreach (string stId in clientState.Decks.CityStyleSupply)
                    {
                        var stDef = CityStyleDatabase.Get(clientState, stId);
                        if (stDef == null) continue;
                        int declCount = entityActive
                            ? readyPlayer.DeclaredCityStyles.Count(d => d != null && d.CityStyleId == stDef.CityStyleId && d.MarkerArea.Length > 0)
                            : readyPlayer.DeclaredCityStyles.Count(d => d != null && d.CityStyleId == stDef.CityStyleId);
                        if (declCount >= stDef.MaxDeclarationsPerPlayer) continue;
                        var m = readyMatcher.Match(clientState, ctx.PlayerId, stDef);
                        if (m.Succeeded && m.UsedCityBoardSlotIndexes != null)
                        {
                            foreach (int sl in m.UsedCityBoardSlotIndexes) readyDeclarableSlots.Add(sl);
                        }
                    }
                }
            }
            if (boardPlanBuild?.HoldLowScoreUrbanizationForDualTowers == true && ctx.View?.ItemZones?.Zones != null)
            {
                blueprintZoneIds = new HashSet<string>(
                    ctx.View.ItemZones.Zones
                        .Where(z => z?.Zone != null && z.Zone.OwnerPlayerId == ctx.PlayerId &&
                                    (string.Equals(z.Zone.LocalZoneId, "blueprints", StringComparison.Ordinal) ||
                                     string.Equals(z.Zone.TemplateId, "core.zone.card_facility_storage", StringComparison.Ordinal)))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
            }

            try
            {
                buildService.WithReadOnlyQuery(clientState, ctx.PlayerId, supplyIds.ToArray(), q =>
                {
                    string facProfileFp = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(ctx.ValueProfile?.Profile);
                    foreach (string facilityItemId in candidateFacilityIds)
                    {
                        if (!q.ValidateFacility(facilityItemId).IsValid) continue;
                        string defId = CandidateEvaluationContext.ResolveItemDefinitionId(ctx.View, facilityItemId);
                        var facFeat = ctx.CapabilityInspector.ClassifyFacility(previewState, ctx.View, ctx.PlayerId, ctx.Round, defId, ctx.ValueProfile, out var facilityDef, profileFingerprint: facProfileFp);
                        if (facilityDef == null) FacilityCardDatabase.TryGet(clientState, facilityItemId, out facilityDef);

                        var validPayModes = new List<string>(2);
                        if (q.ValidatePaymentMode(facilityItemId, BuildFacilityService.PaymentModeResources).IsValid)
                            validPayModes.Add(BuildFacilityService.PaymentModeResources);
                        if (q.ValidatePaymentMode(facilityItemId, BuildFacilityService.PaymentModeGold).IsValid)
                            validPayModes.Add(BuildFacilityService.PaymentModeGold);

                        bool anyPayValid = validPayModes.Count > 0;
                        Dictionary<int, FacilityBuildSlotCandidate> observedSlots = null;
                        bool hasEntry = facilityDef != null && facilityDef.HasEntryEffect;
                        if (anyPayValid && useFormalBuildQueries && ctx.EffectRegistry.FacilityBuildQueries != null)
                        {
                            try
                            {
                                observedSlots = q.GetLegalCityBoardSlots(facilityItemId)
                                    .ToDictionary(s => s.SlotIndex, s => s);
                            }
                            catch
                            {
                                observedSlots = null;
                            }
                        }
                        if (observedSlots != null && observedSlots.Count == 0)
                        {
                            validPayModes.Clear();
                        }

                        double overflowVal = validPayModes.Count > 0
                            ? (ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0)
                            : 10.0;
                        bool slotSensitiveEntry = validPayModes.Count > 0 && hasEntry && (facFeat.HasAdjacencySynergy ||
                            string.Equals(facilityDef?.EffectId, FacilityCardEffectIds.CopyAdjacentEntryEffect, StringComparison.Ordinal));

                        foreach (string payMode in validPayModes)
                        {
                            var costDelta = new AssetDelta();
                            if (facilityDef != null)
                            {
                                if (payMode == BuildFacilityService.PaymentModeGold)
                                {
                                    costDelta.GoldVoucher = facilityDef.GoldVoucherCost;
                                }
                                else
                                {
                                    var effectiveCost = q.GetEffectiveResourceCost(facilityItemId) ?? facilityDef.ResourceCost;
                                    foreach (var kv in effectiveCost.Enumerate())
                                        costDelta.AddResource(kv.Key, kv.Value);
                                }
                            }
                            var negCostDelta = CandidateEvaluationContext.NegateDelta(costDelta);

                            CandidateEffectSummary payParsedEntryBonus = null;
                            bool payEntryQuantified = false;
                            if (hasEntry && !slotSensitiveEntry &&
                                ctx.EntFacValuation.TryEvaluateFacilityEntry(
                                    previewState, ctx.View, ctx.PlayerId, ctx.Round, facilityDef.FacilityId, ctx.ValueProfile,
                                    out var baseEntrySum, out double baseEntryVal,
                                    overflowActionValue: overflowVal,
                                    sourceSlotIndex: null,
                                    pendingCostDelta: negCostDelta,
                                    extraOccupiedBoardSlots: 1,
                                    excludeFacilityItemId: facilityItemId) &&
                                baseEntrySum != null &&
                                (baseEntrySum.CoverageLevel == ValuationCoverageLevel.Full || baseEntryVal >= 8.0))
                            {
                                payParsedEntryBonus = baseEntrySum;
                                payEntryQuantified = true;
                            }

                            for (int slot = 0; slot < BuildFacilityService.CityBoardSlotCount; slot++)
                            {
                                FacilityBuildSlotCandidate slotObs = null;
                                if (observedSlots != null)
                                {
                                    if (!observedSlots.TryGetValue(slot, out slotObs)) continue;
                                }
                                else if (!q.ValidateCityBoardSlot(facilityItemId, slot).IsValid)
                                {
                                    continue;
                                }

                                var cmd = new GameCommand
                                {
                                    PlayerId = ctx.PlayerId,
                                    Kind = GameCommandKind.BuildFacility,
                                    Parameters = new Dictionary<string, string>
                                    {
                                        ["facilityId"] = facilityItemId,
                                        ["cityBoardSlotIndex"] = slot.ToString(CultureInfo.InvariantCulture),
                                        [BuildFacilityCommandHandler.PaymentModeParameter] = payMode
                                    }
                                };
                                if (expectedSourceZoneByItemId != null &&
                                    expectedSourceZoneByItemId.TryGetValue(facilityItemId, out string srcZoneId) &&
                                    !string.IsNullOrEmpty(srcZoneId))
                                {
                                    cmd.Parameters[BuildFacilityCommandHandler.ExpectedSourceZoneIdParameter] = srcZoneId;
                                }
                                if (slotObs != null && slotObs.IsOverlay)
                                {
                                    cmd.Parameters[BuildFacilityCommandHandler.ExpectedTopItemIdParameter] = slotObs.ExpectedTopItemId ?? string.Empty;
                                    cmd.Parameters[BuildFacilityCommandHandler.ExpectedLayerDigestParameter] = slotObs.OrderDigest ?? string.Empty;
                                }

                                var selfDelta = CandidateEvaluationContext.NegateDelta(costDelta);
                                selfDelta.Score += facilityDef?.Score ?? 0;
                                if (facilityDef?.OnBuiltReward != null)
                                {
                                    foreach (var kv in facilityDef.OnBuiltReward.Enumerate())
                                        selfDelta.AddResource(kv.Key, kv.Value);
                                }
                                selfDelta.BuildFacilityCount = 1;

                                bool isOverlayBuild = slotObs != null && slotObs.IsOverlay;
                                if (isOverlayBuild && slotObs.RemovalPrecondition != null)
                                {
                                    string filter = slotObs.RemovalPrecondition.Properties?.FirstOrDefault(p => p.Name == "ownerFilter")?.Value?.StringValue ?? "self";
                                    int reqCount = Math.Max(1, checked((int)(slotObs.RemovalPrecondition.Properties?.FirstOrDefault(p => p.Name == "requiredCount")?.Value?.IntegerValue ?? 1)));
                                    if (string.Equals(filter, "self", StringComparison.OrdinalIgnoreCase))
                                    {
                                        int ownOnBoard = ctx.View?.Map?.Influences?.Count(i =>
                                            i != null && i.PlayerId == ctx.PlayerId && i.OwnerSubject?.SubjectType != "company") ?? 0;
                                        if (ownOnBoard < reqCount)
                                            continue;
                                        selfDelta.RemoveOwnInfluenceCount += reqCount;
                                    }
                                    else if (string.Equals(filter, "any", StringComparison.OrdinalIgnoreCase))
                                    {
                                        int totalOnBoard = ctx.View?.Map?.Influences?.Count(i => i != null && i.PlayerId > 0) ?? 0;
                                        if (totalOnBoard < reqCount)
                                            continue;
                                        int oppOnBoard = ctx.View?.Map?.Influences?.Count(i => i != null && i.PlayerId > 0 && i.PlayerId != ctx.PlayerId) ?? 0;
                                        if (oppOnBoard < reqCount)
                                            selfDelta.RemoveOwnInfluenceCount += (reqCount - oppOnBoard);
                                    }
                                }

                                double buildStratBonus = 0.0;
                                var ftBuild = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                                var consBuild = ctx.StrategicContext?.Consumption;
                                int occupiedSlotsNow = ctx.View?.Map?.Facilities?
                                    .Where(f => f != null && f.PlayerId == ctx.PlayerId && f.CityBoardSlotIndex >= 0)
                                    .Select(f => f.CityBoardSlotIndex)
                                    .Distinct()
                                    .Count() ?? 0;
                                int curGoldNow = ctx.Self?.Resources?.GoldVoucher ?? 0;

                                // 1) 有限 12 格面板与单次主行动的高直分压缩收益（2~3 分大房单次行动单格即可落袋高额永久直分）
                                if (!isOverlayBuild && facilityDef != null && facilityDef.Score > 0)
                                {
                                    buildStratBonus += facilityDef.Score * ftBuild.FacilityDirectVpSlotBonus;
                                }

                                // 2) 面板空位稀缺度保护：已占 >=4 格后抑制无入场效果的 0 分（或负分）纯凑色垃圾房占满剩余格子导致终局 60+ 金券无处可花
                                if (!isOverlayBuild && facilityDef != null && facilityDef.Score <= 0 && !hasEntry && !facFeat.IsWildcardRetirable)
                                {
                                    if (facilityDef.Score < 0)
                                    {
                                        buildStratBonus -= ftBuild.NegativeVpFacilityPenalty;
                                    }
                                    if (occupiedSlotsNow >= 4)
                                    {
                                        var quickStyleCheck = ctx.StyleEvaluator.EvaluatePlacement(
                                            ctx.View, ctx.PlayerId, facilityDef.FacilityId, slot,
                                            ctx.StrategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty,
                                            ctx.PublicDefinitions, boardPlanBuild, ftBuild);
                                        bool finishesHighStyle = quickStyleCheck != null && quickStyleCheck.ImmediateDeclarationReady && quickStyleCheck.MatchedStyleScore >= 4;
                                        if (!finishesHighStyle)
                                        {
                                            buildStratBonus -= ftBuild.ZeroVpSlotScarcityPenalty * ((occupiedSlotsNow - 3) / 3.0);
                                        }
                                    }
                                }

                                if (ctx.StrategicContext?.EntrepreneurPlan?.PreferResourceFacilitiesForStackBase == true &&
                                    facilityDef != null && ctx.Round <= 4 &&
                                    facilityDef.OnBuiltReward != null && facilityDef.OnBuiltReward.Enumerate().Any(kv => kv.Value > 0))
                                {
                                    buildStratBonus += 4.5;
                                }

                                // 3) 资源/金券转直分推进 + 溢余/尾盘作废金券向高直分设施的变现折算（终局金券 = 0 分）
                                if (consBuild != null &&
                                    consBuild.ScoreConversionBoost > 0.0 &&
                                    (facilityDef?.Score ?? 0) >= (ctx.Round >= 7 ? 1 : 2))
                                {
                                    double convMult = payMode == BuildFacilityService.PaymentModeGold ? ftBuild.BuildScoreConvPrimaryMult : ftBuild.BuildScoreConvSecondaryMult;
                                    buildStratBonus += consBuild.ScoreConversionBoost * convMult;
                                }
                                if (payMode == BuildFacilityService.PaymentModeGold &&
                                    facilityDef != null &&
                                    facilityDef.GoldVoucherCost > 0 &&
                                    (facilityDef.Score >= 1 || hasEntry))
                                {
                                    buildStratBonus += YC.AI.Strategic.StrategicContextService.ComputeExcessBuildGoldLiquidationBonus(
                                        consBuild, ftBuild, ctx.ValueProfile, ctx.Round, curGoldNow, facilityDef.GoldVoucherCost, facilityDef.Score);
                                }
                                if (facFeat.IsWildcardRetirable)
                                {
                                    var l3Tuning = ctx.ValueProfile.Profile?.StrategicTuning;
                                    double wildEarly = l3Tuning?.WildcardBuildBonusEarly ?? 9.0;
                                    double wildLate = l3Tuning?.WildcardBuildBonusLate ?? 5.0;
                                    buildStratBonus += ctx.Round <= 6 ? wildEarly : wildLate;
                                    if (slot == 4 || slot == 1 || slot == 3 || slot == 5 || slot == 7)
                                        buildStratBonus += 2.0;
                                }
                                if (isOverlayBuild && boardPlanBuild?.PreferDeclareBeforeOverlay == true)
                                {
                                    bool isPrimaryReserved = boardPlanBuild.ReservedPrimarySlots != null &&
                                                             boardPlanBuild.ReservedPrimarySlots.Contains(slot);
                                    bool isDeclarableSlot = readyDeclarableSlots != null && readyDeclarableSlots.Contains(slot);
                                    if (isDeclarableSlot)
                                        buildStratBonus -= ftBuild.OverlayDeclarableSlotPenalty;
                                    else if (isPrimaryReserved && ctx.Round <= 5)
                                        buildStratBonus -= ftBuild.OverlayReservedSlotPenalty;
                                }
                                if (isOverlayBuild && ctx.StrategicContext?.EntrepreneurPlan != null)
                                {
                                    var epM = ctx.StrategicContext.EntrepreneurPlan;
                                    int slotStackDepth = ctx.View?.Map?.Facilities?.Count(f => f != null && f.PlayerId == ctx.PlayerId && f.CityBoardSlotIndex == slot) ?? 0;
                                    int maxStackDepth = 0;
                                    if (ctx.View?.Map?.Facilities != null)
                                    {
                                        maxStackDepth = ctx.View.Map.Facilities
                                            .Where(f => f != null && f.PlayerId == ctx.PlayerId && f.CityBoardSlotIndex >= 0)
                                            .GroupBy(f => f.CityBoardSlotIndex)
                                            .Select(g => g.Count())
                                            .DefaultIfEmpty(0)
                                            .Max();
                                    }
                                    if (epM.PreferTallSingleStack && slotStackDepth > 0)
                                    {
                                        if (slotStackDepth >= maxStackDepth)
                                            buildStratBonus += ftBuild.EntrepreneurBlueprintStackBonus + Math.Min(3, slotStackDepth) * 2.5;
                                        else
                                            buildStratBonus += 4.0;
                                    }
                                    else if (epM.PreferWideMultipleStacks && slotStackDepth > 0)
                                    {
                                        buildStratBonus += slotStackDepth == 1 ? 14.5 : -2.0;
                                    }
                                    else if (epM.HasBlueprintStackPlan && slotStackDepth > 0 && ctx.Round >= 3 && slotStackDepth >= maxStackDepth)
                                    {
                                        buildStratBonus += 6.0;
                                    }
                                }
                                if (boardPlanBuild?.HoldLowScoreUrbanizationForDualTowers == true &&
                                    facilityDef != null &&
                                    facilityDef.Score <= 1 &&
                                    string.Equals(facilityDef.Color?.Trim(), "yellow", StringComparison.OrdinalIgnoreCase))
                                {
                                    bool fromBlueprints = false;
                                    if (blueprintZoneIds != null && blueprintZoneIds.Count > 0)
                                    {
                                        if (expectedSourceZoneByItemId != null &&
                                            expectedSourceZoneByItemId.TryGetValue(facilityItemId, out string bzId))
                                        {
                                            fromBlueprints = blueprintZoneIds.Contains(bzId);
                                        }
                                        else if (ctx.View?.ItemZones?.Items != null)
                                        {
                                            fromBlueprints = ctx.View.ItemZones.Items.Any(it =>
                                                it != null && string.Equals(it.ItemId, facilityItemId, StringComparison.Ordinal) &&
                                                blueprintZoneIds.Contains(it.ZoneId));
                                        }
                                    }
                                    if (fromBlueprints)
                                        buildStratBonus -= 10.0;
                                }

                                CandidateEffectSummary slotEntryBonus = payParsedEntryBonus;
                                bool slotEntryQuantified = payEntryQuantified;
                                if (hasEntry && (slotSensitiveEntry || (isOverlayBuild && facFeat.HasExtraBuild)))
                                {
                                    slotEntryBonus = null;
                                    slotEntryQuantified = false;
                                    if (ctx.EntFacValuation.TryEvaluateFacilityEntry(
                                            previewState, ctx.View, ctx.PlayerId, ctx.Round, facilityDef.FacilityId, ctx.ValueProfile,
                                            out var sSum, out double sVal,
                                            overflowActionValue: overflowVal,
                                            sourceSlotIndex: slot,
                                            pendingCostDelta: negCostDelta,
                                            extraOccupiedBoardSlots: isOverlayBuild ? 0 : 1,
                                            excludeFacilityItemId: facilityItemId) &&
                                        sSum != null &&
                                        (sSum.CoverageLevel == ValuationCoverageLevel.Full || sVal >= 8.0))
                                    {
                                        slotEntryBonus = sSum;
                                        slotEntryQuantified = true;
                                    }
                                }

                                var buildSummary = new CandidateEffectSummary
                                {
                                    SourceCategory = hasEntry ? "facility.entry_effect" : "build_facility",
                                    SourceDefinitionId = defId,
                                    FacilityDefinitionId = defId,
                                    CityBoardSlotIndex = slot,
                                    IsOverlayBuild = isOverlayBuild,
                                    SelfDelta = selfDelta,
                                    MechanismScoreBonus = buildStratBonus,
                                    ConsumesMainAction = true,
                                    CoverageLevel = facilityDef == null || (hasEntry && !slotEntryQuantified) ? ValuationCoverageLevel.Partial : ValuationCoverageLevel.Full,
                                    CoverageGaps = hasEntry && !slotEntryQuantified ? new List<string> { "facility_entry:" + defId } : new List<string>()
                                };
                                if (slotEntryBonus != null)
                                {
                                    EffectSpecValuationAnalyzer.MergeSummary(buildSummary, slotEntryBonus);
                                }
                                output.Add(new BotCandidate
                                {
                                    CandidateId = $"build:{facilityItemId}:{payMode}:{slot}",
                                    Category = "build_facility",
                                    CommandKind = GameCommandKind.BuildFacility,
                                    Command = cmd,
                                    SourceId = facilityItemId,
                                    TargetId = slot.ToString(CultureInfo.InvariantCulture),
                                    KnownCost = costDelta,
                                    EffectSummary = buildSummary
                                });
                            }
                        }

                        if (!anyPayValid && unaffordableOut != null && facilityDef != null && ctx.Self?.Resources != null)
                        {
                            bool hasEmptySlot = observedSlots != null
                                ? observedSlots.Values.Any(s => s != null && !s.IsOverlay)
                                : (ctx.View?.Map?.Facilities?.Count(f => f != null && f.PlayerId == ctx.PlayerId) ?? 0) < BuildFacilityService.CityBoardSlotCount;
                            if (hasEmptySlot)
                            {
                                var inv = ctx.Self.Resources;
                                var effCost = q.GetEffectiveResourceCost(facilityItemId) ?? facilityDef.ResourceCost;
                                int reqOri = Math.Max(0, (effCost?.Get(ResourceType.Originium) ?? 0) - inv.Originium);
                                int reqSh = Math.Max(0, (effCost?.Get(ResourceType.OriginiumShard) ?? 0) - inv.OriginiumShard);
                                int reqIr = Math.Max(0, (effCost?.Get(ResourceType.Iron) ?? 0) - inv.Iron);
                                int reqPure = Math.Max(0, (effCost?.Get(ResourceType.PureOriginium) ?? 0) - inv.PureOriginium);
                                int sumBasicGap = reqOri + reqSh + reqIr + reqPure;
                                int reqGold = facilityDef.GoldVoucherCost > 0 ? Math.Max(0, facilityDef.GoldVoucherCost - inv.GoldVoucher) : 0;

                                if ((sumBasicGap > 0 && sumBasicGap <= 3) || (reqGold > 0 && reqGold <= 8))
                                {
                                    var prospDelta = new AssetDelta
                                    {
                                        Score = facilityDef.Score,
                                        Originium = -(effCost?.Get(ResourceType.Originium) ?? 0),
                                        OriginiumShard = -(effCost?.Get(ResourceType.OriginiumShard) ?? 0),
                                        Iron = -(effCost?.Get(ResourceType.Iron) ?? 0),
                                        PureOriginium = -(effCost?.Get(ResourceType.PureOriginium) ?? 0)
                                    };
                                    double prospVal = ctx.ValueProfile.EvaluateDelta(prospDelta, ctx.Round, false).TotalValue +
                                                      ctx.ValueProfile.Profile.BuildFacilityBoardProgressBonus;
                                    var stFit = ctx.StyleEvaluator.EvaluateBestSlotForFacility(
                                        ctx.View, ctx.PlayerId, facilityDef.FacilityId,
                                        ctx.StrategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty,
                                        ctx.PublicDefinitions, ctx.StrategicContext?.StyleBoardPlan, ctx.ValueProfile.Profile?.FormulaTuning);
                                    if (stFit != null)
                                        prospVal += stFit.BonusScore * (stFit.ImmediateDeclarationReady ? 1.0 : ctx.ValueProfile.Profile.CityStyleGapScale);
                                    if (facilityDef.HasEntryEffect) prospVal += 10.0;

                                    if (sumBasicGap > 0 && sumBasicGap <= 3)
                                    {
                                        unaffordableOut.Add(new UnlockFacilityShortfall
                                        {
                                            NeedOri = reqOri,
                                            NeedShard = reqSh,
                                            NeedIron = reqIr,
                                            NeedPure = reqPure,
                                            ProspectiveValue = prospVal
                                        });
                                    }
                                    if (reqGold > 0 && reqGold <= 8)
                                    {
                                        unaffordableOut.Add(new UnlockFacilityShortfall
                                        {
                                            NeedGold = reqGold,
                                            ProspectiveValue = prospVal
                                        });
                                    }
                                }
                            }
                        }
                    }
                    return 0;
                });
            }
            catch (InvalidOperationException ex) when (ex.Message == "facility_query_registry_required" || ex.Message == "facility_built_facts_source_missing")
            {
                // 无 EffectRegistry 注入时的安全回退
            }
        }

        internal static void EnumerateAbilityActionCandidates(
            CandidateEvaluationContext ctx,
            bool quickOnly,
            List<BotCandidate> output,
            IReadOnlyList<AbilityActionOption> abilityOptionsOverride = null)
        {
            ctx.EnsureDynamicPricingBound();
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            var preview = ctx.PreviewStateOrNull;
            var abilityList = abilityOptionsOverride ?? ctx.Observation?.AbilityActions;
            if (abilityList == null) return;

            foreach (var ability in abilityList)
            {
                bool isQuick = string.Equals(ability.EntryKind, "quick", StringComparison.OrdinalIgnoreCase);
                bool isSpecial = string.Equals(ability.EntryKind, "special", StringComparison.OrdinalIgnoreCase);
                if (quickOnly && !isQuick) continue;

                var cmd = AbilityActionCommand.Create(playerId, ability);
                string defId = ability.SourceRef?.DefinitionId ?? string.Empty;
                string abilityId = ability.SourceRef?.AbilityId ?? string.Empty;
                string actionId = ability.ActionId ?? string.Empty;

                var summary = new CandidateEffectSummary
                {
                    SourceDefinitionId = defId,
                    ConsumesMainAction = isSpecial
                };

                bool isCityStyleSource = defId.IndexOf("city_style", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isUpgrade = !isCityStyleSource &&
                                 (actionId.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  abilityId.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0);
                bool isEnterpriseSpecial = !isCityStyleSource &&
                                           (abilityId.IndexOf(".special", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            actionId.IndexOf("enterprise.special", StringComparison.OrdinalIgnoreCase) >= 0) &&
                                           defId.IndexOf("enterprise", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isCharacterUse = ability.UsesCharacterModeViewer ||
                                      string.Equals(actionId, "character.use", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(abilityId, "character.use", StringComparison.OrdinalIgnoreCase) ||
                                      actionId.EndsWith(".use", StringComparison.OrdinalIgnoreCase) &&
                                      view.Characters?.Any(c => c != null && string.Equals(c.ItemId, ability.SourceRef?.ItemId, StringComparison.Ordinal)) == true;

                if (isUpgrade)
                {
                    summary.SourceCategory = "enterprise.upgrade";
                    summary.SelfDelta.EnterpriseUpgradeCount = 1;
                    summary.MechanismScoreBonus += ctx.GetEnterpriseUpgradeProgressionDelta(1);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                }
                else if (isEnterpriseSpecial)
                {
                    summary.SourceCategory = "enterprise.special";
                    double bestSpecVal = ctx.EntFacValuation.EvaluateBestAffordableEnterpriseSpecialValue(
                        preview, view, playerId, ctx.GetPlayerEnterpriseStates(), ctx.ValueProfile, ctx.StrategicContext, out bool hasAffordableSpec, topCount: 1);
                    summary.MechanismScoreBonus += hasAffordableSpec ? bestSpecVal : -20.0;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                }
                else if (isCharacterUse)
                {
                    summary.SourceCategory = "ability_action:quick";
                    summary.MechanismScoreBonus = EvaluateCharacterUseTimingScore(ctx, preview, defId, ability.SourceRef?.ItemId ?? string.Empty);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                }
                else
                {
                    summary.SourceCategory = isQuick ? "ability_action:quick" : "ability_action";
                    bool analyzed = false;
                    var combinedSpecs = new List<EffectSpec>();

                    double overflowVal = ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;

                    // 1. 优先消费动作级结构化估值预览（PreviewValuation / valuationPreviews），再从 EffectRegistry 实时预览 entryCost + body + entryAfterEffects 的 EffectSpec 树
                    if (ctx.EffectRegistry != null && preview != null && !string.IsNullOrEmpty(actionId) &&
                        ctx.EffectRegistry.TryPreviewStructuredValuation(
                            preview, playerId, actionId, out var actionVpNode,
                            sourceItemId: ability.SourceRef?.ItemId ?? string.Empty,
                            activeFaceId: ability.SourceRef?.ActiveFaceId ?? string.Empty) &&
                        actionVpNode != null)
                    {
                        var vpSum = ctx.SpecAnalyzer.AnalyzePreviewNode(
                            actionVpNode, view, playerId, ctx.Round, ctx.ValueProfile,
                            isCleanupContext: false, cacheKey: "ab_vp:" + ability.OptionId,
                            sourceCategory: summary.SourceCategory, sourceDefinitionId: defId,
                            effectRegistry: ctx.EffectRegistry, previewState: preview,
                            overflowActionValue: overflowVal);
                        if (vpSum != null && vpSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            EffectSpecValuationAnalyzer.MergeSummary(summary, vpSum);
                            analyzed = true;
                        }
                    }

                    if (!analyzed && ctx.EffectRegistry != null && preview != null && ability.SourceRef != null && !string.IsNullOrEmpty(actionId) &&
                        ctx.EffectRegistry.TryPreviewAbilityActionSpecs(preview, ability.SourceRef, actionId, null, out var costSpecs, out var bodySpecs, out var afterSpecs))
                    {
                        var specStageSummary = new CandidateEffectSummary();
                        var stageSpecs = new List<EffectSpec>();
                        bool specStageHasCov = false;
                        if (costSpecs != null && costSpecs.Count > 0)
                        {
                            var costSum = ctx.SpecAnalyzer.AnalyzeSpecs(costSpecs, view, playerId, ctx.Round, ctx.ValueProfile, defaultAsCost: true, cacheKey: "ab_cost:" + ability.OptionId,
                                effectRegistry: ctx.EffectRegistry, previewState: preview, overflowActionValue: overflowVal);
                            EffectSpecValuationAnalyzer.MergeSummary(specStageSummary, costSum);
                            stageSpecs.AddRange(costSpecs);
                            specStageHasCov = true;
                        }
                        if (bodySpecs != null && bodySpecs.Count > 0)
                        {
                            bool singleConditionBody = (costSpecs == null || costSpecs.Count == 0) &&
                                                       bodySpecs.Count == 1 &&
                                                       bodySpecs[0] != null &&
                                                       bodySpecs[0].EffectTypeId == EffectTypeIds.Condition;
                            var bodySum = ctx.SpecAnalyzer.AnalyzeSpecs(bodySpecs, view, playerId, ctx.Round, ctx.ValueProfile, cacheKey: "ab_body:" + ability.OptionId,
                                effectRegistry: ctx.EffectRegistry, previewState: preview, preserveDirectConditionNetValue: singleConditionBody, overflowActionValue: overflowVal,
                                outerConsumesMainAction: isSpecial);
                            EffectSpecValuationAnalyzer.MergeSummary(specStageSummary, bodySum);
                            stageSpecs.AddRange(bodySpecs);
                            specStageHasCov = bodySum.CoverageLevel != ValuationCoverageLevel.Uncovered || specStageHasCov;
                        }
                        if (afterSpecs != null && afterSpecs.Count > 0)
                        {
                            var afterSum = ctx.SpecAnalyzer.AnalyzeSpecs(afterSpecs, view, playerId, ctx.Round, ctx.ValueProfile, cacheKey: "ab_after:" + ability.OptionId,
                                effectRegistry: ctx.EffectRegistry, previewState: preview, overflowActionValue: overflowVal);
                            EffectSpecValuationAnalyzer.MergeSummary(specStageSummary, afterSum);
                            stageSpecs.AddRange(afterSpecs);
                            specStageHasCov = true;
                        }

                        bool isPartialCostOnly = specStageHasCov && (bodySpecs == null || bodySpecs.Count == 0);
                        if ((!specStageHasCov || isPartialCostOnly) && !string.IsNullOrEmpty(abilityId) &&
                            ctx.EffectRegistry.TryPreviewStructuredValuation(
                                preview, playerId, abilityId, out var abVpNode,
                                sourceItemId: ability.SourceRef?.ItemId ?? string.Empty,
                                activeFaceId: ability.SourceRef?.ActiveFaceId ?? string.Empty) &&
                            abVpNode != null)
                        {
                            var abVpSum = ctx.SpecAnalyzer.AnalyzePreviewNode(
                                abVpNode, view, playerId, ctx.Round, ctx.ValueProfile,
                                isCleanupContext: false, cacheKey: "ab_vp_id:" + ability.OptionId,
                                sourceCategory: summary.SourceCategory, sourceDefinitionId: defId,
                                effectRegistry: ctx.EffectRegistry, previewState: preview,
                                overflowActionValue: overflowVal);
                            if (abVpSum != null && abVpSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                            {
                                EffectSpecValuationAnalyzer.MergeSummary(summary, abVpSum);
                                analyzed = true;
                            }
                        }

                        if (!analyzed && specStageHasCov)
                        {
                            EffectSpecValuationAnalyzer.MergeSummary(summary, specStageSummary);
                            combinedSpecs.AddRange(stageSpecs);
                            analyzed = true;
                        }
                    }

                    SpecialActionDefinition matchedSpecial = ctx.PublicDefinitions?.SpecialActions?.FirstOrDefault(sa =>
                        sa != null && (string.Equals(sa.SpecialActionId, actionId, StringComparison.Ordinal) ||
                                       (!string.IsNullOrEmpty(defId) && string.Equals(sa.CityStyleId, defId, StringComparison.Ordinal))));
                    if (matchedSpecial != null)
                    {
                        if (!analyzed)
                        {
                            if (matchedSpecial.FixedCost != null)
                            {
                                foreach (var kv in matchedSpecial.FixedCost.Enumerate())
                                    if (kv.Value > 0) { summary.SelfDelta.AddResource(kv.Key, -kv.Value); analyzed = true; }
                            }
                            if (matchedSpecial.FlexibleOriginiumAndIronCost > 0)
                            {
                                summary.SelfDelta.Originium -= matchedSpecial.FlexibleOriginiumAndIronCost;
                                analyzed = true;
                            }
                            if (matchedSpecial.ExtraMainActionCount > 0)
                            {
                                summary.SelfDelta.MainActionCount += matchedSpecial.ExtraMainActionCount;
                                summary.IncludesWholeActionBudget = true;
                                analyzed = true;
                            }
                            if (matchedSpecial.FreeMoveCount > 0)
                            {
                                summary.SelfDelta.PlaceInfluenceCount += matchedSpecial.FreeMoveCount;
                                summary.MechanismScoreBonus += matchedSpecial.FreeMoveCount * 8.0;
                                analyzed = true;
                            }
                        }
                        if (matchedSpecial.LocksCharacterCard &&
                            ctx.Self != null &&
                            !ctx.Self.UsedCharacterThisRound &&
                            ctx.Self.HasCoveredCharacterCard &&
                            view != null)
                        {
                            bool resolvedChar = TryResolveAvailableCoveredCharacter(ctx, out string lockCoveredId, out string lockCharDefId);
                            if (view.Phase == GamePhase.ActionRound1)
                            {
                                // AR1 锁角色牌后 AR2 仍可出牌；仅当 AR1 存在当轮过期双发授权时计入失去副模式的机会成本
                                if (HasActionRoundScopedDoubleUseRule(view, playerId) && resolvedChar)
                                {
                                    double sVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                                        preview, view, playerId, lockCharDefId, CharacterEffectModes.Strategy, ctx.ValueProfile, ctx.StrategicContext, lockCoveredId, checkCurrentAffordability: true);
                                    double tVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                                        preview, view, playerId, lockCharDefId, CharacterEffectModes.Tactic, ctx.ValueProfile, ctx.StrategicContext, lockCoveredId, checkCurrentAffordability: true);
                                    summary.MechanismScoreBonus -= Math.Max(0.0, Math.Min(sVal, tVal));
                                }
                            }
                            else if (view.Phase == GamePhase.ActionRound2)
                            {
                                double lostCharVal = 0.0;
                                if (resolvedChar)
                                {
                                    double sVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                                        preview, view, playerId, lockCharDefId, CharacterEffectModes.Strategy, ctx.ValueProfile, ctx.StrategicContext, lockCoveredId, checkCurrentAffordability: true);
                                    double tVal = ctx.CapabilityInspector.EstimateCharacterModeValue(
                                        preview, view, playerId, lockCharDefId, CharacterEffectModes.Tactic, ctx.ValueProfile, ctx.StrategicContext, lockCoveredId, checkCurrentAffordability: true);
                                    double bestNow = Math.Max(sVal, tVal);
                                    lostCharVal = HasActiveActionRoundCharacterDoubleUse(view, playerId)
                                        ? Math.Max(bestNow, sVal + tVal)
                                        : bestNow;
                                }
                                summary.MechanismScoreBonus -= lostCharVal;
                            }
                        }
                    }

                    if (analyzed)
                    {
                        bool canAffordSpecial = summary.MechanismScoreBonus > -30.0 &&
                                                EffectSpecValuationAnalyzer.CanAffordDelta(ctx.Self?.Resources, summary.SelfDelta);
                        if (!canAffordSpecial)
                        {
                            if (summary.MechanismScoreBonus > -30.0)
                                summary.MechanismScoreBonus -= 60.0;
                        }
                        else
                        {
                            if (matchedSpecial != null && !string.IsNullOrEmpty(matchedSpecial.CityStyleId))
                            {
                                var stOvAct = ctx.ValueProfile.Profile?.ResolveCityStyleOverlay(matchedSpecial.CityStyleId);
                                if (stOvAct != null && Math.Abs(stOvAct.SpecialActionPriorityMult - 1.0) > 1e-6)
                                {
                                    bool isWrappedMain = summary.IncludesWholeActionBudget &&
                                                         summary.ConsumesMainAction &&
                                                         summary.SelfDelta != null &&
                                                         summary.SelfDelta.MainActionCount > 0;
                                    double rawNetVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                                        summary, ctx.ValueProfile, view, playerId, ctx.Round,
                                        ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0);
                                    // 1 换 1 包装主行动（如核心商业区/拓荒指挥中枢/源石工业中枢第 1 动）仅缩放样式增量，严禁把内嵌主行动本体打折成严格劣解
                                    double baseActVal = isWrappedMain
                                        ? Math.Max(0.0, rawNetVal - ctx.ValueProfile.GetEffectValue("action.main", ctx.Round))
                                        : Math.Max(4.0, rawNetVal);
                                    summary.MechanismScoreBonus += (Math.Max(0.20, stOvAct.SpecialActionPriorityMult) - 1.0) * baseActVal;
                                }
                            }
                            if (summary.SelfDelta.EnterpriseUpgradeCount > 0)
                            {
                                summary.MechanismScoreBonus += ctx.GetEnterpriseUpgradeProgressionDeltaForSummary(summary, isExtraAcquisition: true, isImmediateExecution: true);
                            }
                            if (summary.SelfDelta.EnterpriseSpecialCount > 0)
                            {
                                double staticSpec = summary.SelfDelta.EnterpriseSpecialCount * ctx.ValueProfile.GetEffectValue("enterprise.special", ctx.Round);
                                double realSpec = ctx.EntFacValuation.EvaluateBestAffordableEnterpriseSpecialValue(
                                    preview, view, playerId, ctx.GetPlayerEnterpriseStates(), ctx.ValueProfile, ctx.StrategicContext,
                                    out bool hasSpec,
                                    topCount: summary.SelfDelta.EnterpriseSpecialCount,
                                    bonusLevelsBeforeSpecial: summary.SelfDelta.EnterpriseUpgradeCount);
                                if (!hasSpec && summary.SelfDelta.EnterpriseUpgradeCount > 0)
                                {
                                    realSpec = 12.0;
                                }
                                summary.MechanismScoreBonus += (realSpec - staticSpec);
                            }
                        }
                        if (summary.GrantsActionRoundCharacterDoubleUse)
                        {
                            if (summary.ActionRoundDoubleUseFallbackAdded)
                            {
                                summary.MechanismScoreBonus -= 10.0;
                                summary.ActionRoundDoubleUseFallbackAdded = false;
                            }
                            if (TryResolveAvailableCoveredCharacter(ctx, out string coveredId, out string charDefId))
                            {
                                double stratNow = ctx.CapabilityInspector.EstimateCharacterModeValue(
                                    preview, view, playerId, charDefId, CharacterEffectModes.Strategy, ctx.ValueProfile, ctx.StrategicContext, coveredId, checkCurrentAffordability: true);
                                double tactNow = ctx.CapabilityInspector.EstimateCharacterModeValue(
                                    preview, view, playerId, charDefId, CharacterEffectModes.Tactic, ctx.ValueProfile, ctx.StrategicContext, coveredId, checkCurrentAffordability: true);
                                double secondModeVal = Math.Max(0.0, Math.Min(stratNow, tactNow));
                                bool willBurnInAr1 = false;
                                if (view != null && view.Phase == GamePhase.ActionRound1)
                                {
                                    double holdThreshold = ComputeAr1CharacterHoldThreshold(ctx, preview, charDefId, Math.Max(stratNow, tactNow));
                                    if (stratNow + tactNow < holdThreshold)
                                    {
                                        willBurnInAr1 = true;
                                    }
                                }
                                if (!willBurnInAr1)
                                {
                                    summary.MechanismScoreBonus += secondModeVal;
                                }
                            }
                        }
                        ApplyEntrepreneurAbilitySynergy(ctx, defId, abilityId, actionId, isQuick, combinedSpecs, summary);
                        if (isSpecial && isCityStyleSource)
                        {
                            var variation = ctx.StrategicContext?.TempoVariation;
                            if (variation?.Kind == TempoVariationKind.CompositePowerRush &&
                                string.Equals(defId, variation.TargetStyleId, StringComparison.Ordinal) &&
                                ctx.Round <= 3)
                            {
                                summary.MechanismScoreBonus += 3.0;
                            }
                            if (ctx.Self?.DeclaredCityStyles != null && ctx.Self.InfluenceSupply >= 2)
                            {
                                int sameStyleDeclared = ctx.Self.DeclaredCityStyles.Count(d =>
                                    d != null && string.Equals(d.CityStyleId, defId, StringComparison.Ordinal));
                                if (sameStyleDeclared >= 3)
                                    summary.MechanismScoreBonus += (ctx.ValueProfile.Profile?.FormulaTuning?.MultiStyleSpecial3xBonus ?? 7.0);
                                else if (sameStyleDeclared == 2)
                                    summary.MechanismScoreBonus += (ctx.ValueProfile.Profile?.FormulaTuning?.MultiStyleSpecial2xBonus ?? 4.0);
                            }
                            if (ctx.Round <= 6 && ctx.Self?.DeclaredCityStyles != null)
                            {
                                var finiteDecl = ctx.Self.DeclaredCityStyles.FirstOrDefault(d =>
                                    d != null &&
                                    string.Equals(d.CityStyleId, defId, StringComparison.Ordinal) &&
                                    (d.MarkerArea == CityStyleMarkerAreas.UsesTwo || d.MarkerArea == CityStyleMarkerAreas.UsesOne));
                                if (finiteDecl != null)
                                {
                                    var ftFin = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                                    double prelimNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                                        summary, ctx.ValueProfile, view, playerId, ctx.Round, overflowVal);
                                    if (finiteDecl.MarkerArea == CityStyleMarkerAreas.UsesTwo && ctx.Round <= 4 && prelimNet < ftFin.Finite2UseSaveNetThreshold)
                                        summary.MechanismScoreBonus -= ftFin.Finite2UseSavePenalty;
                                    else if (finiteDecl.MarkerArea == CityStyleMarkerAreas.UsesOne && ctx.Round <= 6 && prelimNet < ftFin.Finite1UseSaveNetThreshold)
                                        summary.MechanismScoreBonus -= ftFin.Finite1UseSavePenalty;
                                }
                            }
                        }
                        summary.CoverageLevel = ValuationCoverageLevel.Full;
                    }
                    else
                    {
                        summary.CoverageLevel = ValuationCoverageLevel.Partial;
                        summary.CoverageGaps.Add((isQuick ? "quick_ability:" : "ability_action:") + (string.IsNullOrEmpty(abilityId) ? ability.OptionId : abilityId));
                    }
                }

                output.Add(new BotCandidate
                {
                    CandidateId = "ability:" + ability.OptionId,
                    Category = "ability_action",
                    CommandKind = GameCommandKind.InvokeSettlementOption,
                    Command = cmd,
                    SourceId = defId,
                    EffectSummary = summary
                });
            }
        }

        private static void ApplyEntrepreneurAbilitySynergy(
            CandidateEvaluationContext ctx,
            string defId,
            string abilityId,
            string actionId,
            bool isQuick,
            IList<EffectSpec> specs,
            CandidateEffectSummary summary)
        {
            var entPlan = ctx.StrategicContext?.EntrepreneurPlan;
            if (entPlan == null) return;

            bool isEntSource = ((abilityId ?? string.Empty).StartsWith("entrepreneur.", StringComparison.OrdinalIgnoreCase) ||
                                (defId ?? string.Empty).StartsWith("entrepreneur.", StringComparison.OrdinalIgnoreCase));
            var entL3 = ctx.ValueProfile.Profile?.ActiveEntrepreneurTuning;
            if (entL3 != null && Math.Abs(entL3.AbilityActionFocusBonus) > 1e-6 && isEntSource)
            {
                summary.MechanismScoreBonus += entL3.AbilityActionFocusBonus;
            }

            if (entPlan.HasTacticalCommandEngine)
            {
                bool isQuickTactic = isQuick || (actionId ?? string.Empty).EndsWith(".quick", StringComparison.OrdinalIgnoreCase);
                if (entPlan.HasCleanupTacticReplay && isQuickTactic && isEntSource)
                {
                    if (entPlan.CurrentCommandCount <= 2 && ctx.View?.Phase != GamePhase.Cleanup)
                        summary.MechanismScoreBonus -= 3.5;
                    else if (entPlan.CurrentCommandCount >= 4)
                        summary.MechanismScoreBonus += 3.5;
                }
                if (entPlan.NeedInfluenceMajoritySprint &&
                    (summary.SelfDelta.PlaceInfluenceCount > 0 || summary.SelfDelta.RemoveInfluenceCount > 0 ||
                     HasSpecType(specs, InfluenceEffectTypeIds.PlaceInfluence) || HasSpecType(specs, InfluenceEffectTypeIds.RemoveInfluence)))
                {
                    summary.MechanismScoreBonus += 5.5;
                }
            }

            if (entPlan.HasPrestigeEngine &&
                entPlan.HasQuickInvestmentAction &&
                isQuick &&
                ctx.Round >= 7 &&
                entPlan.CurrentPrestigeCount >= 3 &&
                (ctx.Self?.Resources?.GoldVoucher ?? 0) >= Math.Max(2, entPlan.CleanupInvestmentGoldReserve) &&
                isEntSource)
            {
                summary.MechanismScoreBonus += 6.5;
            }

            if (specs == null || specs.Count == 0) return;

            bool touchesFacilityMove = HasSpecType(specs, LuaDomainEffectTypeIds.MoveFacilityCard) ||
                                       HasSpecType(specs, FacilityEntryEffectTypeIds.Build);
            bool touchesInfluenceMoveOrRemove = HasSpecType(specs, InfluenceEffectTypeIds.MoveInfluence) ||
                                                HasSpecType(specs, InfluenceEffectTypeIds.RemoveInfluence) ||
                                                HasSpecType(specs, InfluenceEffectTypeIds.ReplaceInfluence);

            if (entPlan.HasBlueprintStackPlan && entPlan.WaitForCoreTowersBeforeBlueprintBuild && touchesFacilityMove)
            {
                summary.MechanismScoreBonus -= 8.0;
            }
            if (entPlan.HasGangRecycleLoop)
            {
                if (entPlan.DeployedGangCount > 0 &&
                    (summary.SelfDelta.RemoveOwnInfluenceCount > 0 || HasSpecType(specs, InfluenceEffectTypeIds.RemoveInfluence)) &&
                    (ctx.Self?.InfluenceSupply ?? 0) > 0)
                {
                    // 保罗帮派棋子离场后自动在城市补充普通影响力（抵消移除己方影响力的 -10 惩罚）
                    summary.MechanismScoreBonus += 10.0;
                }
                if (touchesInfluenceMoveOrRemove)
                {
                    if (entPlan.DeployedGangCount > 0) summary.MechanismScoreBonus += 8.0;
                    else if (entPlan.NonGangAtCityCount >= 2) summary.MechanismScoreBonus += 5.5;

                    if (entPlan.HasGangHarvestAction &&
                        entPlan.DeployedGangCount >= 2 &&
                        entPlan.NonGangAtCityCount >= 2 &&
                        (summary.SelfDelta.RemoveOwnInfluenceCount > 0 || HasSpecType(specs, InfluenceEffectTypeIds.RemoveInfluence)))
                    {
                        summary.MechanismScoreBonus += 3.5 * Math.Min(4, entPlan.DeployedGangCount);
                    }
                }
            }
        }

        private static bool HasSpecType(IList<EffectSpec> specs, string targetType)
        {
            if (specs == null) return false;
            foreach (var sp in specs)
            {
                if (sp == null) continue;
                if (string.Equals(sp.EffectTypeId, targetType, StringComparison.Ordinal)) return true;
                if (HasSpecType(sp.Children, targetType)) return true;
                if (sp.NestedEffectGroups != null && sp.NestedEffectGroups.Any(g => HasSpecType(g, targetType))) return true;
            }
            return false;
        }

        private static bool TryResolveAvailableCoveredCharacter(
            CandidateEvaluationContext ctx,
            out string coveredId,
            out string charDefId)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            coveredId = ctx.Self?.CoveredCharacterCardId ?? string.Empty;
            charDefId = !string.IsNullOrEmpty(coveredId)
                ? CandidateEvaluationContext.ResolveItemDefinitionId(view, coveredId)
                : string.Empty;
            if (string.IsNullOrEmpty(charDefId) && view?.Characters != null)
            {
                var availChar = view.Characters.FirstOrDefault(c => c != null && c.ControllerPlayerId == playerId && c.CanUse);
                if (availChar != null)
                {
                    coveredId = availChar.ItemId ?? string.Empty;
                    charDefId = !string.IsNullOrEmpty(availChar.DefinitionId)
                        ? availChar.DefinitionId
                        : CandidateEvaluationContext.ResolveItemDefinitionId(view, coveredId);
                }
            }
            return !string.IsNullOrEmpty(charDefId);
        }

        private static bool HasActionRoundScopedDoubleUseRule(GameStateView view, int playerId)
        {
            if (view == null || playerId <= 0 || view.Effects == null || view.Round < 1 ||
                (view.Phase != GamePhase.ActionRound1 && view.Phase != GamePhase.ActionRound2))
            {
                return false;
            }
            int curSeq = (view.Round - 1) * 2 + (view.Phase == GamePhase.ActionRound2 ? 2 : 1);
            foreach (var e in view.Effects)
            {
                if (e == null || e.PlayerId != playerId || e.Status != EffectNodeStatus.Completed ||
                    e.EffectTypeId != LuaDomainEffectTypeIds.SetCharacterDoubleUseRule)
                {
                    continue;
                }
                var exp = e.NormalizedArguments?.Properties?.FirstOrDefault(p => string.Equals(p.Name, "expiresActionRoundSequence", StringComparison.Ordinal))?.Value;
                if (exp != null && exp.Kind == NormalizedValueKind.Integer && exp.IntegerValue == curSeq)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasActiveActionRoundCharacterDoubleUse(GameStateView view, int playerId)
        {
            if (view == null || playerId <= 0) return false;
            if (view.StartPlayerId == playerId) return true;
            if (view.CharacterUses != null && view.CharacterUses.Any(u =>
                    u != null && u.ExecutingPlayerId == playerId && u.DoubleUseGranted && !u.Finished))
            {
                return true;
            }
            return HasActionRoundScopedDoubleUseRule(view, playerId);
        }

        private static double ComputeAr1CharacterHoldThreshold(
            CandidateEvaluationContext ctx,
            GameState previewState,
            string cardDefId,
            double bestNow)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            var vp = ctx.ValueProfile;
            var timing = ctx.StrategicContext?.CharacterTiming;
            double scale = Math.Max(0.0, vp.Profile?.Ar1CharacterHoldThresholdScale ?? 1.0);
            if (scale <= 1e-6) return 0.0;

            double holdThreshold = timing != null ? timing.BaseAr1HoldThreshold : (8.0 * scale);
            if (timing != null && timing.EnterpriseSpecialWaitBonus > 0.0 &&
                ctx.CapabilityInspector.CharacterContainsEnterpriseSpecial(previewState, view, playerId, cardDefId, vp))
            {
                if (!timing.HasAnyUnlockedEnterpriseSpecial)
                {
                    ctx.EntFacValuation.EvaluateBestAffordableEnterpriseSpecialValue(
                        previewState, view, playerId, ctx.GetPlayerEnterpriseStates(), vp, ctx.StrategicContext, out bool unlockedNow, topCount: 1);
                    if (!unlockedNow) holdThreshold += timing.EnterpriseSpecialWaitBonus;
                }
                else
                {
                    holdThreshold += timing.EnterpriseSpecialWaitBonus;
                }
            }
            if (timing != null && timing.ConsumptionWaitBonus > 0.0 && bestNow <= 6.0)
            {
                holdThreshold += timing.ConsumptionWaitBonus;
            }
            return holdThreshold;
        }

        private static double EvaluateCharacterUseTimingScore(
            CandidateEvaluationContext ctx,
            GameState previewState,
            string cardDefId,
            string cardInstanceId)
        {
            var view = ctx.View;
            int playerId = ctx.PlayerId;
            var vp = ctx.ValueProfile;

            double stratNow = ctx.CapabilityInspector.EstimateCharacterModeValue(
                previewState, view, playerId, cardDefId, CharacterEffectModes.Strategy, vp, ctx.StrategicContext, cardInstanceId, checkCurrentAffordability: true);
            double tactNow = ctx.CapabilityInspector.EstimateCharacterModeValue(
                previewState, view, playerId, cardDefId, CharacterEffectModes.Tactic, vp, ctx.StrategicContext, cardInstanceId, checkCurrentAffordability: true);
            double bestNow = Math.Max(stratNow, tactNow);
            bool doubleUseActive = HasActiveActionRoundCharacterDoubleUse(view, playerId);
            double charNowVal = doubleUseActive
                ? Math.Max(bestNow, stratNow + tactNow)
                : bestNow + Math.Min(stratNow, tactNow) * 0.10;

            bool isAr1 = view != null && view.Phase == GamePhase.ActionRound1;
            if (!isAr1) return charNowVal;

            double holdThreshold = ComputeAr1CharacterHoldThreshold(ctx, previewState, cardDefId, bestNow);
            if (holdThreshold <= 1e-6) return charNowVal;

            return charNowVal < holdThreshold ? charNowVal - holdThreshold : charNowVal;
        }
    }
}
