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
        private static readonly TacticalFormulaParams DefaultFormula = new TacticalFormulaParams();
        private readonly object exploreBfsCacheLock = new object();
        private string cachedExploreBfsKey = string.Empty;
        private ExploreRedPathBfsSnapshot cachedExploreBfsSnapshot;

        private sealed class ExploreRedPathBfsSnapshot
        {
            public HashSet<string> OtherCities;
            public HashSet<string> ActiveOwnCubes;
            public int BaseDistToRed;
            public Dictionary<string, int> HopFromCity;
            public Dictionary<string, int> ReverseDistToRed;
        }

        private static TacticalFormulaParams FT(ValueProfileService vp) => vp?.Profile?.FormulaTuning ?? DefaultFormula;

        public SpatialValuationService(IMapQueryService mapQuery)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            redZoneDistances = ComputeRedZoneDistances(this.mapQuery);
            allPairsDistances = ComputeAllPairsDistances(this.mapQuery);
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
                        return EvaluateCityDestinationValue(view, observation.SeatPlayerId, locId, remainingHarvestRounds, valueProfile, round);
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
                        double harvest = EvaluateLocationHarvestValue(view, locId, remainingHarvestRounds, valueProfile, round) * ftLoc.LocationTargetHarvestScale;
                        var reg = ResolveRegionForLocation(locId);
                        double regBonus = reg != null
                            ? EvaluateShallowRegionControlDelta(view, reg, observation.SeatPlayerId, selfDelta: +1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots) * ftLoc.LocationTargetRegionScale
                            : 0.0;
                        return harvest + regBonus;
                    }

                    if (candidate.RequestKind == "effect.route.choose")
                    {
                        string routeId = !string.IsNullOrEmpty(candidate.TargetId) ? candidate.TargetId : candidate.EffectSummary?.TargetRouteId;
                        return EvaluateRouteControlValue(view, observation.SeatPlayerId, routeId, remainingHarvestRounds, valueProfile);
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
                        if (infOp == "place" || infOp == "move")
                            return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, targetRef, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                    }

                    if (!string.IsNullOrEmpty(candidate.EffectSummary?.TargetSlotId))
                    {
                        return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, candidate.EffectSummary.TargetSlotId, remainingHarvestRounds, valueProfile, round, regionSnapshots);
                    }
                    if (!string.IsNullOrEmpty(candidate.EffectSummary?.TargetLocationId))
                    {
                        return EvaluateLocationHarvestValue(view, candidate.EffectSummary.TargetLocationId, remainingHarvestRounds, valueProfile, round) * FT(valueProfile).LocationFallbackHarvestScale;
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
                         candidate.EffectSummary.SelfDelta.MoveInfluenceCount > 0))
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
            if (region != null)
            {
                score += EvaluateShallowRegionControlDelta(view, region, playerId, selfDelta: +1, oppPlayerId: -1, oppDelta: 0, valueProfile, round, regionSnapshots);
            }
            return score;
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
                    int ownCubesHere = view.Map?.Influences?.Count(i => i != null && i.PlayerId == playerId && i.LocationId == locationId) ?? 0;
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
                        score += EvaluateLocationHarvestValue(view, locationId, remainingHarvestRounds, valueProfile, round);
                    }
                }
            }
            else if (slotId.StartsWith("route:", StringComparison.Ordinal))
            {
                string[] parts = slotId.Split(':');
                if (parts.Length >= 2)
                {
                    string routeId = parts[1];
                    score += EvaluateRouteControlValue(view, playerId, routeId, remainingHarvestRounds, valueProfile);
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
                int cubesThere = view.Map?.Influences?.Count(i => i != null && i.PlayerId == playerId && i.LocationId == existing.LocationId) ?? 0;
                double fullHarvest = EvaluateLocationHarvestValue(view, existing.LocationId, remainingHarvestRounds, valueProfile, round);
                return cubesThere > 1 ? fullHarvest * FT(valueProfile).DuplicateCubeHarvestRetention : fullHarvest;
            }
            if (!string.IsNullOrEmpty(existing.RouteId))
                return EvaluateRouteControlValue(view, playerId, existing.RouteId, remainingHarvestRounds, valueProfile);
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
                val += EvaluateRouteControlValue(view, selfPlayerId, targetInf.RouteId, remainingHarvestRounds, valueProfile) * ft.RemoveOppRouteScale;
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
            string key = $"{view?.GameId ?? string.Empty}|{view?.StateRevision ?? -1}|{playerId}|{myCity}|{view?.Map?.Influences?.Count ?? 0}";
            if (!string.IsNullOrEmpty(view?.GameId))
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
            int round)
        {
            if (string.IsNullOrEmpty(locationId) || remainingHarvestRounds <= 0) return 0.0;
            var ft = FT(valueProfile);
            double resourceVal = EvaluateLocationResourceValue(view, locationId, valueProfile, round);
            bool isRed = redZoneDistances.TryGetValue(locationId, out int d) && d == 0;
            double zoneMult = isRed ? ft.RedZoneLocationHarvestMult : ft.OuterZoneLocationHarvestMult;
            double harvestFactor = Math.Min(ft.HarvestHorizonCap, ft.HarvestBaseOffset + remainingHarvestRounds * ft.HarvestPerRoundSlope);
            return resourceVal * zoneMult * ft.HarvestSlotScale * harvestFactor * valueProfile.Profile.HarvestSpatialScale;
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
            return after - before;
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

            // 规则：驶入 destinationId 会清除该地块上所有现存影响力（含己方与对手）
            int ownOnDest = 0;
            var oppOnDest = new Dictionary<int, int>();
            if (view.Map?.Influences != null && !string.IsNullOrEmpty(destinationId))
            {
                foreach (var inf in view.Map.Influences)
                {
                    if (inf == null || inf.LocationId != destinationId || inf.PlayerId <= 0) continue;
                    if (inf.PlayerId == selfPlayerId) ownOnDest++;
                    else oppOnDest[inf.PlayerId] = oppOnDest.TryGetValue(inf.PlayerId, out int c) ? c + 1 : 1;
                }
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
                double after = EvaluateRegionControlExpectedValue(counts, selfPlayerId, effScore, round, valueProfile, winsTie, selfTieScoreDelta);
                totalDelta += after - before;
            }
            return totalDelta;
        }

        private double EvaluateRouteControlValue(GameStateView view, int playerId, string routeId, int remainingHarvestRounds, ValueProfileService valueProfile = null)
        {
            if (string.IsNullOrEmpty(routeId) || remainingHarvestRounds <= 0) return 0.0;
            var ft = FT(valueProfile);
            try
            {
                var route = mapQuery.GetRoute(routeId);
                double traffic = ft.RouteBaseTrafficWeight;
                if (view.Players != null)
                {
                    foreach (var p in view.Players)
                    {
                        if (string.IsNullOrEmpty(p.CityLocationId)) continue;
                        if (p.CityLocationId == route.FromLocationId || p.CityLocationId == route.ToLocationId ||
                            (route.CoveredLocationIds != null && route.CoveredLocationIds.Contains(p.CityLocationId)))
                        {
                            // 己方城市旁（省路费）或对手城市旁（收过路费）
                            traffic += p.PlayerId == playerId ? ft.RouteOwnCityTrafficWeight : ft.RouteOppCityTrafficWeight;
                        }
                    }
                }
                return traffic * Math.Min(ft.RouteHorizonCap, ft.RouteHorizonOffset + remainingHarvestRounds * ft.RouteHorizonSlope);
            }
            catch (ArgumentException)
            {
                return 0.0;
            }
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
                int totalCubesOnDest = 0;
                var oppPlayersOnDest = new HashSet<int>();
                if (view.Map?.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf == null || inf.LocationId != destinationId) continue;
                        totalCubesOnDest++;
                        if (inf.PlayerId == playerId) ownCubesOnDest++;
                        else if (inf.PlayerId > 0) oppPlayersOnDest.Add(inf.PlayerId);
                    }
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
                    double oppCountFactor = Math.Min(2.3, oppPlayersOnDest.Count == 1 ? 1.0 : 1.0 + ft.StrongholdOppExtraSlope * (oppPlayersOnDest.Count - 1));
                    strongholdAndDenialNet += destActualRes * effHorizon * denialWeight * oppCountFactor;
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
            // 1) R1-R3 向红区（IsRedZone）缩短 BFS 步数的定位势能
            // 2) R4-R6 开放后驶入红区（或继续在未翻开红区开矿）的进红区势能，均由离线训练校准（已驻扎高价值矿点时不鼓励弃矿漫游）
            double redZoneBonus = 0.0;
            double approachWeight = valueProfile.Profile.RedZoneApproachPotential;
            if (round <= 3 && Math.Abs(approachWeight) > 1e-6 &&
                redZoneDistances.TryGetValue(curLocId, out int curDist) &&
                redZoneDistances.TryGetValue(destinationId, out int destDist) &&
                curDist > destDist)
            {
                double roundRamp = round == 1 ? ft.RedApproachRampR1 : round == 2 ? ft.RedApproachRampR2 : ft.RedApproachRampR3;
                redZoneBonus += (curDist - destDist) * approachWeight * roundRamp;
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
                    ? Math.Min(1.45, Math.Max(0.80, ft.UnrevealedYellowExpectedUnits * 0.60))
                    : Math.Min(1.35, Math.Max(0.75, ft.UnrevealedGreenExpectedUnits * 0.65));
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
            double redScale = Math.Min(1.15, Math.Max(0.75, ft.UnrevealedRedExpectedUnits * 0.45));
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
                    total += (bestPairVal - summary.UnboundCityMoveCount * cityMoveStaticRef);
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

                    total += (bestMoveSpatial - cityMoveStaticRef);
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
                    total += (bestExplore - 10.0);
                }
            }

            // 3. 未定落点自由放置影响力（返回相对第一层静态底价的净空间增量，杜绝与 influence.place 重复计价；若上方 UnboundCityMove 已计入则不重复累加）
            int purePlaceCount = Math.Max(0, summary.SelfDelta.PlaceInfluenceCount - summary.UnboundExploreCount);
            if (summary.UnboundCityMoveCount <= 0 && purePlaceCount > 0)
            {
                total += EvaluateBestUnboundSlotPlacements(view, playerId, purePlaceCount, remainingHarvestRounds, valueProfile, round, regionSnapshots);
            }

            // 4. 未定目标替换 / 移除对手影响力（返回相对第一层静态底价的净空间增量）
            if (summary.SelfDelta.ReplaceInfluenceCount > 0 && view.Map?.Influences != null)
            {
                double replaceRef = valueProfile.GetEffectValue("influence.replace", round);
                var repScores = new List<double>();
                foreach (var inf in view.Map.Influences)
                {
                    if (inf == null || inf.PlayerId <= 0 || inf.PlayerId == playerId || inf.OwnerSubject?.SubjectType == "company") continue;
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
                var remScores = new List<double>();
                foreach (var inf in view.Map.Influences)
                {
                    if (inf == null || inf.PlayerId <= 0 || inf.OwnerSubject?.SubjectType == "company") continue;
                    if (inf.PlayerId == playerId && !canBenefitFromSelfRem) continue;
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
    }
}
