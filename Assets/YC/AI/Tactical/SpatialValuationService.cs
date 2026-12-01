using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Valuation;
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

        public SpatialValuationService(IMapQueryService mapQuery)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
        }

        public double EvaluateCandidateSpatialDelta(
            BotObservation observation,
            BotCandidate candidate,
            ValueProfileService valueProfile)
        {
            if (observation?.View == null || candidate == null || valueProfile == null) return 0.0;
            var view = observation.View;
            int round = Math.Max(1, observation.Round);
            int remainingHarvestRounds = Math.Max(1, 9 - round);

            switch (candidate.Category)
            {
                case "deploy_influence":
                    return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, candidate.TargetId, remainingHarvestRounds, valueProfile, round);

                case "dispatch_influence":
                    double toVal = EvaluateSlotPlacementValue(view, observation.SeatPlayerId, candidate.TargetId, remainingHarvestRounds, valueProfile, round);
                    double fromVal = EvaluateSlotRemovalPenalty(view, observation.SeatPlayerId, candidate.SourceId, remainingHarvestRounds, valueProfile, round);
                    return toVal - fromVal * 0.6;

                case "explore_location":
                case "explore.route_select":
                    return EvaluateLocationValue(view, observation.SeatPlayerId, candidate.TargetId, remainingHarvestRounds, valueProfile, round) + 4.0;

                case "move_city":
                    return EvaluateCityDestinationValue(view, observation.SeatPlayerId, candidate.TargetId, remainingHarvestRounds, valueProfile, round);

                case "collect.route_select":
                    return EvaluateLocationResourceValue(view, candidate.TargetId, valueProfile, round) * 0.2;

                default:
                    if (!string.IsNullOrEmpty(candidate.EffectSummary?.TargetSlotId))
                    {
                        if (candidate.RequestKind == "effect.influence.remove.target")
                        {
                            return EvaluateOpponentSlotRemovalValue(view, observation.SeatPlayerId, candidate.EffectSummary.TargetSlotId);
                        }
                        if (candidate.RequestKind == "effect.influence.place.target" || candidate.RequestKind == "effect.influence.move.target")
                        {
                            return EvaluateSlotPlacementValue(view, observation.SeatPlayerId, candidate.EffectSummary.TargetSlotId, remainingHarvestRounds, valueProfile, round);
                        }
                    }
                    if (!string.IsNullOrEmpty(candidate.EffectSummary?.TargetLocationId))
                    {
                        return EvaluateLocationValue(view, observation.SeatPlayerId, candidate.EffectSummary.TargetLocationId, remainingHarvestRounds, valueProfile, round) * 0.5;
                    }
                    return 0.0;
            }
        }

        private double EvaluateSlotPlacementValue(
            GameStateView view,
            int playerId,
            string slotId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round)
        {
            if (string.IsNullOrEmpty(slotId)) return 0.0;
            double score = 0.0;

            if (slotId.StartsWith("location:", StringComparison.Ordinal))
            {
                string[] parts = slotId.Split(':');
                if (parts.Length >= 2)
                {
                    string locationId = parts[1];
                    score += EvaluateLocationValue(view, playerId, locationId, remainingHarvestRounds, valueProfile, round);

                    // 若自己城脚下已有自己都市且无免费全采需求，避免浪费影响力在脚下或重复点
                    var self = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
                    if (self != null && self.CityLocationId == locationId)
                    {
                        score -= 4.0;
                    }
                    bool alreadyHasOwnHere = view.Map?.Influences?.Any(i => i.PlayerId == playerId && i.LocationId == locationId) == true;
                    if (alreadyHasOwnHere)
                    {
                        score -= 2.5;
                    }
                }
            }
            else if (slotId.StartsWith("route:", StringComparison.Ordinal))
            {
                string[] parts = slotId.Split(':');
                if (parts.Length >= 2)
                {
                    string routeId = parts[1];
                    score += EvaluateRouteControlValue(view, playerId, routeId, remainingHarvestRounds);
                }
            }

            return score;
        }

        private double EvaluateSlotRemovalPenalty(
            GameStateView view,
            int playerId,
            string influenceId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round)
        {
            var existing = view.Map?.Influences?.FirstOrDefault(i => i.InfluenceId == influenceId);
            if (existing == null) return 0.0;
            if (!string.IsNullOrEmpty(existing.LocationId))
                return EvaluateLocationValue(view, playerId, existing.LocationId, remainingHarvestRounds, valueProfile, round) * 0.7;
            if (!string.IsNullOrEmpty(existing.RouteId))
                return EvaluateRouteControlValue(view, playerId, existing.RouteId, remainingHarvestRounds) * 0.7;
            return 0.0;
        }

        private double EvaluateOpponentSlotRemovalValue(GameStateView view, int selfPlayerId, string slotOrInfluenceId)
        {
            var targetInf = view.Map?.Influences?.FirstOrDefault(i => i.InfluenceId == slotOrInfluenceId || i.SlotId == slotOrInfluenceId);
            if (targetInf == null || targetInf.PlayerId == selfPlayerId) return 0.0;

            if (!string.IsNullOrEmpty(targetInf.LocationId))
            {
                try
                {
                    var region = mapQuery.GetRegionForLocation(targetInf.LocationId);
                    return EvaluateRegionCompetitiveness(view, selfPlayerId, region) * 1.2 + 2.0;
                }
                catch (ArgumentException) { }
            }
            return 2.0;
        }

        private double EvaluateLocationValue(
            GameStateView view,
            int playerId,
            string locationId,
            int remainingHarvestRounds,
            ValueProfileService valueProfile,
            int round)
        {
            if (string.IsNullOrEmpty(locationId)) return 0.0;
            double resourceVal = EvaluateLocationResourceValue(view, locationId, valueProfile, round);
            double harvestFactor = Math.Min(3.5, 0.5 + remainingHarvestRounds * 0.35);

            double regionBonus = 0.0;
            try
            {
                var region = mapQuery.GetRegionForLocation(locationId);
                regionBonus = EvaluateRegionCompetitiveness(view, playerId, region);
            }
            catch (ArgumentException) { }

            return resourceVal * 0.35 * harvestFactor + regionBonus;
        }

        private double EvaluateLocationResourceValue(
            GameStateView view,
            string locationId,
            ValueProfileService valueProfile,
            int round)
        {
            if (view.Map?.ResourceTokens == null) return 0.0;
            double total = 0.0;
            foreach (var token in view.Map.ResourceTokens.Where(t => t.LocationId == locationId))
            {
                total += token.Amount * valueProfile.GetEffectiveUnitPrice(ValueProfile.ToAssetKind(token.ResourceType), round);
            }
            return total;
        }

        private double EvaluateRegionCompetitiveness(GameStateView view, int playerId, MapRegionDefinition region)
        {
            if (region == null || view.Map?.Influences == null) return 0.0;
            var locSet = new HashSet<string>(region.LocationIds ?? new List<string>(), StringComparer.Ordinal);
            var counts = new Dictionary<int, int>();
            foreach (var inf in view.Map.Influences)
            {
                if (!string.IsNullOrEmpty(inf.LocationId) && locSet.Contains(inf.LocationId))
                {
                    counts[inf.PlayerId] = counts.TryGetValue(inf.PlayerId, out int c) ? c + 1 : 1;
                }
            }

            int selfCount = counts.TryGetValue(playerId, out int sc) ? sc : 0;
            int bestOther = 0;
            foreach (var kv in counts)
            {
                if (kv.Key != playerId && kv.Value > bestOther) bestOther = kv.Value;
            }

            int gap = Math.Abs(selfCount - bestOther);
            double regionWeight = Math.Max(1, region.ScoreValue) * 1.5;
            // 争夺差值在 0..2 之间边际价值最高；大幅领先或大幅落后价值递减
            if (gap == 0) return regionWeight * 0.9;
            if (gap == 1) return regionWeight * 0.7;
            if (gap == 2) return regionWeight * 0.35;
            return regionWeight * 0.1;
        }

        private double EvaluateRouteControlValue(GameStateView view, int playerId, string routeId, int remainingHarvestRounds)
        {
            if (string.IsNullOrEmpty(routeId)) return 0.0;
            try
            {
                var route = mapQuery.GetRoute(routeId);
                double traffic = 1.0;
                if (view.Players != null)
                {
                    foreach (var p in view.Players)
                    {
                        if (string.IsNullOrEmpty(p.CityLocationId)) continue;
                        if (p.CityLocationId == route.FromLocationId || p.CityLocationId == route.ToLocationId ||
                            (route.CoveredLocationIds != null && route.CoveredLocationIds.Contains(p.CityLocationId)))
                        {
                            // 己方城市旁（省路费）或对手城市旁（收过路费）
                            traffic += p.PlayerId == playerId ? 2.5 : 2.0;
                        }
                    }
                }
                return traffic * Math.Min(3.0, 0.4 + remainingHarvestRounds * 0.3);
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
            if (string.IsNullOrEmpty(destinationId)) return 0.0;
            double value = EvaluateLocationResourceValue(view, destinationId, valueProfile, round) * 0.5;
            try
            {
                var adjacent = mapQuery.GetAdjacentLocations(destinationId);
                double adjRes = 0.0;
                foreach (var loc in adjacent)
                {
                    adjRes += EvaluateLocationResourceValue(view, loc.LocationId, valueProfile, round);
                }
                value += adjRes * 0.15 * Math.Min(3.0, remainingHarvestRounds * 0.4);
            }
            catch (ArgumentException) { }
            return value;
        }
    }
}
