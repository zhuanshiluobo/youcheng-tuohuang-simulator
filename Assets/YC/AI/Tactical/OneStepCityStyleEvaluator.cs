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

    public sealed class PatternPlacementMatch
    {
        public int Matched;
        public int Missing;
        public int RotationDegrees;
        public List<int> TargetSlots = new List<int>();
    }

    /// <summary>
    /// 纯只读一步可达样式匹配：
    /// 建造选牌与落位时，不克隆完整 GameState、不修改任何规则状态，
    /// 直接复用只读 CityStylePatternMatcher 识别“本次落子立即满足宣告”或“缺口收窄”的局部增量。
    /// </summary>
    public sealed class OneStepCityStyleEvaluator
    {
        private readonly CityStylePatternMatcher matcher = new CityStylePatternMatcher();
        private readonly GameContentDefinitions defaultDefinitions;
        private static readonly TacticalFormulaParams DefaultFormula = new TacticalFormulaParams();

        public OneStepCityStyleEvaluator(GameContentDefinitions publicDefinitions = null)
        {
            defaultDefinitions = publicDefinitions;
        }

        public static bool TryResolveFacilityDefinition(
            GameStateView view,
            string idOrInstanceId,
            out FacilityCardDefinition definition,
            GameContentDefinitions contentDefs = null)
        {
            definition = null;
            if (string.IsNullOrEmpty(idOrInstanceId)) return false;

            string resolvedId = idOrInstanceId;
            if (view?.ItemZones?.Items != null)
            {
                for (int i = 0; i < view.ItemZones.Items.Count; i++)
                {
                    var item = view.ItemZones.Items[i];
                    if (item != null && string.Equals(item.ItemId, idOrInstanceId, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(item.DefinitionId))
                            resolvedId = item.DefinitionId;
                        break;
                    }
                }
            }

            if (contentDefs?.Facilities != null)
            {
                for (int i = 0; i < contentDefs.Facilities.Count; i++)
                {
                    var f = contentDefs.Facilities[i];
                    if (f != null && string.Equals(f.FacilityId, resolvedId, StringComparison.Ordinal))
                    {
                        definition = f;
                        return true;
                    }
                }
            }

            return FacilityCardDatabase.IsInitialized &&
                   FacilityCardDatabase.TryGet(resolvedId, out definition) &&
                   definition != null;
        }

        public static bool TryResolveCityStyleDefinition(
            GameStateView view,
            string styleIdOrInstanceId,
            out CityStyleDefinition definition,
            GameContentDefinitions contentDefs = null)
        {
            definition = null;
            if (string.IsNullOrEmpty(styleIdOrInstanceId)) return false;

            string resolvedId = styleIdOrInstanceId;
            if (view?.ItemZones?.Items != null)
            {
                for (int i = 0; i < view.ItemZones.Items.Count; i++)
                {
                    var item = view.ItemZones.Items[i];
                    if (item != null && string.Equals(item.ItemId, styleIdOrInstanceId, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(item.DefinitionId))
                            resolvedId = item.DefinitionId;
                        break;
                    }
                }
            }

            if (contentDefs?.CityStyles != null)
            {
                for (int i = 0; i < contentDefs.CityStyles.Count; i++)
                {
                    var s = contentDefs.CityStyles[i];
                    if (s != null && string.Equals(s.CityStyleId, resolvedId, StringComparison.Ordinal))
                    {
                        definition = s;
                        return true;
                    }
                }
            }

            return CityStyleDatabase.IsInitialized &&
                   CityStyleDatabase.TryGet(resolvedId, out definition) &&
                   definition != null;
        }

        public StyleMatchEvaluationResult EvaluatePlacement(
            GameStateView view,
            int playerId,
            string facilityDefinitionId,
            int slotIndex,
            string preferredStyleId = "",
            GameContentDefinitions contentDefs = null,
            CityStyleBoardPlan boardPlan = null,
            TacticalFormulaParams formula = null)
        {
            var result = new StyleMatchEvaluationResult();
            var ft = formula ?? DefaultFormula;
            if (view == null || string.IsNullOrEmpty(facilityDefinitionId) ||
                slotIndex < 0 || slotIndex >= BuildFacilityService.CityBoardSlotCount)
            {
                return result;
            }

            var effectiveDefs = contentDefs ?? defaultDefinitions;
            if (!TryResolveFacilityDefinition(view, facilityDefinitionId, out var addedDef, effectiveDefs) || addedDef == null)
            {
                return result;
            }

            var self = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            if (self == null) return result;

            var supplyStyleIds = CollectPublicStyleIds(view);
            if (supplyStyleIds.Count == 0) return result;

            // 构造仅含当前玩家己建未宣告顶层设施的微型只读状态，严禁克隆完整 GameState
            // 按实例 ID + 旋转态识别已宣告设施（兼容临时聚居点回盒后腾空槽复用、马丁叠放顶层新设施）
            var usedSlots = new HashSet<int>(self.CityStyleUsedSlotIndexes ?? new List<int>());
            var usedInstanceIds = CollectDeclaredFacilityInstanceIds(view, self, playerId);
            var beforeState = BuildLightweightProbeState(view, playerId, usedSlots, usedInstanceIds, null, -1, effectiveDefs);
            var afterState = BuildLightweightProbeState(view, playerId, usedSlots, usedInstanceIds, addedDef.FacilityId, slotIndex, effectiveDefs);

            int bestBeforeFit = 0;
            int bestAfterFit = 0;
            bool improvesPrimary = false;
            string primaryId = !string.IsNullOrEmpty(boardPlan?.PrimaryPlannedStyleId) ? boardPlan.PrimaryPlannedStyleId : preferredStyleId;

            foreach (string styleId in supplyStyleIds)
            {
                if (!TryResolveCityStyleDefinition(view, styleId, out var styleDef, effectiveDefs) || styleDef == null) continue;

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

                // 2. 计算图案缺口收窄增量（包含首选样式与多宣告样式如三军工倾斜）
                int beforeFit = ComputePatternFit(view, beforeState.Map.Facilities, playerId, styleDef, -1, effectiveDefs);
                int afterFit = ComputePatternFit(view, afterState.Map.Facilities, playerId, styleDef, slotIndex, effectiveDefs);
                bestBeforeFit = Math.Max(bestBeforeFit, beforeFit);
                bestAfterFit = Math.Max(bestAfterFit, afterFit);

                bool isPrimary = !string.IsNullOrEmpty(primaryId) &&
                                 (styleId == primaryId || styleDef.CityStyleId == primaryId);
                if (isPrimary && ((!beforeMatch.Succeeded && afterMatch.Succeeded) || afterFit > beforeFit))
                    improvesPrimary = true;

                double styleWeight = isPrimary ? ft.StylePrimaryDirectionMult : 1.0;
                if (boardPlan?.TargetDeclareCounts != null &&
                    boardPlan.TargetDeclareCounts.TryGetValue(styleDef.CityStyleId, out int targetDeclCnt) &&
                    targetDeclCnt > 1)
                {
                    int alreadyDeclared = self.DeclaredCityStyles?.Count(d => d != null && string.Equals(d.CityStyleId, styleDef.CityStyleId, StringComparison.Ordinal)) ?? 0;
                    if (alreadyDeclared < targetDeclCnt)
                        styleWeight = Math.Max(styleWeight, ft.StyleMultiDeclareMult);
                }

                if (afterFit > beforeFit)
                {
                    double scoreTilt = ft.StyleScoreTiltBase + Math.Min(1.25, styleDef.Score * ft.StyleScoreTiltSlope);
                    result.BestGapReduction = Math.Max(result.BestGapReduction, afterFit - beforeFit);
                    result.BonusScore = Math.Max(result.BonusScore, (afterFit - beforeFit) * ft.StyleGapBaseUnit * scoreTilt * styleWeight);
                }
            }

            if (result.ImmediateDeclarationReady)
            {
                double readyBoost = result.MatchedStyleScore * ft.StyleImmediateScoreMult + ft.StyleImmediateFlatBonus;
                if (boardPlan?.TargetDeclareCounts != null &&
                    !string.IsNullOrEmpty(result.MatchedStyleId) &&
                    boardPlan.TargetDeclareCounts.TryGetValue(result.MatchedStyleId, out int tgtCnt) &&
                    tgtCnt > 1)
                {
                    int alreadyDecl = self.DeclaredCityStyles?.Count(d => d != null && string.Equals(d.CityStyleId, result.MatchedStyleId, StringComparison.Ordinal)) ?? 0;
                    if (alreadyDecl < tgtCnt)
                        readyBoost *= ft.StyleMultiDeclareMult;
                }
                result.BonusScore = Math.Max(result.BonusScore, readyBoost);
            }

            if (boardPlan != null)
            {
                if (boardPlan.ReservedPrimarySlots != null && boardPlan.ReservedPrimarySlots.Contains(slotIndex))
                {
                    if (improvesPrimary)
                        result.BonusScore += ft.StyleReservedSlotImproveBonus;
                    else if (boardPlan.ProtectBoardFromSmallConsume)
                        result.BonusScore -= ft.StyleReservedSlotProtectPenalty;
                }

                if (boardPlan.AdjacencyReserveSlots != null && boardPlan.AdjacencyReserveSlots.Contains(slotIndex))
                {
                    bool hasAdjSynergy =
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.CopyAdjacentEntryEffect, StringComparison.Ordinal) ||
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.GainGoldPerCoreAdjacentFacility, StringComparison.Ordinal) ||
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.SetupCoreCommandTower, StringComparison.Ordinal) ||
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.BuildExtensionHub, StringComparison.Ordinal);
                    result.BonusScore += hasAdjSynergy ? 2.5 : -1.5;
                }
            }

            return result;
        }

        public StyleMatchEvaluationResult EvaluateBestSlotForFacility(
            GameStateView view,
            int playerId,
            string facilityDefinitionId,
            string preferredStyleId = "",
            GameContentDefinitions contentDefs = null,
            CityStyleBoardPlan boardPlan = null,
            TacticalFormulaParams formula = null)
        {
            var best = new StyleMatchEvaluationResult();
            if (view == null || string.IsNullOrEmpty(facilityDefinitionId)) return best;
            var effectiveDefs = contentDefs ?? defaultDefinitions;
            var occupied = new HashSet<int>();
            if (view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f.PlayerId == playerId && f.CityBoardSlotIndex >= 0)
                        occupied.Add(f.CityBoardSlotIndex);
                }
            }
            bool allOccupied = occupied.Count >= BuildFacilityService.CityBoardSlotCount;
            for (int slot = 0; slot < BuildFacilityService.CityBoardSlotCount; slot++)
            {
                if (!allOccupied && occupied.Contains(slot)) continue;
                var eval = EvaluatePlacement(view, playerId, facilityDefinitionId, slot, preferredStyleId, effectiveDefs, boardPlan, formula);
                if (eval.BonusScore > best.BonusScore) best = eval;
            }
            return best;
        }

        public static PatternPlacementMatch FindBestPatternPlacement(
            GameStateView view,
            int playerId,
            CityStyleDefinition styleDef,
            GameContentDefinitions contentDefs = null)
        {
            var best = new PatternPlacementMatch();
            var req = styleDef?.DeclarationRequirement;
            if (view == null || req == null) return best;

            var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            var usedSlots = new HashSet<int>(self?.CityStyleUsedSlotIndexes ?? new List<int>());
            var usedInstanceIds = CollectDeclaredFacilityInstanceIds(view, self, playerId);
            var undeclaredBySlot = new Dictionary<int, FacilityCardDefinition>();

            if (view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f == null || f.PlayerId != playerId || f.CityBoardSlotIndex < 0 || f.CityBoardSlotIndex >= BuildFacilityService.CityBoardSlotCount)
                        continue;
                    bool alreadyDeclared = !string.IsNullOrEmpty(f.ContentInstanceId)
                        ? usedInstanceIds.Contains(f.ContentInstanceId)
                        : usedSlots.Contains(f.CityBoardSlotIndex);
                    if (alreadyDeclared) continue;
                    if (TryResolveFacilityDefinition(view, f.FacilityCardId, out var def, contentDefs) && def != null)
                        undeclaredBySlot[f.CityBoardSlotIndex] = def;
                }
            }

            if (req.RequiredPatternCells == null || req.RequiredPatternCells.Count == 0)
            {
                int need = Math.Max(1, req.RequiredFacilityCount);
                int matched = 0;
                foreach (var kv in undeclaredBySlot)
                {
                    if (req.RequiredCityBoardSlotIndexes.Count > 0 && !req.RequiredCityBoardSlotIndexes.Contains(kv.Key)) continue;
                    if (req.RequiredResourceTypes.Count > 0 && !req.RequiredResourceTypes.Any(r => kv.Value.ResourceCost.Get(r) > 0)) continue;
                    best.TargetSlots.Add(kv.Key);
                    matched++;
                }
                best.Matched = Math.Min(need, matched);
                best.Missing = Math.Max(0, need - best.Matched);
                return best;
            }

            int cols = BuildFacilityService.CityBoardSlotCountPerRow;
            int rows = BuildFacilityService.CityBoardSlotCount / cols;
            int bestScore = int.MinValue;
            int totalCells = req.RequiredPatternCells.Count;

            for (int rot = 0; rot < 4; rot++)
            {
                for (int r0 = 0; r0 < rows; r0++)
                {
                    for (int c0 = 0; c0 < cols; c0++)
                    {
                        bool valid = true;
                        int matched = 0;
                        int conflictOccupied = 0;
                        var slots = new List<int>(totalCells);

                        foreach (var cell in req.RequiredPatternCells)
                        {
                            int dr = cell.RowOffset;
                            int dc = cell.ColumnOffset;
                            for (int t = 0; t < rot; t++)
                            {
                                int prev = dr;
                                dr = dc;
                                dc = -prev;
                            }
                            int r = r0 + dr;
                            int c = c0 + dc;
                            if (r < 0 || r >= rows || c < 0 || c >= cols)
                            {
                                valid = false;
                                break;
                            }
                            int slot = r * cols + c;
                            slots.Add(slot);
                            if (undeclaredBySlot.TryGetValue(slot, out var existing))
                            {
                                if (MatchesFacilityColors(existing, cell.AllowedFacilityColors))
                                    matched++;
                                else
                                    conflictOccupied++;
                            }
                        }

                        if (!valid) continue;
                        int rankScore = matched * 10 - conflictOccupied * 4;
                        if (rankScore > bestScore)
                        {
                            bestScore = rankScore;
                            best.Matched = matched;
                            best.Missing = Math.Max(0, totalCells - matched);
                            best.RotationDegrees = rot * 90;
                            best.TargetSlots = slots;
                        }
                    }
                }
            }

            if (bestScore == int.MinValue)
                best.Missing = totalCells;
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

        private static HashSet<string> CollectDeclaredFacilityInstanceIds(
            GameStateView view,
            PlayerStateView self,
            int playerId)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (self?.DeclaredCityStyles != null)
            {
                foreach (var decl in self.DeclaredCityStyles)
                {
                    if (decl?.UsedFacilityIds == null) continue;
                    foreach (var id in decl.UsedFacilityIds)
                    {
                        if (!string.IsNullOrEmpty(id)) result.Add(id);
                    }
                }
            }
            if (view?.ItemZones?.Items != null)
            {
                foreach (var item in view.ItemZones.Items)
                {
                    if (item == null || string.IsNullOrEmpty(item.ItemId)) continue;
                    if (item.ControllerSubject.PlayerId == playerId && FacilityLayerQuery.IsRotated(item))
                    {
                        result.Add(item.ItemId);
                    }
                }
            }
            return result;
        }

        private static GameState BuildLightweightProbeState(
            GameStateView view,
            int playerId,
            HashSet<int> usedSlots,
            HashSet<string> usedInstanceIds,
            string extraFacilityDefId,
            int extraSlotIndex,
            GameContentDefinitions contentDefs)
        {
            var probe = new GameState
            {
                GameId = view.GameId,
                MapId = view.MapId,
                ContentDefinitions = contentDefs
            };
            var p = new PlayerState { PlayerId = playerId };
            probe.Players.Add(p);

            if (view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f.PlayerId != playerId || f.CityBoardSlotIndex < 0) continue;
                    // 若新落子叠放在该槽位，原槽位顶层设施被覆盖，不与新设施同时参与匹配
                    if (extraSlotIndex >= 0 && f.CityBoardSlotIndex == extraSlotIndex) continue;

                    bool alreadyDeclared = !string.IsNullOrEmpty(f.ContentInstanceId)
                        ? usedInstanceIds.Contains(f.ContentInstanceId)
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

        private static bool MatchesFacilityColors(FacilityCardDefinition facility, List<string> allowedColors)
        {
            if (allowedColors == null || allowedColors.Count == 0) return true;
            if (facility == null || string.IsNullOrEmpty(facility.Color)) return false;

            var facilityColors = facility.Color.Split(new[] { ',', '/', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < facilityColors.Length; i++)
            {
                string fc = facilityColors[i].Trim();
                if (string.Equals(fc, "rainbow", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                for (int j = 0; j < allowedColors.Count; j++)
                {
                    if (string.Equals(fc, (allowedColors[j] ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static int ComputePatternFit(
            GameStateView view,
            IReadOnlyList<FacilityPlacement> facilities,
            int playerId,
            CityStyleDefinition styleDef,
            int requiredSlot,
            GameContentDefinitions contentDefs)
        {
            var req = styleDef?.DeclarationRequirement;
            if (req == null) return 0;

            var eligible = new List<(int Slot, FacilityCardDefinition Card)>();
            foreach (var f in facilities)
            {
                if (f.PlayerId != playerId || f.CityBoardSlotIndex < 0) continue;
                if (!TryResolveFacilityDefinition(view, f.FacilityCardId, out var def, contentDefs) || def == null) continue;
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
                            var hit = eligible.FirstOrDefault(e => e.Slot == targetSlot && MatchesFacilityColors(e.Card, cell.AllowedFacilityColors));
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
