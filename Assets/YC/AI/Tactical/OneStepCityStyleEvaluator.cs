using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.CityStyles;
using YC.Domain.Facilities;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Tactical
{
    public sealed class StyleMatchEvaluationResult
    {
        public bool ImmediateDeclarationReady;
        public string MatchedStyleId = string.Empty;
        public int MatchedStyleScore;
        public int BestGapReduction;
        public double BonusScore;
    }

    /// <summary>
    /// 纯只读一步可达样式匹配：
    /// 建造选牌与落位时，不克隆完整 GameState、不修改任何规则状态，
    /// 直接复用只读 CityStylePatternMatcher 识别“本次落子立即满足宣告”或“缺口收窄”的局部增量。
    /// </summary>
    public sealed class OneStepCityStyleEvaluator
    {
        private readonly CityStylePatternMatcher matcher = new CityStylePatternMatcher();

        public StyleMatchEvaluationResult EvaluatePlacement(
            GameStateView view,
            int playerId,
            string facilityDefinitionId,
            int slotIndex,
            string preferredStyleId = "")
        {
            var result = new StyleMatchEvaluationResult();
            if (view == null || string.IsNullOrEmpty(facilityDefinitionId) ||
                slotIndex < 0 || slotIndex >= BuildFacilityService.CityBoardSlotCount)
            {
                return result;
            }

            if (!FacilityCardDatabase.TryGet(facilityDefinitionId, out var addedDef) || addedDef == null)
            {
                return result;
            }

            var self = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            if (self == null) return result;

            var supplyStyleIds = CollectPublicStyleIds(view);
            if (supplyStyleIds.Count == 0) return result;

            // 构造仅含当前玩家己建非宣告设施的微型只读状态，严禁克隆完整 GameState
            var usedSlots = new HashSet<int>(self.CityStyleUsedSlotIndexes ?? new List<int>());
            var beforeState = BuildLightweightProbeState(view, playerId, usedSlots, null, -1);
            var afterState = BuildLightweightProbeState(view, playerId, usedSlots, facilityDefinitionId, slotIndex);

            int bestBeforeFit = 0;
            int bestAfterFit = 0;

            foreach (string styleId in supplyStyleIds)
            {
                if (!CityStyleDatabase.TryGet(styleId, out var styleDef) || styleDef == null) continue;

                // 1. 直接复用官方只读 CityStylePatternMatcher 判定是否“本次落子立即满足宣告”
                var beforeMatch = matcher.Match(beforeState, playerId, styleDef);
                var afterMatch = matcher.Match(afterState, playerId, styleDef);
                if (!beforeMatch.Succeeded && afterMatch.Succeeded)
                {
                    result.ImmediateDeclarationReady = true;
                    if (styleDef.Score >= result.MatchedStyleScore)
                    {
                        result.MatchedStyleScore = styleDef.Score;
                        result.MatchedStyleId = styleId;
                    }
                }

                // 2. 计算图案缺口收窄增量（包含首选样式倾斜）
                int beforeFit = ComputePatternFit(beforeState.Map.Facilities, playerId, styleDef, -1);
                int afterFit = ComputePatternFit(afterState.Map.Facilities, playerId, styleDef, slotIndex);
                bestBeforeFit = Math.Max(bestBeforeFit, beforeFit);
                bestAfterFit = Math.Max(bestAfterFit, afterFit);

                double styleWeight = !string.IsNullOrEmpty(preferredStyleId) &&
                                     (styleId == preferredStyleId || styleDef.CityStyleId == preferredStyleId)
                    ? 1.4
                    : 1.0;

                if (afterFit > beforeFit)
                {
                    // 回归简洁基准尺度（每步缺口收窄以 6.0 为基准按样式分温和倾斜），具体强度交由 ValueProfile.CityStyleGapScale 离线训练校准
                    double scoreTilt = 0.75 + Math.Min(1.25, styleDef.Score * 0.15);
                    result.BestGapReduction = Math.Max(result.BestGapReduction, afterFit - beforeFit);
                    result.BonusScore = Math.Max(result.BonusScore, (afterFit - beforeFit) * 6.0 * scoreTilt * styleWeight);
                }
            }

            if (result.ImmediateDeclarationReady)
            {
                // 立即达成可宣告：给予接近该样式真实分数一半的即时激励（不压过前期地图占点与高产采集引擎）
                result.BonusScore = Math.Max(result.BonusScore, result.MatchedStyleScore * 7.5 + 8.0);
            }

            return result;
        }

        public StyleMatchEvaluationResult EvaluateBestSlotForFacility(
            GameStateView view,
            int playerId,
            string facilityDefinitionId,
            string preferredStyleId = "")
        {
            var best = new StyleMatchEvaluationResult();
            if (view == null || string.IsNullOrEmpty(facilityDefinitionId)) return best;
            var occupied = new HashSet<int>();
            if (view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f.PlayerId == playerId && f.CityBoardSlotIndex >= 0)
                        occupied.Add(f.CityBoardSlotIndex);
                }
            }
            for (int slot = 0; slot < BuildFacilityService.CityBoardSlotCount; slot++)
            {
                if (occupied.Contains(slot)) continue;
                var eval = EvaluatePlacement(view, playerId, facilityDefinitionId, slot, preferredStyleId);
                if (eval.BonusScore > best.BonusScore) best = eval;
            }
            return best;
        }

        private static List<string> CollectPublicStyleIds(GameStateView view)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (view.Decks?.PublicCityStyleSupplyIds != null)
            {
                foreach (var id in view.Decks.PublicCityStyleSupplyIds)
                {
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
            }
            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var supplyZones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null && (z.Zone.TemplateId == "core.zone.city_style_supply" || z.Zone.LocalZoneId.Contains("city_style_supply")))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                foreach (var item in view.ItemZones.Items)
                {
                    if (item != null && supplyZones.Contains(item.ZoneId) && !string.IsNullOrEmpty(item.DefinitionId))
                    {
                        ids.Add(item.DefinitionId);
                    }
                }
            }
            return ids.ToList();
        }

        private static GameState BuildLightweightProbeState(
            GameStateView view,
            int playerId,
            HashSet<int> usedSlots,
            string extraFacilityDefId,
            int extraSlotIndex)
        {
            var probe = new GameState
            {
                GameId = view.GameId,
                MapId = view.MapId
            };
            var p = new PlayerState { PlayerId = playerId };
            foreach (int s in usedSlots)
            {
                p.DeclaredCityStyles.Add(new CityStyleDeclarationState
                {
                    CityStyleId = "probe",
                    UsedCityBoardSlotIndexes = new List<int> { s }
                });
            }
            probe.Players.Add(p);

            if (view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f.PlayerId != playerId || f.CityBoardSlotIndex < 0 || usedSlots.Contains(f.CityBoardSlotIndex))
                        continue;
                    probe.Map.Facilities.Add(new FacilityPlacement
                    {
                        PlayerId = playerId,
                        FacilityCardId = f.FacilityCardId,
                        CityBoardSlotIndex = f.CityBoardSlotIndex
                    });
                }
            }

            if (!string.IsNullOrEmpty(extraFacilityDefId) && extraSlotIndex >= 0)
            {
                probe.Map.Facilities.Add(new FacilityPlacement
                {
                    PlayerId = playerId,
                    FacilityCardId = extraFacilityDefId,
                    CityBoardSlotIndex = extraSlotIndex
                });
            }

            return probe;
        }

        private static int ComputePatternFit(
            IReadOnlyList<FacilityPlacement> facilities,
            int playerId,
            CityStyleDefinition styleDef,
            int requiredSlot)
        {
            var req = styleDef?.DeclarationRequirement;
            if (req == null) return 0;

            var eligible = new List<(int Slot, FacilityCardDefinition Card)>();
            foreach (var f in facilities)
            {
                if (f.PlayerId != playerId || f.CityBoardSlotIndex < 0) continue;
                if (!FacilityCardDatabase.TryGet(f.FacilityCardId, out var def) || def == null) continue;
                if (req.RequiredCityBoardSlotIndexes.Count > 0 && !req.RequiredCityBoardSlotIndexes.Contains(f.CityBoardSlotIndex)) continue;
                if (req.RequiredResourceTypes.Count > 0 && !req.RequiredResourceTypes.Any(r => def.ResourceCost.Get(r) > 0)) continue;
                eligible.Add((f.CityBoardSlotIndex, def));
            }

            if (eligible.Count == 0) return 0;
            if (req.RequiredPatternCells == null || req.RequiredPatternCells.Count == 0)
            {
                if (requiredSlot >= 0 && !eligible.Any(e => e.Slot == requiredSlot)) return 0;
                return req.RequireSameCityBoardRow && requiredSlot >= 0
                    ? eligible.Count(e => e.Slot / BuildFacilityService.CityBoardSlotCountPerRow == requiredSlot / BuildFacilityService.CityBoardSlotCountPerRow)
                    : eligible.Count;
            }

            int best = 0;
            int cols = BuildFacilityService.CityBoardSlotCountPerRow;
            int rows = BuildFacilityService.CityBoardSlotCount / cols;
            for (int rot = 0; rot < 4; rot++)
            {
                for (int r0 = 0; r0 < rows; r0++)
                {
                    for (int c0 = 0; c0 < cols; c0++)
                    {
                        int matched = 0;
                        bool includesAdded = requiredSlot < 0;
                        bool valid = true;
                        foreach (var cell in req.RequiredPatternCells)
                        {
                            int dr = cell.RowOffset, dc = cell.ColumnOffset;
                            for (int t = 0; t < rot; t++) { int prev = dr; dr = dc; dc = -prev; }
                            int r = r0 + dr, c = c0 + dc;
                            if (r < 0 || r >= rows || c < 0 || c >= cols) { valid = false; break; }
                            int targetSlot = r * cols + c;
                            var hit = eligible.FirstOrDefault(e => e.Slot == targetSlot && (cell.AllowedFacilityColors.Count == 0 ||
                                cell.AllowedFacilityColors.Any(col => string.Equals(col.Trim(), e.Card.Color.Trim(), StringComparison.OrdinalIgnoreCase))));
                            if (hit.Card != null)
                            {
                                matched++;
                                if (targetSlot == requiredSlot) includesAdded = true;
                            }
                        }
                        if (valid && includesAdded) best = Math.Max(best, matched);
                    }
                }
            }
            return best;
        }
    }
}
