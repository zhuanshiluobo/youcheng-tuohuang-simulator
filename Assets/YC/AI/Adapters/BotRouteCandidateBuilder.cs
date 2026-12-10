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
            List<BotCandidate> output)
        {
            string selfCityLoc = ctx.Self?.CityLocationId;
            if (string.IsNullOrEmpty(selfCityLoc) || ctx.Self.HasMovedCityThisRound) return;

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
            List<BotCandidate> output)
        {
            if (!ctx.RouteService.TryCreateExplorationPreview(clientState, ctx.PlayerId, out var expSession, out var expDraft, out _).IsValid)
                return;

            var eligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(clientState, expSession, ctx.MapQuery)
                .Where(id => expSession.SelectableLocationUpperBound.Contains(id)).ToArray();
            var prepared = ctx.RouteService.PrepareQuery(clientState, expSession, eligible);
            var oppScoreCache = new Dictionary<int, double>();
            var seenExp = new HashSet<string>(StringComparer.Ordinal);
            var visitedExpPaths = new HashSet<string>(StringComparer.Ordinal);
            var expQueue = new Queue<(List<string> Routes, List<RouteRecipientChoice> Recipients)>();
            expQueue.Enqueue((new List<string>(), new List<RouteRecipientChoice>()));
            visitedExpPaths.Add(string.Empty);

            int maxDepth = Math.Min(3, Math.Max(0, expSession.StartGoldVoucherAmount));
            int states = 0;
            while (expQueue.Count > 0 && states < 24)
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

                    var cost = new AssetDelta { GoldVoucher = recipients.Count };
                    var summary = BuildMultiRouteSelectionSummary(ctx.View, expSession, new[] { loc.LocationId }, recipients, ctx.PlayerId);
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

                if (routes.Count >= maxDepth) continue;
                foreach (var nextRoute in (proj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>()))
                {
                    if (!nextRoute.IsFrontier || nextRoute.FreeReason != RouteFreeReason.None || !nextRoute.CanAffordIfCharged ||
                        routes.Contains(nextRoute.RouteId) || nextRoute.EligibleRecipients.Count == 0)
                        continue;
                    var bestRec = SelectBestTollRecipient(ctx.View, ctx.MapQuery, ctx.PlayerId, nextRoute, null, oppScoreCache);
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
            Dictionary<int, double> opponentScoreCache = null)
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
                        oppScore = EstimateOpponentProjectedTotalScore(view, mapQuery, pl);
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
            PlayerStateView opp)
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
                    else if (oppCnt == maxOther) total += reg.ScoreValue * 0.25;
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
            var view = ctx.View;
            var vp = ctx.ValueProfile;
            var locTokenDeltaCache = new Dictionary<string, AssetDelta>(StringComparer.Ordinal);
            var locRawValCache = new Dictionary<string, double>(StringComparer.Ordinal);
            double tollStepCost = vp.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, ctx.Round) *
                                  (1.0 + vp.Profile.OpponentHarmWeight * 0.6);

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

            double EstimateLocationRawValue(string locId)
            {
                if (locRawValCache.TryGetValue(locId, out double cached)) return cached;
                var locDelta = GetLocationResourceDelta(locId);
                double val = locDelta.IsZero() ? 0.0
                    : ctx.Round >= 7
                        ? vp.EvaluateEndgameRoundingDelta(ctx.Self?.Resources, locDelta).TotalValue
                        : vp.EvaluateDelta(locDelta, ctx.Round, isExchange: false).TotalValue;
                locRawValCache[locId] = val;
                return val;
            }

            List<string> PickBestLocations(RouteSelectionProjection proj, int routeCount)
            {
                int maxLocsByAnswer = Math.Max(0, request.MaxSelections - 1 - routeCount);
                int cap = Math.Min(maxLocs, maxLocsByAnswer);
                if (cap <= 0) return new List<string>();
                var candidates = (proj.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                    .Where(l => (l.IsReachableInOriginalDraft || l.IsFreeCollection) &&
                                candidateIdSet.Contains(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, l.LocationId)))
                    .ToList();

                if (ctx.Round >= 7 && candidates.Count > cap)
                {
                    // R7/R8 受上限截断时，按累计库存动态跨取整线边际价值贪心挑选
                    var accInv = ctx.Self?.Resources != null ? ctx.Self.Resources.Clone() : new ResourceSet();
                    var chosen = new List<string>(cap);
                    var remaining = new List<RouteSelectionLocationOption>(candidates);
                    for (int step = 0; step < cap && remaining.Count > 0; step++)
                    {
                        int bestIdx = 0;
                        double bestStepVal = double.NegativeInfinity;
                        for (int i = 0; i < remaining.Count; i++)
                        {
                            var ld = GetLocationResourceDelta(remaining[i].LocationId);
                            double sv = ld.IsZero() ? 0.0 : vp.EvaluateEndgameRoundingDelta(accInv, ld).TotalValue;
                            if (sv > bestStepVal + 1e-9 ||
                                (Math.Abs(sv - bestStepVal) <= 1e-9 && string.Compare(remaining[i].LocationId, remaining[bestIdx].LocationId, StringComparison.Ordinal) < 0))
                            {
                                bestStepVal = sv;
                                bestIdx = i;
                            }
                        }
                        string pickedLoc = remaining[bestIdx].LocationId;
                        chosen.Add(pickedLoc);
                        var pickedDelta = GetLocationResourceDelta(pickedLoc);
                        accInv.Set(ResourceType.Originium, accInv.Get(ResourceType.Originium) + pickedDelta.Originium);
                        accInv.Set(ResourceType.OriginiumShard, accInv.Get(ResourceType.OriginiumShard) + pickedDelta.OriginiumShard);
                        accInv.Set(ResourceType.Iron, accInv.Get(ResourceType.Iron) + pickedDelta.Iron);
                        accInv.Set(ResourceType.PureOriginium, accInv.Get(ResourceType.PureOriginium) + pickedDelta.PureOriginium);
                        accInv.Set(ResourceType.GoldVoucher, accInv.Get(ResourceType.GoldVoucher) + pickedDelta.GoldVoucher);
                        remaining.RemoveAt(bestIdx);
                    }
                    return chosen;
                }

                return candidates
                    .OrderByDescending(l => EstimateLocationRawValue(l.LocationId))
                    .ThenBy(l => l.LocationId, StringComparer.Ordinal)
                    .Take(cap)
                    .Select(l => l.LocationId)
                    .ToList();
            }

            bool TryEmitBundle(List<string> routes, List<RouteRecipientChoice> recipients, int expansionDepth, List<string> locIds, string tag)
            {
                if (locIds.Count < Math.Max(1, session.MinimumLocations)) return false;
                var selected = new RouteSelectionDraft(session.SessionId, expansionDepth, routes, locIds, recipients);
                var selectedProj = ctx.RouteService.QueryPrepared(prepared, selected, computePlanDigest: false);
                if (!selectedProj.Validation.IsValid || selectedProj.Preview == null || !selectedProj.Preview.FinalizationValidation.IsValid)
                    return false;

                var answer = new List<string> { commit };
                foreach (string lid in locIds)
                    answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, lid));
                foreach (var r in recipients)
                    answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r.RouteId, r.ReceiverSubjectKey));

                if (answer.Count < request.MinSelections || answer.Count > request.MaxSelections ||
                    answer.Any(id => !candidateIdSet.Contains(id)))
                    return false;

                string key = string.Join(",", locIds.OrderBy(x => x, StringComparer.Ordinal)) + "|" + string.Join(",", routes.OrderBy(x => x, StringComparer.Ordinal));
                if (!emittedKeys.Add(key)) return false;

                var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                cmd.OptionIds.AddRange(answer);
                var summary = BuildMultiRouteSelectionSummary(view, session, locIds, recipients, ctx.PlayerId);
                output.Add(new BotCandidate
                {
                    CandidateId = $"route_bundle:{tag}:{locIds.Count}locs_{routes.Count}tolls",
                    Category = "collect.route_select",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    TargetId = locIds[0],
                    OptionIds = answer,
                    EffectSummary = summary
                });
                return true;
            }

            var curRoutes = new List<string>();
            var curRecipients = new List<RouteRecipientChoice>();
            var baseDraft = new RouteSelectionDraft(session.SessionId, 0, curRoutes, Array.Empty<string>(), curRecipients);
            var curProj = ctx.RouteService.QueryPrepared(prepared, baseDraft, computePlanDigest: false);
            var curLocs = PickBestLocations(curProj, 0);
            TryEmitBundle(curRoutes, curRecipients, 0, curLocs, "free");

            int maxTolls = Math.Min(7, Math.Max(0, session.StartGoldVoucherAmount));
            for (int depth = 1; depth <= maxTolls; depth++)
            {
                var curLocSet = new HashSet<string>(curLocs, StringComparer.Ordinal);
                var frontier = (curProj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                    .Where(r => r.IsFrontier && r.FreeReason == RouteFreeReason.None && r.CanAffordIfCharged && !curRoutes.Contains(r.RouteId))
                    .ToList();
                if (frontier.Count == 0) break;

                RouteSelectionRouteOption bestRoute = null;
                RouteRecipientChoice bestRecipient = null;
                RouteSelectionProjection bestProj = null;
                List<string> bestLocs = null;
                double bestGain = double.NegativeInfinity;
                var zeroGainBridges = new List<(RouteSelectionRouteOption Route, RouteRecipientChoice Rec, List<string> TrialRoutes, List<RouteRecipientChoice> TrialRecs, RouteSelectionProjection TrialProj, List<string> TrialLocs)>();

                foreach (var route in frontier)
                {
                    var rec = SelectBestTollRecipient(view, ctx.MapQuery, ctx.PlayerId, route, r => candidateIdSet.Contains(
                        RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)), oppScoreCache);
                    if (rec == null) continue;

                    var trialRoutes = new List<string>(curRoutes) { route.RouteId };
                    var trialRecs = new List<RouteRecipientChoice>(curRecipients) { new RouteRecipientChoice(route.RouteId, rec.SubjectKey) };
                    var trialDraft = new RouteSelectionDraft(session.SessionId, depth, trialRoutes, Array.Empty<string>(), trialRecs);
                    var trialProj = ctx.RouteService.QueryPrepared(prepared, trialDraft, computePlanDigest: false);
                    var trialLocs = PickBestLocations(trialProj, trialRoutes.Count);

                    double addedVal = trialLocs.Where(l => !curLocSet.Contains(l)).Sum(EstimateLocationRawValue);
                    if (addedVal <= 1e-6)
                    {
                        if (depth <= 2 && depth < maxTolls)
                            zeroGainBridges.Add((route, new RouteRecipientChoice(route.RouteId, rec.SubjectKey), trialRoutes, trialRecs, trialProj, trialLocs));
                        continue;
                    }

                    if (depth == 1)
                    {
                        TryEmitBundle(trialRoutes, trialRecs, depth, trialLocs, "hop1_" + route.RouteId);
                    }

                    if (addedVal > bestGain)
                    {
                        bestGain = addedVal;
                        bestRoute = route;
                        bestRecipient = new RouteRecipientChoice(route.RouteId, rec.SubjectKey);
                        bestProj = trialProj;
                        bestLocs = trialLocs;
                    }
                }

                if (bestRoute == null && zeroGainBridges.Count > 0)
                {
                    foreach (var br in zeroGainBridges.Take(4))
                    {
                        double bestSecondVal = 0.0;
                        var nextFrontier = (br.TrialProj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                            .Where(ro => ro.IsFrontier && ro.FreeReason == RouteFreeReason.None && ro.CanAffordIfCharged && !br.TrialRoutes.Contains(ro.RouteId))
                            .Take(3)
                            .ToList();
                        foreach (var r2 in nextFrontier)
                        {
                            var rec2 = SelectBestTollRecipient(view, ctx.MapQuery, ctx.PlayerId, r2, r => candidateIdSet.Contains(
                                RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r2.RouteId, r.SubjectKey)), oppScoreCache);
                            if (rec2 == null) continue;
                            var t2Routes = new List<string>(br.TrialRoutes) { r2.RouteId };
                            var t2Recs = new List<RouteRecipientChoice>(br.TrialRecs) { new RouteRecipientChoice(r2.RouteId, rec2.SubjectKey) };
                            var t2Draft = new RouteSelectionDraft(session.SessionId, depth + 1, t2Routes, Array.Empty<string>(), t2Recs);
                            var t2Proj = ctx.RouteService.QueryPrepared(prepared, t2Draft, computePlanDigest: false);
                            var t2Locs = PickBestLocations(t2Proj, t2Routes.Count);
                            double v2 = t2Locs.Where(l => !curLocSet.Contains(l)).Sum(EstimateLocationRawValue);
                            if (v2 > bestSecondVal)
                            {
                                bestSecondVal = v2;
                                if (v2 > 0)
                                    TryEmitBundle(t2Routes, t2Recs, depth + 1, t2Locs, "bridge2_" + br.Route.RouteId + "_" + r2.RouteId);
                            }
                        }
                        double bridgeScore = bestSecondVal * 0.45;
                        if (bridgeScore > bestGain && bestSecondVal > 0)
                        {
                            bestGain = bridgeScore;
                            bestRoute = br.Route;
                            bestRecipient = br.Rec;
                            bestProj = br.TrialProj;
                            bestLocs = br.TrialLocs;
                        }
                    }
                }

                if (bestRoute == null || bestGain <= 1e-6) break;
                if (depth >= 2 && bestGain < tollStepCost * 0.85) break;
                curRoutes.Add(bestRoute.RouteId);
                curRecipients.Add(bestRecipient);
                curProj = bestProj;
                curLocs = bestLocs;
                TryEmitBundle(curRoutes, curRecipients, depth, curLocs, $"greedy_d{depth}");
            }

            if (output.Count == 0)
            {
                EnumerateSingleLocationRouteTargets(ctx, prepared, session, binding, request, candidateIdSet, oppScoreCache, commit, output);
            }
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
            var seenLocations = new HashSet<string>(StringComparer.Ordinal);
            var visitedPaths = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(List<string> Routes, List<RouteRecipientChoice> Recipients)>();
            queue.Enqueue((new List<string>(), new List<RouteRecipientChoice>()));
            visitedPaths.Add(string.Empty);

            int maxDepth = Math.Min(3, Math.Max(0, session.StartGoldVoucherAmount));
            int exploredStates = 0;

            while (queue.Count > 0 && exploredStates < 26)
            {
                var (routes, recipients) = queue.Dequeue();
                exploredStates++;
                var draft = new RouteSelectionDraft(session.SessionId, routes.Count, routes, Array.Empty<string>(), recipients);
                var projection = ctx.RouteService.QueryPrepared(prepared, draft, computePlanDigest: false);

                foreach (var loc in projection.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                {
                    if ((!loc.IsReachableInOriginalDraft && !loc.IsFreeCollection) || !seenLocations.Add(loc.LocationId)) continue;
                    string locCandidate = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, loc.LocationId);
                    if (!candidateIdSet.Contains(locCandidate)) continue;

                    var selected = new RouteSelectionDraft(session.SessionId, routes.Count, routes, new[] { loc.LocationId }, recipients);
                    var selectedProj = ctx.RouteService.QueryPrepared(prepared, selected, computePlanDigest: false);
                    if (!selectedProj.Validation.IsValid || selectedProj.Preview == null || !selectedProj.Preview.FinalizationValidation.IsValid)
                        continue;

                    var answer = new List<string> { commit, locCandidate };
                    foreach (var r in recipients)
                        answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r.RouteId, r.ReceiverSubjectKey));
                    if (answer.Count < request.MinSelections || answer.Count > request.MaxSelections ||
                        answer.Any(id => !candidateIdSet.Contains(id)))
                        continue;

                    var cmd = CandidateEvaluationContext.CreateBaseAnswerCommand(request, ctx.PlayerId);
                    cmd.OptionIds.AddRange(answer);
                    var summary = BuildMultiRouteSelectionSummary(ctx.View, session, new[] { loc.LocationId }, recipients, ctx.PlayerId);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "route:" + loc.LocationId,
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
                foreach (var route in projection.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                {
                    if (!route.IsFrontier || route.FreeReason != RouteFreeReason.None || !route.CanAffordIfCharged || routes.Contains(route.RouteId))
                        continue;
                    var rec = SelectBestTollRecipient(ctx.View, ctx.MapQuery, ctx.PlayerId, route, r => candidateIdSet.Contains(
                        RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)), oppScoreCache);
                    if (rec == null) continue;

                    var nextRoutes = new List<string>(routes) { route.RouteId };
                    string pathKey = string.Join(",", nextRoutes.OrderBy(x => x, StringComparer.Ordinal));
                    if (!visitedPaths.Add(pathKey)) continue;

                    var nextRecs = new List<RouteRecipientChoice>(recipients) { new RouteRecipientChoice(route.RouteId, rec.SubjectKey) };
                    queue.Enqueue((nextRoutes, nextRecs));
                }
            }
        }

        private static CandidateEffectSummary BuildMultiRouteSelectionSummary(
            GameStateView view,
            RouteSelectionSession session,
            IReadOnlyList<string> locationIds,
            List<RouteRecipientChoice> recipients,
            int selfPlayerId)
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

            foreach (var rec in recipients)
            {
                summary.SelfDelta.GoldVoucher -= 1;
                if (int.TryParse(rec.ReceiverSubjectKey.Replace("player:", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetPid) &&
                    targetPid > 0 && targetPid != selfPlayerId)
                {
                    var impact = new DirectPlayerImpact { TargetPlayerId = targetPid };
                    impact.TargetDelta.GoldVoucher += 1;
                    summary.DirectPlayerImpacts.Add(impact);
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
