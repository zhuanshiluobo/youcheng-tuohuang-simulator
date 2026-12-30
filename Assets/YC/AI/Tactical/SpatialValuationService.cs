using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Domain.Effects;
using YC.Domain.Influence;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.AI.Tactical
{
    /// <summary>
    /// 纯只读轻量空间估值：
    /// 仅读取静态地图与当前可见 GameStateView，不克隆完整状态、不执行假设命令、不展开后续采集链。
    /// </summary>
    public sealed class SpatialValuationService
    {
        private readonly IMapQueryService mapQuery;
        private readonly Dictionary<string, int> redZoneDistances;
        private readonly Dictionary<string, Dictionary<string, int>> allPairsDistances;
        private readonly Dictionary<string, List<string>> routeCoveredLocations;
        private readonly Dictionary<string, double> regionRedZoneRatio;
        private static readonly TacticalFormulaParams DefaultFormula = new TacticalFormulaParams();
        private readonly object exploreBfsCacheLock = new object();
        private string cachedExploreBfsKey = string.Empty;
        private ExploreRedPathBfsSnapshot cachedExploreBfsSnapshot;
        private readonly object routeTrafficCacheLock = new object();
        private ulong cachedRouteTrafficHash;
        private string cachedRouteTrafficGameId = string.Empty;
        private int cachedRouteTrafficRev = -1;
        private RouteTrafficSnapshot cachedRouteTrafficSnapshot;

        private sealed class ExploreRedPathBfsSnapshot
        {
            public HashSet<string> OtherCities;
            public HashSet<string> ActiveOwnCubes;
            public int BaseDistToRed;
            public Dictionary<string, int> HopFromCity;
            public Dictionary<string, int> ReverseDistToRed;
        }

        private sealed class RouteTrafficSnapshot
        {
            public HashSet<string> Roads;
            public HashSet<string> RevealedLocations;
            public Dictionary<string, HashSet<int>> RouteOwners;
            public Dictionary<string, Dictionary<int, int>> RouteOwnerCubeCounts;
            public Dictionary<int, string> PlayerCityById;
            public Dictionary<int, HashSet<string>> PlayerRemoteMines;
            public Dictionary<int, Dictionary<string, int>> MinTollFromCity;
            public Dictionary<int, Dictionary<string, Dictionary<string, int>>> MinTollToMine;
        }

        private static TacticalFormulaParams FT(ValueProfileService vp) => vp?.Profile?.FormulaTuning ?? DefaultFormula;

        public SpatialValuationService(IMapQueryService mapQuery)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            redZoneDistances = ComputeRedZoneDistances(this.mapQuery);
            allPairsDistances = ComputeAllPairsDistances(this.mapQuery);
            routeCoveredLocations = BuildRouteCoveredLocations(this.mapQuery);
            regionRedZoneRatio = BuildRegionRedZoneRatios(this.mapQuery);
        }

        private static Dictionary<string, List<string>> BuildRouteCoveredLocations(IMapQueryService mq)
        {
            var dict = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (mq?.Map?.Routes == null) return dict;
            foreach (var r in mq.Map.Routes)
            {
                if (r == null || string.IsNullOrEmpty(r.RouteId)) continue;
                var locs = new List<string>();
                if (r.CoveredLocationIds != null)
                {
                    foreach (string locId in r.CoveredLocationIds)
                    {
                        if (!string.IsNullOrEmpty(locId) && !locs.Contains(locId))
                            locs.Add(locId);
                    }
                }
                if (!string.IsNullOrEmpty(r.FromLocationId) && !locs.Contains(r.FromLocationId))
                    locs.Add(r.FromLocationId);
                if (!string.IsNullOrEmpty(r.ToLocationId) && !locs.Contains(r.ToLocationId))
                    locs.Add(r.ToLocationId);
                dict[r.RouteId] = locs;
            }
            return dict;
        }

        private static Dictionary<string, double> BuildRegionRedZoneRatios(IMapQueryService mq)
        {
            var dict = new Dictionary<string, double>(StringComparer.Ordinal);
            if (mq?.Map?.Regions == null || mq.Map.Locations == null) return dict;
            var redLocs = new HashSet<string>(
                mq.Map.Locations.Where(l => l != null && l.IsRedZone && !string.IsNullOrEmpty(l.LocationId)).Select(l => l.LocationId),
                StringComparer.Ordinal);
            foreach (var reg in mq.Map.Regions)
            {
                if (reg == null || string.IsNullOrEmpty(reg.RegionId) || reg.LocationIds == null || reg.LocationIds.Count == 0)
                    continue;
                int redCnt = 0;
                for (int i = 0; i < reg.LocationIds.Count; i++)
                {
                    if (redLocs.Contains(reg.LocationIds[i])) redCnt++;
                }
                dict[reg.RegionId] = (double)redCnt / reg.LocationIds.Count;
            }
            return dict;
        }

        private static Dictionary<string, Dictionary<string, int>> ComputeAllPairsDistances(IMapQueryService mq)
        {
            var table = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            if (mq?.Map?.Locations == null) return table;
            foreach (var src in mq.Map.Locations)
            {
                if (src == null || string.IsNullOrEmpty(src.LocationId) || table.ContainsKey(src.LocationId)) continue;
                var dist = new Dictionary<string, int>(StringComparer.Ordinal) { [src.LocationId] = 0 };
                var q = new Queue<string>();
                q.Enqueue(src.LocationId);
                while (q.Count > 0)
                {
                    string cur = q.Dequeue();
                    int d = dist[cur];
                    try
                    {
                        foreach (var adj in mq.GetAdjacentLocations(cur))
                        {
                            if (adj != null && !string.IsNullOrEmpty(adj.LocationId) && !dist.ContainsKey(adj.LocationId))
                            {
                                dist[adj.LocationId] = d + 1;
                                q.Enqueue(adj.LocationId);
                            }
                        }
                    }
                    catch (ArgumentException) { }
                }
                table[src.LocationId] = dist;
            }
            return table;
        }

        private int GetHopDistance(string fromLocId, string toLocId)
        {
            if (string.IsNullOrEmpty(fromLocId) || string.IsNullOrEmpty(toLocId)) return 99;
            if (string.Equals(fromLocId, toLocId, StringComparison.Ordinal)) return 0;
            return allPairsDistances.TryGetValue(fromLocId, out var row) && row.TryGetValue(toLocId, out int d) ? d : 99;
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

        public double EvaluateCandidateSpatialDelta(
            BotObservation observation,
            BotCandidate candidate,
            ValueProfileService valueProfile,
            StrategicContext strategicContext = null)
        {
            if (observation?.View == null || candidate == null || valueProfile == null) return 0.0;
            var view = observation.View;
            int round = Math.Max(1, observation.Round);
            int maxRounds = observation.MaxRounds > 0 ? observation.MaxRounds : (view.MaxRounds > 0 ? view.MaxRounds : 8);
            bool thisRoundHarvestAvailable =
                view.Phase != GamePhase.Cleanup &&
                view.Phase != GamePhase.FinalScoring &&
                view.Phase != GamePhase.GameOver &&
                !(view.Phase == GamePhase.ResourceCollection && (observation.Self?.HasCollectedResourcesThisRound ?? false));
            int futureFullRounds = Math.Max(0, maxRounds - round);
            int remainingHarvestRounds = futureFullRounds + (thisRoundHarvestAvailable ? 1 : 0);
            var regionSnapshots = observation.RegionControlById;

            switch (candidate.Category)
            {
                case "deploy_influence":
                    if (string.IsNullOrEmpty(candidate.TargetId)) return 0.0;
                    return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, candidate.TargetId, remainingHarvestRounds, valueProfile, round, regionSnapshots) -
                           valueProfile.GetEffectValue("influence.place", round);

                case "dispatch_influence":
                    if (string.IsNullOrEmpty(candidate.TargetId)) return 0.0;
                    return EvaluateInfluenceMoveValue(view, observation.SeatPlayerId, candidate.SourceId, candidate.TargetId, remainingHarvestRounds, valueProfile, round, regionSnapshots) -
                           valueProfile.GetEffectValue("influence.move", round);

                case "explore_location":
                case "explore.route_select":
                    return EvaluateExploreLocationValue(view, observation.SeatPlayerId, candidate.TargetId, remainingHarvestRounds, valueProfile, round, regionSnapshots, strategicContext);

                case "move_city":
                    return EvaluateCityMoveNetValue(view, observation.SeatPlayerId, candidate.TargetId, remainingHarvestRounds, valueProfile, round, regionSnapshots);

                case "collect.route_select":
                    // 多点采集的精确资源收益与过路费已在 SelfDelta 中完整核算，不再叠加单点估算
                    return 0.0;

                default:
                    if (candidate.RequestKind == "entrance.location")
                    {
                        string locId = !string.IsNullOrEmpty(candidate.TargetId) ? candidate.TargetId : candidate.EffectSummary?.TargetLocationId;
                        return EvaluateEntranceLocationValue(view, observation.SeatPlayerId, locId, remainingHarvestRounds, valueProfile, round, strategicContext, observation.PublicDefinitions);
                    }

                    if (candidate.RequestKind == "effect.city.move.target")
                    {
                        string locId = !string.IsNullOrEmpty(candidate.TargetId) ? candidate.TargetId : candidate.EffectSummary?.TargetLocationId;
                        if (!string.IsNullOrEmpty(observation.Self?.CityLocationId))
                        {
                            return EvaluateCityMoveNetValue(view, observation.SeatPlayerId, locId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        }
                        return EvaluateCityDestinationValue(view, observation.SeatPlayerId, locId, remainingHarvestRounds, valueProfile, round);
                    }

                    if (candidate.RequestKind == "effect.map.location.target")
                    {
                        var ftLoc = FT(valueProfile);
                        string locId = !string.IsNullOrEmpty(candidate.TargetId) ? candidate.TargetId : candidate.EffectSummary?.TargetLocationId;
                        double harvest = EvaluateLocationHarvestValue(view, locId, remainingHarvestRounds, valueProfile, round, observation.SeatPlayerId) * ftLoc.LocationTargetHarvestScale;
                        var reg = ResolveRegionForLocation(locId);
                        double regBonus = reg != null
                            ? EvaluateShallowRegionControlDelta(view, reg, observation.SeatPlayerId, selfDelta: +1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots) * ftLoc.LocationTargetRegionScale
                            : 0.0;
                        return harvest + regBonus;
                    }

                    if (candidate.RequestKind == "effect.route.choose")
                    {
                        string routeId = !string.IsNullOrEmpty(candidate.TargetId) ? candidate.TargetId : candidate.EffectSummary?.TargetRouteId;
                        return EvaluateRouteControlValue(view, observation.SeatPlayerId, routeId, remainingHarvestRounds, valueProfile, round);
                    }

                    // 影响力移动选择（格式："move|<infId>|<destSlotId>"）
                    if ((candidate.RequestKind == "character.ability.choice.move" || candidate.RequestKind == "effect.influence.move.target") &&
                        !string.IsNullOrEmpty(candidate.TargetId) && candidate.TargetId.StartsWith("move|", StringComparison.Ordinal))
                    {
                        var parts = candidate.TargetId.Split('|');
                        if (parts.Length >= 3)
                        {
                            return EvaluateInfluenceMoveValue(view, observation.SeatPlayerId, parts[1], parts[2], remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        }
                    }

                    // 识别影响力操作类型（兼容 effect.influence.*.target 与 character.ability.target）
                    string infOp = ResolveInfluenceOperation(observation, candidate);
                    string targetRef = !string.IsNullOrEmpty(candidate.TargetId)
                        ? candidate.TargetId
                        : candidate.EffectSummary?.TargetSlotId;
                    if (!string.IsNullOrEmpty(infOp) && !string.IsNullOrEmpty(targetRef))
                    {
                        if (infOp == "remove")
                            return EvaluateInfluenceRemovalValue(view, observation.SeatPlayerId, targetRef, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        if (infOp == "replace")
                            return EvaluateInfluenceReplaceValue(view, observation.SeatPlayerId, targetRef, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        if (infOp == "place")
                        {
                            if (IsCompanyPlacementInteraction(observation, candidate))
                                return EvaluateCompanySlotPlacementValue(view, observation.SeatPlayerId, targetRef, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                            return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, targetRef, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        }
                        if (infOp == "move")
                            return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, targetRef, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                    }

                    if (!string.IsNullOrEmpty(candidate.EffectSummary?.TargetSlotId))
                    {
                        return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, candidate.EffectSummary.TargetSlotId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                    }
                    if (!string.IsNullOrEmpty(candidate.EffectSummary?.TargetLocationId))
                    {
                        return EvaluateLocationHarvestValue(view, candidate.EffectSummary.TargetLocationId, remainingHarvestRounds, valueProfile, round, observation.SeatPlayerId) * FT(valueProfile).LocationFallbackHarvestScale;
                    }
                    bool supportsUnboundSpatial =
                        candidate.Category == "build_facility" ||
                        candidate.Category == "ability_action" ||
                        candidate.Category == "use_special_action" ||
                        candidate.Category == "settlement.option" ||
                        candidate.Category == "interaction.accept" ||
                        candidate.Category == "interaction.action.decline_effect" ||
                        candidate.RequestKind == "action.decline_effect" ||
                        candidate.RequestKind == "effect.condition.confirm" ||
                        candidate.RequestKind == "enterprise.special" ||
                        candidate.RequestKind == "character.use.mode" ||
                        candidate.RequestKind == "facility.build.normal" ||
                        candidate.RequestKind == "facility.supply.select" ||
                        candidate.RequestKind == "facility.entry.choice" ||
                        candidate.RequestKind == LuaDomainEffectTypeIds.ChoiceExecutionInteraction;
                    if (supportsUnboundSpatial &&
                        candidate.EffectSummary != null &&
                        !candidate.EffectSummary.IsDeclineOrEnd &&
                        (candidate.EffectSummary.UnboundCityMoveCount > 0 ||
                         candidate.EffectSummary.UnboundExploreCount > 0 ||
                         candidate.EffectSummary.SelfDelta.PlaceInfluenceCount > 0 ||
                         candidate.EffectSummary.SelfDelta.ReplaceInfluenceCount > 0 ||
                         candidate.EffectSummary.SelfDelta.RemoveInfluenceCount > 0 ||
                         candidate.EffectSummary.SelfDelta.MoveInfluenceCount > 0 ||
                         candidate.EffectSummary.CompanyMoveInfluenceCount > 0))
                    {
                        return EvaluateUnboundAbilitySpatialDelta(
                            view,
                            observation.SeatPlayerId,
                            candidate.EffectSummary,
                            remainingHarvestRounds,
                            valueProfile,
                            round,
                            regionSnapshots,
                            Math.Max(0, candidate.KnownCost?.GoldVoucher ?? 0),
                            strategicContext);
                    }
                    return 0.0;
            }
        }

        private static string ResolveInfluenceOperation(BotObservation observation, BotCandidate candidate)
        {
            if (candidate.RequestKind == "effect.influence.remove.target") return "remove";
            if (candidate.RequestKind == "effect.influence.replace.target") return "replace";
            if (candidate.RequestKind == "effect.influence.place.target") return "place";
            if (candidate.RequestKind == "effect.influence.move.target" || candidate.RequestKind == "character.ability.choice.move") return "move";
            if (candidate.RequestKind == "character.ability.target" && observation?.OpenRequests != null)
            {
                var req = observation.OpenRequests.FirstOrDefault(r => r.InteractionId == candidate.RequestId);
                string op = req?.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "influenceOperation")?.Value?.StringValue;
                if (!string.IsNullOrEmpty(op)) return op;
            }
            return string.Empty;
        }

        private static bool IsCompanyPlacementInteraction(BotObservation observation, BotCandidate candidate)
        {
            if (observation?.View?.Effects == null || observation.OpenRequests == null || candidate == null)
                return false;
            if (candidate.RequestKind != "effect.influence.place.target")
                return false;
            var req = observation.OpenRequests.FirstOrDefault(r => r != null && string.Equals(r.InteractionId, candidate.RequestId, StringComparison.Ordinal));
            if (req == null || string.IsNullOrEmpty(req.OwnerEffectId))
                return false;
            var ownerNode = observation.View.Effects.FirstOrDefault(n => n != null && string.Equals(n.EffectId, req.OwnerEffectId, StringComparison.Ordinal));
            var props = ownerNode?.NormalizedArguments?.Properties;
            if (props == null) return false;

            for (int i = 0; i < props.Count; i++)
            {
                var p = props[i];
                if (p == null || p.Value == null) continue;
                if (string.Equals(p.Name, "ownerSubject", StringComparison.Ordinal) && p.Value.Kind == NormalizedValueKind.Object && p.Value.Properties != null)
                {
                    foreach (var sp in p.Value.Properties)
                    {
                        if (sp != null && (string.Equals(sp.Name, "subjectType", StringComparison.Ordinal) || string.Equals(sp.Name, "kind", StringComparison.Ordinal)) &&
                            string.Equals(sp.Value?.StringValue, "company", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                else if (string.Equals(p.Name, "influenceSource", StringComparison.Ordinal))
                {
                    if (p.Value.Kind == NormalizedValueKind.String && string.Equals(p.Value.StringValue, "company_supply", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (p.Value.Kind == NormalizedValueKind.Object && p.Value.Properties != null)
                    {
                        foreach (var sp in p.Value.Properties)
                        {
                            if (sp != null && string.Equals(sp.Name, "kind", StringComparison.Ordinal) &&
                                string.Equals(sp.Value?.StringValue, "company_supply", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                    }
                }
            }
            return false;
        }

        private int CountCompanyMarkersInRegion(GameStateView view, string regionId)
        {
            if (view?.Map?.Influences == null || string.IsNullOrEmpty(regionId)) return 0;
            int cnt = 0;
            for (int i = 0; i < view.Map.Influences.Count; i++)
            {
                var inf = view.Map.Influences[i];
                if (!EffectSpecValuationAnalyzer.IsCompanyInfluence(inf)) continue;
                var reg = ResolveRegionForInfluence(inf);
                if (reg != null && string.Equals(reg.RegionId, regionId, StringComparison.Ordinal))
                    cnt++;
            }
            return cnt;
        }

        private static bool HasPlayerExistingNormalAccessToLocation(
            GameStateView view,
            int playerId,
            string locationId,
            string excludeInfluenceId,
            EffectSpecValuationAnalyzer.CompanyInfluenceBoardFacts facts)
        {
            if (view == null || playerId <= 0 || string.IsNullOrEmpty(locationId)) return false;
            if (view.Players != null && view.Players.Any(p => p != null && p.PlayerId == playerId && string.Equals(p.CityLocationId, locationId, StringComparison.Ordinal)))
                return true;
            if (view.Map?.Influences == null) return false;
            bool hasContract = facts != null && facts.ContractHolders.Contains(playerId);
            for (int i = 0; i < view.Map.Influences.Count; i++)
            {
                var inf = view.Map.Influences[i];
                if (inf == null || !string.Equals(inf.LocationId, locationId, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(excludeInfluenceId) && string.Equals(inf.InfluenceId, excludeInfluenceId, StringComparison.Ordinal))
                    continue;
                bool isComp = EffectSpecValuationAnalyzer.IsCompanyInfluence(inf);
                if (!isComp && inf.PlayerId == playerId)
                    return true;
                if (isComp && hasContract)
                    return true;
            }
            return false;
        }

        private static bool HasOtherCompanyMarkerAtLocation(GameStateView view, string locationId, string excludeInfluenceId)
        {
            if (view?.Map?.Influences == null || string.IsNullOrEmpty(locationId)) return false;
            for (int i = 0; i < view.Map.Influences.Count; i++)
            {
                var inf = view.Map.Influences[i];
                if (!EffectSpecValuationAnalyzer.IsCompanyInfluence(inf)) continue;
                if (!string.Equals(inf.LocationId, locationId, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(excludeInfluenceId) && string.Equals(inf.InfluenceId, excludeInfluenceId, StringComparison.Ordinal))
                    continue;
                return true;
            }
            return false;
        }

        private double EvaluateCompanyRegionControlDelta(
            GameStateView view,
            MapRegionDefinition region,
            int selfPlayerId,
            int deltaCompany,
            EffectSpecValuationAnalyzer.CompanyInfluenceBoardFacts facts,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots,
            bool allowProspectSetup,
            int extraSelfDelta = 0)
        {
            if (region == null || (deltaCompany == 0 && extraSelfDelta == 0)) return 0.0;
            var counts = ComputeRegionEffectiveCounts(view, region, selfPlayerId, regionSnapshots, out int effScoreVal, out bool snapTieWin, out int selfTieScoreDelta);
            bool winsTie = snapTieWin || (regionSnapshots != null && regionSnapshots.TryGetValue(region.RegionId, out var rs) && rs.TieClaimPlayerIds.Contains(selfPlayerId));
            double before = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScoreVal, round, valueProfile, winsTie, selfTieScoreDelta);

            int c0 = CountCompanyMarkersInRegion(view, region.RegionId);
            int c1 = Math.Max(0, c0 + deltaCompany);
            int exactContribDelta = (c1 / 2) - (c0 / 2);

            if (extraSelfDelta != 0)
            {
                int cur = counts.TryGetValue(selfPlayerId, out int sc) ? sc : 0;
                counts[selfPlayerId] = Math.Max(0, cur + extraSelfDelta);
            }
            if (exactContribDelta != 0 && facts != null && facts.ContractHolders.Count > 0)
            {
                foreach (int holderPid in facts.ContractHolders)
                {
                    if (holderPid <= 0) continue;
                    int cur = counts.TryGetValue(holderPid, out int hc) ? hc : 0;
                    counts[holderPid] = Math.Max(0, cur + exactContribDelta);
                }
            }

            double after = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScoreVal, round, valueProfile, winsTie, selfTieScoreDelta);
            double totalDelta = after - before;

            // 偶->奇铺垫半对或奇->偶拆掉半对的温和潜在值（仅对已有持约者，或资源点上己方存在冲约预期时生效；航道绝不给无约前景分）
            if (exactContribDelta == 0 && deltaCompany != 0 && facts != null)
            {
                var ft = FT(valueProfile);
                int maxRounds = view?.MaxRounds > 0 ? view.MaxRounds : 8;
                bool canCompleteLater = round < maxRounds || facts.CompanySupplyRemaining > 1;
                if (facts.ContractHolders.Count > 0 && canCompleteLater)
                {
                    var hypo = new Dictionary<int, int>(counts);
                    int stepSign = deltaCompany > 0 ? +1 : -1;
                    foreach (int holderPid in facts.ContractHolders)
                    {
                        if (holderPid <= 0) continue;
                        int cur = hypo.TryGetValue(holderPid, out int hc) ? hc : 0;
                        hypo[holderPid] = Math.Max(0, cur + 1);
                    }
                    double pairVal = EvaluateRegionControlExpectedValue(hypo, selfPlayerId, effScoreVal, round, valueProfile, winsTie, selfTieScoreDelta) - after;
                    double setupWeight = deltaCompany > 0 ? ft.CompanyPairSetupAddWeight : ft.CompanyPairSetupRemoveWeight;
                    totalDelta += stepSign * pairVal * setupWeight;
                }
                else if (facts.ContractHolders.Count == 0 && allowProspectSetup && facts.SelfContractProspectWeight > 0.0)
                {
                    var hypo = new Dictionary<int, int>(counts);
                    int curSelf = hypo.TryGetValue(selfPlayerId, out int sc) ? sc : 0;
                    hypo[selfPlayerId] = Math.Max(0, curSelf + (deltaCompany > 0 ? 1 : -1));
                    double prospectDelta = EvaluateRegionControlExpectedValue(hypo, selfPlayerId, effScoreVal, round, valueProfile, winsTie, selfTieScoreDelta) - after;
                    totalDelta += prospectDelta * facts.SelfContractProspectWeight * ft.CompanyProspectRegionScale;
                }
            }

            return totalDelta;
        }

        private double EvaluateCompanySlotPlacementValue(
            GameStateView view,
            int selfPlayerId,
            string slotId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            if (string.IsNullOrEmpty(slotId) || view == null) return 0.0;
            var ft = FT(valueProfile);
            var facts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, selfPlayerId, ft);
            var region = ResolveRegionForSlot(slotId);
            bool isRoute = slotId.StartsWith("route:", StringComparison.Ordinal);

            if (isRoute)
            {
                // 前期/无人持终身安保合约时，岩蹄标记放航道无采集权、无免路费、无收路费、无区控，收益不存在；
                // 中后期对持有终身安保合约的玩家，仅核算 2:1 区控价值。
                if (facts.ContractHolders.Count == 0)
                    return -Math.Max(0.0, ft.CompanyEarlyRoutePenalty);
                return EvaluateCompanyRegionControlDelta(
                    view, region, selfPlayerId, deltaCompany: +1, facts, valueProfile, round, regionSnapshots, allowProspectSetup: false);
            }

            double score = 0.0;
            string locId = ExtractLocationIdFromSlotId(slotId);
            if (!string.IsNullOrEmpty(locId))
            {
                double harmScale = Math.Max(0.0, valueProfile?.Profile?.OpponentHarmWeight ?? ft.OpponentHarmWeight);

                if (facts.SelfHasContract)
                {
                    if (!HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, locId, null, facts))
                    {
                        score += EvaluateLocationHarvestValue(view, locId, remainingHarvestRounds, valueProfile, round, selfPlayerId);
                    }
                    else if (HasOtherCompanyMarkerAtLocation(view, locId, null))
                    {
                        score -= ft.CompanyDuplicateLocPenalty;
                    }
                }
                else if (facts.SelfContractProspectWeight > 0.0)
                {
                    if (!HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, locId, null, facts) &&
                        !HasOtherCompanyMarkerAtLocation(view, locId, null))
                    {
                        int futureHarvestRounds = Math.Max(0, remainingHarvestRounds - 1);
                        if (futureHarvestRounds > 0)
                        {
                            double futureHarvest = EvaluateLocationHarvestValue(view, locId, futureHarvestRounds, valueProfile, round, selfPlayerId);
                            score += futureHarvest * facts.SelfContractProspectWeight * ft.CompanyProspectHarvestScale;
                        }
                    }
                    else if (HasOtherCompanyMarkerAtLocation(view, locId, null))
                    {
                        score -= ft.CompanyDuplicateLocPenalty;
                    }
                }

                for (int i = 0; i < facts.OpponentContractHolders.Count; i++)
                {
                    int oppPid = facts.OpponentContractHolders[i];
                    if (!HasPlayerExistingNormalAccessToLocation(view, oppPid, locId, null, facts))
                    {
                        double oppHarvest = EvaluateLocationHarvestValue(view, locId, remainingHarvestRounds, valueProfile, round, oppPid);
                        score -= oppHarvest * harmScale;
                    }
                }
            }

            if (region != null)
            {
                score += EvaluateCompanyRegionControlDelta(
                    view, region, selfPlayerId, deltaCompany: +1, facts, valueProfile, round, regionSnapshots, allowProspectSetup: true);
            }
            return score;
        }

        private double EvaluateCompanyInfluenceMoveValue(
            GameStateView view,
            int selfPlayerId,
            InfluencePlacementView inf,
            string destSlotId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null,
            EffectSpecValuationAnalyzer.CompanyInfluenceBoardFacts precomputedFacts = null)
        {
            if (inf == null || string.IsNullOrEmpty(destSlotId)) return 0.0;
            var ft = FT(valueProfile);
            var facts = precomputedFacts ?? EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, selfPlayerId, ft);
            double harmScale = Math.Max(0.0, valueProfile?.Profile?.OpponentHarmWeight ?? ft.OpponentHarmWeight);
            double score = 0.0;

            string fromLoc = inf.LocationId ?? string.Empty;
            bool destIsRoute = destSlotId.StartsWith("route:", StringComparison.Ordinal);
            string destLoc = destIsRoute ? string.Empty : ExtractLocationIdFromSlotId(destSlotId);
            bool sameLocation = !string.IsNullOrEmpty(fromLoc) && string.Equals(fromLoc, destLoc, StringComparison.Ordinal);

            if (!sameLocation)
            {
                if (!string.IsNullOrEmpty(fromLoc))
                {
                    if (facts.SelfHasContract)
                    {
                        if (!HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, fromLoc, inf.InfluenceId, facts))
                            score -= EvaluateLocationHarvestValue(view, fromLoc, remainingHarvestRounds, valueProfile, round, selfPlayerId) * ft.MoveOwnFromHarvestLossRatio;
                    }
                    else if (facts.SelfContractProspectWeight > 0.0)
                    {
                        if (!HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, fromLoc, inf.InfluenceId, facts) &&
                            !HasOtherCompanyMarkerAtLocation(view, fromLoc, inf.InfluenceId))
                        {
                            score -= EvaluateLocationHarvestValue(view, fromLoc, remainingHarvestRounds, valueProfile, round, selfPlayerId) * facts.SelfContractProspectWeight * ft.CompanyMoveProspectFromLossScale;
                        }
                    }

                    for (int i = 0; i < facts.OpponentContractHolders.Count; i++)
                    {
                        int oppPid = facts.OpponentContractHolders[i];
                        if (!HasPlayerExistingNormalAccessToLocation(view, oppPid, fromLoc, inf.InfluenceId, facts))
                            score += EvaluateLocationHarvestValue(view, fromLoc, remainingHarvestRounds, valueProfile, round, oppPid) * harmScale;
                    }
                }

                if (destIsRoute)
                {
                    if (facts.ContractHolders.Count == 0)
                        score -= Math.Max(0.0, ft.CompanyEarlyRoutePenalty);
                }
                else if (!string.IsNullOrEmpty(destLoc))
                {
                    if (facts.SelfHasContract)
                    {
                        if (!HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, destLoc, inf.InfluenceId, facts))
                            score += EvaluateLocationHarvestValue(view, destLoc, remainingHarvestRounds, valueProfile, round, selfPlayerId);
                    }
                    else if (facts.SelfContractProspectWeight > 0.0)
                    {
                        if (!HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, destLoc, inf.InfluenceId, facts) &&
                            !HasOtherCompanyMarkerAtLocation(view, destLoc, inf.InfluenceId))
                        {
                            int futureHarvestRounds = Math.Max(0, remainingHarvestRounds - 1);
                            if (futureHarvestRounds > 0)
                                score += EvaluateLocationHarvestValue(view, destLoc, futureHarvestRounds, valueProfile, round, selfPlayerId) * facts.SelfContractProspectWeight * ft.CompanyProspectHarvestScale;
                        }
                    }

                    for (int i = 0; i < facts.OpponentContractHolders.Count; i++)
                    {
                        int oppPid = facts.OpponentContractHolders[i];
                        if (!HasPlayerExistingNormalAccessToLocation(view, oppPid, destLoc, inf.InfluenceId, facts))
                            score -= EvaluateLocationHarvestValue(view, destLoc, remainingHarvestRounds, valueProfile, round, oppPid) * harmScale;
                    }
                }
            }

            var fromRegion = ResolveRegionForInfluence(inf);
            var toRegion = ResolveRegionForSlot(destSlotId);
            if (fromRegion?.RegionId != toRegion?.RegionId)
            {
                if (fromRegion != null)
                {
                    score += EvaluateCompanyRegionControlDelta(
                        view, fromRegion, selfPlayerId, deltaCompany: -1, facts, valueProfile, round, regionSnapshots,
                        allowProspectSetup: !string.IsNullOrEmpty(fromLoc));
                }
                if (toRegion != null)
                {
                    score += EvaluateCompanyRegionControlDelta(
                        view, toRegion, selfPlayerId, deltaCompany: +1, facts, valueProfile, round, regionSnapshots,
                        allowProspectSetup: !destIsRoute);
                }
            }
            return score;
        }

        private double EvaluateCompanyInfluenceRemovalValue(
            GameStateView view,
            int selfPlayerId,
            InfluencePlacementView targetInf,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            if (targetInf == null) return 0.0;
            var ft = FT(valueProfile);
            var facts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, selfPlayerId, ft);
            if (facts.ContractHolders.Count == 0)
            {
                // 无人持有终身安保合约时，移除岩蹄标记无实质对手破坏收益，避免误抢真对手拆子机会
                return facts.SelfContractProspectWeight > 0.0
                    ? -Math.Max(0.0, ft.CompanyRemoveUnownedProspectPenalty) * facts.SelfContractProspectWeight
                    : -Math.Max(0.0, ft.CompanyRemoveUnownedBasePenalty);
            }

            double harmScale = Math.Max(0.0, valueProfile?.Profile?.OpponentHarmWeight ?? ft.OpponentHarmWeight);
            var region = ResolveRegionForInfluence(targetInf);
            double val = region != null
                ? EvaluateCompanyRegionControlDelta(view, region, selfPlayerId, deltaCompany: -1, facts, valueProfile, round, regionSnapshots, allowProspectSetup: false)
                : 0.0;

            if (!string.IsNullOrEmpty(targetInf.LocationId))
            {
                if (facts.SelfHasContract &&
                    !HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, targetInf.LocationId, targetInf.InfluenceId, facts))
                {
                    val -= EvaluateLocationHarvestValue(view, targetInf.LocationId, remainingHarvestRounds, valueProfile, round) * ft.RemoveOwnHarvestLossRatio;
                }

                double locRes = EvaluateLocationResourceValue(view, targetInf.LocationId, valueProfile, round);
                for (int i = 0; i < facts.OpponentContractHolders.Count; i++)
                {
                    int oppPid = facts.OpponentContractHolders[i];
                    if (!HasPlayerExistingNormalAccessToLocation(view, oppPid, targetInf.LocationId, targetInf.InfluenceId, facts))
                    {
                        val += ft.RemoveOppBaseBonus * ft.CompanyRemoveOppBaseScale + locRes * ft.RemoveOppLocResourceScale * harmScale;
                    }
                }
            }

            if (facts.SelfHasContract && facts.OpponentContractHolders.Count == 0)
            {
                val -= ft.RemoveOwnDuplicatePenalty;
            }
            return val;
        }

        private double EvaluateCompanyInfluenceReplaceValue(
            GameStateView view,
            int selfPlayerId,
            InfluencePlacementView targetInf,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            if (targetInf == null) return 0.0;
            var ft = FT(valueProfile);
            var facts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, selfPlayerId, ft);
            double harmScale = Math.Max(0.0, valueProfile?.Profile?.OpponentHarmWeight ?? ft.OpponentHarmWeight);

            double placeHarvest;
            if (!string.IsNullOrEmpty(targetInf.LocationId) &&
                facts.SelfHasContract &&
                !HasPlayerExistingNormalAccessToLocation(view, selfPlayerId, targetInf.LocationId, targetInf.InfluenceId, facts))
            {
                // 己方已持约且靠该岩蹄标记即可正常采集，替换为己方子仅保底采集权（并解锁额外采集）
                placeHarvest = ft.CompanyReplaceSelfOwnedRetentionBonus;
            }
            else
            {
                placeHarvest = EvaluateSlotHarvestOrRouteValue(view, selfPlayerId, targetInf.SlotId, remainingHarvestRounds, valueProfile, round);
            }

            double oppLossHarvest = 0.0;
            if (!string.IsNullOrEmpty(targetInf.LocationId) && facts.OpponentContractHolders.Count > 0)
            {
                double locHarvest = EvaluateLocationHarvestValue(view, targetInf.LocationId, remainingHarvestRounds, valueProfile, round);
                for (int i = 0; i < facts.OpponentContractHolders.Count; i++)
                {
                    int oppPid = facts.OpponentContractHolders[i];
                    if (!HasPlayerExistingNormalAccessToLocation(view, oppPid, targetInf.LocationId, targetInf.InfluenceId, facts))
                    {
                        oppLossHarvest += locHarvest * ft.ReplaceOppHarvestBonusRatio * harmScale;
                    }
                }
            }

            var region = ResolveRegionForInfluence(targetInf);
            double regionSwing = region != null
                ? EvaluateCompanyRegionControlDelta(view, region, selfPlayerId, deltaCompany: -1, facts, valueProfile, round, regionSnapshots, allowProspectSetup: false, extraSelfDelta: +1)
                : 0.0;
            double tempoBonus = facts.OpponentContractHolders.Count > 0 ? ft.ReplaceTempoFlatBonus * ft.CompanyReplaceOppTempoScale : 0.0;
            return placeHarvest + oppLossHarvest + regionSwing + tempoBonus;
        }

        private double EvaluateInfluenceMoveValue(
            GameStateView view,
            int selfPlayerId,
            string influenceId,
            string destSlotId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            var inf = view.Map?.Influences?.FirstOrDefault(i => i.InfluenceId == influenceId || i.SlotId == influenceId);
            if (inf == null)
                return EvaluateSlotPlacementValue(view, selfPlayerId, destSlotId, remainingHarvestRounds, valueProfile, round, regionSnapshots);

            if (EffectSpecValuationAnalyzer.IsCompanyInfluence(inf))
                return EvaluateCompanyInfluenceMoveValue(view, selfPlayerId, inf, destSlotId, remainingHarvestRounds, valueProfile, round, regionSnapshots);

            var fromRegion = ResolveRegionForInfluence(inf);
            var toRegion = ResolveRegionForSlot(destSlotId);

            var ft = FT(valueProfile);
            if (inf.PlayerId == selfPlayerId)
            {
                double toHarvest = EvaluateSlotHarvestOrRouteValue(view, selfPlayerId, destSlotId, remainingHarvestRounds, valueProfile, round);
                double fromHarvest = EvaluateInfluenceHarvestOrRouteValue(view, selfPlayerId, inf, remainingHarvestRounds, valueProfile, round);
                double regionDelta = 0.0;
                if (fromRegion?.RegionId != toRegion?.RegionId)
                {
                    if (toRegion != null)
                        regionDelta += EvaluateShallowRegionControlDelta(view, toRegion, selfPlayerId, selfDelta: +1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots);
                    if (fromRegion != null)
                        regionDelta += EvaluateShallowRegionControlDelta(view, fromRegion, selfPlayerId, selfDelta: -1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots);
                }
                return (toHarvest - fromHarvest * ft.MoveOwnFromHarvestLossRatio) + regionDelta;
            }

            // 移动对手影响力：从对手有威胁的高价值区移出，移入对手无关紧要/已弃或低价值点
            double oppFromHarvest = EvaluateInfluenceHarvestOrRouteValue(view, inf.PlayerId, inf, remainingHarvestRounds, valueProfile, round);
            double oppToHarvest = EvaluateSlotHarvestOrRouteValue(view, inf.PlayerId, destSlotId, remainingHarvestRounds, valueProfile, round);
            double oppRegionSwing = 0.0;
            if (fromRegion?.RegionId != toRegion?.RegionId)
            {
                if (fromRegion != null)
                    oppRegionSwing += EvaluateShallowRegionControlDelta(view, fromRegion, selfPlayerId, selfDelta: 0, oppPlayerId: inf.PlayerId, oppDelta: -1, valueProfile, round, regionSnapshots);
                if (toRegion != null)
                    oppRegionSwing += EvaluateShallowRegionControlDelta(view, toRegion, selfPlayerId, selfDelta: 0, oppPlayerId: inf.PlayerId, oppDelta: +1, valueProfile, round, regionSnapshots);
            }
            return (oppFromHarvest - oppToHarvest) * ft.MoveOppHarvestSwingScale + oppRegionSwing;
        }

        private double EvaluateInfluenceReplaceValue(
            GameStateView view,
            int selfPlayerId,
            string slotOrInfluenceId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            var targetInf = view.Map?.Influences?.FirstOrDefault(i => i.InfluenceId == slotOrInfluenceId || i.SlotId == slotOrInfluenceId);
            if (targetInf == null)
                return EvaluateSlotPlacementValue(view, selfPlayerId, slotOrInfluenceId, remainingHarvestRounds, valueProfile, round, regionSnapshots);

            if (EffectSpecValuationAnalyzer.IsCompanyInfluence(targetInf))
                return EvaluateCompanyInfluenceReplaceValue(view, selfPlayerId, targetInf, remainingHarvestRounds, valueProfile, round, regionSnapshots);

            var ft = FT(valueProfile);
            if (targetInf.PlayerId == selfPlayerId)
            {
                // 替换己方已有影响力几乎无净收益，应强烈避免
                return -ft.ReplaceOwnSlotPenalty;
            }

            double placeHarvest = EvaluateSlotHarvestOrRouteValue(view, selfPlayerId, targetInf.SlotId, remainingHarvestRounds, valueProfile, round);
            double oppLossHarvest = EvaluateInfluenceHarvestOrRouteValue(view, targetInf.PlayerId, targetInf, remainingHarvestRounds, valueProfile, round) * ft.ReplaceOppHarvestBonusRatio;
            var region = ResolveRegionForInfluence(targetInf);
            double regionSwing = region != null
                ? EvaluateShallowRegionControlDelta(view, region, selfPlayerId, selfDelta: +1, oppPlayerId: targetInf.PlayerId, oppDelta: -1, valueProfile, round, regionSnapshots)
                : 0.0;
            return placeHarvest + oppLossHarvest + regionSwing + ft.ReplaceTempoFlatBonus;
        }

        private double EvaluateSlotPlacementValue(
            GameStateView view,
            int playerId,
            string slotId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            if (string.IsNullOrEmpty(slotId)) return 0.0;
            double score = EvaluateSlotHarvestOrRouteValue(view, playerId, slotId, remainingHarvestRounds, valueProfile, round);
            var region = ResolveRegionForSlot(slotId);
            double regionDelta = region != null
                ? EvaluateShallowRegionControlDelta(view, region, playerId, selfDelta: +1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots)
                : 0.0;

            // 资源点落子若正处于对手城市（或己方红区推进路径）的 1 跳必经高风险碾压位，按预期存活折损折扣收益
            if (slotId.StartsWith("location:", StringComparison.Ordinal) && remainingHarvestRounds >= 2)
            {
                string locId = ExtractLocationIdFromSlotId(slotId);
                if (!string.IsNullOrEmpty(locId))
                {
                    double trampleRisk = ComputeLocationPlacementTrampleDiscount(view, playerId, locId, round, valueProfile);
                    if (trampleRisk > 1e-6)
                    {
                        if (score > 0.0) score *= (1.0 - trampleRisk);
                        if (regionDelta > 0.0) regionDelta *= (1.0 - trampleRisk * 0.55);
                    }
                }
            }

            return score + regionDelta;
        }

        private double ComputeLocationPlacementTrampleDiscount(
            GameStateView view,
            int playerId,
            string locationId,
            int round,
            ValueProfileService valueProfile)
        {
            if (view?.Players == null || string.IsNullOrEmpty(locationId)) return 0.0;
            int locRedDist = GetDistanceToRedZone(locationId);
            bool locHasPure = view.Map?.ResourceTokens?.Any(t =>
                t != null && string.Equals(t.LocationId, locationId, StringComparison.Ordinal) && t.ResourceType == ResourceType.PureOriginium) == true;
            double maxRisk = 0.0;
            var ft = FT(valueProfile);

            for (int i = 0; i < view.Players.Count; i++)
            {
                var p = view.Players[i];
                if (p == null || string.IsNullOrEmpty(p.CityLocationId) || string.Equals(p.CityLocationId, locationId, StringComparison.Ordinal))
                    continue;
                if (GetHopDistance(p.CityLocationId, locationId) != 1)
                    continue;

                int cityRedDist = GetDistanceToRedZone(p.CityLocationId);
                bool advancesToRed = locRedDist < cityRedDist;
                if (p.PlayerId == playerId)
                {
                    if (round <= 3 && advancesToRed && (valueProfile?.Profile?.RedZoneApproachPotential ?? 0.0) > ft.ExploreRedPathMinApproach)
                    {
                        if (0.28 > maxRisk) maxRisk = 0.28;
                    }
                }
                else
                {
                    bool oppCityHasPure = view.Map?.ResourceTokens?.Any(t =>
                        t != null && string.Equals(t.LocationId, p.CityLocationId, StringComparison.Ordinal) && t.ResourceType == ResourceType.PureOriginium) == true;
                    if (locHasPure && !oppCityHasPure)
                    {
                        if (0.35 > maxRisk) maxRisk = 0.35;
                    }
                    else if (round <= 5 && advancesToRed)
                    {
                        if (0.32 > maxRisk) maxRisk = 0.32;
                    }
                }
            }

            return maxRisk;
        }

        private double EvaluateSlotHarvestOrRouteValue(
            GameStateView view,
            int playerId,
            string slotId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round)
        {
            if (string.IsNullOrEmpty(slotId)) return 0.0;
            double score = 0.0;

            var ft = FT(valueProfile);
            if (slotId.StartsWith("location:", StringComparison.Ordinal))
            {
                string[] parts = slotId.Split(':');
                if (parts.Length >= 2)
                {
                    string locationId = parts[1];
                    // 规则：每个资源点在每次采集中对同一玩家最多结算 1 次（无论凭移动城市还是 1~N 枚影响力）。
                    // 因此若己方移动城市已驻扎该点，或己方在该点已有影响力，新增落子的边际采集增量为 0（区控净收益在外部单独计入）。
                    var self = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
                    bool hasOwnCityHere = self != null && self.CityLocationId == locationId;
                    int ownCubesHere = view.Map?.Influences?.Count(i => i != null && i.PlayerId == playerId && !EffectSpecValuationAnalyzer.IsCompanyInfluence(i) && i.LocationId == locationId) ?? 0;
                    if (hasOwnCityHere)
                    {
                        score -= ft.SlotOwnCityFootPenalty;
                    }
                    else if (ownCubesHere > 0)
                    {
                        score -= ft.SlotDuplicateOwnPenalty;
                    }
                    else
                    {
                        score += EvaluateLocationHarvestValue(view, locationId, remainingHarvestRounds, valueProfile, round, playerId);
                    }
                }
            }
            else if (slotId.StartsWith("route:", StringComparison.Ordinal))
            {
                string[] parts = slotId.Split(':');
                if (parts.Length >= 2)
                {
                    string routeId = parts[1];
                    var snap = GetOrBuildRouteTrafficSnapshot(view, valueProfile);
                    int ownCubesOnRoute = GetOwnRouteCubeCount(snap, playerId, routeId);
                    if (ownCubesOnRoute > 0)
                    {
                        // 规则：同一航道放第 2 枚己方影响力不增加免路费或收租能力（仅提供外部区控增量），杜绝双份航道流量虚高
                        score -= ft.SlotDuplicateOwnPenalty * 0.55;
                    }
                    else
                    {
                        score += EvaluateRouteControlValue(view, playerId, routeId, remainingHarvestRounds, valueProfile, round);
                    }
                }
            }

            return score;
        }

        private double EvaluateInfluenceHarvestOrRouteValue(
            GameStateView view,
            int playerId,
            InfluencePlacementView existing,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round)
        {
            if (existing == null) return 0.0;
            if (!string.IsNullOrEmpty(existing.LocationId))
            {
                bool hasCityThere = view.Players?.Any(p => p != null && p.PlayerId == playerId && p.CityLocationId == existing.LocationId) == true;
                if (hasCityThere) return 0.0;
                int cubesThere = view.Map?.Influences?.Count(i => i != null && i.PlayerId == playerId && !EffectSpecValuationAnalyzer.IsCompanyInfluence(i) && i.LocationId == existing.LocationId) ?? 0;
                double fullHarvest = EvaluateLocationHarvestValue(view, existing.LocationId, remainingHarvestRounds, valueProfile, round, playerId);
                return cubesThere > 1 ? fullHarvest * FT(valueProfile).DuplicateCubeHarvestRetention : fullHarvest;
            }
            if (!string.IsNullOrEmpty(existing.RouteId))
            {
                var snap = GetOrBuildRouteTrafficSnapshot(view, valueProfile);
                int cubesOnRoute = GetOwnRouteCubeCount(snap, playerId, existing.RouteId);
                double fullRoute = EvaluateRouteControlValue(view, playerId, existing.RouteId, remainingHarvestRounds, valueProfile, round);
                return cubesOnRoute > 1 ? fullRoute * FT(valueProfile).DuplicateCubeHarvestRetention : fullRoute;
            }
            return 0.0;
        }

        private double EvaluateInfluenceRemovalValue(
            GameStateView view,
            int selfPlayerId,
            string slotOrInfluenceId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            var targetInf = view.Map?.Influences?.FirstOrDefault(i => i.InfluenceId == slotOrInfluenceId || i.SlotId == slotOrInfluenceId);
            if (targetInf == null) return 0.0;

            if (EffectSpecValuationAnalyzer.IsCompanyInfluence(targetInf))
                return EvaluateCompanyInfluenceRemovalValue(view, selfPlayerId, targetInf, remainingHarvestRounds, valueProfile, round, regionSnapshots);

            var region = ResolveRegionForInfluence(targetInf);

            var ft = FT(valueProfile);
            if (targetInf.PlayerId == selfPlayerId)
            {
                // 移除己方影响力为负面代价：若被迫自拆，优先拆驻城脚下冗余子、已放弃区/溢出安全区/重复格（采集与区控损失接近 0）
                double harvestLoss = EvaluateInfluenceHarvestOrRouteValue(view, selfPlayerId, targetInf, remainingHarvestRounds, valueProfile, round) * ft.RemoveOwnHarvestLossRatio;
                double regionLoss = region != null
                    ? -EvaluateShallowRegionControlDelta(view, region, selfPlayerId, selfDelta: -1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots)
                    : 0.0;
                bool hasOwnCityThere = !string.IsNullOrEmpty(targetInf.LocationId) &&
                    view.Players?.Any(p => p != null && p.PlayerId == selfPlayerId && p.CityLocationId == targetInf.LocationId) == true;
                bool duplicateHere = hasOwnCityThere || (!string.IsNullOrEmpty(targetInf.LocationId) &&
                    view.Map.Influences.Count(i => i.PlayerId == selfPlayerId && i.LocationId == targetInf.LocationId) > 1);
                double remTriggerBonus = valueProfile?.DynamicPricing?.RemoveOwnTriggerBonusPerUse ?? 0.0;
                double presencePenalty = duplicateHere
                    ? (hasOwnCityThere && remTriggerBonus > 0.0 ? ft.RemoveOwnDuplicatePenalty * ft.RemoveOwnCityFootSynergyRatio : ft.RemoveOwnDuplicatePenalty)
                    : ft.RemoveOwnBasePenalty;
                double baseSelfLoss = -(harvestLoss + regionLoss + presencePenalty);
                return baseSelfLoss + remTriggerBonus;
            }

            double val = ft.RemoveOppBaseBonus;
            if (!string.IsNullOrEmpty(targetInf.LocationId))
            {
                bool oppCityThere = view.Players?.Any(p => p != null && p.PlayerId == targetInf.PlayerId && p.CityLocationId == targetInf.LocationId) == true;
                if (oppCityThere)
                {
                    // 对手驻城脚下的滞留冗余子本身无增量采集且释放回对手供应堆，基础破坏收益折半
                    val *= ft.RemoveOppCityFootScale;
                }
                int oppCubesThere = view.Map?.Influences?.Count(i => i != null && i.PlayerId == targetInf.PlayerId && i.LocationId == targetInf.LocationId) ?? 1;
                double anchorScale = oppCityThere ? 0.0 : (oppCubesThere > 1 ? ft.RemoveOppDuplicateAnchorScale : 1.0);
                val += EvaluateLocationResourceValue(view, targetInf.LocationId, valueProfile, round) * ft.RemoveOppLocResourceScale * anchorScale;
            }
            else if (!string.IsNullOrEmpty(targetInf.RouteId))
            {
                int targetOwner = targetInf.PlayerId > 0 ? targetInf.PlayerId : selfPlayerId;
                var snap = GetOrBuildRouteTrafficSnapshot(view, valueProfile);
                int oppRouteCubes = GetOwnRouteCubeCount(snap, targetOwner, targetInf.RouteId);
                double routeAnchor = oppRouteCubes > 1 ? ft.RemoveOppDuplicateAnchorScale : 1.0;
                val += EvaluateRouteControlValue(view, targetOwner, targetInf.RouteId, remainingHarvestRounds, valueProfile, round) * ft.RemoveOppRouteScale * routeAnchor;
            }

            if (region != null)
            {
                val += EvaluateShallowRegionControlDelta(view, region, selfPlayerId, selfDelta: 0, oppPlayerId: targetInf.PlayerId, oppDelta: -1, valueProfile, round, regionSnapshots);
            }
            return val;
        }

        private double EvaluateExploreLocationValue(
            GameStateView view,
            int playerId,
            string locationId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null,
            StrategicContext strategicContext = null)
        {
            double baseVal = EvaluateLocationHarvestValue(view, locationId, remainingHarvestRounds, valueProfile, round);
            double regionDelta = 0.0;
            if (!string.IsNullOrEmpty(locationId))
            {
                var region = ResolveRegionForLocation(locationId);
                if (region != null)
                {
                    regionDelta = EvaluateShallowRegionControlDelta(view, region, playerId, selfDelta: +1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots);
                    baseVal += regionDelta;
                }
            }
            if (string.IsNullOrEmpty(locationId)) return baseVal;

            // 探索未揭开地块会翻开对应颜色事件牌并生成该点长期可采资源（官方与 DIY 地图通用）
            try
            {
                var loc = mapQuery.GetLocation(locationId);
                bool hasTokensAlready = view.Map?.ResourceTokens?.Any(t => t.LocationId == locationId) == true;
                if (!hasTokensAlready)
                {
                    var ft = FT(valueProfile);
                    string evKey = loc.EventColor == EventColor.Red ? "event.red"
                        : loc.EventColor == EventColor.Yellow ? "event.yellow"
                        : "event.green";
                    double eventVal = valueProfile.GetEffectValue(evKey, round);
                    baseVal += eventVal;
                    // 翻开新资源点后带来的剩余回合采集潜力（按真实事件牌堆颜色分布估算，禁止误读底图占位 ResourceType）
                    double unitRes = EstimateUnrevealedLocationResourceValue(view, loc, valueProfile, round);
                    double zoneMult = loc.IsRedZone ? ft.RedZoneLocationHarvestMult : ft.OuterZoneLocationHarvestMult;
                    double harvestFactor = Math.Min(ft.HarvestHorizonCap, ft.HarvestBaseOffset + remainingHarvestRounds * ft.HarvestPerRoundSlope);
                    double futureHarvestVal = unitRes * zoneMult * Math.Max(ft.HarvestSlotScale, ft.ExploreFutureYieldScale) * harvestFactor * valueProfile.Profile.HarvestSpatialScale;
                    baseVal += futureHarvestVal;

                    // 统一亏动模型：R1-R3 进红区途中探索自身进红区必经/最短路径格会迫使未来在“自碾（浪费本次探索）”与“绕路（多花 Δd 动移城）”间二选一
                    baseVal -= EvaluateExploreRedPathActionLoss(
                        view,
                        playerId,
                        locationId,
                        loc,
                        remainingHarvestRounds,
                        valueProfile,
                        round,
                        strategicContext,
                        eventVal,
                        futureHarvestVal,
                        harvestFactor,
                        regionDelta);
                }
            }
            catch (ArgumentException) { }
            return baseVal;
        }

        private ExploreRedPathBfsSnapshot GetOrBuildExploreRedPathBfsSnapshot(
            GameStateView view,
            int playerId,
            string myCity)
        {
            ulong stateHash = 14695981039346656037UL;
            unchecked
            {
                void MixStr(string s)
                {
                    stateHash = (stateHash ^ 0xFFUL) * 1099511628211UL;
                    if (string.IsNullOrEmpty(s)) return;
                    for (int i = 0; i < s.Length; i++) stateHash = (stateHash ^ s[i]) * 1099511628211UL;
                }
                if (view?.Players != null)
                {
                    for (int i = 0; i < view.Players.Count; i++)
                    {
                        var p = view.Players[i];
                        if (p != null && p.PlayerId != playerId && !string.IsNullOrEmpty(p.CityLocationId))
                            MixStr(p.CityLocationId);
                    }
                }
                if (view?.Map?.Influences != null)
                {
                    for (int i = 0; i < view.Map.Influences.Count; i++)
                    {
                        var inf = view.Map.Influences[i];
                        if (inf != null && inf.PlayerId == playerId &&
                            !string.IsNullOrEmpty(inf.LocationId) &&
                            !string.Equals(inf.OwnerSubject?.SubjectType, "company", StringComparison.Ordinal))
                        {
                            MixStr(inf.LocationId);
                        }
                    }
                }
            }
            string key = $"{view?.GameId ?? string.Empty}|{view?.ContentPackHash ?? string.Empty}|{view?.StateRevision ?? -1}|{playerId}|{myCity}|{stateHash:x16}";
            if (!string.IsNullOrEmpty(view?.GameId) && (view?.StateRevision ?? 0) > 0)
            {
                lock (exploreBfsCacheLock)
                {
                    if (cachedExploreBfsSnapshot != null && string.Equals(cachedExploreBfsKey, key, StringComparison.Ordinal))
                        return cachedExploreBfsSnapshot;
                }
            }

            var otherCities = new HashSet<string>(StringComparer.Ordinal);
            if (view?.Players != null)
            {
                foreach (var p in view.Players)
                {
                    if (p != null && p.PlayerId != playerId && !string.IsNullOrEmpty(p.CityLocationId))
                        otherCities.Add(p.CityLocationId);
                }
            }

            var ownCubes = new HashSet<string>(StringComparer.Ordinal);
            if (view?.Map?.Influences != null)
            {
                foreach (var inf in view.Map.Influences)
                {
                    if (inf != null && inf.PlayerId == playerId &&
                        !string.IsNullOrEmpty(inf.LocationId) &&
                        !string.Equals(inf.OwnerSubject?.SubjectType, "company", StringComparison.Ordinal))
                    {
                        ownCubes.Add(inf.LocationId);
                    }
                }
            }

            var activeOwnCubes = ownCubes;
            var revDist = ComputeReverseCleanDistancesToRedZone(otherCities, activeOwnCubes, excludeLocId: null);
            int d0 = revDist.TryGetValue(myCity, out int dClean) ? dClean : 99;
            if (d0 >= 90)
            {
                // 若所有零自碾路径均被己方影响力堵死，退回仅避开他城占格的最短距离（不再直接误判为无冲突）
                activeOwnCubes = null;
                revDist = ComputeReverseCleanDistancesToRedZone(otherCities, null, excludeLocId: null);
                d0 = revDist.TryGetValue(myCity, out int dFallback) ? dFallback : 99;
            }
            var hopFromCity = ComputeCleanHopsFromCity(myCity, otherCities, activeOwnCubes);
            var snap = new ExploreRedPathBfsSnapshot
            {
                OtherCities = otherCities,
                ActiveOwnCubes = activeOwnCubes,
                BaseDistToRed = d0,
                HopFromCity = hopFromCity,
                ReverseDistToRed = revDist
            };

            if (!string.IsNullOrEmpty(view?.GameId))
            {
                lock (exploreBfsCacheLock)
                {
                    cachedExploreBfsKey = key;
                    cachedExploreBfsSnapshot = snap;
                }
            }
            return snap;
        }

        private double EvaluateExploreRedPathActionLoss(
            GameStateView view,
            int playerId,
            string targetLocId,
            MapLocationDefinition targetLoc,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            StrategicContext strategicContext,
            double eventVal,
            double futureHarvestVal,
            double harvestFactor,
            double regionDelta)
        {
            if (round > 3 || targetLoc == null || !targetLoc.CanDockCity || targetLoc.IsRedZone)
                return 0.0;
            if (strategicContext != null && strategicContext.RouteStance == StrategicRouteStance.Camp)
                return 0.0;
            var ft = FT(valueProfile);
            if ((valueProfile?.Profile?.RedZoneApproachPotential ?? 0.0) <= ft.ExploreRedPathMinApproach)
                return 0.0;

            var self = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            string myCity = self?.CityLocationId ?? string.Empty;
            if (string.IsNullOrEmpty(myCity) || string.Equals(myCity, targetLocId, StringComparison.Ordinal))
                return 0.0;

            var snap = GetOrBuildExploreRedPathBfsSnapshot(view, playerId, myCity);
            if (snap.OtherCities.Contains(targetLocId) || snap.BaseDistToRed < 2 || snap.BaseDistToRed >= 90)
                return 0.0;

            int d0 = snap.BaseDistToRed;
            int hopFromCity = snap.HopFromCity.TryGetValue(targetLocId, out int hc) ? hc : 99;
            int distTargetToRed = snap.ReverseDistToRed.TryGetValue(targetLocId, out int dr) ? dr : 99;
            if (hopFromCity <= 0 || hopFromCity >= 90 || distTargetToRed <= 0 || distTargetToRed >= d0)
                return 0.0;

            // 若目标格根本不在当前任意干净进红区最短路上，则排除它不会增加最短路径长度，直接 O(1) 返回 0
            if (hopFromCity + distTargetToRed > d0)
                return 0.0;

            int etaRounds = Math.Max(1, Math.Min(hopFromCity, Math.Max(1, 4 - round)));
            double earlyFactor = Math.Min(ft.HarvestHorizonCap, ft.HarvestBaseOffset + Math.Min(etaRounds, remainingHarvestRounds) * ft.HarvestPerRoundSlope);
            double lostHarvestShare = harvestFactor > 1e-6
                ? Math.Max(ft.ExploreRedPathMinLostShare, Math.Min(1.0, 1.0 - (earlyFactor / harvestFactor) * ft.ExploreRedPathEarlyHarvestCredit))
                : 0.75;
            double selfTrampleLoss = Math.Max(0.0, eventVal)
                                   + Math.Max(0.0, futureHarvestVal) * lostHarvestShare
                                   + Math.Max(0.0, regionDelta);

            double lostActionUnit = EffectSpecValuationAnalyzer.ResolveLostActionValue(strategicContext, valueProfile);
            double shardUnit = valueProfile.GetEffectiveUnitPrice(AssetValueKind.OriginiumShard, round);
            double oneMoveActionLoss = Math.Max(0.0, lostActionUnit + shardUnit);

            int d1 = ComputeCleanDistanceToRedZone(myCity, snap.OtherCities, snap.ActiveOwnCubes, excludeLocId: targetLocId);
            if (d1 >= 90)
            {
                // 排除目标格后已不存在任何合法绕路：必然只能自碾，直接按完整自碾损失结算（不假定存在虚构的 2 跳绕路）
                return selfTrampleLoss;
            }

            int detourHops = Math.Max(0, d1 - d0);
            if (detourHops >= 1)
            {
                double detourLoss = detourHops * oneMoveActionLoss;
                return Math.Min(selfTrampleLoss, detourLoss);
            }

            // Δd == 0：目标位于并行干净最短路上，基于缓存的同层节点直接统计其余并行支路与对手邻接威胁（零额外 BFS）
            int altBranches = 0;
            bool altThreatenedByOpp = false;
            foreach (var kv in snap.HopFromCity)
            {
                if (kv.Value != hopFromCity) continue;
                string candLoc = kv.Key;
                if (string.Equals(candLoc, targetLocId, StringComparison.Ordinal)) continue;
                if (snap.ReverseDistToRed.TryGetValue(candLoc, out int cd) && hopFromCity + cd == d0)
                {
                    altBranches++;
                    if (!altThreatenedByOpp && snap.OtherCities.Count > 0)
                    {
                        foreach (string oc in snap.OtherCities)
                        {
                            if (GetHopDistance(oc, candLoc) <= 1)
                            {
                                altThreatenedByOpp = true;
                                break;
                            }
                        }
                    }
                }
            }

            if (altBranches <= 0)
                return Math.Min(selfTrampleLoss, oneMoveActionLoss);

            double blockProb = altBranches == 1
                ? (altThreatenedByOpp ? ft.ExploreRedPathBlockProb1Threat : ft.ExploreRedPathBlockProb1Safe)
                : (altThreatenedByOpp ? ft.ExploreRedPathBlockProbMultiThreat : ft.ExploreRedPathBlockProbMultiSafe);
            if (hopFromCity >= 2)
                blockProb *= ft.ExploreRedPathFarHopDecay;

            return blockProb * Math.Min(selfTrampleLoss, oneMoveActionLoss);
        }

        private Dictionary<string, int> ComputeReverseCleanDistancesToRedZone(
            HashSet<string> otherCities,
            HashSet<string> ownCubes,
            string excludeLocId)
        {
            var dist = new Dictionary<string, int>(StringComparer.Ordinal);
            if (mapQuery?.Map?.Locations == null) return dist;
            var queue = new Queue<string>();
            foreach (var loc in mapQuery.Map.Locations)
            {
                if (loc == null || !loc.IsRedZone || !loc.CanDockCity || string.IsNullOrEmpty(loc.LocationId)) continue;
                // 先检查动态占位与排除目标，绝不把被他城占据的红区格当成可停靠终点
                if (!string.IsNullOrEmpty(excludeLocId) && string.Equals(loc.LocationId, excludeLocId, StringComparison.Ordinal)) continue;
                if (otherCities != null && otherCities.Contains(loc.LocationId)) continue;
                if (ownCubes != null && ownCubes.Contains(loc.LocationId)) continue;
                if (!dist.ContainsKey(loc.LocationId))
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
                    foreach (var adj in mapQuery.GetAdjacentLocations(cur))
                    {
                        if (adj == null || !adj.CanDockCity || adj.IsRedZone || string.IsNullOrEmpty(adj.LocationId)) continue;
                        if (!string.IsNullOrEmpty(excludeLocId) && string.Equals(adj.LocationId, excludeLocId, StringComparison.Ordinal)) continue;
                        if (otherCities != null && otherCities.Contains(adj.LocationId)) continue;
                        if (ownCubes != null && ownCubes.Contains(adj.LocationId)) continue;
                        if (!dist.ContainsKey(adj.LocationId))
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

        private Dictionary<string, int> ComputeCleanHopsFromCity(
            string startLocId,
            HashSet<string> otherCities,
            HashSet<string> ownCubes)
        {
            var dist = new Dictionary<string, int>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(startLocId) || mapQuery?.Map == null) return dist;
            dist[startLocId] = 0;
            var queue = new Queue<string>();
            queue.Enqueue(startLocId);
            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                int d = dist[cur];
                try
                {
                    foreach (var adj in mapQuery.GetAdjacentLocations(cur))
                    {
                        if (adj == null || !adj.CanDockCity || adj.IsRedZone || string.IsNullOrEmpty(adj.LocationId)) continue;
                        if (otherCities != null && otherCities.Contains(adj.LocationId)) continue;
                        if (ownCubes != null && ownCubes.Contains(adj.LocationId)) continue;
                        if (!dist.ContainsKey(adj.LocationId))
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

        private int ComputeCleanDistanceToRedZone(
            string startLocId,
            HashSet<string> otherCities,
            HashSet<string> ownCubes,
            string excludeLocId)
        {
            if (string.IsNullOrEmpty(startLocId) || mapQuery?.Map == null) return 99;
            try
            {
                var startDef = mapQuery.GetLocation(startLocId);
                if (startDef != null && startDef.IsRedZone) return 0;
            }
            catch (ArgumentException) { return 99; }

            var dist = new Dictionary<string, int>(StringComparer.Ordinal) { [startLocId] = 0 };
            var queue = new Queue<string>();
            queue.Enqueue(startLocId);
            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                int d = dist[cur];
                try
                {
                    foreach (var adj in mapQuery.GetAdjacentLocations(cur))
                    {
                        if (adj == null || !adj.CanDockCity || string.IsNullOrEmpty(adj.LocationId)) continue;
                        // 先校验排除点与动态占位/己方障碍，再接受红区终点
                        if (!string.IsNullOrEmpty(excludeLocId) && string.Equals(adj.LocationId, excludeLocId, StringComparison.Ordinal)) continue;
                        if (otherCities != null && otherCities.Contains(adj.LocationId)) continue;
                        if (ownCubes != null && ownCubes.Contains(adj.LocationId)) continue;
                        if (adj.IsRedZone) return d + 1;
                        if (!dist.ContainsKey(adj.LocationId))
                        {
                            dist[adj.LocationId] = d + 1;
                            queue.Enqueue(adj.LocationId);
                        }
                    }
                }
                catch (ArgumentException) { }
            }
            return 99;
        }

        private double EvaluateLocationHarvestValue(
            GameStateView view,
            string locationId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            int playerId = -1)
        {
            if (string.IsNullOrEmpty(locationId) || remainingHarvestRounds <= 0) return 0.0;
            var ft = FT(valueProfile);
            double resourceVal = EvaluateLocationResourceValue(view, locationId, valueProfile, round);
            if (resourceVal <= 1e-6) return 0.0;
            bool isRed = redZoneDistances.TryGetValue(locationId, out int d) && d == 0;
            double zoneMult = isRed ? ft.RedZoneLocationHarvestMult : ft.OuterZoneLocationHarvestMult;
            double harvestFactor = Math.Min(ft.HarvestHorizonCap, ft.HarvestBaseOffset + remainingHarvestRounds * ft.HarvestPerRoundSlope);
            double tollEfficiency = 1.0;
            if (playerId > 0 && view != null)
            {
                var snap = GetOrBuildRouteTrafficSnapshot(view, valueProfile);
                if (snap.PlayerCityById.TryGetValue(playerId, out string selfCity) &&
                    !string.IsNullOrEmpty(selfCity) &&
                    !string.Equals(selfCity, locationId, StringComparison.Ordinal) &&
                    snap.MinTollFromCity.TryGetValue(playerId, out var distMap) &&
                    distMap.TryGetValue(locationId, out int minToll) &&
                    minToll < 999)
                {
                    if (minToll == 0)
                    {
                        tollEfficiency = Math.Max(1.0, ft.LocationFreeRouteHarvestBonus);
                    }
                    else
                    {
                        double goldUnitNow = valueProfile != null ? valueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, round) : 1.0;
                        double avgGoldUnit = 0.5 * goldUnitNow + 0.5 * 0.8;
                        double estTollCost = minToll * avgGoldUnit * Math.Max(0.05, ft.LocationEstTollCostDiscount);
                        tollEfficiency = Math.Max(0.20, Math.Min(1.0, (resourceVal - estTollCost) / Math.Max(1.0, resourceVal)));
                    }
                }
            }
            return resourceVal * tollEfficiency * zoneMult * ft.HarvestSlotScale * harvestFactor * valueProfile.Profile.HarvestSpatialScale;
        }

        private double EvaluateLocationResourceValue(
            GameStateView view,
            string locationId,
            ValueProfileService valueProfile,
            int round)
        {
            if (view.Map?.ResourceTokens == null) return 0.0;
            double total = 0.0;
            foreach (var token in view.Map.ResourceTokens)
            {
                if (token.LocationId != locationId) continue;
                total += token.Amount * valueProfile.GetEffectiveUnitPrice(ValueProfile.ToAssetKind(token.ResourceType), round);
            }
            return total;
        }

        private MapRegionDefinition ResolveRegionForLocation(string locationId)
        {
            if (string.IsNullOrEmpty(locationId)) return null;
            try { return mapQuery.GetRegionForLocation(locationId); }
            catch (ArgumentException) { return null; }
        }

        private MapRegionDefinition ResolveRegionForRoute(string routeId)
        {
            if (string.IsNullOrEmpty(routeId)) return null;
            try
            {
                var route = mapQuery.GetRoute(routeId);
                if (string.IsNullOrEmpty(route.RegionId)) return null;
                return mapQuery.Map?.Regions?.FirstOrDefault(r => r != null && r.RegionId == route.RegionId);
            }
            catch (ArgumentException) { return null; }
        }

        public int GetDistanceToRedZone(string locationId)
        {
            if (string.IsNullOrEmpty(locationId)) return 99;
            return redZoneDistances.TryGetValue(locationId, out int d) ? d : 99;
        }

        public static string ExtractLocationIdFromSlotId(string slotId)
        {
            if (string.IsNullOrEmpty(slotId)) return string.Empty;
            if (slotId.StartsWith("location:", StringComparison.Ordinal))
            {
                var parts = slotId.Split(':');
                return parts.Length >= 2 ? parts[1] : string.Empty;
            }
            if (slotId.StartsWith("route:", StringComparison.Ordinal)) return string.Empty;
            return slotId;
        }

        private MapRegionDefinition ResolveRegionForSlot(string slotId)
        {
            if (string.IsNullOrEmpty(slotId)) return null;
            if (slotId.StartsWith("location:", StringComparison.Ordinal))
            {
                var parts = slotId.Split(':');
                return parts.Length >= 2 ? ResolveRegionForLocation(parts[1]) : null;
            }
            if (slotId.StartsWith("route:", StringComparison.Ordinal))
            {
                var parts = slotId.Split(':');
                return parts.Length >= 2 ? ResolveRegionForRoute(parts[1]) : null;
            }
            return ResolveRegionForLocation(slotId);
        }

        private MapRegionDefinition ResolveRegionForInfluence(InfluencePlacementView inf)
        {
            if (inf == null) return null;
            if (!string.IsNullOrEmpty(inf.LocationId)) return ResolveRegionForLocation(inf.LocationId);
            if (!string.IsNullOrEmpty(inf.RouteId)) return ResolveRegionForRoute(inf.RouteId);
            return ResolveRegionForSlot(inf.SlotId);
        }

        /// <summary>
        /// 精确按规则统计某区域当前有效影响力（过滤 PlayerId <= 0 公共标记，补齐 SlotId 归属，计入 CompanyControl；存在自定义计分修正时优先读取轻量缓存快照）。
        /// </summary>
        private Dictionary<int, int> ComputeRegionEffectiveCounts(
            GameStateView view,
            MapRegionDefinition region,
            int selfPlayerId,
            Dictionary<string, RegionControlObservation> regionSnapshots,
            out int effectiveScoreValue,
            out bool selfWinsTie,
            out int selfTieScoreDelta)
        {
            effectiveScoreValue = region?.ScoreValue ?? 0;
            selfWinsTie = false;
            selfTieScoreDelta = 0;
            if (region != null && regionSnapshots != null && regionSnapshots.TryGetValue(region.RegionId, out var snap) && snap != null)
            {
                effectiveScoreValue = snap.ScoreValue;
                selfWinsTie = snap.TieClaimPlayerIds != null && selfPlayerId > 0 && snap.TieClaimPlayerIds.Contains(selfPlayerId);
                if (selfWinsTie && snap.TieWinValueDeltaByPlayer != null &&
                    snap.TieWinValueDeltaByPlayer.TryGetValue(selfPlayerId, out int tieDelta))
                {
                    selfTieScoreDelta = tieDelta;
                }
                return new Dictionary<int, int>(snap.EffectiveCounts);
            }

            var counts = new Dictionary<int, int>();
            if (region == null || view == null) return counts;
            var locSet = new HashSet<string>(region.LocationIds ?? new List<string>(), StringComparer.Ordinal);

            if (view.Map?.Influences != null)
            {
                foreach (var inf in view.Map.Influences)
                {
                    if (inf == null || inf.PlayerId <= 0) continue;
                    bool inRegion = false;
                    if (!string.IsNullOrEmpty(inf.LocationId))
                    {
                        inRegion = locSet.Contains(inf.LocationId);
                    }
                    else if (!string.IsNullOrEmpty(inf.RouteId))
                    {
                        var rr = ResolveRegionForRoute(inf.RouteId);
                        inRegion = rr != null && rr.RegionId == region.RegionId;
                    }
                    else if (!string.IsNullOrEmpty(inf.SlotId))
                    {
                        var sr = ResolveRegionForSlot(inf.SlotId);
                        inRegion = sr != null && sr.RegionId == region.RegionId;
                    }
                    if (inRegion)
                    {
                        counts[inf.PlayerId] = counts.TryGetValue(inf.PlayerId, out int c) ? c + 1 : 1;
                    }
                }
            }

            if (view.CompanyControl != null)
            {
                for (int i = 0; i < view.CompanyControl.Count; i++)
                {
                    var cc = view.CompanyControl[i];
                    if (cc != null && cc.PlayerId > 0 && cc.Contribution != 0 &&
                        string.Equals(cc.RegionId, region.RegionId, StringComparison.Ordinal))
                    {
                        counts[cc.PlayerId] = (counts.TryGetValue(cc.PlayerId, out int c) ? c : 0) + cc.Contribution;
                    }
                }
            }

            if (view.Players != null)
            {
                foreach (var pl in view.Players)
                {
                    if (pl != null && !string.IsNullOrEmpty(pl.CityLocationId) && locSet.Contains(pl.CityLocationId))
                    {
                        counts[pl.PlayerId] = counts.TryGetValue(pl.PlayerId, out int c) ? c + 2 : 2;
                    }
                }
            }

            return counts;
        }

        /// <summary>
        /// 浅区控期望价值函数（可训练）：
        /// - 唯一正最高者赢得 region.ScoreValue * 15.0；平局默认 0 分（拥有平局胜出修正者按领先 1 子并计入平局分值修正估值）；
        /// - 落后 >= RegionAbandonDeficit 子时期望归 0（主动弃区保其余区）；
        /// - 领先 >= RegionSafeLead 子时边际递减饱和（不向已稳赢区无限堆子）；
        /// - 随回合从 RegionEarlyWeight 平滑爬升至 R8 = 1.0。
        /// </summary>
        private static double EvaluateRegionControlExpectedValue(
            Dictionary<int, int> counts,
            int selfPlayerId,
            int regionScoreValue,
            int round,
            ValueProfileService valueProfile,
            bool selfWinsTie = false,
            int selfTieScoreDelta = 0)
        {
            int selfCount = counts.TryGetValue(selfPlayerId, out int sc) ? sc : 0;
            if (selfCount <= 0 || regionScoreValue <= 0) return 0.0;

            int bestOther = 0;
            foreach (var kv in counts)
            {
                if (kv.Key > 0 && kv.Key != selfPlayerId && kv.Value > bestOther)
                    bestOther = kv.Value;
            }

            var prof = valueProfile.Profile;
            var ft = FT(valueProfile);
            int effScoreForCase = regionScoreValue;
            if (selfCount - bestOther == 0 && selfWinsTie)
            {
                effScoreForCase = Math.Max(0, regionScoreValue + selfTieScoreDelta);
                if (effScoreForCase <= 0) return 0.0;
            }
            double vpVal = Math.Max(1, effScoreForCase) * valueProfile.GetEffectiveUnitPrice(AssetValueKind.Score, round);
            double earlyW = Math.Max(0.02, Math.Min(1.2, prof.RegionEarlyWeight));
            double roundProgress = Math.Max(0.0, Math.Min(1.0, (round - 1.0) / 7.0));
            double roundWeight = earlyW + (1.0 - earlyW) * Math.Pow(roundProgress, Math.Max(0.2, ft.RegionRoundExponent));

            double abandonGap = Math.Max(0.8, prof.RegionAbandonDeficit);
            double safeLead = Math.Max(0.8, prof.RegionSafeLead);
            int diff = selfCount - bestOther;

            double controlProb;
            if (diff > 0 || (diff == 0 && selfWinsTie))
            {
                int effDiff = diff > 0 ? diff : 1;
                double effectiveScale = Math.Max(0.35, safeLead * Math.Max(0.1, ft.RegionLeadScaleBase - ft.RegionLeadScaleDecay * roundProgress));
                double tieBase = Math.Max(0.0, Math.Min(0.95, ft.RegionWinTieBaseProb - ft.RegionWinTieDecay * roundProgress));
                controlProb = tieBase + (0.98 - tieBase) * (1.0 - Math.Exp(-effDiff / effectiveScale));
            }
            else if (diff == 0)
            {
                controlProb = Math.Max(0.0, ft.RegionTieProbBase - ft.RegionTieProbDecay * roundProgress);
            }
            else
            {
                int deficit = -diff;
                if (deficit >= abandonGap)
                {
                    controlProb = 0.0;
                }
                else
                {
                    double ratio = 1.0 - deficit / abandonGap;
                    controlProb = Math.Max(0.0, ft.RegionDeficitProbBase - ft.RegionDeficitProbDecay * roundProgress) * Math.Pow(ratio, Math.Max(0.3, ft.RegionDeficitExponent));
                }
            }

            return vpVal * controlProb * roundWeight * prof.RegionControlScale;
        }

        private double EvaluateShallowRegionControlDelta(
            GameStateView view,
            MapRegionDefinition region,
            int selfPlayerId,
            int selfDelta,
            int oppPlayerId,
            int oppDelta,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            if (region == null) return 0.0;
            var counts = ComputeRegionEffectiveCounts(view, region, selfPlayerId, regionSnapshots, out int effScoreVal, out bool snapTieWin, out int selfTieScoreDelta);
            bool winsTie = snapTieWin || (regionSnapshots != null && regionSnapshots.TryGetValue(region.RegionId, out var rs) && rs.TieClaimPlayerIds.Contains(selfPlayerId));
            int totalBefore = 0;
            foreach (var kv in counts)
            {
                if (kv.Key > 0 && kv.Value > 0) totalBefore += kv.Value;
            }
            double before = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScoreVal, round, valueProfile, winsTie, selfTieScoreDelta);

            if (selfDelta != 0)
            {
                int cur = counts.TryGetValue(selfPlayerId, out int c) ? c : 0;
                counts[selfPlayerId] = Math.Max(0, cur + selfDelta);
            }
            if (oppPlayerId > 0 && oppPlayerId != selfPlayerId && oppDelta != 0)
            {
                int cur = counts.TryGetValue(oppPlayerId, out int c) ? c : 0;
                counts[oppPlayerId] = Math.Max(0, cur + oppDelta);
            }

            double after = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScoreVal, round, valueProfile, winsTie, selfTieScoreDelta);
            double delta = after - before;

            // R1–R3 红区未开放前，空无一人的高红区占比区块（如 E/F）终局高度动荡（后续大量城市+影响力涌入），
            // 对盲占空红区区块的早期区控增幅做温和波动折价，防止 R1 为抢空区而把影响力扔到零即时收益死航道
            if (round <= 3 && delta > 0.0 && totalBefore == 0 && selfDelta > 0 && oppDelta == 0 &&
                regionRedZoneRatio.TryGetValue(region.RegionId, out double redRatio) && redRatio >= 0.5)
            {
                double earlyClosedScale = round == 1 ? 0.55 : round == 2 ? 0.70 : 0.85;
                delta *= earlyClosedScale;
            }

            return delta;
        }

        private double EvaluateCityMoveRegionControlDelta(
            GameStateView view,
            int selfPlayerId,
            string curLocId,
            string destinationId,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            var self = view.Players?.FirstOrDefault(p => p.PlayerId == selfPlayerId);
            int leftBehind = (self?.InfluenceSupply ?? 0) > 0 ? 1 : 0;

            var curRegion = ResolveRegionForLocation(curLocId);
            var destRegion = ResolveRegionForLocation(destinationId);

            int curCityWeight = 2;
            int destCityWeight = 2;
            if (regionSnapshots != null)
            {
                if (curRegion != null && regionSnapshots.TryGetValue(curRegion.RegionId, out var curSnap) &&
                    curSnap.CityCounts.TryGetValue(selfPlayerId, out int cw) && cw > 0)
                {
                    curCityWeight = cw;
                    destCityWeight = cw;
                }
                else if (destRegion != null && regionSnapshots.TryGetValue(destRegion.RegionId, out var dSnap) &&
                         dSnap.CityCounts.TryGetValue(selfPlayerId, out int dw) && dw > 0)
                {
                    destCityWeight = dw;
                }
            }

            // 规则：驶入 destinationId 会清除该地块上所有现存影响力（含己方、对手与岩蹄安保公司标记）
            int ownOnDest = 0;
            int companyOnDest = 0;
            var oppOnDest = new Dictionary<int, int>();
            if (view.Map?.Influences != null && !string.IsNullOrEmpty(destinationId))
            {
                foreach (var inf in view.Map.Influences)
                {
                    if (inf == null || inf.LocationId != destinationId) continue;
                    if (EffectSpecValuationAnalyzer.IsCompanyInfluence(inf))
                    {
                        companyOnDest++;
                        continue;
                    }
                    if (inf.PlayerId <= 0) continue;
                    if (inf.PlayerId == selfPlayerId) ownOnDest++;
                    else oppOnDest[inf.PlayerId] = oppOnDest.TryGetValue(inf.PlayerId, out int c) ? c + 1 : 1;
                }
            }

            EffectSpecValuationAnalyzer.CompanyInfluenceBoardFacts companyFacts = companyOnDest > 0
                ? EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, selfPlayerId, FT(valueProfile))
                : null;
            int companyContribLoss = 0;
            if (companyOnDest > 0 && destRegion != null && companyFacts != null && companyFacts.ContractHolders.Count > 0)
            {
                int c0 = CountCompanyMarkersInRegion(view, destRegion.RegionId);
                int c1 = Math.Max(0, c0 - companyOnDest);
                companyContribLoss = (c0 / 2) - (c1 / 2);
            }

            if (curRegion != null && destRegion != null && curRegion.RegionId == destRegion.RegionId)
            {
                var counts = ComputeRegionEffectiveCounts(view, destRegion, selfPlayerId, regionSnapshots, out int effScore, out bool snapTieWin, out int selfTieScoreDelta);
                bool winsTie = snapTieWin || (regionSnapshots != null && regionSnapshots.TryGetValue(destRegion.RegionId, out var rs) && rs.TieClaimPlayerIds.Contains(selfPlayerId));
                double before = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScore, round, valueProfile, winsTie, selfTieScoreDelta);
                int curSelf = counts.TryGetValue(selfPlayerId, out int sc) ? sc : 0;
                counts[selfPlayerId] = Math.Max(0, curSelf + leftBehind - ownOnDest);
                foreach (var kv in oppOnDest)
                {
                    int oc = counts.TryGetValue(kv.Key, out int v) ? v : 0;
                    counts[kv.Key] = Math.Max(0, oc - kv.Value);
                }
                if (companyContribLoss > 0 && companyFacts != null)
                {
                    foreach (int holderPid in companyFacts.ContractHolders)
                    {
                        if (holderPid <= 0) continue;
                        int hc = counts.TryGetValue(holderPid, out int v) ? v : 0;
                        counts[holderPid] = Math.Max(0, hc - companyContribLoss);
                    }
                }
                double after = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScore, round, valueProfile, winsTie, selfTieScoreDelta);
                return after - before;
            }

            double totalDelta = 0.0;
            if (curRegion != null)
            {
                totalDelta += EvaluateShallowRegionControlDelta(view, curRegion, selfPlayerId, selfDelta: -curCityWeight + leftBehind, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots);
            }
            if (destRegion != null)
            {
                var counts = ComputeRegionEffectiveCounts(view, destRegion, selfPlayerId, regionSnapshots, out int effScore, out bool snapTieWin, out int selfTieScoreDelta);
                bool winsTie = snapTieWin || (regionSnapshots != null && regionSnapshots.TryGetValue(destRegion.RegionId, out var rs) && rs.TieClaimPlayerIds.Contains(selfPlayerId));
                double before = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScore, round, valueProfile, winsTie, selfTieScoreDelta);
                int curSelf = counts.TryGetValue(selfPlayerId, out int sc) ? sc : 0;
                counts[selfPlayerId] = Math.Max(0, curSelf + destCityWeight - ownOnDest);
                foreach (var kv in oppOnDest)
                {
                    int oc = counts.TryGetValue(kv.Key, out int v) ? v : 0;
                    counts[kv.Key] = Math.Max(0, oc - kv.Value);
                }
                if (companyContribLoss > 0 && companyFacts != null)
                {
                    foreach (int holderPid in companyFacts.ContractHolders)
                    {
                        if (holderPid <= 0) continue;
                        int hc = counts.TryGetValue(holderPid, out int v) ? v : 0;
                        counts[holderPid] = Math.Max(0, hc - companyContribLoss);
                    }
                }
                double after = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScore, round, valueProfile, winsTie, selfTieScoreDelta);
                totalDelta += after - before;
            }
            return totalDelta;
        }

        private static ulong ComputeRouteTrafficStateHash(GameStateView view)
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                void MixInt(int v)
                {
                    h ^= (uint)v;
                    h *= 1099511628211UL;
                }
                void MixStr(string s)
                {
                    if (string.IsNullOrEmpty(s)) { MixInt(0); return; }
                    for (int i = 0; i < s.Length; i++)
                    {
                        h ^= s[i];
                        h *= 1099511628211UL;
                    }
                }

                MixInt(view?.Round ?? 0);
                if (view?.Players != null)
                {
                    MixInt(view.Players.Count);
                    for (int i = 0; i < view.Players.Count; i++)
                    {
                        var p = view.Players[i];
                        if (p == null) continue;
                        MixInt(p.PlayerId);
                        MixStr(p.CityLocationId);
                    }
                }
                if (view?.Map?.Influences != null)
                {
                    MixInt(view.Map.Influences.Count);
                    for (int i = 0; i < view.Map.Influences.Count; i++)
                    {
                        var inf = view.Map.Influences[i];
                        if (inf == null) continue;
                        MixInt(inf.PlayerId);
                        MixStr(inf.OwnerSubject?.SubjectType);
                        MixStr(inf.OwnerSubject?.InstanceId);
                        MixStr(inf.OwnerSubject?.DefinitionId);
                        MixStr(inf.SlotId);
                        MixStr(inf.RouteId);
                        MixStr(inf.LocationId);
                    }
                }
                if (view?.CompanyControl != null)
                {
                    MixInt(view.CompanyControl.Count);
                    for (int i = 0; i < view.CompanyControl.Count; i++)
                    {
                        var cc = view.CompanyControl[i];
                        if (cc != null) MixInt(cc.PlayerId);
                    }
                }
                if (view?.ItemZones?.Items != null)
                {
                    for (int i = 0; i < view.ItemZones.Items.Count; i++)
                    {
                        var it = view.ItemZones.Items[i];
                        if (it != null && string.Equals(it.DefinitionId, CompanyInfluenceRules.ContractDefinitionId, StringComparison.Ordinal))
                            MixStr(it.ZoneId);
                    }
                }
                if (view?.Map?.ResourceTokens != null)
                {
                    MixInt(view.Map.ResourceTokens.Count);
                    for (int i = 0; i < view.Map.ResourceTokens.Count; i++)
                    {
                        var tok = view.Map.ResourceTokens[i];
                        if (tok == null) continue;
                        MixStr(tok.LocationId);
                        MixInt((int)tok.ResourceType);
                        MixInt(tok.Amount);
                    }
                }
                if (view?.Map?.RoadRouteIds != null)
                {
                    MixInt(view.Map.RoadRouteIds.Count);
                    for (int i = 0; i < view.Map.RoadRouteIds.Count; i++)
                        MixStr(view.Map.RoadRouteIds[i]);
                }
                return h;
            }
        }

        private string ResolveInfluenceRouteId(InfluencePlacementView inf)
        {
            if (inf == null) return string.Empty;
            if (!string.IsNullOrEmpty(inf.RouteId)) return inf.RouteId;
            if (!string.IsNullOrEmpty(inf.SlotId) && inf.SlotId.StartsWith("route:", StringComparison.Ordinal))
            {
                var parts = inf.SlotId.Split(':');
                if (parts.Length >= 2) return parts[1];
            }
            return string.Empty;
        }

        private Dictionary<string, int> ComputeMinTollFromSource(
            string sourceLocId,
            HashSet<string> roads,
            HashSet<string> freeRoutesForPlayer,
            string forcePaidRouteId = null)
        {
            var dist = new Dictionary<string, int>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(sourceLocId) || mapQuery?.Map?.Routes == null) return dist;
            dist[sourceLocId] = 0;

            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                string cur = null;
                int curDist = int.MaxValue;
                foreach (var kv in dist)
                {
                    if (!visited.Contains(kv.Key) && kv.Value < curDist)
                    {
                        curDist = kv.Value;
                        cur = kv.Key;
                    }
                }
                if (cur == null) break;
                visited.Add(cur);

                foreach (var kvRoute in routeCoveredLocations)
                {
                    var locs = kvRoute.Value;
                    if (locs == null || locs.Count < 2 || !locs.Contains(cur)) continue;
                    string rId = kvRoute.Key;
                    bool isForcedPaid = !string.IsNullOrEmpty(forcePaidRouteId) && string.Equals(rId, forcePaidRouteId, StringComparison.Ordinal);
                    bool isFree = !isForcedPaid && (roads.Contains(rId) || (freeRoutesForPlayer != null && freeRoutesForPlayer.Contains(rId)));
                    int edgeCost = isFree ? 0 : RouteTollService.RouteCostGoldVoucher;
                    int nextDist = curDist + edgeCost;
                    for (int i = 0; i < locs.Count; i++)
                    {
                        string nb = locs[i];
                        if (string.Equals(nb, cur, StringComparison.Ordinal)) continue;
                        if (!dist.TryGetValue(nb, out int oldDist) || nextDist < oldDist)
                        {
                            dist[nb] = nextDist;
                        }
                    }
                }
            }
            return dist;
        }

        private RouteTrafficSnapshot GetOrBuildRouteTrafficSnapshot(GameStateView view, ValueProfileService valueProfile)
        {
            string gameId = view?.GameId ?? string.Empty;
            int rev = view?.StateRevision ?? -1;
            ulong hash = ComputeRouteTrafficStateHash(view);
            lock (routeTrafficCacheLock)
            {
                if (cachedRouteTrafficSnapshot != null &&
                    cachedRouteTrafficHash == hash &&
                    cachedRouteTrafficRev == rev &&
                    string.Equals(cachedRouteTrafficGameId, gameId, StringComparison.Ordinal))
                {
                    return cachedRouteTrafficSnapshot;
                }
            }

            var roads = new HashSet<string>(view?.Map?.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);
            var revealed = new HashSet<string>(StringComparer.Ordinal);
            if (view?.Map?.ResourceTokens != null)
            {
                for (int i = 0; i < view.Map.ResourceTokens.Count; i++)
                {
                    var tok = view.Map.ResourceTokens[i];
                    if (tok != null && tok.Amount > 0 && !string.IsNullOrEmpty(tok.LocationId))
                        revealed.Add(tok.LocationId);
                }
            }

            var routeOwners = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            var routeOwnerCounts = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
            var playerFreeRoutes = new Dictionary<int, HashSet<string>>();
            var playerCityById = new Dictionary<int, string>();
            var playerRemoteMines = new Dictionary<int, HashSet<string>>();

            if (view?.Players != null)
            {
                for (int i = 0; i < view.Players.Count; i++)
                {
                    var p = view.Players[i];
                    if (p == null || p.PlayerId <= 0) continue;
                    playerCityById[p.PlayerId] = p.CityLocationId ?? string.Empty;
                    playerFreeRoutes[p.PlayerId] = new HashSet<string>(StringComparer.Ordinal);
                    playerRemoteMines[p.PlayerId] = new HashSet<string>(StringComparer.Ordinal);
                }
            }

            EffectSpecValuationAnalyzer.CompanyInfluenceBoardFacts companyFacts = null;
            if (view?.Map?.Influences != null)
            {
                bool hasAnyCompanyInf = false;
                for (int i = 0; i < view.Map.Influences.Count; i++)
                {
                    var inf = view.Map.Influences[i];
                    if (inf == null) continue;
                    if (EffectSpecValuationAnalyzer.IsCompanyInfluence(inf))
                    {
                        hasAnyCompanyInf = true;
                        continue;
                    }
                    if (inf.PlayerId <= 0) continue;

                    string rId = ResolveInfluenceRouteId(inf);
                    if (!string.IsNullOrEmpty(rId))
                    {
                        if (!routeOwners.TryGetValue(rId, out var owners))
                            routeOwners[rId] = owners = new HashSet<int>();
                        owners.Add(inf.PlayerId);

                        if (!routeOwnerCounts.TryGetValue(rId, out var cntMap))
                            routeOwnerCounts[rId] = cntMap = new Dictionary<int, int>();
                        cntMap[inf.PlayerId] = cntMap.TryGetValue(inf.PlayerId, out int c) ? c + 1 : 1;

                        if (!playerFreeRoutes.TryGetValue(inf.PlayerId, out var fr))
                            playerFreeRoutes[inf.PlayerId] = fr = new HashSet<string>(StringComparer.Ordinal);
                        fr.Add(rId);
                    }
                    else if (!string.IsNullOrEmpty(inf.LocationId) && revealed.Contains(inf.LocationId))
                    {
                        playerCityById.TryGetValue(inf.PlayerId, out string cityLoc);
                        if (!string.Equals(cityLoc, inf.LocationId, StringComparison.Ordinal))
                        {
                            if (!playerRemoteMines.TryGetValue(inf.PlayerId, out var mines))
                                playerRemoteMines[inf.PlayerId] = mines = new HashSet<string>(StringComparer.Ordinal);
                            mines.Add(inf.LocationId);
                        }
                    }
                }

                if (hasAnyCompanyInf)
                {
                    companyFacts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, -1, FT(valueProfile));
                    if (companyFacts.ContractHolders.Count > 0)
                    {
                        for (int i = 0; i < view.Map.Influences.Count; i++)
                        {
                            var inf = view.Map.Influences[i];
                            if (!EffectSpecValuationAnalyzer.IsCompanyInfluence(inf) || string.IsNullOrEmpty(inf.LocationId) || !revealed.Contains(inf.LocationId))
                                continue;
                            foreach (int holderPid in companyFacts.ContractHolders)
                            {
                                if (holderPid <= 0) continue;
                                playerCityById.TryGetValue(holderPid, out string cityLoc);
                                if (!string.Equals(cityLoc, inf.LocationId, StringComparison.Ordinal))
                                {
                                    if (!playerRemoteMines.TryGetValue(holderPid, out var mines))
                                        playerRemoteMines[holderPid] = mines = new HashSet<string>(StringComparer.Ordinal);
                                    mines.Add(inf.LocationId);
                                }
                            }
                        }
                    }
                }
            }

            var minTollFromCity = new Dictionary<int, Dictionary<string, int>>();
            var minTollToMine = new Dictionary<int, Dictionary<string, Dictionary<string, int>>>();
            foreach (var kv in playerCityById)
            {
                int pid = kv.Key;
                string cityLoc = kv.Value;
                if (string.IsNullOrEmpty(cityLoc)) continue;
                playerFreeRoutes.TryGetValue(pid, out var fr);
                minTollFromCity[pid] = ComputeMinTollFromSource(cityLoc, roads, fr);

                if (playerRemoteMines.TryGetValue(pid, out var mines) && mines.Count > 0)
                {
                    var mineDists = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
                    foreach (string mineLoc in mines)
                    {
                        mineDists[mineLoc] = ComputeMinTollFromSource(mineLoc, roads, fr);
                    }
                    minTollToMine[pid] = mineDists;
                }
            }

            var snap = new RouteTrafficSnapshot
            {
                Roads = roads,
                RevealedLocations = revealed,
                RouteOwners = routeOwners,
                RouteOwnerCubeCounts = routeOwnerCounts,
                PlayerCityById = playerCityById,
                PlayerRemoteMines = playerRemoteMines,
                MinTollFromCity = minTollFromCity,
                MinTollToMine = minTollToMine
            };

            lock (routeTrafficCacheLock)
            {
                cachedRouteTrafficGameId = gameId;
                cachedRouteTrafficRev = rev;
                cachedRouteTrafficHash = hash;
                cachedRouteTrafficSnapshot = snap;
            }
            return snap;
        }

        private static int GetOwnRouteCubeCount(RouteTrafficSnapshot snap, int playerId, string routeId)
        {
            if (snap == null || playerId <= 0 || string.IsNullOrEmpty(routeId)) return 0;
            return snap.RouteOwnerCubeCounts.TryGetValue(routeId, out var cntMap) && cntMap.TryGetValue(playerId, out int cnt)
                ? cnt
                : 0;
        }

        private double EvaluateRouteControlValue(
            GameStateView view,
            int playerId,
            string routeId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile = null,
            int round = 1)
        {
            if (string.IsNullOrEmpty(routeId) || remainingHarvestRounds <= 0 || view == null) return 0.0;
            var ft = FT(valueProfile);
            MapRouteDefinition route;
            try
            {
                route = mapQuery.GetRoute(routeId);
            }
            catch (ArgumentException)
            {
                return 0.0;
            }
            if (route == null) return 0.0;

            var snap = GetOrBuildRouteTrafficSnapshot(view, valueProfile);
            if (snap.Roads.Contains(routeId)) return 0.0;

            if (!routeCoveredLocations.TryGetValue(routeId, out var covered) || covered == null || covered.Count == 0)
                return 0.0;

            int effRound = round > 0 ? round : Math.Max(1, view.Round);
            double goldUnit = valueProfile != null
                ? valueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, effRound)
                : 1.0;
            double goldScale = Math.Max(0.15, Math.Min(2.0, goldUnit));
            double horizon = Math.Min(ft.RouteHorizonCap, ft.RouteHorizonOffset + remainingHarvestRounds * ft.RouteHorizonSlope);
            double futureHorizon = remainingHarvestRounds > 1
                ? Math.Min(ft.RouteHorizonCap, ft.RouteHorizonOffset + (remainingHarvestRounds - 1) * ft.RouteHorizonSlope)
                : 0.0;

            int otherOwnersOnRoute = 0;
            bool selfAlreadyOwnsRoute = false;
            if (snap.RouteOwners.TryGetValue(routeId, out var owners))
            {
                foreach (int ownerPid in owners)
                {
                    if (ownerPid == playerId) selfAlreadyOwnsRoute = true;
                    else if (ownerPid > 0) otherOwnersOnRoute++;
                }
            }

            // 规则：若航道上已有其他玩家占槽，过路玩家可选择付给其他占槽者，收租期望按分流折扣
            double tollShare = otherOwnersOnRoute == 0 ? 1.0 : 1.0 / (otherOwnersOnRoute + Math.Max(1.0, ft.RouteSharedOwnerDenomBias));
            double slotFactor = route.InfluenceSlotCount <= 1 ? 1.10 : 0.92;
            double baseTollUnit = Math.Max(1.8, 0.55 * ft.RouteOwnCityTrafficWeight + 0.45 * ft.RouteOppCityTrafficWeight);

            // 统计航道端点当前可达性与揭露度（R1–R3 红区封闭期间，全端封闭或仅 1 端开放的航道无法产生真实通行）
            int openCount = 0;
            int revealedCount = 0;
            bool anyCityTouchesRoute = false;
            var oppCitySet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kvCity in snap.PlayerCityById)
            {
                if (kvCity.Key != playerId && !string.IsNullOrEmpty(kvCity.Value))
                    oppCitySet.Add(kvCity.Value);
            }

            for (int i = 0; i < covered.Count; i++)
            {
                string locId = covered[i];
                if (snap.RevealedLocations.Contains(locId)) revealedCount++;
                bool closedRed = false;
                try
                {
                    var locDef = mapQuery.GetLocation(locId);
                    closedRed = locDef != null && locDef.IsRedZone && effRound < 4 && !snap.RevealedLocations.Contains(locId);
                }
                catch (ArgumentException) { }
                if (!closedRed) openCount++;
            }

            foreach (var kvCity in snap.PlayerCityById)
            {
                if (!string.IsNullOrEmpty(kvCity.Value) && covered.Contains(kvCity.Value))
                {
                    anyCityTouchesRoute = true;
                    break;
                }
            }

            // A. 己方即时采集省费：该航道是否直接降低己方城市到已存在远端矿点的最短过路费
            double ownActiveSaving = 0.0;
            if (playerId > 0 &&
                snap.PlayerCityById.TryGetValue(playerId, out string selfCity) &&
                !string.IsNullOrEmpty(selfCity) &&
                snap.PlayerRemoteMines.TryGetValue(playerId, out var selfMines) &&
                selfMines.Count > 0 &&
                snap.MinTollFromCity.TryGetValue(playerId, out var selfDistFromCity))
            {
                int savedMineCount = 0;
                double bestOwnProfitRatio = 0.0;
                Dictionary<string, int> selfDistWithoutRoute = null;
                if (selfAlreadyOwnsRoute)
                {
                    var ownFree = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var kvOwners in snap.RouteOwners)
                    {
                        if (kvOwners.Value.Contains(playerId)) ownFree.Add(kvOwners.Key);
                    }
                    selfDistWithoutRoute = ComputeMinTollFromSource(selfCity, snap.Roads, ownFree, forcePaidRouteId: routeId);
                }

                snap.MinTollToMine.TryGetValue(playerId, out var selfMineDists);
                foreach (string mineLoc in selfMines)
                {
                    if (!selfDistFromCity.TryGetValue(mineLoc, out int curDist)) continue;
                    int distAfterFree;
                    bool helps;
                    if (selfAlreadyOwnsRoute && selfDistWithoutRoute != null)
                    {
                        int distWithout = selfDistWithoutRoute.TryGetValue(mineLoc, out int dw) ? dw : 999;
                        helps = curDist < distWithout;
                        distAfterFree = curDist;
                    }
                    else
                    {
                        if (curDist <= 0 || selfMineDists == null || !selfMineDists.TryGetValue(mineLoc, out var toMine))
                            continue;
                        int bestViaFree = int.MaxValue;
                        for (int i = 0; i < covered.Count; i++)
                        {
                            if (!selfDistFromCity.TryGetValue(covered[i], out int d1)) continue;
                            for (int j = 0; j < covered.Count; j++)
                            {
                                if (i == j || !toMine.TryGetValue(covered[j], out int d2)) continue;
                                int cand = d1 + d2;
                                if (cand < bestViaFree) bestViaFree = cand;
                            }
                        }
                        helps = bestViaFree < curDist;
                        distAfterFree = bestViaFree;
                    }

                    if (!helps) continue;
                    double mineRes = valueProfile != null
                        ? EvaluateLocationResourceValue(view, mineLoc, valueProfile, effRound)
                        : 3.0;
                    if (mineRes <= 1e-6) continue;
                    double profitRatio = Math.Max(0.25, Math.Min(1.0, (mineRes - distAfterFree * goldUnit * 0.45) / Math.Max(2.0, 2.0 * goldUnit)));
                    savedMineCount++;
                    if (profitRatio > bestOwnProfitRatio) bestOwnProfitRatio = profitRatio;
                }

                if (savedMineCount > 0)
                {
                    double multiMineBoost = savedMineCount >= 2 ? Math.Max(1.0, ft.RouteMultiMineSavingBoost) : 1.0;
                    double harmWeight = Math.Max(0.0, valueProfile?.Profile?.OpponentHarmWeight ?? ft.OpponentHarmWeight);
                    double denyOppMult = otherOwnersOnRoute > 0 ? (1.0 + harmWeight * Math.Max(0.0, ft.RouteDenyOppTollFactor)) : 1.0;
                    ownActiveSaving = baseTollUnit * Math.Max(0.10, ft.RouteOwnActiveSavingScale) * bestOwnProfitRatio * multiMineBoost * denyOppMult * goldScale * horizon;
                }
            }

            // B. 对手即时采集收租：尚未在本航道占子的对手，其远端矿点最短付费路径必经本航道
            double oppActiveToll = 0.0;
            var activeOppPayers = new HashSet<int>();
            foreach (var kvCity in snap.PlayerCityById)
            {
                int oppPid = kvCity.Key;
                if (oppPid <= 0 || oppPid == playerId) continue;
                if (owners != null && owners.Contains(oppPid)) continue;
                if (string.IsNullOrEmpty(kvCity.Value)) continue;
                if (!snap.PlayerRemoteMines.TryGetValue(oppPid, out var oppMines) || oppMines.Count == 0) continue;
                if (!snap.MinTollFromCity.TryGetValue(oppPid, out var oppDistFromCity)) continue;
                if (!snap.MinTollToMine.TryGetValue(oppPid, out var oppMineDists)) continue;

                double bestOppContrib = 0.0;
                foreach (string mineLoc in oppMines)
                {
                    if (!oppDistFromCity.TryGetValue(mineLoc, out int curDist) || curDist < RouteTollService.RouteCostGoldVoucher)
                        continue;
                    if (!oppMineDists.TryGetValue(mineLoc, out var toMine)) continue;

                    int bestViaFree = int.MaxValue;
                    for (int i = 0; i < covered.Count; i++)
                    {
                        if (!oppDistFromCity.TryGetValue(covered[i], out int d1)) continue;
                        for (int j = 0; j < covered.Count; j++)
                        {
                            if (i == j || !toMine.TryGetValue(covered[j], out int d2)) continue;
                            int cand = d1 + d2;
                            if (cand < bestViaFree) bestViaFree = cand;
                        }
                    }

                    if (bestViaFree + RouteTollService.RouteCostGoldVoucher != curDist)
                        continue;

                    double mineRes = valueProfile != null
                        ? EvaluateLocationResourceValue(view, mineLoc, valueProfile, effRound)
                        : 3.0;
                    if (mineRes < curDist * goldUnit * 0.55) continue;

                    double certainty = curDist == RouteTollService.RouteCostGoldVoucher ? 1.0 : Math.Max(0.10, Math.Min(1.0, ft.RouteMultiHopTollCertainty));
                    double oppProfitRatio = Math.Max(0.45, Math.Min(1.0, mineRes / Math.Max(2.0, curDist * goldUnit * 1.15)));
                    double contrib = certainty * oppProfitRatio;
                    if (contrib > bestOppContrib) bestOppContrib = contrib;
                }

                if (bestOppContrib > 0.0)
                {
                    activeOppPayers.Add(oppPid);
                    oppActiveToll += baseTollUnit * Math.Max(0.10, ft.RouteOppActiveTollScale) * bestOppContrib * tollShare * slotFactor * goldScale * horizon;
                }
            }

            // C. 潜在/未来城市交通分：仅当该玩家尚无即时采集流量且航道连通至少 2 个开放端点时给予折价前景分
            double speculativeTraffic = 0.0;
            if (openCount >= 2 && futureHorizon > 0.0)
            {
                if (playerId > 0 &&
                    ownActiveSaving <= 1e-6 &&
                    snap.PlayerCityById.TryGetValue(playerId, out string selfCitySpec) &&
                    !string.IsNullOrEmpty(selfCitySpec) &&
                    covered.Contains(selfCitySpec))
                {
                    bool hasOpenDestination = false;
                    for (int i = 0; i < covered.Count; i++)
                    {
                        string locId = covered[i];
                        if (string.Equals(locId, selfCitySpec, StringComparison.Ordinal) || oppCitySet.Contains(locId)) continue;
                        try
                        {
                            var locDef = mapQuery.GetLocation(locId);
                            if (locDef != null && !(locDef.IsRedZone && effRound < 4 && !snap.RevealedLocations.Contains(locId)))
                            {
                                hasOpenDestination = true;
                                break;
                            }
                        }
                        catch (ArgumentException) { }
                    }
                    if (hasOpenDestination)
                    {
                        speculativeTraffic += ft.RouteOwnCityTrafficWeight * Math.Max(0.0, ft.RouteSpecSelfTrafficScale) * goldScale * futureHorizon;
                    }
                }

                foreach (var kvCity in snap.PlayerCityById)
                {
                    int oppPid = kvCity.Key;
                    string oppCity = kvCity.Value;
                    if (oppPid <= 0 || oppPid == playerId || string.IsNullOrEmpty(oppCity)) continue;
                    if (owners != null && owners.Contains(oppPid)) continue;
                    if (activeOppPayers.Contains(oppPid)) continue;
                    if (!covered.Contains(oppCity)) continue;

                    int oppRedDist = GetDistanceToRedZone(oppCity);
                    bool leadsForward = false;
                    for (int i = 0; i < covered.Count; i++)
                    {
                        string locId = covered[i];
                        if (string.Equals(locId, oppCity, StringComparison.Ordinal)) continue;
                        bool isUnrev = !snap.RevealedLocations.Contains(locId);
                        try
                        {
                            var locDef = mapQuery.GetLocation(locId);
                            if (locDef == null || (locDef.IsRedZone && effRound < 4 && isUnrev)) continue;
                            if (GetDistanceToRedZone(locId) < oppRedDist || isUnrev)
                            {
                                leadsForward = true;
                                break;
                            }
                        }
                        catch (ArgumentException) { }
                    }
                    double dirScale = leadsForward
                        ? Math.Max(0.0, ft.RouteSpecOppForwardScale)
                        : Math.Max(0.0, ft.RouteSpecOppSideScale);
                    speculativeTraffic += ft.RouteOppCityTrafficWeight * dirScale * tollShare * slotFactor * goldScale * futureHorizon;
                }
            }

            // D. 航道基础活跃度分：仅对当前可通行（>=2 开放端点）航道生效；封闭死航道归 0，远离城矿的空白航道大幅压低
            double baseTraffic = 0.0;
            if (openCount >= 2)
            {
                if (revealedCount == 0 && !anyCityTouchesRoute)
                {
                    baseTraffic = ft.RouteBaseTrafficWeight * 0.12 * tollShare * goldScale * horizon * 0.5;
                }
                else
                {
                    double liveness = Math.Min(1.0, 0.35 + 0.25 * revealedCount);
                    baseTraffic = ft.RouteBaseTrafficWeight * liveness * tollShare * goldScale * horizon * 0.45;
                }
            }

            return ownActiveSaving + oppActiveToll + speculativeTraffic + baseTraffic;
        }

        private double EvaluateCityMoveNetValue(
            GameStateView view,
            int playerId,
            string destinationId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            var self = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            string curLocId = self?.CityLocationId ?? string.Empty;
            return EvaluateCityMoveNetValueFrom(
                view, playerId, curLocId, destinationId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
        }

        private double EvaluateCityMoveNetValueFrom(
            GameStateView view,
            int playerId,
            string fromLocationId,
            string destinationId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots = null)
        {
            var ft = FT(valueProfile);
            var self = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            bool hasSpareSupply = (self?.InfluenceSupply ?? 0) > 0;
            double destVal = EvaluateCityDestinationValue(view, playerId, destinationId, remainingHarvestRounds, valueProfile, round);
            string curLocId = fromLocationId ?? string.Empty;
            double curVal = !string.IsNullOrEmpty(curLocId)
                ? EvaluateCityDestinationValue(view, playerId, curLocId, remainingHarvestRounds, valueProfile, round)
                : 0.0;

            // 规则：离开起点时若供应区仍有影响力则会留下 1 枚（保留单子采集通道），否则无法留子将损失 100% 起点采集
            double departureLossRatio = hasSpareSupply ? ft.CityDepartureRetentionRatio : 1.0;
            double harvestNet = destVal - curVal * departureLossRatio;

            // 规则精确语义：只有驶入尚未翻开事件/资源的地块才会触发对应颜色事件并生成新资源点；已翻开地块不触发事件
            double eventAndRevealBonus = 0.0;
            bool isUnrevealed = view.Map?.ResourceTokens?.Any(t => t.LocationId == destinationId) != true;
            MapLocationDefinition destLoc = null;
            MapLocationDefinition curLoc = null;
            try { destLoc = mapQuery.GetLocation(destinationId); } catch (ArgumentException) { }
            try { if (!string.IsNullOrEmpty(curLocId)) curLoc = mapQuery.GetLocation(curLocId); } catch (ArgumentException) { }

            if (isUnrevealed && destLoc != null)
            {
                string evKey = destLoc.EventColor == EventColor.Red ? "event.red"
                    : destLoc.EventColor == EventColor.Yellow ? "event.yellow" : "event.green";
                eventAndRevealBonus += valueProfile.GetEffectValue(evKey, round) * valueProfile.Profile.UnrevealedCityMoveEventScale;
            }

            // 移动城市占矿/清子断供与锁矿封锁净收益：
            // 1) 驶入已翻开高价值矿点（如至纯源石）：清除全部对手现存影响力断绝其多轮采集，并以移动城市独占封锁、免除自身每轮采集路费与被拔子/被碾风险；
            // 2) 驶离已占领的高价值矿点：解除城市封锁会让对手趁虚而入落子分矿甚至移城碾掉留下的单子，必须计入与事件收益同量纲的封锁丧失代价；
            // 3) 若 2~3 步内存在无人驻城封锁的已翻开高价值矿点，按最短路径缩短步数提供逼近势能。
            double strongholdAndDenialNet = 0.0;
            double scoreUnit = Math.Max(6.0, valueProfile.GetEffectiveUnitPrice(AssetValueKind.Score, round));
            double effHorizon = Math.Min(ft.StrongholdHorizonCap, ft.StrongholdHorizonOffset + remainingHarvestRounds * ft.StrongholdHorizonSlope);

            double destActualRes = !isUnrevealed ? EvaluateLocationResourceValue(view, destinationId, valueProfile, round) : 0.0;
            double destHighRatio = Math.Max(0.0, (destActualRes - scoreUnit * ft.StrongholdHighMineThreshold) / scoreUnit);
            if (destActualRes > 1e-6)
            {
                int ownCubesOnDest = 0;
                int companyCubesOnDest = 0;
                int totalCubesOnDest = 0;
                var oppPlayersOnDest = new HashSet<int>();
                if (view.Map?.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf == null || inf.LocationId != destinationId) continue;
                        totalCubesOnDest++;
                        if (EffectSpecValuationAnalyzer.IsCompanyInfluence(inf)) companyCubesOnDest++;
                        else if (inf.PlayerId == playerId) ownCubesOnDest++;
                        else if (inf.PlayerId > 0) oppPlayersOnDest.Add(inf.PlayerId);
                    }
                }
                if (companyCubesOnDest > 0)
                {
                    var destCompFacts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, playerId, ft);
                    for (int ci = 0; ci < destCompFacts.OpponentContractHolders.Count; ci++)
                        oppPlayersOnDest.Add(destCompFacts.OpponentContractHolders[ci]);
                }

                if (destHighRatio > 0.0)
                {
                    int slotCap = destLoc?.InfluenceSlotCount ?? 2;
                    bool slotsFullForDeploy = ownCubesOnDest == 0 && totalCubesOnDest >= slotCap;
                    double strongholdMult = ownCubesOnDest == 0 ? (ft.StrongholdEmptyMult + (slotsFullForDeploy ? ft.StrongholdFullSlotBonus : 0.0)) : ft.StrongholdOwnCubeMult;
                    strongholdAndDenialNet += destActualRes * effHorizon * strongholdMult * Math.Min(ft.StrongholdRichnessCap, ft.StrongholdRichnessOffset + destHighRatio);
                }

                if (oppPlayersOnDest.Count > 0)
                {
                    double denialWeight = ft.StrongholdOppDenialBase + ft.StrongholdOppDenialHarmSlope * Math.Max(0.0, valueProfile.Profile.OpponentHarmWeight);
                    double mineTierScale = destHighRatio > 0.0 ? 1.0 : Math.Max(0.0, ft.StrongholdOppDenialLowMineScale);
                    double tollWeight = Math.Max(0.0, ft.StrongholdOppDenialTollWeight);
                    double tollFloor = Math.Max(0.0, Math.Min(1.0, ft.StrongholdOppDenialTollFloor));
                    double goldUnitNow = Math.Max(0.0, valueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, round));
                    RouteTrafficSnapshot trafficSnap = tollWeight > 1e-6 ? GetOrBuildRouteTrafficSnapshot(view, valueProfile) : null;

                    double maxOppRatio = 0.0;
                    double sumOppRatios = 0.0;
                    foreach (int oppPid in oppPlayersOnDest.OrderBy(id => id))
                    {
                        double oppRatio = 1.0;
                        if (trafficSnap != null && oppPid > 0)
                        {
                            if (trafficSnap.PlayerCityById.TryGetValue(oppPid, out string oppCity) &&
                                !string.IsNullOrEmpty(oppCity) &&
                                !string.Equals(oppCity, destinationId, StringComparison.Ordinal))
                            {
                                if (trafficSnap.MinTollFromCity.TryGetValue(oppPid, out var oppDistMap) &&
                                    oppDistMap.TryGetValue(destinationId, out int minToll) &&
                                    minToll < 999)
                                {
                                    if (minToll > 0)
                                    {
                                        double oppTollCost = minToll * goldUnitNow * tollWeight;
                                        oppRatio = Math.Max(tollFloor, Math.Min(1.0, (destActualRes - oppTollCost) / Math.Max(1.0, destActualRes)));
                                    }
                                }
                                else
                                {
                                    oppRatio = tollFloor;
                                }
                            }
                        }
                        if (oppRatio > maxOppRatio) maxOppRatio = oppRatio;
                        sumOppRatios += oppRatio;
                    }

                    double oppCountFactor = oppPlayersOnDest.Count == 1
                        ? maxOppRatio
                        : Math.Min(2.3, maxOppRatio + ft.StrongholdOppExtraSlope * Math.Max(0.0, sumOppRatios - maxOppRatio));
                    strongholdAndDenialNet += destActualRes * effHorizon * denialWeight * oppCountFactor * mineTierScale;
                }
            }

            int oppPlayerCount = view.Players?.Count(p => p != null && p.PlayerId != playerId) ?? 0;
            double curActualRes = !string.IsNullOrEmpty(curLocId) ? EvaluateLocationResourceValue(view, curLocId, valueProfile, round) : 0.0;
            double curHighRatio = Math.Max(0.0, (curActualRes - scoreUnit * ft.StrongholdHighMineThreshold) / scoreUnit);
            if (curHighRatio > 0.0 && oppPlayerCount > 0)
            {
                bool oppCityAdjacentToCur = false;
                if (view.Players != null && !string.IsNullOrEmpty(curLocId))
                {
                    try
                    {
                        var curNeighbors = mapQuery.GetAdjacentLocations(curLocId);
                        foreach (var p in view.Players)
                        {
                            if (p == null || p.PlayerId == playerId || string.IsNullOrEmpty(p.CityLocationId)) continue;
                            if (curNeighbors.Any(n => n != null && n.LocationId == p.CityLocationId))
                            {
                                oppCityAdjacentToCur = true;
                                break;
                            }
                        }
                    }
                    catch (ArgumentException) { }
                }
                double realCurRes = Math.Min(curActualRes, scoreUnit * ft.StrongholdHoldLossResCap);
                double holdHorizon = Math.Min(ft.StrongholdHoldHorizonCap, ft.StrongholdHoldHorizonOffset + remainingHarvestRounds * ft.StrongholdHorizonSlope);
                double threatMult = oppCityAdjacentToCur ? ft.StrongholdHoldThreatAdjMult : ft.StrongholdHoldThreatBaseMult;
                strongholdAndDenialNet -= realCurRes * holdHorizon * Math.Min(ft.StrongholdRichnessCap, ft.StrongholdRichnessOffset + curHighRatio) * threatMult;
            }
            else if (curHighRatio <= 0.0 && destHighRatio <= 0.0 && round >= 4 && remainingHarvestRounds >= 2 && destLoc != null && view?.Map?.ResourceTokens != null)
            {
                double bestPullBonus = 0.0;
                var seenMineLocs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tok in view.Map.ResourceTokens)
                {
                    if (tok == null || string.IsNullOrEmpty(tok.LocationId) || !seenMineLocs.Add(tok.LocationId)) continue;
                    if (tok.LocationId == curLocId || tok.LocationId == destinationId) continue;
                    bool occupiedByAnyCity = view.Players?.Any(p => p != null && p.CityLocationId == tok.LocationId) == true;
                    if (occupiedByAnyCity) continue;
                    MapLocationDefinition mineDef = null;
                    try { mineDef = mapQuery.GetLocation(tok.LocationId); } catch (ArgumentException) { }
                    if (mineDef == null || !mineDef.CanDockCity) continue;
                    double mineRes = EvaluateLocationResourceValue(view, tok.LocationId, valueProfile, round);
                    if (mineRes < scoreUnit * ft.MinePullMinThreshold) continue;

                    int curHops = !string.IsNullOrEmpty(curLocId) ? GetHopDistance(curLocId, tok.LocationId) : 99;
                    int destHops = GetHopDistance(destinationId, tok.LocationId);
                    if (destHops < curHops)
                    {
                        double hopPull = 0.0;
                        if (destHops == 1)
                        {
                            hopPull = ft.MinePullHop1Weight * mineRes * Math.Min(3.2, (remainingHarvestRounds - 1) * 0.80);
                        }
                        else if (destHops == 2 && remainingHarvestRounds >= 3)
                        {
                            hopPull = ft.MinePullHop2Weight * mineRes * Math.Min(2.6, (remainingHarvestRounds - 2) * 0.75);
                        }
                        if (hopPull > bestPullBonus) bestPullBonus = hopPull;
                    }
                }
                strongholdAndDenialNet += bestPullBonus;
            }

            // 浅区控净变化（含离开原地 -2 城市 +1 留子、驶入目标 +2 城市及清掉目标格对手/己方影响力）
            // 蹲坑路线与红区路线均共享此项：即使在蹲坑路线下，动数溢出或翻盘关键区控时也会自然选择移城
            double regionDelta = EvaluateCityMoveRegionControlDelta(view, playerId, curLocId, destinationId, valueProfile, round, regionSnapshots);

            // 通用地图拓扑势能：
            // 1) R1-R3 向红区（IsRedZone）缩短/远离 BFS 步数的对称定位势能，以及 R3 离开红区 1 步门户位时结合预计 R4 顺位的先手保护惩罚
            // 2) R4-R6 开放后驶入红区（或继续在未翻开红区开矿）的进红区势能，均由离线训练校准（已驻扎高价值矿点时不鼓励弃矿漫游）
            double redZoneBonus = 0.0;
            double approachWeight = valueProfile.Profile.RedZoneApproachPotential;
            if (round <= 3 && Math.Abs(approachWeight) > 1e-6 &&
                redZoneDistances.TryGetValue(curLocId, out int curDist) &&
                redZoneDistances.TryGetValue(destinationId, out int destDist))
            {
                double roundRamp = round == 1 ? ft.RedApproachRampR1 : round == 2 ? ft.RedApproachRampR2 : ft.RedApproachRampR3;
                if (curDist > destDist)
                {
                    redZoneBonus += (curDist - destDist) * approachWeight * roundRamp;
                }
                else if (destDist > curDist && approachWeight > 1e-6)
                {
                    redZoneBonus -= (destDist - curDist) * approachWeight * roundRamp * Math.Max(0.0, ft.RedApproachRetreatPenaltyRatio);
                }

                if (round == 3 && curDist == 1 && destDist > 1 && approachWeight > 1e-6)
                {
                    double gatewayEntryWeight = Math.Max(0.0, valueProfile.Profile.RedZoneEntryBonus);
                    if (gatewayEntryWeight > 1e-6 && HasLiveAdjacentRedZoneGateway(view, playerId, curLocId))
                    {
                        double orderFactor = ComputeProjectedNextRoundOrderFactor(view, playerId);
                        double gatewayPenalty = gatewayEntryWeight *
                            (Math.Max(0.0, ft.RedGatewayLeaveBasePenalty) + orderFactor * Math.Max(0.0, ft.RedGatewayLeaveFirstOrderBonus));
                        redZoneBonus -= gatewayPenalty;
                    }
                }
            }

            double entryWeight = valueProfile.Profile.RedZoneEntryBonus;
            if (curHighRatio <= 0.0 && round >= 4 && round <= 6 && Math.Abs(entryWeight) > 1e-6 && destLoc != null && destLoc.IsRedZone)
            {
                bool enteringFromOutside = curLoc == null || !curLoc.IsRedZone;
                if (enteringFromOutside)
                {
                    redZoneBonus += entryWeight * (round == 4 ? ft.RedEntryRampR4 : round == 5 ? ft.RedEntryRampR5 : ft.RedEntryRampR6);
                }
                else if (isUnrevealed)
                {
                    redZoneBonus += entryWeight * ft.RedEntryInnerUnrevealedRatio;
                }
            }

            return harvestNet + eventAndRevealBonus + strongholdAndDenialNet + regionDelta + redZoneBonus + valueProfile.Profile.CityMoveBaseBonus;
        }

        private bool HasLiveAdjacentRedZoneGateway(GameStateView view, int selfPlayerId, string curLocId)
        {
            if (string.IsNullOrEmpty(curLocId) || mapQuery == null) return false;
            var otherCities = new HashSet<string>(StringComparer.Ordinal);
            if (view?.Players != null)
            {
                foreach (var p in view.Players)
                {
                    if (p != null && p.PlayerId != selfPlayerId && !string.IsNullOrEmpty(p.CityLocationId))
                        otherCities.Add(p.CityLocationId);
                }
            }
            try
            {
                foreach (var adj in mapQuery.GetAdjacentLocations(curLocId))
                {
                    if (adj != null && adj.IsRedZone && adj.CanDockCity && !otherCities.Contains(adj.LocationId))
                        return true;
                }
            }
            catch (ArgumentException) { }
            return false;
        }

        private static double ComputeProjectedNextRoundOrderFactor(GameStateView view, int playerId)
        {
            if (view == null || playerId <= 0) return 0.5;
            List<int> order = null;
            if (view.CurrentRoundPlayerOrder != null && view.CurrentRoundPlayerOrder.Count > 0)
            {
                order = view.CurrentRoundPlayerOrder;
            }
            else if (view.LaunchPlayerOrder != null && view.LaunchPlayerOrder.Count > 0)
            {
                order = RotatePlayerOrder(view.LaunchPlayerOrder, view.StartPlayerId);
            }
            else if (view.Players != null && view.Players.Count > 0)
            {
                var ids = new List<int>(view.Players.Count);
                for (int i = 0; i < view.Players.Count; i++)
                {
                    if (view.Players[i] != null && view.Players[i].PlayerId > 0)
                        ids.Add(view.Players[i].PlayerId);
                }
                order = RotatePlayerOrder(ids, view.StartPlayerId);
            }

            if (order == null || order.Count <= 1) return 1.0;
            int idx = order.IndexOf(playerId);
            if (idx < 0) return 0.5;
            // 标准回合轮转下，下回合由当前顺位第 2 位（idx=1）起手，因此预计下回合 0-based 顺位为 (idx - 1 + n) % n
            int n = order.Count;
            int nextRank = (idx - 1 + n) % n;
            return Math.Max(0.0, Math.Min(1.0, 1.0 - (double)nextRank / Math.Max(1, n - 1)));
        }

        private static List<int> RotatePlayerOrder(IReadOnlyList<int> source, int startPlayerId)
        {
            var result = new List<int>(source.Count);
            if (source.Count == 0) return result;
            int startIdx = 0;
            for (int i = 0; i < source.Count; i++)
            {
                if (source[i] == startPlayerId)
                {
                    startIdx = i;
                    break;
                }
            }
            for (int offset = 0; offset < source.Count; offset++)
            {
                result.Add(source[(startIdx + offset) % source.Count]);
            }
            return result;
        }

        private double EstimateUnrevealedLocationResourceValue(
            GameStateView view,
            MapLocationDefinition loc,
            ValueProfileService valueProfile,
            int round)
        {
            if (loc == null || valueProfile == null) return 0.0;
            var ft = FT(valueProfile);
            double oriUnit = valueProfile.GetEffectiveUnitPrice(AssetValueKind.Originium, round);
            double shardUnit = valueProfile.GetEffectiveUnitPrice(AssetValueKind.OriginiumShard, round);
            double ironUnit = valueProfile.GetEffectiveUnitPrice(AssetValueKind.Iron, round);
            double avgBasicUnit = (oriUnit + shardUnit + ironUnit) / 3.0;

            bool isRedEvent = loc.IsRedZone || loc.EventColor == EventColor.Red;
            if (!isRedEvent)
            {
                double outerMult = loc.EventColor == EventColor.Yellow
                    ? Math.Min(3.20, Math.Max(0.20, ft.UnrevealedYellowExpectedUnits * 0.60))
                    : Math.Min(2.80, Math.Max(0.15, ft.UnrevealedGreenExpectedUnits * 0.65));
                return avgBasicUnit * outerMult;
            }

            double pureUnit = valueProfile.GetEffectiveUnitPrice(AssetValueKind.PureOriginium, round);
            double pureProb = 0.50;
            if (mapQuery?.Map?.Locations != null && view?.Map?.ResourceTokens != null)
            {
                int totalRedLocs = 0;
                int revealedRedLocs = 0;
                int revealedRedPure = 0;
                foreach (var mLoc in mapQuery.Map.Locations)
                {
                    if (mLoc == null || (!mLoc.IsRedZone && mLoc.EventColor != EventColor.Red)) continue;
                    totalRedLocs++;
                    bool hasTok = false;
                    bool hasPure = false;
                    foreach (var tok in view.Map.ResourceTokens)
                    {
                        if (tok == null || tok.LocationId != mLoc.LocationId) continue;
                        hasTok = true;
                        if (tok.ResourceType == ResourceType.PureOriginium) hasPure = true;
                    }
                    if (hasTok) revealedRedLocs++;
                    if (hasPure) revealedRedPure++;
                }
                if (totalRedLocs >= 5 && totalRedLocs <= 6)
                {
                    if (revealedRedPure >= 3)
                    {
                        pureProb = 0.05;
                    }
                    else
                    {
                        int remCards = Math.Max(1, 6 - revealedRedLocs);
                        int remPure = Math.Max(0, 3 - revealedRedPure);
                        pureProb = Math.Max(0.05, Math.Min(0.95, (double)remPure / remCards));
                    }
                }
            }

            double nonPureRedAvg = (4.0 * oriUnit + 1.0 * ironUnit) / 3.0;
            double redScale = Math.Min(2.60, Math.Max(0.25, ft.UnrevealedRedExpectedUnits * 0.45));
            return (pureProb * pureUnit + (1.0 - pureProb) * nonPureRedAvg) * redScale;
        }

        private double EvaluateExpectedLocationResourceValue(
            GameStateView view,
            string locationId,
            ValueProfileService valueProfile,
            int round)
        {
            var ft = FT(valueProfile);
            bool isRed = redZoneDistances.TryGetValue(locationId, out int d) && d == 0;
            double zoneMult = isRed ? ft.RedZoneLocationHarvestMult : ft.OuterZoneLocationHarvestMult;
            double actual = EvaluateLocationResourceValue(view, locationId, valueProfile, round);
            if (actual > 1e-6) return actual * zoneMult;
            // 未揭开地块当前地图尚无资源标记：按该地块真实事件颜色牌堆的期望产出估算，禁止误用底图占位 ResourceType
            try
            {
                var loc = mapQuery.GetLocation(locationId);
                double locZoneMult = loc.IsRedZone ? ft.RedZoneLocationHarvestMult : ft.OuterZoneLocationHarvestMult;
                return EstimateUnrevealedLocationResourceValue(view, loc, valueProfile, round) * locZoneMult;
            }
            catch (ArgumentException)
            {
                return 0.0;
            }
        }

        private double EvaluateEntranceLocationValue(
            GameStateView view,
            int playerId,
            string destinationId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            StrategicContext strategicContext,
            GameContentDefinitions publicDefs = null)
        {
            if (string.IsNullOrEmpty(destinationId) || remainingHarvestRounds <= 0 || valueProfile == null || mapQuery == null)
                return 0.0;

            var ft = FT(valueProfile);
            var prof = valueProfile.Profile;
            double baseDest = EvaluateCityDestinationValue(view, playerId, destinationId, remainingHarvestRounds, valueProfile, round);

            MapLocationDefinition locDef = null;
            try { locDef = mapQuery.GetLocation(destinationId); } catch (ArgumentException) { }
            if (locDef == null) return baseDest;

            int rzDist = redZoneDistances.TryGetValue(destinationId, out int d) ? d : 4;
            double rzFastScore = Math.Max(0.0, 4.0 - rzDist);

            int adjCount = 0;
            int forwardExitCount = 0;
            int yellowAdjCount = 0;
            var adjIds = new HashSet<string>(StringComparer.Ordinal);
            var forwardExitIds = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var adj in mapQuery.GetAdjacentLocations(destinationId))
                {
                    if (adj == null || string.IsNullOrEmpty(adj.LocationId)) continue;
                    adjCount++;
                    adjIds.Add(adj.LocationId);
                    if (adj.EventColor == EventColor.Yellow) yellowAdjCount++;
                    // 仅统计真正踏入中圈/红区方向（adjDist <= 2 且严格拉近红区）的有效推进出口，避免 B-01(dist=4) 邻接 5 个绿格(dist=3) 被误算成 5 个推进出口
                    if (redZoneDistances.TryGetValue(adj.LocationId, out int adjDist) && adjDist < rzDist && adjDist <= 2)
                    {
                        forwardExitCount++;
                        forwardExitIds.Add(adj.LocationId);
                    }
                }
            }
            catch (ArgumentException) { }

            double hubScore = adjCount - 4.0;
            int sameRegionRivalCount = 0;
            double sameRegionPressure = 0.0;
            double adjRivalPressure = 0.0;
            double sharedForwardPressure = 0.0;
            double twoHopRivalPressure = 0.0;
            string locRegionId = locDef.RegionId ?? string.Empty;

            // 1) 已入场城市（不可选位置）扩展分析：融合已落位对手的先后手顺序、所用企业家、自选企业及 1/2 跳走廊重叠
            if (view?.Players != null)
            {
                foreach (var p in view.Players)
                {
                    if (p == null || p.PlayerId == playerId || string.IsNullOrEmpty(p.CityLocationId))
                        continue;
                    string rCity = p.CityLocationId;

                    double rPickProgress = ComputeEntrancePickProgress(view, p.PlayerId);
                    double rOrderLead = 1.0 - rPickProgress; // 首动=1.0，末动=0.0
                    double orderMult = Math.Max(0.1, 1.0 + rOrderLead * ft.EntranceRivalOrderThreatScale);

                    double rEpNbrDelta = 0.0;
                    double rEpCorDelta = 0.0;
                    if (prof?.EntrepreneurProfiles != null && prof.EntrepreneurProfiles.Count > 0)
                    {
                        string rEpId = ValueProfileFactory.ResolveEntrepreneurId(view, p.PlayerId, null);
                        if (!string.IsNullOrEmpty(rEpId))
                        {
                            EntrepreneurLayer3Params rEp = null;
                            if (!prof.EntrepreneurProfiles.TryGetValue(rEpId, out rEp))
                                prof.EntrepreneurProfiles.TryGetValue("default", out rEp);
                            if (rEp != null)
                            {
                                double rEpRed = rEp.EntranceRedRushBias + rEp.RouteStanceRedZoneBiasDelta * ft.EntranceEntRouteBiasScale;
                                rEpCorDelta = rEpRed * ft.EntranceRivalEpCorridorScale;
                                rEpNbrDelta = (rEp.EntranceRivalRepelBias + ft.EntranceFlankToNeighborThreat * rEp.EntranceFlankAloneBias) * ft.EntranceRivalEpNeighborScale;
                            }
                        }
                    }

                    double rEntNbrDelta = 0.0;
                    double rEntCorDelta = 0.0;
                    if (prof != null && Math.Abs(ft.EntranceRivalEntThreatScale) > 1e-9)
                    {
                        var rEntStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, p.PlayerId);
                        if (rEntStates != null && rEntStates.Count > 0)
                        {
                            double sumR = 0.0, sumF = 0.0;
                            int cnt = 0;
                            foreach (var rst in rEntStates)
                            {
                                if (rst.Level <= 0 || string.IsNullOrEmpty(rst.DefId)) continue;
                                var rov = prof.ResolveEnterpriseOverlay(rst.DefId);
                                if (rov == null) continue;
                                sumR += rov.EntranceRedRushBias + rov.RouteRedZoneBiasDelta * ft.EntranceEntRouteBiasScale;
                                sumF += rov.EntranceFlankAloneBias;
                                cnt++;
                            }
                            if (cnt > 0)
                            {
                                rEntCorDelta = (sumR / cnt) * ft.EntranceRivalEntThreatScale;
                                rEntNbrDelta = (sumF / cnt) * ft.EntranceRivalEntThreatScale;
                            }
                        }
                    }

                    double rivalNbrWeight = Math.Max(0.1, Math.Min(4.0, orderMult + rEpNbrDelta + rEntNbrDelta));
                    double rivalCorWeight = Math.Max(0.1, Math.Min(4.0, orderMult + rEpCorDelta + rEntCorDelta));

                    bool isAdj = adjIds.Contains(rCity);
                    if (isAdj)
                    {
                        adjRivalPressure += rivalNbrWeight;
                    }
                    else if (GetHopDistance(destinationId, rCity) == 2)
                    {
                        twoHopRivalPressure += rivalCorWeight;
                    }

                    try
                    {
                        var rLoc = mapQuery.GetLocation(rCity);
                        if (rLoc != null && !string.IsNullOrEmpty(locRegionId) &&
                            string.Equals(rLoc.RegionId, locRegionId, StringComparison.Ordinal))
                        {
                            sameRegionRivalCount++;
                            sameRegionPressure += rivalNbrWeight;
                        }
                        if (forwardExitIds.Count > 0)
                        {
                            foreach (var rAdj in mapQuery.GetAdjacentLocations(rCity))
                            {
                                if (rAdj != null && forwardExitIds.Contains(rAdj.LocationId))
                                {
                                    sharedForwardPressure += rivalCorWeight;
                                    break;
                                }
                            }
                        }
                    }
                    catch (ArgumentException) { }
                }
            }

            // 2) 入场顺序：pickProgress = 0（首动/10金）.. 1（末动/18金）；orderSign = +1（首动）.. -1（末动）
            double pickProgress = ComputeEntrancePickProgress(view, playerId);
            double orderSign = 1.0 - 2.0 * pickProgress;

            double redRushAxis = rzFastScore + 0.5 * forwardExitCount;
            double flankAloneAxis = (sameRegionRivalCount == 0 ? 1.0 : -1.0) - 0.5 * hubScore - 0.5 * adjRivalPressure;

            // 3) 本局在场企业（环境池）+ 自己选的企业（Level > 0，或回退 ActiveSeatEnterpriseOverlay）
            double selfEntRedBias = 0.0;
            double selfEntFlankBias = 0.0;
            double tableEntRedBias = 0.0;
            double tableEntFlankBias = 0.0;

            var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, playerId);
            if (entStates != null && entStates.Count > 0 && prof != null)
            {
                int selfCnt = 0;
                int tableCnt = 0;
                foreach (var st in entStates)
                {
                    if (string.IsNullOrEmpty(st.DefId)) continue;
                    var ov = prof.ResolveEnterpriseOverlay(st.DefId);
                    if (ov == null) continue;
                    double rBias = ov.EntranceRedRushBias + ov.RouteRedZoneBiasDelta * ft.EntranceEntRouteBiasScale;
                    double fBias = ov.EntranceFlankAloneBias;
                    tableEntRedBias += rBias;
                    tableEntFlankBias += fBias;
                    tableCnt++;
                    if (st.Level > 0)
                    {
                        selfEntRedBias += rBias;
                        selfEntFlankBias += fBias;
                        selfCnt++;
                    }
                }
                if (tableCnt > 0)
                {
                    tableEntRedBias /= tableCnt;
                    tableEntFlankBias /= tableCnt;
                }
                if (selfCnt > 0)
                {
                    selfEntRedBias /= selfCnt;
                    selfEntFlankBias /= selfCnt;
                }
            }

            if (Math.Abs(selfEntRedBias) <= 1e-9 && Math.Abs(selfEntFlankBias) <= 1e-9 && prof?.ActiveSeatEnterpriseOverlay != null)
            {
                var seatOv = prof.ActiveSeatEnterpriseOverlay;
                selfEntRedBias = seatOv.EntranceRedRushBias + seatOv.RouteRedZoneBiasDelta * ft.EntranceEntRouteBiasScale;
                selfEntFlankBias = seatOv.EntranceFlankAloneBias;
            }

            // 4) 本局可见城市样式（CityStyleStrategyOverlay + 通用结构需求）
            double tableStyleRedBias = 0.0;
            double tableStyleFlankBias = 0.0;
            double styleReqDelta = 0.0;
            var styleColorDemand = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            double styleColorDemandTotal = 0.0;

            var publicStyleIds = view?.Decks?.PublicCityStyleSupplyIds;
            if (publicStyleIds != null && publicStyleIds.Count > 0)
            {
                double styleOvWeightSum = 0.0;
                double reqFacSum = 0.0;
                int resolvedStyleCount = 0;
                for (int i = 0; i < publicStyleIds.Count; i++)
                {
                    string rawStyleId = publicStyleIds[i];
                    if (string.IsNullOrEmpty(rawStyleId)) continue;

                    string resolvedStyleId = rawStyleId;
                    if (OneStepCityStyleEvaluator.TryResolveCityStyleDefinition(view, rawStyleId, out var stDef, publicDefs) && stDef != null)
                    {
                        resolvedStyleId = stDef.CityStyleId;
                        resolvedStyleCount++;
                        int reqCnt = stDef.DeclarationRequirement?.RequiredFacilityCount ?? 0;
                        if (reqCnt <= 0 && stDef.DeclarationRequirement?.RequiredPatternCells != null)
                            reqCnt = stDef.DeclarationRequirement.RequiredPatternCells.Count;
                        reqFacSum += reqCnt > 0 ? reqCnt : 2.5;

                        double levelW = stDef.Level == 1 ? 1.5 : 1.0;
                        var cells = stDef.DeclarationRequirement?.RequiredPatternCells;
                        if (cells != null)
                        {
                            for (int ci = 0; ci < cells.Count; ci++)
                            {
                                var allowed = cells[ci]?.AllowedFacilityColors;
                                if (allowed == null || allowed.Count == 0) continue;
                                double perColorW = levelW / allowed.Count;
                                for (int ai = 0; ai < allowed.Count; ai++)
                                {
                                    string col = allowed[ai];
                                    if (string.IsNullOrEmpty(col)) continue;
                                    styleColorDemand[col] = (styleColorDemand.TryGetValue(col, out double curW) ? curW : 0.0) + perColorW;
                                    styleColorDemandTotal += perColorW;
                                }
                            }
                        }
                    }

                    if (prof?.ActiveCityStyleProfiles != null && prof.ActiveCityStyleProfiles.Count > 0)
                    {
                        var sov = prof.ResolveCityStyleOverlay(resolvedStyleId);
                        if (sov != null)
                        {
                            double w = Math.Max(0.35, Math.Min(2.0, 1.0 + sov.TargetPlanPriorityBias * 0.03));
                            tableStyleRedBias += w * (sov.EntranceRedRushBias + sov.RouteRedZoneBiasDelta * ft.EntranceStyleRouteToRedWeight);
                            tableStyleFlankBias += w * (sov.EntranceFlankAloneBias + sov.BoardBuildTempoDelta * ft.EntranceStyleTempoToFlankWeight);
                            styleOvWeightSum += w;
                        }
                    }
                }
                if (styleOvWeightSum > 1e-9)
                {
                    tableStyleRedBias /= styleOvWeightSum;
                    tableStyleFlankBias /= styleOvWeightSum;
                }
                if (resolvedStyleCount > 0)
                {
                    styleReqDelta = (reqFacSum / resolvedStyleCount) - 2.5;
                }
            }

            // 5) 初始设施供应区（6 张明牌设施的廉价度、样式配色契合度、入场节奏密度与基础矿产渴求度，官方与 DIY 通用）
            double facAffordDelta = 0.0;
            double facStyleSynDelta = 0.0;
            double facEntryDelta = 0.0;
            double facBasicDelta = 0.0;

            var publicFacilityIds = view?.Decks?.PublicFacilitySupplyIds;
            if (publicFacilityIds != null && publicFacilityIds.Count > 0)
            {
                double affordSum = 0.0;
                double basicShareSum = 0.0;
                double entryCount = 0.0;
                double styleSynSum = 0.0;
                int resolvedFacCount = 0;
                for (int i = 0; i < publicFacilityIds.Count; i++)
                {
                    string rawFacId = publicFacilityIds[i];
                    if (string.IsNullOrEmpty(rawFacId)) continue;
                    if (!OneStepCityStyleEvaluator.TryResolveFacilityDefinition(view, rawFacId, out var fdef, publicDefs) || fdef == null)
                        continue;

                    resolvedFacCount++;
                    var rc = fdef.ResourceCost;
                    int basicCost = rc != null
                        ? Math.Max(0, rc.Originium)
                          + Math.Max(0, rc.OriginiumShard)
                          + Math.Max(0, rc.Iron)
                          + Math.Max(0, rc.PureOriginium) * 3
                        : 0;
                    int goldCost = Math.Max(0, fdef.GoldVoucherCost);
                    double totalEffCost = goldCost + basicCost * 3.0;
                    double affordDenom = Math.Max(6.0, ft.EntranceFacAffordNormDenom);
                    affordSum += Math.Max(0.0, Math.Min(1.0, 1.0 - totalEffCost / affordDenom));
                    basicShareSum += totalEffCost > 1e-6 ? (basicCost * 3.0) / totalEffCost : 0.0;
                    bool isEntry = fdef.HasEntryEffect ||
                        (fdef.Keywords != null && fdef.Keywords.Any(k => string.Equals(k, "entry", StringComparison.OrdinalIgnoreCase)));
                    if (isEntry) entryCount += 1.0;

                    if (styleColorDemandTotal > 1e-6)
                    {
                        string fColor = fdef.Color ?? string.Empty;
                        if (string.Equals(fColor, "rainbow", StringComparison.OrdinalIgnoreCase))
                        {
                            styleSynSum += 1.0;
                        }
                        else if (!string.IsNullOrEmpty(fColor) && styleColorDemand.TryGetValue(fColor, out double cDemand))
                        {
                            // 单色在 3 色池均值为 ~0.33，乘以可训练协同倍率并截断到 1.0 得到 [0, 1] 契合度
                            styleSynSum += Math.Min(1.0, (cDemand / styleColorDemandTotal) * Math.Max(0.25, ft.EntranceFacStyleSynMult));
                        }
                    }
                }

                if (resolvedFacCount > 0)
                {
                    facAffordDelta = (affordSum / resolvedFacCount) - 0.50;
                    facBasicDelta = (basicShareSum / resolvedFacCount) - 0.55;
                    facEntryDelta = (entryCount / resolvedFacCount) - 0.35;
                    if (styleColorDemandTotal > 1e-6)
                    {
                        facStyleSynDelta = (styleSynSum / resolvedFacCount) - 0.50;
                    }
                }
            }

            // 6) 自己所用企业家入场倾向（直接读 ActiveEntrepreneurTuning，或按 ResolveEntrepreneurId 回退）
            double epRedBias = 0.0;
            double epFlankBias = 0.0;
            var epTuning = prof?.ActiveEntrepreneurTuning;
            if (epTuning == null && prof?.EntrepreneurProfiles != null && prof.EntrepreneurProfiles.Count > 0)
            {
                string epId = ValueProfileFactory.ResolveEntrepreneurId(view, playerId, strategicContext);
                if (!string.IsNullOrEmpty(epId))
                {
                    if (!prof.EntrepreneurProfiles.TryGetValue(epId, out epTuning))
                        prof.EntrepreneurProfiles.TryGetValue("default", out epTuning);
                }
            }
            if (epTuning != null)
            {
                epRedBias = epTuning.EntranceRedRushBias + epTuning.RouteStanceRedZoneBiasDelta * ft.EntranceEntRouteBiasScale;
                epFlankBias = epTuning.EntranceFlankAloneBias;
            }

            double combinedRedBias = selfEntRedBias
                                   + tableEntRedBias * ft.EntranceTableEntRedScale
                                   + tableStyleRedBias * ft.EntranceTableStyleRedScale
                                   + epRedBias * ft.EntrepreneurEntranceRedRushScale
                                   + facAffordDelta * ft.EntranceFacAffordRedWeight
                                   + facStyleSynDelta * ft.EntranceFacStyleSynRedWeight
                                   + facEntryDelta * ft.EntranceFacEntryRedWeight;
            double combinedFlankBias = selfEntFlankBias
                                     + tableEntFlankBias * ft.EntranceTableEntCrowdScale
                                     + tableStyleFlankBias * ft.EntranceTableStyleFlankScale
                                     + epFlankBias * ft.EntrepreneurEntranceFlankScale
                                     + facAffordDelta * ft.EntranceFacAffordFlankWeight
                                     + facStyleSynDelta * ft.EntranceFacStyleSynFlankWeight
                                     + styleReqDelta * ft.EntranceStyleReqFlankWeight;
            double yellowBasicAxis = yellowAdjCount - 1.5;

            return baseDest
                 + rzFastScore * ft.EntranceRedDistWeight
                 + forwardExitCount * ft.EntranceForwardExitWeight
                 + yellowAdjCount * ft.EntranceYellowAdjWeight
                 + hubScore * ft.EntranceHubDegreeWeight
                 - sameRegionPressure * ft.EntranceSameRegionRivalPenalty
                 - adjRivalPressure * ft.EntranceAdjRivalPenalty
                 - sharedForwardPressure * ft.EntranceSharedExitRivalPenalty
                 - twoHopRivalPressure * ft.EntranceTwoHopRivalPenalty
                 + orderSign * redRushAxis * ft.EntranceOrderRedBiasSlope
                 + orderSign * hubScore * ft.EntranceOrderHubBiasSlope
                 - pickProgress * (sameRegionPressure + 0.5 * adjRivalPressure) * ft.EntranceOrderAvoidRivalSlope
                 + combinedRedBias * redRushAxis
                 + combinedFlankBias * flankAloneAxis
                 + facBasicDelta * yellowBasicAxis * ft.EntranceFacBasicDemandYellowWeight;
        }

        private static double ComputeEntrancePickProgress(GameStateView view, int playerId)
        {
            if (view == null || playerId <= 0) return 0.5;
            List<int> order = null;
            if (view.LaunchPlayerOrder != null && view.LaunchPlayerOrder.Count > 0)
                order = view.LaunchPlayerOrder;
            else if (view.CurrentRoundPlayerOrder != null && view.CurrentRoundPlayerOrder.Count > 0)
                order = view.CurrentRoundPlayerOrder;
            else if (view.Players != null && view.Players.Count > 0)
            {
                order = new List<int>(view.Players.Count);
                for (int i = 0; i < view.Players.Count; i++)
                {
                    if (view.Players[i] != null && view.Players[i].PlayerId > 0)
                        order.Add(view.Players[i].PlayerId);
                }
            }
            if (order == null || order.Count <= 1) return 0.0;
            int idx = order.IndexOf(playerId);
            if (idx < 0) return 0.5;
            return Math.Max(0.0, Math.Min(1.0, (double)idx / Math.Max(1, order.Count - 1)));
        }

        private double EvaluateCityDestinationValue(
            GameStateView view,
            int playerId,
            string destinationId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round)
        {
            if (string.IsNullOrEmpty(destinationId) || remainingHarvestRounds <= 0) return 0.0;
            var ft = FT(valueProfile);
            double harvestFactor = Math.Min(ft.CityDestHorizonCap, ft.CityDestHorizonOffset + remainingHarvestRounds * ft.CityDestHorizonSlope);
            double value = EvaluateExpectedLocationResourceValue(view, destinationId, valueProfile, round) * ft.CityDestSelfWeight * harvestFactor;
            try
            {
                var adjacent = mapQuery.GetAdjacentLocations(destinationId);
                double adjRes = 0.0;
                foreach (var loc in adjacent)
                {
                    adjRes += EvaluateExpectedLocationResourceValue(view, loc.LocationId, valueProfile, round);
                }
                value += adjRes * ft.CityDestAdjWeight * harvestFactor;
            }
            catch (ArgumentException) { }
            return value * valueProfile.Profile.HarvestSpatialScale;
        }

        private bool TryFindFreeTraversedRouteSlot(
            GameStateView view,
            string fromLoc,
            string toLoc,
            HashSet<string> occupiedSlots,
            HashSet<string> roads,
            int spareSupply,
            out string freeSlotId)
        {
            freeSlotId = string.Empty;
            if (spareSupply <= 0 || string.IsNullOrEmpty(fromLoc) || string.IsNullOrEmpty(toLoc) || mapQuery == null)
                return false;
            try
            {
                var traversedRoute = mapQuery.FindRoute(fromLoc, toLoc);
                if (traversedRoute == null || traversedRoute.InfluenceSlotCount <= 0)
                    return false;
                if (roads != null && roads.Contains(traversedRoute.RouteId))
                    return false;

                for (int idx = 0; idx < traversedRoute.InfluenceSlotCount; idx++)
                {
                    string sid = InfluenceService.GetRouteSlotId(traversedRoute.RouteId, idx);
                    if (occupiedSlots == null || !occupiedSlots.Contains(sid))
                    {
                        freeSlotId = sid;
                        return true;
                    }
                }
            }
            catch (ArgumentException) { }
            return false;
        }

        /// <summary>
        /// 为尚未指定具体落点/终点的通用能力与特殊行动（如军工区放 1~3 子、复合动力移城+铺路、拓荒前哨探索等）
        /// 按真实地图空槽与邻接可停靠点计算轻量 Top-K 空间期望，消除与手动单次行动的估值不对称。
        /// </summary>
        private double EvaluateUnboundAbilitySpatialDelta(
            GameStateView view,
            int playerId,
            CandidateEffectSummary summary,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots,
            int knownGoldCost = 0,
            StrategicContext strategicContext = null)
        {
            if (view == null || summary == null || mapQuery?.Map == null) return 0.0;

            double total = 0.0;
            var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);

            // 1. 未定终点城市移动：用最优合法相邻可停靠点空间价值替换静态 city.move 占位分；支持两步连跳与经过航道铺子空槽实判
            string movedCityDest = string.Empty;
            if (summary.UnboundCityMoveCount > 0)
            {
                string selfCity = self?.CityLocationId ?? string.Empty;
                var otherCities = new HashSet<string>(StringComparer.Ordinal);
                if (view.Players != null)
                {
                    foreach (var p in view.Players)
                    {
                        if (p != null && p.PlayerId != playerId && !string.IsNullOrEmpty(p.CityLocationId))
                            otherCities.Add(p.CityLocationId);
                    }
                }

                var occupied = new HashSet<string>(StringComparer.Ordinal);
                if (view.Map?.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf != null && !string.IsNullOrEmpty(inf.SlotId))
                            occupied.Add(inf.SlotId);
                    }
                }
                var roads = new HashSet<string>(view.Map?.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);
                int spareAfterDeparture = Math.Max(0, (self?.InfluenceSupply ?? 0) - (string.IsNullOrEmpty(selfCity) ? 0 : 1));
                double cityMoveStaticRef = valueProfile.GetEffectValue("city.move", round);
                double cityMoveLayer1Ref = valueProfile.GetEffectReferenceValue("city.move");
                double cityMoveBaselineToDeduct = (summary.CityMovePlaceholderAdded > 0.0 || summary.BonusCityMoveCount > 0)
                    ? (summary.CityMovePlaceholderAdded + summary.BonusCityMoveCount * cityMoveLayer1Ref)
                    : (summary.UnboundCityMoveCount * cityMoveStaticRef);

                if (summary.UnboundCityMoveCount >= 2 && !string.IsNullOrEmpty(selfCity))
                {
                    double bestPairVal = double.NegativeInfinity;
                    string bestPairDest = string.Empty;
                    try
                    {
                        foreach (var hop1 in mapQuery.GetAdjacentLocations(selfCity))
                        {
                            if (hop1 == null || !hop1.CanDockCity || otherCities.Contains(hop1.LocationId)) continue;
                            bool hasRes1 = view.Map?.ResourceTokens?.Any(t => t != null && t.LocationId == hop1.LocationId) == true;
                            if (hop1.IsRedZone && round < 4 && !hasRes1) continue;

                            double v1 = EvaluateCityMoveNetValueFrom(
                                view, playerId, selfCity, hop1.LocationId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                            double bestHop2 = 0.0;
                            string bestHop2Loc = hop1.LocationId;
                            try
                            {
                                foreach (var hop2 in mapQuery.GetAdjacentLocations(hop1.LocationId))
                                {
                                    if (hop2 == null || !hop2.CanDockCity ||
                                        string.Equals(hop2.LocationId, selfCity, StringComparison.Ordinal) ||
                                        otherCities.Contains(hop2.LocationId))
                                    {
                                        continue;
                                    }
                                    bool hasRes2 = view.Map?.ResourceTokens?.Any(t => t != null && t.LocationId == hop2.LocationId) == true;
                                    if (hop2.IsRedZone && round < 4 && !hasRes2) continue;

                                    double v2 = EvaluateCityMoveNetValueFrom(
                                        view, playerId, hop1.LocationId, hop2.LocationId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                                    if (v2 > bestHop2)
                                    {
                                        bestHop2 = v2;
                                        bestHop2Loc = hop2.LocationId;
                                    }
                                }
                            }
                            catch (ArgumentException) { }

                            double pairVal = v1 + Math.Max(0.0, bestHop2 * FT(valueProfile).TwoHopSecondMoveDiscount);
                            if (pairVal > bestPairVal)
                            {
                                bestPairVal = pairVal;
                                bestPairDest = bestHop2Loc;
                            }
                        }
                    }
                    catch (ArgumentException) { }

                    if (double.IsNegativeInfinity(bestPairVal))
                    {
                        return -25.0;
                    }
                    total += (bestPairVal - cityMoveBaselineToDeduct);
                    movedCityDest = bestPairDest;
                }
                else
                {
                    string bestDest = string.Empty;
                    double bestMoveSpatial = double.NegativeInfinity;
                    if (!string.IsNullOrEmpty(selfCity))
                    {
                        try
                        {
                            foreach (var adj in mapQuery.GetAdjacentLocations(selfCity))
                            {
                                if (adj == null || !adj.CanDockCity || otherCities.Contains(adj.LocationId)) continue;
                                bool hasRes = view.Map?.ResourceTokens?.Any(t => t != null && t.LocationId == adj.LocationId) == true;
                                if (adj.IsRedZone && round < 4 && !hasRes) continue;
                                double moveVal = EvaluateCityMoveNetValueFrom(view, playerId, selfCity, adj.LocationId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                                if (summary.HasTraversedRoutePlacement &&
                                    TryFindFreeTraversedRouteSlot(view, selfCity, adj.LocationId, occupied, roads, spareAfterDeparture, out string freeRouteSlot))
                                {
                                    moveVal += Math.Max(0.0, EvaluateSlotPlacementValue(view, playerId, freeRouteSlot, remainingHarvestRounds, valueProfile, round, regionSnapshots));
                                }
                                if (moveVal > bestMoveSpatial)
                                {
                                    bestMoveSpatial = moveVal;
                                    bestDest = adj.LocationId;
                                }
                            }
                        }
                        catch (ArgumentException) { }
                    }

                    if (string.IsNullOrEmpty(bestDest))
                    {
                        return -25.0;
                    }

                    total += (bestMoveSpatial - cityMoveBaselineToDeduct);
                    movedCityDest = bestDest;

                    // 若伴随额外自由放子/航道铺子，匹配对应航道空槽净空间增量（扣除第一层静态底价防重复计价）
                    int extraMovePlacements = Math.Max(0, summary.SelfDelta.PlaceInfluenceCount - summary.UnboundCityMoveCount - summary.UnboundExploreCount);
                    if (extraMovePlacements > 0 && !string.IsNullOrEmpty(selfCity))
                    {
                        double placeRef = valueProfile.GetEffectValue("influence.place", round);
                        if (TryFindFreeTraversedRouteSlot(view, selfCity, bestDest, occupied, roads, spareAfterDeparture, out string freeSlotId))
                        {
                            double rawSlotVal = EvaluateSlotPlacementValue(view, playerId, freeSlotId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                            total += Math.Max(-placeRef, rawSlotVal - placeRef);
                            extraMovePlacements--;
                        }
                        if (extraMovePlacements > 0)
                        {
                            total += EvaluateBestUnboundSlotPlacements(view, playerId, extraMovePlacements, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        }
                    }
                }

                // 若无伴随未定目标探索，直接返回；若同时包含未定目标探索则继续走下方统一探索及后续空间估值（单跳/双跳统一不早退）
                if (summary.UnboundExploreCount <= 0)
                {
                    return total;
                }
            }

            // 2. 未定目标探索：按实际金券与航道可达性筛选合法未揭开探索点，用最优空间收益替换静态 10.0 期望事件占位
            if (summary.UnboundExploreCount > 0)
            {
                int availableGold = Math.Max(0, (self?.Resources?.GoldVoucher ?? 0) - knownGoldCost);
                int alreadyDeductedExploreToll = Math.Max(0, -(summary.SelfDelta?.GoldVoucher ?? 0) - knownGoldCost);
                double goldUnitPrice = valueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, round);
                var reachableTolls = EffectSpecValuationAnalyzer.ComputeExploreReachableTolls(
                    mapQuery, view, playerId, round, availableGold, cityLocationIdOverride: movedCityDest);

                double bestExplore = double.NegativeInfinity;
                foreach (var kv in reachableTolls)
                {
                    int extraToll = Math.Max(0, kv.Value - alreadyDeductedExploreToll);
                    double ev = EvaluateExploreLocationValue(view, playerId, kv.Key, remainingHarvestRounds, valueProfile, round, regionSnapshots, strategicContext)
                              - extraToll * goldUnitPrice;
                    if (ev > bestExplore) bestExplore = ev;
                }
                if (!double.IsNegativeInfinity(bestExplore))
                {
                    double explorePlaceholder = summary.ExplorePlaceholderAdded > 0.0
                        ? (summary.ExplorePlaceholderAdded / Math.Max(1, summary.UnboundExploreCount))
                        : FT(valueProfile).ExploreFlatMechanismValue;
                    total += (bestExplore - explorePlaceholder);
                }
            }

            // 3. 未定落点自由放置影响力（返回相对第一层静态底价的净空间增量，杜绝与 influence.place 重复计价；若上方 UnboundCityMove 已计入则不重复累加）
            int purePlaceCount = Math.Max(0, summary.SelfDelta.PlaceInfluenceCount - summary.UnboundExploreCount);
            if (summary.UnboundCityMoveCount <= 0 && purePlaceCount > 0)
            {
                total += EvaluateBestUnboundSlotPlacements(view, playerId, purePlaceCount, remainingHarvestRounds, valueProfile, round, regionSnapshots);
            }

            // 4. 未定目标替换 / 移除对手影响力（返回相对第一层静态底价的净空间增量；对手持约时同步计入岩蹄标记目标）
            if (summary.SelfDelta.ReplaceInfluenceCount > 0 && view.Map?.Influences != null)
            {
                double replaceRef = valueProfile.GetEffectValue("influence.replace", round);
                var repFacts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, playerId, FT(valueProfile));
                var repScores = new List<double>();
                foreach (var inf in view.Map.Influences)
                {
                    if (inf == null) continue;
                    bool isComp = EffectSpecValuationAnalyzer.IsCompanyInfluence(inf);
                    if (isComp)
                    {
                        if (repFacts.OpponentContractHolders.Count == 0) continue;
                    }
                    else if (inf.PlayerId <= 0 || inf.PlayerId == playerId)
                    {
                        continue;
                    }
                    double rv = EvaluateInfluenceReplaceValue(view, playerId, inf.InfluenceId ?? inf.SlotId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                    if (rv > 0.0) repScores.Add(rv);
                }
                repScores.Sort((a, b) => b.CompareTo(a));
                int takeRep = Math.Min(summary.SelfDelta.ReplaceInfluenceCount, repScores.Count);
                double multiRepDisc = FT(valueProfile).UnboundMultiInfluenceDiscount;
                for (int i = 0; i < takeRep; i++)
                {
                    double discount = i == 0 ? 1.0 : multiRepDisc;
                    total += Math.Max(-replaceRef, repScores[i] * discount - replaceRef);
                }
            }
            if (summary.SelfDelta.RemoveInfluenceCount > 0 && view.Map?.Influences != null)
            {
                double removeRef = valueProfile.GetEffectValue("influence.remove", round);
                bool canBenefitFromSelfRem = (valueProfile?.DynamicPricing?.RemoveOwnTriggerBonusPerUse ?? 0.0) > 0.0;
                var remFacts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, playerId, FT(valueProfile));
                var remScores = new List<double>();
                foreach (var inf in view.Map.Influences)
                {
                    if (inf == null) continue;
                    bool isComp = EffectSpecValuationAnalyzer.IsCompanyInfluence(inf);
                    if (isComp)
                    {
                        if (remFacts.OpponentContractHolders.Count == 0) continue;
                    }
                    else
                    {
                        if (inf.PlayerId <= 0) continue;
                        if (inf.PlayerId == playerId && !canBenefitFromSelfRem) continue;
                    }
                    double rv = EvaluateInfluenceRemovalValue(view, playerId, inf.InfluenceId ?? inf.SlotId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                    if (rv > 0.0) remScores.Add(rv);
                }
                remScores.Sort((a, b) => b.CompareTo(a));
                int takeRem = Math.Min(summary.SelfDelta.RemoveInfluenceCount, remScores.Count);
                double multiRemDisc = FT(valueProfile).UnboundMultiInfluenceDiscount;
                for (int i = 0; i < takeRem; i++)
                {
                    double discount = i == 0 ? 1.0 : multiRemDisc;
                    total += Math.Max(-removeRef, remScores[i] * discount - removeRef);
                }
            }

            // 5. 未定目标移动己方影响力（例如黑钢 L2 移动 2 枚影响力）：按盘面最优可迁移源与目标空槽估算净空间增量
            if (summary.SelfDelta.MoveInfluenceCount > 0)
            {
                total += EvaluateBestUnboundInfluenceMoves(view, playerId, summary.SelfDelta.MoveInfluenceCount, remainingHarvestRounds, valueProfile, round, regionSnapshots);
            }

            // 6. 未定目标移动岩蹄安保公司影响力（例如岩蹄 L1 移 2 枚 / L4 移 1 枚）：按盘面真实公司标记与合法空槽重算净空间增量
            if (summary.CompanyMoveInfluenceCount > 0)
            {
                total += EvaluateBestUnboundCompanyInfluenceMoves(view, playerId, summary.CompanyMoveInfluenceCount, remainingHarvestRounds, valueProfile, round, regionSnapshots);
            }

            return total;
        }

        private List<(string SlotId, double PlacementScore)> CollectOpenEntitySlotScores(
            GameStateView view,
            int playerId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots)
        {
            var entityBestScores = new List<(string SlotId, double PlacementScore)>();
            if (view?.Map == null || mapQuery?.Map == null) return entityBestScores;

            var occupied = new HashSet<string>(StringComparer.Ordinal);
            if (view.Map.Influences != null)
            {
                foreach (var inf in view.Map.Influences)
                {
                    if (inf != null && !string.IsNullOrEmpty(inf.SlotId))
                        occupied.Add(inf.SlotId);
                }
            }
            var otherCities = new HashSet<string>(StringComparer.Ordinal);
            if (view.Players != null)
            {
                foreach (var p in view.Players)
                {
                    if (p != null && p.PlayerId != playerId && !string.IsNullOrEmpty(p.CityLocationId))
                        otherCities.Add(p.CityLocationId);
                }
            }
            var resourceLocs = new HashSet<string>(StringComparer.Ordinal);
            if (view.Map.ResourceTokens != null)
            {
                foreach (var t in view.Map.ResourceTokens)
                {
                    if (t != null && !string.IsNullOrEmpty(t.LocationId))
                        resourceLocs.Add(t.LocationId);
                }
            }
            var roads = new HashSet<string>(view.Map.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);

            // 按地理实体（单地点/单航道）各自取最佳空槽，避免多子重复累加同一地点最高分
            if (mapQuery.Map.Locations != null)
            {
                foreach (var loc in mapQuery.Map.Locations)
                {
                    if (loc == null || !resourceLocs.Contains(loc.LocationId) || otherCities.Contains(loc.LocationId)) continue;
                    string freeSlot = null;
                    for (int idx = 0; idx < loc.InfluenceSlotCount; idx++)
                    {
                        string sid = InfluenceService.GetLocationSlotId(loc.LocationId, idx);
                        if (!occupied.Contains(sid)) { freeSlot = sid; break; }
                    }
                    if (!string.IsNullOrEmpty(freeSlot))
                    {
                        double raw = EvaluateSlotPlacementValue(view, playerId, freeSlot, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        entityBestScores.Add((freeSlot, raw));
                    }
                }
            }
            if (mapQuery.Map.Routes != null)
            {
                foreach (var route in mapQuery.Map.Routes)
                {
                    if (route == null || roads.Contains(route.RouteId)) continue;
                    string freeSlot = null;
                    for (int idx = 0; idx < route.InfluenceSlotCount; idx++)
                    {
                        string sid = InfluenceService.GetRouteSlotId(route.RouteId, idx);
                        if (!occupied.Contains(sid)) { freeSlot = sid; break; }
                    }
                    if (!string.IsNullOrEmpty(freeSlot))
                    {
                        double raw = EvaluateSlotPlacementValue(view, playerId, freeSlot, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        entityBestScores.Add((freeSlot, raw));
                    }
                }
            }

            entityBestScores.Sort((a, b) => b.PlacementScore.CompareTo(a.PlacementScore));
            return entityBestScores;
        }

        private double EvaluateBestUnboundSlotPlacements(
            GameStateView view,
            int playerId,
            int count,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots)
        {
            if (count <= 0 || view?.Map == null || mapQuery?.Map == null) return 0.0;
            var entityBestScores = CollectOpenEntitySlotScores(view, playerId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
            if (entityBestScores.Count == 0) return 0.0;

            double placeRef = valueProfile.GetEffectValue("influence.place", round);
            var ftPlace = FT(valueProfile);
            double sum = 0.0;
            int take = Math.Min(count, entityBestScores.Count);
            for (int i = 0; i < take; i++)
            {
                double discount = i == 0 ? 1.0 : (i == 1 ? ftPlace.UnboundPlace2ndDiscount : ftPlace.UnboundPlace3rdDiscount);
                double netSlot = Math.Max(0.0, entityBestScores[i].PlacementScore) * discount;
                sum += Math.Max(-placeRef, netSlot - placeRef);
            }
            return sum;
        }

        private double EvaluateBestUnboundInfluenceMoves(
            GameStateView view,
            int playerId,
            int count,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots)
        {
            if (count <= 0 || view?.Map == null || mapQuery?.Map == null) return 0.0;

            double moveRef = valueProfile.GetEffectValue("influence.move", round);
            var ownInfs = view.Map.Influences?
                .Where(i => i != null && i.PlayerId == playerId && i.OwnerSubject?.SubjectType != "company")
                .ToList() ?? new List<InfluencePlacementView>();
            if (ownInfs.Count == 0)
            {
                // 盘面尚无己方影响力时移动能力无法落地，抵消第一层静态底价避免虚高
                return -count * moveRef;
            }

            var openSlots = CollectOpenEntitySlotScores(view, playerId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
            int maxDest = Math.Min(openSlots.Count, 24);
            var usedInf = new HashSet<int>();
            var usedDest = new HashSet<int>();
            double sum = 0.0;
            int matched = 0;

            int steps = Math.Min(count, Math.Min(ownInfs.Count, maxDest));
            for (int s = 0; s < steps; s++)
            {
                int bestInfIdx = -1;
                int bestDestIdx = -1;
                double bestVal = 0.0;
                for (int ii = 0; ii < ownInfs.Count; ii++)
                {
                    if (usedInf.Contains(ii)) continue;
                    string infRef = !string.IsNullOrEmpty(ownInfs[ii].InfluenceId) ? ownInfs[ii].InfluenceId : ownInfs[ii].SlotId;
                    if (string.IsNullOrEmpty(infRef)) continue;
                    for (int di = 0; di < maxDest; di++)
                    {
                        if (usedDest.Contains(di)) continue;
                        string destSlot = openSlots[di].SlotId;
                        if (string.Equals(destSlot, ownInfs[ii].SlotId, StringComparison.Ordinal)) continue;
                        double mv = EvaluateInfluenceMoveValue(view, playerId, infRef, destSlot, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                        if (mv > bestVal)
                        {
                            bestVal = mv;
                            bestInfIdx = ii;
                            bestDestIdx = di;
                        }
                    }
                }
                if (bestInfIdx < 0) break;
                usedInf.Add(bestInfIdx);
                usedDest.Add(bestDestIdx);
                double discount = matched == 0 ? 1.0 : FT(valueProfile).UnboundMultiInfluenceDiscount;
                sum += Math.Max(-moveRef, bestVal * discount - moveRef);
                matched++;
            }

            if (matched < count)
            {
                sum -= (count - matched) * moveRef;
            }
            return sum;
        }

        private double EvaluateBestUnboundCompanyInfluenceMoves(
            GameStateView view,
            int playerId,
            int count,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round,
            Dictionary<string, RegionControlObservation> regionSnapshots)
        {
            if (count <= 0 || view?.Map == null || mapQuery?.Map == null) return 0.0;

            var ftMove = FT(valueProfile);
            var facts = EffectSpecValuationAnalyzer.InspectCompanyInfluenceBoard(view, playerId, ftMove);
            double moveRef = valueProfile.GetEffectValue("influence.move", round);
            double sharedRatio = ftMove.SharedCompanyInfluencePlaceRatio;
            double moveScale = (facts.SelfHasContract || facts.OpponentContractHolders.Count > 0)
                ? ftMove.CompanyMoveActiveScale
                : (facts.RemainingContractsInPool > 0
                    ? (ftMove.CompanyMoveProspectBase + ftMove.CompanyMoveProspectSlope * facts.SelfContractProspectWeight)
                    : ftMove.CompanyMoveNoContractScale);
            double staticPlaceholderPerMove = moveRef * sharedRatio * moveScale;

            var companyInfs = view.Map.Influences?
                .Where(EffectSpecValuationAnalyzer.IsCompanyInfluence)
                .ToList() ?? new List<InfluencePlacementView>();
            if (companyInfs.Count == 0)
            {
                return -count * staticPlaceholderPerMove;
            }

            var occupied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var inf in view.Map.Influences)
            {
                if (inf != null && !string.IsNullOrEmpty(inf.SlotId))
                    occupied.Add(inf.SlotId);
            }
            var dockedCities = new HashSet<string>(StringComparer.Ordinal);
            if (view.Players != null)
            {
                foreach (var p in view.Players)
                {
                    if (p != null && !string.IsNullOrEmpty(p.CityLocationId))
                        dockedCities.Add(p.CityLocationId);
                }
            }
            var resourceLocs = new HashSet<string>(StringComparer.Ordinal);
            if (view.Map.ResourceTokens != null)
            {
                foreach (var t in view.Map.ResourceTokens)
                {
                    if (t != null && !string.IsNullOrEmpty(t.LocationId))
                        resourceLocs.Add(t.LocationId);
                }
            }
            var roads = new HashSet<string>(view.Map.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);

            var destSlots = new List<string>();
            if (mapQuery.Map.Locations != null)
            {
                foreach (var loc in mapQuery.Map.Locations)
                {
                    if (loc == null || !resourceLocs.Contains(loc.LocationId) || dockedCities.Contains(loc.LocationId)) continue;
                    for (int idx = 0; idx < loc.InfluenceSlotCount; idx++)
                    {
                        string sid = InfluenceService.GetLocationSlotId(loc.LocationId, idx);
                        if (!occupied.Contains(sid)) { destSlots.Add(sid); break; }
                    }
                }
            }
            if (facts.ContractHolders.Count > 0 && mapQuery.Map.Routes != null)
            {
                // 同区域内的不同航道空槽对公司标记仅提供相同的 2:1 区控价值，每区最多保留 count 个代表空槽即可等价
                var routeSlotsPerRegion = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var route in mapQuery.Map.Routes)
                {
                    if (route == null || roads.Contains(route.RouteId)) continue;
                    var routeRegion = ResolveRegionForRoute(route.RouteId);
                    string regKey = routeRegion?.RegionId ?? string.Empty;
                    if (routeSlotsPerRegion.TryGetValue(regKey, out int existingCnt) && existingCnt >= count)
                        continue;
                    for (int idx = 0; idx < route.InfluenceSlotCount; idx++)
                    {
                        string sid = InfluenceService.GetRouteSlotId(route.RouteId, idx);
                        if (!occupied.Contains(sid))
                        {
                            destSlots.Add(sid);
                            routeSlotsPerRegion[regKey] = existingCnt + 1;
                            break;
                        }
                    }
                }
            }

            if (destSlots.Count == 0)
                return -count * staticPlaceholderPerMove;

            var usedInf = new HashSet<int>();
            var usedDest = new HashSet<int>();
            double sum = 0.0;
            int matched = 0;
            int steps = Math.Min(count, Math.Min(companyInfs.Count, destSlots.Count));
            for (int s = 0; s < steps; s++)
            {
                int bestInfIdx = -1;
                int bestDestIdx = -1;
                double bestVal = 0.0;
                for (int ii = 0; ii < companyInfs.Count; ii++)
                {
                    if (usedInf.Contains(ii)) continue;
                    for (int di = 0; di < destSlots.Count; di++)
                    {
                        if (usedDest.Contains(di)) continue;
                        string destSlot = destSlots[di];
                        if (string.Equals(destSlot, companyInfs[ii].SlotId, StringComparison.Ordinal)) continue;
                        double mv = EvaluateCompanyInfluenceMoveValue(view, playerId, companyInfs[ii], destSlot, remainingHarvestRounds, valueProfile, round, regionSnapshots, facts);
                        if (mv > bestVal)
                        {
                            bestVal = mv;
                            bestInfIdx = ii;
                            bestDestIdx = di;
                        }
                    }
                }
                if (bestInfIdx < 0) break;
                usedInf.Add(bestInfIdx);
                usedDest.Add(bestDestIdx);
                double discount = matched == 0 ? 1.0 : FT(valueProfile).UnboundMultiInfluenceDiscount;
                double defaultMoveScale = (facts.SelfHasContract || facts.OpponentContractHolders.Count > 0)
                    ? 0.65
                    : (facts.RemainingContractsInPool > 0
                        ? Math.Max(0.05, 0.20 + 0.45 * facts.SelfContractProspectWeight)
                        : 0.05);
                double spatialMoveMult = Math.Max(0.10, Math.Min(3.0, moveScale / defaultMoveScale));
                sum += Math.Max(-staticPlaceholderPerMove, bestVal * spatialMoveMult * discount - staticPlaceholderPerMove);
                matched++;
            }

            if (matched < count)
            {
                sum -= (count - matched) * staticPlaceholderPerMove;
            }
            return sum;
        }
    }
}
