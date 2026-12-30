using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Application.Gameplay;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.AI.Adapters
{
    /// <summary>
    /// 路线选择（route_resource.selection）、城市移动（MoveCity）与地图探索（ExploreLocation）候选构建器。
    /// 严格保留全部原生 GameCommand 协议与 3 跳前沿 BFS。
    /// </summary>
    internal static class BotRouteCandidateBuilder
    {
        public static void EnumerateRouteSelectionCandidates(
            CandidateEvaluationContext ctx,
            InteractionView request,
            List<BotCandidate> output)
        {
            var clientState = ctx.ClientState;
            var readRes = ctx.RouteAuthority.TryRead(ctx.View, request, out var session, out var binding);
            if (!readRes.IsValid) return;

            var eligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(clientState, session, ctx.MapQuery)
                .Where(id => session.SelectableLocationUpperBound.Contains(id)).ToArray();

            var candidateIdSet = new HashSet<string>(request.CandidateIds ?? (IEnumerable<string>)Array.Empty<string>(), StringComparer.Ordinal);
            var prepared = ctx.RouteService.PrepareQuery(clientState, session, eligible);
            var oppScoreCache = new Dictionary<int, double>();

            string commit = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Commit);
            if (candidateIdSet.Contains(commit))
            {
                if (session.Purpose != RouteSelectionPurpose.Exploration || session.MaximumLocations > 1)
                {
                    EnumerateMultiLocationCollectionBundles(ctx, prepared, session, binding, request, candidateIdSet, oppScoreCache, commit, output);
                }
                else
                {
                    EnumerateSingleLocationRouteTargets(ctx, prepared, session, binding, request, candidateIdSet, oppScoreCache, commit, output);
                }

                if (session.MinimumLocations == 0)
                {
                    var empty = new RouteSelectionDraft(session.SessionId, 0, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<RouteRecipientChoice>(), "", true);
                    var emptyProj = ctx.RouteService.QueryPrepared(prepared, empty, computePlanDigest: false);
                    if (emptyProj.Validation.IsValid && emptyProj.Preview != null && emptyProj.Preview.FinalizationValidation.IsValid)
                    {
                        var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                        cmd.OptionIds.Add(commit);
                        output.Add(new BotCandidate
                        {
                            CandidateId = "route:empty_commit",
                            Category = "collect.route_select",
                            CommandKind = GameCommandKind.AnswerInteraction,
                            Command = cmd,
                            RequestId = request.InteractionId,
                            RequestKind = request.Kind,
                            OptionIds = new List<string> { commit },
                            EffectSummary = new CandidateEffectSummary
                            {
                                IsDeclineOrEnd = true,
                                SourceCategory = "collect_empty",
                                CoverageLevel = ValuationCoverageLevel.Full
                            }
                        });
                    }
                }
            }

            string cancel = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Cancel);
            if (session.AllowCancelBeforeCommit && candidateIdSet.Contains(cancel))
            {
                var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                cmd.OptionIds.Add(cancel);
                output.Add(new BotCandidate
                {
                    CandidateId = "route:cancel",
                    Category = "route_select.cancel",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    OptionIds = new List<string> { cancel },
                    EffectSummary = new CandidateEffectSummary
                    {
                        IsDeclineOrEnd = true,
                        IsOptional = true,
                        SourceCategory = "route_cancel",
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        public static void EnumerateMoveCityCandidates(
            CandidateEvaluationContext ctx,
            GameState clientState,
            List<BotCandidate> output,
            bool ignoreMovedThisRound = false)
        {
            string selfCityLoc = ctx.Self?.CityLocationId;
            if (string.IsNullOrEmpty(selfCityLoc) || (!ignoreMovedThisRound && ctx.Self.HasMovedCityThisRound)) return;

            int moveBaseCost = ctx.TravelCost.GetCityMoveBaseCost().OriginiumShard;
            int curShards = ctx.Self.Resources?.OriginiumShard ?? 0;
            bool hasAltMoveSource = curShards < moveBaseCost && ctx.CapabilityInspector.HasActivePaymentSubstitution(ctx.View, ctx.PlayerId);
            if (curShards < moveBaseCost && !hasAltMoveSource) return;

            var otherCities = new HashSet<string>(
                ctx.View.Players.Where(p => p.PlayerId != ctx.PlayerId && !string.IsNullOrEmpty(p.CityLocationId)).Select(p => p.CityLocationId),
                StringComparer.Ordinal);
            foreach (var adj in ctx.MapQuery.GetAdjacentLocations(selfCityLoc))
            {
                if (!adj.CanDockCity || otherCities.Contains(adj.LocationId)) continue;
                if (RedZoneAccessRule.IsClosed(clientState, ctx.MapQuery.Map, adj)) continue;
                string routeId = string.Empty;
                try { routeId = ctx.MapQuery.FindRoute(selfCityLoc, adj.LocationId).RouteId; }
                catch (ArgumentException) { }

                var cmd = new GameCommand
                {
                    PlayerId = ctx.PlayerId,
                    Kind = GameCommandKind.MoveCity,
                    TargetId = adj.LocationId
                };
                int ownSupply = Math.Max(0, ctx.Self?.InfluenceSupply ?? 0);
                output.Add(new BotCandidate
                {
                    CandidateId = "move_city:" + adj.LocationId,
                    Category = "move_city",
                    CommandKind = GameCommandKind.MoveCity,
                    Command = cmd,
                    TargetId = adj.LocationId,
                    KnownCost = new AssetDelta { OriginiumShard = moveBaseCost },
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "move_city",
                        TargetLocationId = adj.LocationId,
                        TargetRouteId = routeId,
                        SelfDelta = new AssetDelta
                        {
                            OriginiumShard = -moveBaseCost,
                            PlaceInfluenceCount = ownSupply > 0 ? 1 : 0
                        },
                        ConsumesMainAction = true,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        public static void EnumerateExploreCandidates(
            CandidateEvaluationContext ctx,
            GameState clientState,
            List<BotCandidate> output,
            bool ignoreMainActionBudget = false)
        {
            RouteSelectionSession expSession;
            RouteSelectionDraft expDraft;
            if (!ctx.RouteService.TryCreateExplorationPreview(clientState, ctx.PlayerId, out expSession, out expDraft, out _).IsValid)
            {
                if (!ignoreMainActionBudget || clientState == null || ctx.MapQuery?.Map == null)
                    return;
                var player = clientState.FindPlayer(ctx.PlayerId);
                if (player == null || string.IsNullOrEmpty(player.CityLocationId) || ctx.MapQuery.Map.MapId != clientState.MapId)
                    return;
                var seedSession = new RouteSelectionSession
                {
                    PlayerId = ctx.PlayerId,
                    Purpose = RouteSelectionPurpose.Exploration,
                    ActionContextId = "main_action"
                };
                var rawEligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(clientState, seedSession, ctx.MapQuery);
                if (rawEligible == null || rawEligible.Count == 0)
                    return;
                int rev = clientState.EffectRuntime?.StateRevision ?? ctx.View?.StateRevision ?? 0;
                string previewId = $"imm_explore_preview_{ctx.PlayerId}_{rev}";
                expSession = new RouteSelectionSession
                {
                    SessionId = previewId,
                    OwnerEffectId = string.Empty,
                    Purpose = RouteSelectionPurpose.Exploration,
                    PlayerId = ctx.PlayerId,
                    MapId = clientState.MapId,
                    StartLocationId = player.CityLocationId,
                    ActionContextId = "main_action",
                    OpenedAtStateRevision = rev,
                    StartGoldVoucherAmount = player.Resources?.GoldVoucher ?? 0,
                    BudgetBindingId = string.Empty,
                    SelectableLocationUpperBound = new List<string>(rawEligible),
                    MinimumLocations = 1,
                    MaximumLocations = 1,
                    AllowCancelBeforeCommit = true,
                    Stage = RouteSelectionStage.Selecting
                };
                expDraft = new RouteSelectionDraft(previewId, 0, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<RouteRecipientChoice>());
            }

            var eligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(clientState, expSession, ctx.MapQuery)
                .Where(id => expSession.SelectableLocationUpperBound.Contains(id)).ToArray();
            var prepared = ctx.RouteService.PrepareQuery(clientState, expSession, eligible);
            var oppScoreCache = new Dictionary<int, double>();
            var seenExp = new HashSet<string>(StringComparer.Ordinal);
            var visitedExpPaths = new HashSet<string>(StringComparer.Ordinal);
            var expQueue = new Queue<(List<string> Routes, List<RouteRecipientChoice> Recipients)>();
            expQueue.Enqueue((new List<string>(), new List<RouteRecipientChoice>()));
            visitedExpPaths.Add(string.Empty);

            int maxGoldHops = Math.Max(0, expSession.StartGoldVoucherAmount / Math.Max(1, RouteTollService.RouteCostGoldVoucher));
            int maxDepth = Math.Min(3, maxGoldHops);
            int maxStates = 24;
            int initialOutputCount = output.Count;
            int states = 0;
            while (expQueue.Count > 0 && states < maxStates)
            {
                var (routes, recipients) = expQueue.Dequeue();
                states++;
                var d = expDraft.WithSelection(routes, Array.Empty<string>(), recipients);
                var proj = ctx.RouteService.QueryPrepared(prepared, d, computePlanDigest: false);
                foreach (var loc in proj.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                {
                    if (!loc.IsReachableInOriginalDraft || !seenExp.Add(loc.LocationId)) continue;
                    var sel = expDraft.WithSelection(routes, new[] { loc.LocationId }, recipients);
                    var selProj = ctx.RouteService.QueryPrepared(prepared, sel, computePlanDigest: false);
                    if (!selProj.Validation.IsValid || selProj.Preview == null || !selProj.Preview.FinalizationValidation.IsValid)
                        continue;

                    var cmd = new GameCommand
                    {
                        PlayerId = ctx.PlayerId,
                        Kind = GameCommandKind.ExploreLocation,
                        TargetId = loc.LocationId
                    };
                    if (routes.Count > 0) cmd.Parameters[ExploreLocationCommandHandler.RouteIdsParameter] = string.Join(",", routes);
                    if (recipients.Count > 0)
                    {
                        cmd.Parameters[ExploreLocationCommandHandler.PaymentRecipientsParameter] =
                            string.Join(";", recipients.Select(r => r.RouteId + "=" + EncodeExploreRecipient(r.ReceiverSubjectKey)));
                    }

                    var cost = new AssetDelta { GoldVoucher = selProj.Preview?.PaymentPlan?.TotalGoldVoucherAmount ?? (recipients.Count * RouteTollService.RouteCostGoldVoucher) };
                    var summary = BuildMultiRouteSelectionSummary(ctx.View, expSession, new[] { loc.LocationId }, recipients, ctx.PlayerId, selProj.Preview?.PaymentPlan);
                    summary.SourceCategory = "explore_location";
                    summary.ConsumesMainAction = true;
                    output.Add(new BotCandidate
                    {
                        CandidateId = "explore:" + loc.LocationId,
                        Category = "explore_location",
                        CommandKind = GameCommandKind.ExploreLocation,
                        Command = cmd,
                        TargetId = loc.LocationId,
                        KnownCost = cost,
                        EffectSummary = summary
                    });
                }

                // 若 3 跳快速搜索结束仍未找到任何可探地点，自动放宽至玩家金券真实可达跳数上限，杜绝远端唯一未探点漏枚举
                int effectiveDepthCap = (output.Count == initialOutputCount && (expQueue.Count == 0 || states >= maxStates))
                    ? maxGoldHops
                    : maxDepth;
                if (effectiveDepthCap > maxDepth)
                {
                    maxDepth = effectiveDepthCap;
                    maxStates = 256;
                }

                if (routes.Count >= maxDepth) continue;
                int expAvailGold = proj.Budget?.AvailableSelectionGoldVoucherAmount ?? expSession.StartGoldVoucherAmount;
                int expProvGold = proj.ProvisionalGoldVoucherAmount;
                foreach (var nextRoute in (proj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>()))
                {
                    if (!nextRoute.IsFrontier || nextRoute.FreeReason != RouteFreeReason.None || !nextRoute.CanAffordIfCharged ||
                        expProvGold + nextRoute.TollGoldVoucherAmount > expAvailGold ||
                        routes.Contains(nextRoute.RouteId) || nextRoute.EligibleRecipients.Count == 0)
                        continue;
                    double tieRegW = ctx.ValueProfile?.Profile?.FormulaTuning?.OpponentTiedRegionWeight ?? 0.25;
                    var bestRec = SelectBestTollRecipient(ctx.View, ctx.MapQuery, ctx.PlayerId, nextRoute, null, oppScoreCache, tieRegW);
                    if (bestRec == null) continue;
                    var nr = new List<string>(routes) { nextRoute.RouteId };
                    string key = string.Join(",", nr.OrderBy(x => x, StringComparer.Ordinal));
                    if (!visitedExpPaths.Add(key)) continue;
                    var nrec = new List<RouteRecipientChoice>(recipients)
                    {
                        new RouteRecipientChoice(nextRoute.RouteId, bestRec.SubjectKey)
                    };
                    expQueue.Enqueue((nr, nrec));
                }
            }
        }

        private static RouteRecipient SelectBestTollRecipient(
            GameStateView view,
            IMapQueryService mapQuery,
            int selfPlayerId,
            RouteSelectionRouteOption route,
            Func<RouteRecipient, bool> isLegal = null,
            Dictionary<int, double> opponentScoreCache = null,
            double tiedRegionWeight = 0.25)
        {
            if (route?.EligibleRecipients == null || route.EligibleRecipients.Count == 0) return null;
            RouteRecipient best = null;
            double bestProjScore = double.PositiveInfinity;
            foreach (var rec in route.EligibleRecipients)
            {
                if (rec == null || (isLegal != null && !isLegal(rec))) continue;
                if (string.Equals(rec.SubjectKey, "bank", StringComparison.OrdinalIgnoreCase))
                    return rec;
                double oppScore = double.MaxValue / 2.0;
                if (!string.IsNullOrEmpty(rec.SubjectKey) &&
                    rec.SubjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(rec.SubjectKey.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) &&
                    pid != selfPlayerId)
                {
                    if (opponentScoreCache != null && opponentScoreCache.TryGetValue(pid, out double cachedOpp))
                    {
                        oppScore = cachedOpp;
                    }
                    else
                    {
                        var pl = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == pid);
                        oppScore = EstimateOpponentProjectedTotalScore(view, mapQuery, pl, tiedRegionWeight);
                        if (opponentScoreCache != null) opponentScoreCache[pid] = oppScore;
                    }
                }
                if (best == null || oppScore < bestProjScore)
                {
                    best = rec;
                    bestProjScore = oppScore;
                }
            }
            return best;
        }

        private static double EstimateOpponentProjectedTotalScore(
            GameStateView view,
            IMapQueryService mapQuery,
            PlayerStateView opp,
            double tiedRegionWeight = 0.25)
        {
            if (opp == null) return 0.0;
            double total = opp.Score;
            if (opp.Resources != null)
            {
                if (view != null && view.Round >= 8)
                {
                    total += opp.Resources.PureOriginium
                           + opp.Resources.Iron / 6
                           + opp.Resources.OriginiumShard / 8
                           + opp.Resources.Originium / 9
                           + opp.Resources.GoldVoucher * 0.01;
                }
                else
                {
                    total += opp.Resources.PureOriginium
                           + opp.Resources.Iron / 6.0
                           + opp.Resources.OriginiumShard / 8.0
                           + opp.Resources.Originium / 9.0
                           + opp.Resources.GoldVoucher * 0.01;
                }
            }
            if (mapQuery?.Map?.Regions != null && view != null)
            {
                foreach (var reg in mapQuery.Map.Regions)
                {
                    if (reg == null || reg.ScoreValue <= 0) continue;
                    var locSet = new HashSet<string>(reg.LocationIds ?? new List<string>(), StringComparer.Ordinal);
                    var counts = new Dictionary<int, int>();
                    if (view.Map?.Influences != null)
                    {
                        foreach (var inf in view.Map.Influences)
                        {
                            if (inf == null || inf.PlayerId <= 0) continue;
                            bool inReg = false;
                            if (!string.IsNullOrEmpty(inf.LocationId))
                            {
                                inReg = locSet.Contains(inf.LocationId);
                            }
                            else if (!string.IsNullOrEmpty(inf.RouteId))
                            {
                                inReg = (reg.RouteIds != null && reg.RouteIds.Contains(inf.RouteId)) ||
                                        string.Equals(TryResolveRouteRegionId(mapQuery, inf.RouteId), reg.RegionId, StringComparison.Ordinal);
                            }
                            else if (!string.IsNullOrEmpty(inf.SlotId))
                            {
                                if (inf.SlotId.StartsWith("location:", StringComparison.Ordinal))
                                {
                                    var parts = inf.SlotId.Split(':');
                                    inReg = parts.Length >= 2 && locSet.Contains(parts[1]);
                                }
                                else if (inf.SlotId.StartsWith("route:", StringComparison.Ordinal))
                                {
                                    var parts = inf.SlotId.Split(':');
                                    inReg = parts.Length >= 2 &&
                                            ((reg.RouteIds != null && reg.RouteIds.Contains(parts[1])) ||
                                             string.Equals(TryResolveRouteRegionId(mapQuery, parts[1]), reg.RegionId, StringComparison.Ordinal));
                                }
                            }
                            if (inReg) counts[inf.PlayerId] = counts.TryGetValue(inf.PlayerId, out int c) ? c + 1 : 1;
                        }
                    }
                    if (view.CompanyControl != null)
                    {
                        for (int i = 0; i < view.CompanyControl.Count; i++)
                        {
                            var cc = view.CompanyControl[i];
                            if (cc != null && cc.PlayerId > 0 && cc.Contribution != 0 &&
                                string.Equals(cc.RegionId, reg.RegionId, StringComparison.Ordinal))
                            {
                                counts[cc.PlayerId] = (counts.TryGetValue(cc.PlayerId, out int c) ? c : 0) + cc.Contribution;
                            }
                        }
                    }
                    if (view.Players != null)
                    {
                        foreach (var p in view.Players)
                        {
                            if (p != null && !string.IsNullOrEmpty(p.CityLocationId) && locSet.Contains(p.CityLocationId))
                                counts[p.PlayerId] = counts.TryGetValue(p.PlayerId, out int c) ? c + 2 : 2;
                        }
                    }
                    int oppCnt = counts.TryGetValue(opp.PlayerId, out int oc) ? oc : 0;
                    if (oppCnt <= 0) continue;
                    int maxOther = 0;
                    foreach (var kv in counts)
                    {
                        if (kv.Key != opp.PlayerId && kv.Value > maxOther) maxOther = kv.Value;
                    }
                    if (oppCnt > maxOther) total += reg.ScoreValue;
                    else if (oppCnt == maxOther) total += reg.ScoreValue * tiedRegionWeight;
                }
            }
            return total;
        }

        private static string TryResolveRouteRegionId(IMapQueryService mapQuery, string routeId)
        {
            if (mapQuery == null || string.IsNullOrEmpty(routeId)) return string.Empty;
            try
            {
                return mapQuery.GetRoute(routeId)?.RegionId ?? string.Empty;
            }
            catch (ArgumentException)
            {
                return string.Empty;
            }
        }

        private static string BuildCanonicalRouteBundleKey(
            IEnumerable<string> locIds,
            IEnumerable<RouteRecipientChoice> recipients)
        {
            string locPart = string.Join(",", (locIds ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.Ordinal));
            string tollPart = string.Join(";", (recipients ?? Array.Empty<RouteRecipientChoice>())
                .Where(r => r != null)
                .OrderBy(r => r.RouteId, StringComparer.Ordinal)
                .ThenBy(r => r.ReceiverSubjectKey, StringComparer.Ordinal)
                .Select(r => r.RouteId + "=" + r.ReceiverSubjectKey));
            return $"locs={locPart}|tolls={tollPart}";
        }

        private static List<RouteRecipient> SelectCandidateTollRecipients(
            GameStateView view,
            IMapQueryService mapQuery,
            int selfPlayerId,
            RouteSelectionRouteOption route,
            Func<RouteRecipient, bool> isLegal,
            Dictionary<int, double> opponentScoreCache,
            int maxRecipients = 3)
        {
            var result = new List<RouteRecipient>();
            if (route?.EligibleRecipients == null || route.EligibleRecipients.Count == 0)
                return result;

            var legal = new List<RouteRecipient>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in route.EligibleRecipients)
            {
                if (rec == null || string.IsNullOrEmpty(rec.SubjectKey)) continue;
                if (isLegal != null && !isLegal(rec)) continue;
                if (seenKeys.Add(rec.SubjectKey))
                    legal.Add(rec);
            }
            if (legal.Count == 0) return result;

            // 若可付给银行，银行始终排第一；同时保留对手候选供统一评分器根据关系账本与终局形势比较
            double ScoreOrder(RouteRecipient rec)
            {
                if (string.Equals(rec.SubjectKey, "bank", StringComparison.OrdinalIgnoreCase))
                    return double.NegativeInfinity;
                if (rec.SubjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(rec.SubjectKey.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) &&
                    pid != selfPlayerId)
                {
                    if (opponentScoreCache != null && opponentScoreCache.TryGetValue(pid, out double cached))
                        return cached;
                    var pl = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == pid);
                    double est = EstimateOpponentProjectedTotalScore(view, mapQuery, pl);
                    if (opponentScoreCache != null) opponentScoreCache[pid] = est;
                    return est;
                }
                return double.MaxValue / 2.0;
            }

            return legal
                .OrderBy(ScoreOrder)
                .ThenBy(r => r.SubjectKey, StringComparer.Ordinal)
                .Take(Math.Max(1, maxRecipients))
                .ToList();
        }

        private static void EnumerateMultiLocationCollectionBundles(
            CandidateEvaluationContext ctx,
            RouteResourceSelectionService.PreparedQuery prepared,
            RouteSelectionSession session,
            RouteSelectionRequestBinding binding,
            InteractionView request,
            HashSet<string> candidateIdSet,
            Dictionary<int, double> oppScoreCache,
            string commit,
            List<BotCandidate> output)
        {
            var emittedKeys = new HashSet<string>(StringComparer.Ordinal);
            int maxLocs = Math.Max(1, session.MaximumLocations);
            int minLocs = Math.Max(1, session.MinimumLocations);
            var view = ctx.View;
            var vp = ctx.ValueProfile;
            var locTokenDeltaCache = new Dictionary<string, AssetDelta>(StringComparer.Ordinal);
            var locSingleValCache = new Dictionary<string, double>(StringComparer.Ordinal);

            AssetDelta GetLocationResourceDelta(string locId)
            {
                if (locTokenDeltaCache.TryGetValue(locId, out var cached)) return cached;
                var locDelta = new AssetDelta();
                if (view.Map?.ResourceTokens != null)
                {
                    foreach (var t in view.Map.ResourceTokens)
                    {
                        if (t.LocationId == locId)
                            locDelta.AddResource(t.ResourceType, t.Amount);
                    }
                }
                locTokenDeltaCache[locId] = locDelta;
                return locDelta;
            }

            double EvaluateSingleOrderHint(string locId)
            {
                if (locSingleValCache.TryGetValue(locId, out double cached)) return cached;
                var locDelta = GetLocationResourceDelta(locId);
                double val = locDelta.IsZero()
                    ? 0.0
                    : vp.EvaluateDelta(locDelta, ctx.Round, isExchange: false).TotalValue;
                // 在末轮精准清算中单个零头值可能为 0，给非空资源点一个极小顺序提示仅用于超大集合的展开排序，绝不进入最终评分
                if (Math.Abs(val) < 1e-9 && !locDelta.IsZero())
                {
                    val = 1e-5 * (locDelta.PureOriginium * 10 + locDelta.Iron * 3 + locDelta.OriginiumShard * 2 + locDelta.Originium + locDelta.GoldVoucher);
                }
                locSingleValCache[locId] = val;
                return val;
            }

            double EvaluateWholeBundleNet(IReadOnlyList<string> locIds, List<RouteRecipientChoice> recipients)
            {
                var summary = BuildMultiRouteSelectionSummary(view, session, locIds, recipients, ctx.PlayerId);
                return Valuation.EffectSpecValuationAnalyzer.EvaluateSummaryCore(
                    summary, vp, view, ctx.PlayerId, ctx.Round,
                    overflowActionValue: ctx.StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0,
                    useEndgameRounding: false,
                    useConversionCurve: true).TotalValue;
            }

            List<List<string>> EnumerateBestLocationBundlesForProjection(
                RouteSelectionProjection proj,
                int routeCount,
                List<RouteRecipientChoice> recipients,
                out bool isExactLocEnum,
                out int prunedLocCombos)
            {
                isExactLocEnum = true;
                prunedLocCombos = 0;
                int maxLocsByAnswer = Math.Max(0, request.MaxSelections - 1 - routeCount);
                int cap = Math.Min(maxLocs, maxLocsByAnswer);
                if (cap < minLocs) return new List<List<string>>();

                var reachable = (proj.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                    .Where(l => (l.IsReachableInOriginalDraft || l.IsFreeCollection) &&
                                candidateIdSet.Contains(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, l.LocationId)))
                    .OrderBy(l => l.LocationId, StringComparer.Ordinal)
                    .ToList();
                if (reachable.Count < minLocs) return new List<List<string>>();

                // 优先过滤出含资源的矿点；若含资源点数不足 minLocs 则补入其余可达点
                var nonEmpty = reachable.Where(l => !GetLocationResourceDelta(l.LocationId).IsZero()).ToList();
                var pool = nonEmpty.Count >= minLocs ? nonEmpty : reachable;
                int effectiveSize = Math.Min(cap, pool.Count);

                if (pool.Count <= cap)
                {
                    return new List<List<string>> { pool.Select(l => l.LocationId).ToList() };
                }

                // 估算组合数 C(pool.Count, effectiveSize)：小集合全枚举整组组合（撤掉单点贪心截断）
                const int ExactComboLimit = 84; // C(9,3)=84
                long comboCount = BinomialCapped(pool.Count, effectiveSize, ExactComboLimit + 1);
                List<string> enumPool;
                if (comboCount <= ExactComboLimit)
                {
                    enumPool = pool.Select(l => l.LocationId).ToList();
                }
                else
                {
                    isExactLocEnum = false;
                    // 大集合将单点贪心降为确定性展开排序（兼顾资源种类多样性，确保跨分线组合不会被单一种类挤出）
                    int poolLimit = effectiveSize <= 2 ? 12 : (effectiveSize == 3 ? 9 : 8);
                    var byTypeTop = new List<string>();
                    var added = new HashSet<string>(StringComparer.Ordinal);
                    void AddTopFor(Func<AssetDelta, int> selector, int take)
                    {
                        foreach (var l in pool
                            .Where(x => selector(GetLocationResourceDelta(x.LocationId)) > 0)
                            .OrderByDescending(x => selector(GetLocationResourceDelta(x.LocationId)))
                            .ThenByDescending(x => EvaluateSingleOrderHint(x.LocationId))
                            .ThenBy(x => x.LocationId, StringComparer.Ordinal)
                            .Take(take))
                        {
                            if (added.Add(l.LocationId)) byTypeTop.Add(l.LocationId);
                        }
                    }
                    AddTopFor(d => d.PureOriginium, 2);
                    AddTopFor(d => d.Iron, 3);
                    AddTopFor(d => d.OriginiumShard, 3);
                    AddTopFor(d => d.Originium, 3);
                    AddTopFor(d => d.GoldVoucher, 2);
                    foreach (var l in pool
                        .OrderByDescending(x => EvaluateSingleOrderHint(x.LocationId))
                        .ThenBy(x => x.LocationId, StringComparer.Ordinal))
                    {
                        if (byTypeTop.Count >= poolLimit) break;
                        if (added.Add(l.LocationId)) byTypeTop.Add(l.LocationId);
                    }
                    enumPool = byTypeTop.Take(poolLimit).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    prunedLocCombos = (int)Math.Min(int.MaxValue, Math.Max(0, comboCount - BinomialCapped(enumPool.Count, effectiveSize, 100000)));
                }

                var combos = new List<(List<string> Locs, double Score, string Key)>();
                var current = new List<string>(effectiveSize);
                void Dfs(int start)
                {
                    if (current.Count == effectiveSize)
                    {
                        var copy = new List<string>(current);
                        double s = EvaluateWholeBundleNet(copy, recipients);
                        combos.Add((copy, s, string.Join(",", copy)));
                        return;
                    }
                    int need = effectiveSize - current.Count;
                    for (int i = start; i <= enumPool.Count - need; i++)
                    {
                        current.Add(enumPool[i]);
                        Dfs(i + 1);
                        current.RemoveAt(current.Count - 1);
                    }
                }
                Dfs(0);

                // 按整组净值与规范键排序，保留最优与次优若干组供统一评分器最终比较（确保并列及空间差异均不丢失）
                int keepK = isExactLocEnum ? 6 : 4;
                if (combos.Count > keepK)
                {
                    prunedLocCombos += combos.Count - keepK;
                }
                return combos
                    .OrderByDescending(c => c.Score)
                    .ThenBy(c => c.Key, StringComparer.Ordinal)
                    .Take(keepK)
                    .Select(c => c.Locs)
                    .ToList();
            }

            var emittedBundlesThisCall = new List<BotCandidate>();

            bool TryEmitBundle(
                List<string> routes,
                List<RouteRecipientChoice> recipients,
                int expansionDepth,
                List<string> locIds)
            {
                if (locIds == null || locIds.Count < minLocs) return false;
                var orderedLocs = locIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
                var selected = new RouteSelectionDraft(session.SessionId, expansionDepth, routes, orderedLocs, recipients);
                var selectedProj = ctx.RouteService.QueryPrepared(prepared, selected, computePlanDigest: false);
                if (!selectedProj.Validation.IsValid || selectedProj.Preview == null || !selectedProj.Preview.FinalizationValidation.IsValid)
                    return false;
                // 若存在被图裁剪掉的冗余收费航道，说明更浅 BFS 层已以更少航道覆盖相同地点集，不生成含冗余航道的重复候选
                if (selectedProj.Preview.PrunedRouteIds != null && selectedProj.Preview.PrunedRouteIds.Count > 0)
                    return false;

                var answer = new List<string> { commit };
                foreach (string lid in orderedLocs)
                    answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, lid));
                foreach (var r in recipients)
                    answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r.RouteId, r.ReceiverSubjectKey));

                if (answer.Count < request.MinSelections || answer.Count > request.MaxSelections ||
                    answer.Any(id => !candidateIdSet.Contains(id)))
                    return false;

                string canonicalKey = BuildCanonicalRouteBundleKey(orderedLocs, recipients);
                if (!emittedKeys.Add(canonicalKey)) return false;

                var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                cmd.OptionIds.AddRange(answer);
                var summary = BuildMultiRouteSelectionSummary(view, session, orderedLocs, recipients, ctx.PlayerId, selectedProj.Preview.PaymentPlan);
                var cand = new BotCandidate
                {
                    CandidateId = "route_bundle:" + canonicalKey,
                    Category = "collect.route_select",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    TargetId = orderedLocs[0],
                    OptionIds = answer,
                    EffectSummary = summary,
                    Diagnostic = string.Empty
                };
                output.Add(cand);
                emittedBundlesThisCall.Add(cand);
                return true;
            }

            // 确定性有界 BFS 展开：允许经过当步零收益桥，起始可用金券严格限定于 StartGoldVoucherAmount，保留不同收款人分支
            int affordableMaxTolls = Math.Max(0, session.StartGoldVoucherAmount / Math.Max(1, RouteTollService.RouteCostGoldVoucher));
            int maxTolls = Math.Min(4, affordableMaxTolls);
            const int MaxExpandedRouteStates = 72;
            const int MaxEmittedBundles = 48;

            var visitedRouteStates = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(List<string> Routes, List<RouteRecipientChoice> Recipients, int Depth)>();
            queue.Enqueue((new List<string>(), new List<RouteRecipientChoice>(), 0));
            visitedRouteStates.Add(string.Empty);

            int expandedStates = 0;
            int prunedStates = 0;
            int prunedRecipients = 0;
            int totalPrunedLocPool = 0;
            int totalTrimmedLocTopK = 0;
            bool depthCapped = false;
            bool stateBudgetHit = false;
            bool outputBudgetHit = false;
            bool locPoolPruned = false;

            while (queue.Count > 0)
            {
                if (expandedStates >= MaxExpandedRouteStates)
                {
                    stateBudgetHit = true;
                    prunedStates += queue.Count;
                    break;
                }
                if (output.Count >= MaxEmittedBundles)
                {
                    outputBudgetHit = true;
                    prunedStates += queue.Count;
                    break;
                }

                var (routes, recipients, depth) = queue.Dequeue();
                expandedStates++;

                var draft = new RouteSelectionDraft(session.SessionId, depth, routes, Array.Empty<string>(), recipients);
                var proj = ctx.RouteService.QueryPrepared(prepared, draft, computePlanDigest: false);
                if (!proj.Validation.IsValid) continue;

                var bestLocSets = EnumerateBestLocationBundlesForProjection(
                    proj, routes.Count, recipients, out bool isExactLoc, out int locPrunedDelta);
                if (!isExactLoc)
                {
                    locPoolPruned = true;
                    totalPrunedLocPool += locPrunedDelta;
                }
                else if (locPrunedDelta > 0)
                {
                    totalTrimmedLocTopK += locPrunedDelta;
                }

                for (int b = 0; b < bestLocSets.Count; b++)
                {
                    if (output.Count >= MaxEmittedBundles)
                    {
                        outputBudgetHit = true;
                        break;
                    }
                    TryEmitBundle(routes, recipients, depth, bestLocSets[b]);
                }

                // 确定性顺序展开所有合法前沿收费航道（包含当步零收益桥），不再因存在正收益路而裁掉空桥
                int availGold = proj.Budget?.AvailableSelectionGoldVoucherAmount ?? session.StartGoldVoucherAmount;
                int provGold = proj.ProvisionalGoldVoucherAmount;
                var frontier = (proj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                    .Where(r => r.IsFrontier &&
                                r.FreeReason == RouteFreeReason.None &&
                                r.CanAffordIfCharged &&
                                provGold + r.TollGoldVoucherAmount <= availGold &&
                                !routes.Contains(r.RouteId))
                    .OrderBy(r => r.RouteId, StringComparer.Ordinal)
                    .ToList();

                if (depth >= maxTolls)
                {
                    if (frontier.Count > 0)
                        depthCapped = true;
                    continue;
                }

                int recipientLimit = depth == 0 ? 3 : (depth == 1 ? 2 : 1);
                foreach (var route in frontier)
                {
                    int totalLegalRecs = (route.EligibleRecipients ?? Array.Empty<RouteRecipient>())
                        .Where(r => r != null && !string.IsNullOrEmpty(r.SubjectKey) &&
                                    candidateIdSet.Contains(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)))
                        .Select(r => r.SubjectKey)
                        .Distinct(StringComparer.Ordinal)
                        .Count();
                    var candRecs = SelectCandidateTollRecipients(
                        view, ctx.MapQuery, ctx.PlayerId, route,
                        r => candidateIdSet.Contains(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)),
                        oppScoreCache,
                        maxRecipients: recipientLimit);
                    if (totalLegalRecs > candRecs.Count)
                    {
                        prunedRecipients += totalLegalRecs - candRecs.Count;
                    }

                    foreach (var rec in candRecs)
                    {
                        var nextRoutes = new List<string>(routes) { route.RouteId };
                        var nextRecs = new List<RouteRecipientChoice>(recipients)
                        {
                            new RouteRecipientChoice(route.RouteId, rec.SubjectKey)
                        };
                        string stateKey = BuildCanonicalRouteBundleKey(Array.Empty<string>(), nextRecs);
                        if (!visitedRouteStates.Add(stateKey)) continue;
                        queue.Enqueue((nextRoutes, nextRecs, depth + 1));
                    }
                }
            }

            // 搜索结束后统一汇总整次请求的裁剪原因并回填至所有候选，避免早先候选误标 exact
            var reasons = new List<string>();
            if (depthCapped) reasons.Add("depth");
            if (stateBudgetHit) reasons.Add("state");
            if (outputBudgetHit) reasons.Add("output");
            if (prunedRecipients > 0) reasons.Add("recipient");
            if (locPoolPruned) reasons.Add("locPool");
            if (totalTrimmedLocTopK > 0) reasons.Add("locTopK");

            string finalDiag;
            if (reasons.Count == 0)
            {
                finalDiag = $"route_enum:exact_global(states={expandedStates})";
            }
            else if (reasons.Count == 1 && totalTrimmedLocTopK > 0)
            {
                finalDiag = $"route_enum:exact_local_trimmed(states={expandedStates},trimmedLocs={totalTrimmedLocTopK})";
            }
            else
            {
                finalDiag = $"route_enum:approx(states={expandedStates},reasons={string.Join("|", reasons)},prunedStates={prunedStates},prunedRecipients={prunedRecipients},prunedLocPool={totalPrunedLocPool},trimmedLocs={totalTrimmedLocTopK})";
            }
            for (int i = 0; i < emittedBundlesThisCall.Count; i++)
            {
                emittedBundlesThisCall[i].Diagnostic = finalDiag;
            }

            if (output.Count == 0)
            {
                EnumerateSingleLocationRouteTargets(ctx, prepared, session, binding, request, candidateIdSet, oppScoreCache, commit, output);
            }
        }

        private static long BinomialCapped(int n, int k, long cap)
        {
            if (k < 0 || k > n) return 0;
            if (k == 0 || k == n) return 1;
            if (k > n - k) k = n - k;
            long res = 1;
            for (int i = 1; i <= k; i++)
            {
                res = res * (n - k + i) / i;
                if (res >= cap) return cap;
            }
            return res;
        }

        private static void EnumerateSingleLocationRouteTargets(
            CandidateEvaluationContext ctx,
            RouteResourceSelectionService.PreparedQuery prepared,
            RouteSelectionSession session,
            RouteSelectionRequestBinding binding,
            InteractionView request,
            HashSet<string> candidateIdSet,
            Dictionary<int, double> oppScoreCache,
            string commit,
            List<BotCandidate> output)
        {
            var emittedKeys = new HashSet<string>(StringComparer.Ordinal);
            var visitedPaths = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(List<string> Routes, List<RouteRecipientChoice> Recipients)>();
            queue.Enqueue((new List<string>(), new List<RouteRecipientChoice>()));
            visitedPaths.Add(string.Empty);

            int maxDepth = Math.Min(3, Math.Max(0, session.StartGoldVoucherAmount / Math.Max(1, RouteTollService.RouteCostGoldVoucher)));
            int exploredStates = 0;

            while (queue.Count > 0 && exploredStates < 36)
            {
                var (routes, recipients) = queue.Dequeue();
                exploredStates++;
                var draft = new RouteSelectionDraft(session.SessionId, routes.Count, routes, Array.Empty<string>(), recipients);
                var projection = ctx.RouteService.QueryPrepared(prepared, draft, computePlanDigest: false);

                foreach (var loc in (projection.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                    .OrderBy(l => l.LocationId, StringComparer.Ordinal))
                {
                    if (!loc.IsReachableInOriginalDraft && !loc.IsFreeCollection) continue;
                    string locCandidate = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, loc.LocationId);
                    if (!candidateIdSet.Contains(locCandidate)) continue;

                    string canonicalKey = BuildCanonicalRouteBundleKey(new[] { loc.LocationId }, recipients);
                    if (!emittedKeys.Add(canonicalKey)) continue;

                    var selected = new RouteSelectionDraft(session.SessionId, routes.Count, routes, new[] { loc.LocationId }, recipients);
                    var selectedProj = ctx.RouteService.QueryPrepared(prepared, selected, computePlanDigest: false);
                    if (!selectedProj.Validation.IsValid || selectedProj.Preview == null || !selectedProj.Preview.FinalizationValidation.IsValid)
                        continue;
                    if (selectedProj.Preview.PrunedRouteIds != null && selectedProj.Preview.PrunedRouteIds.Count > 0)
                        continue;

                    var answer = new List<string> { commit, locCandidate };
                    foreach (var r in recipients)
                        answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r.RouteId, r.ReceiverSubjectKey));
                    if (answer.Count < request.MinSelections || answer.Count > request.MaxSelections ||
                        answer.Any(id => !candidateIdSet.Contains(id)))
                        continue;

                    var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                    cmd.OptionIds.AddRange(answer);
                    var summary = BuildMultiRouteSelectionSummary(ctx.View, session, new[] { loc.LocationId }, recipients, ctx.PlayerId, selectedProj.Preview.PaymentPlan);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "route:" + canonicalKey,
                        Category = session.Purpose == RouteSelectionPurpose.Exploration ? "explore.route_select" : "collect.route_select",
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        TargetId = loc.LocationId,
                        OptionIds = answer,
                        EffectSummary = summary
                    });
                }

                if (routes.Count >= maxDepth) continue;
                int singleAvailGold = projection.Budget?.AvailableSelectionGoldVoucherAmount ?? session.StartGoldVoucherAmount;
                int singleProvGold = projection.ProvisionalGoldVoucherAmount;
                int recLimit = routes.Count == 0 ? 2 : 1;
                foreach (var route in (projection.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                    .OrderBy(r => r.RouteId, StringComparer.Ordinal))
                {
                    if (!route.IsFrontier || route.FreeReason != RouteFreeReason.None || !route.CanAffordIfCharged ||
                        singleProvGold + route.TollGoldVoucherAmount > singleAvailGold || routes.Contains(route.RouteId))
                        continue;
                    var candRecs = SelectCandidateTollRecipients(ctx.View, ctx.MapQuery, ctx.PlayerId, route, r => candidateIdSet.Contains(
                        RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)),
                        oppScoreCache, maxRecipients: recLimit);

                    foreach (var rec in candRecs)
                    {
                        var nextRoutes = new List<string>(routes) { route.RouteId };
                        var nextRecs = new List<RouteRecipientChoice>(recipients) { new RouteRecipientChoice(route.RouteId, rec.SubjectKey) };
                        string pathKey = BuildCanonicalRouteBundleKey(Array.Empty<string>(), nextRecs);
                        if (!visitedPaths.Add(pathKey)) continue;
                        queue.Enqueue((nextRoutes, nextRecs));
                    }
                }
            }
        }

        private static CandidateEffectSummary BuildMultiRouteSelectionSummary(
            GameStateView view,
            RouteSelectionSession session,
            IReadOnlyList<string> locationIds,
            List<RouteRecipientChoice> recipients,
            int selfPlayerId,
            RouteTollPlan paymentPlan = null)
        {
            var summary = new CandidateEffectSummary
            {
                SourceCategory = session.Purpose == RouteSelectionPurpose.Exploration ? "explore_location" : "collect_resource",
                TargetLocationId = locationIds != null && locationIds.Count > 0 ? locationIds[0] : string.Empty,
                CoverageLevel = ValuationCoverageLevel.Full
            };

            if (view.Map?.ResourceTokens != null && locationIds != null && locationIds.Count > 0)
            {
                var locSet = new HashSet<string>(locationIds, StringComparer.Ordinal);
                foreach (var token in view.Map.ResourceTokens.Where(t => locSet.Contains(t.LocationId)))
                {
                    summary.SelfDelta.AddResource(token.ResourceType, token.Amount);
                }
            }

            if (paymentPlan?.Lines != null)
            {
                foreach (var line in paymentPlan.Lines)
                {
                    if (line == null || line.GoldVoucherAmount <= 0) continue;
                    summary.SelfDelta.GoldVoucher -= line.GoldVoucherAmount;
                    if (!string.IsNullOrEmpty(line.ReceiverSubjectKey) &&
                        line.ReceiverSubjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line.ReceiverSubjectKey.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetPid) &&
                        targetPid > 0 && targetPid != selfPlayerId)
                    {
                        var impact = new DirectPlayerImpact { TargetPlayerId = targetPid };
                        impact.TargetDelta.GoldVoucher += line.GoldVoucherAmount;
                        summary.DirectPlayerImpacts.Add(impact);
                    }
                }
            }
            else if (recipients != null)
            {
                int unitToll = Math.Max(1, RouteTollService.RouteCostGoldVoucher);
                foreach (var rec in recipients)
                {
                    summary.SelfDelta.GoldVoucher -= unitToll;
                    if (!string.IsNullOrEmpty(rec.ReceiverSubjectKey) &&
                        rec.ReceiverSubjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(rec.ReceiverSubjectKey.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetPid) &&
                        targetPid > 0 && targetPid != selfPlayerId)
                    {
                        var impact = new DirectPlayerImpact { TargetPlayerId = targetPid };
                        impact.TargetDelta.GoldVoucher += unitToll;
                        summary.DirectPlayerImpacts.Add(impact);
                    }
                }
            }

            if (session.Purpose == RouteSelectionPurpose.Exploration)
            {
                var selfPl = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId);
                int ownSup = selfPl?.InfluenceSupply ?? 1;
                if (ownSup > 0)
                {
                    summary.SelfDelta.PlaceInfluenceCount += 1;
                }
            }
            return summary;
        }

        private static string EncodeExploreRecipient(string subjectKey)
        {
            if (string.IsNullOrEmpty(subjectKey) || string.Equals(subjectKey, "bank", StringComparison.OrdinalIgnoreCase))
                return "-1";
            if (subjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase))
                return subjectKey.Substring("player:".Length);
            return subjectKey;
        }
    }
}
