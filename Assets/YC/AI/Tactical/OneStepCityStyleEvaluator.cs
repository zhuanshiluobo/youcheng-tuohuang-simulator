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
        public bool HasValidGeometry = true;
        public int Matched;
        public int Missing;
        public int BlockedSlots;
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
            bool allowOverlay = boardPlan?.PreferDeclareBeforeOverlay == true;
            var usedSlots = new HashSet<int>(self.CityStyleUsedSlotIndexes ?? new List<int>());
            var usedInstanceIds = CollectDeclaredFacilityInstanceIds(view, self, playerId);
            var beforeBlockedSlots = CollectDeclaredOnlySlots(view, playerId, usedSlots, usedInstanceIds, -1);
            var afterBlockedSlots = CollectDeclaredOnlySlots(view, playerId, usedSlots, usedInstanceIds, slotIndex);
            var beforeState = BuildLightweightProbeState(view, playerId, usedSlots, usedInstanceIds, null, -1, effectiveDefs);
            var afterState = BuildLightweightProbeState(view, playerId, usedSlots, usedInstanceIds, addedDef.FacilityId, slotIndex, effectiveDefs);

            int bestBeforeFit = 0;
            int bestAfterFit = 0;
            bool improvesPrimary = false;
            int primaryFitDrop = 0;
            bool hasInfluenceToDeclare = self.InfluenceSupply > 0;
            string primaryId = !string.IsNullOrEmpty(boardPlan?.PrimaryPlannedStyleId) ? boardPlan.PrimaryPlannedStyleId : preferredStyleId;

            foreach (string styleId in supplyStyleIds)
            {
                if (!TryResolveCityStyleDefinition(view, styleId, out var styleDef, effectiveDefs) || styleDef == null) continue;

                int alreadyDeclaredForStyle = CountPlayerDeclarations(view, self, styleDef);
                if (alreadyDeclaredForStyle >= styleDef.MaxDeclarationsPerPlayer)
                    continue;

                bool isPrimary = !string.IsNullOrEmpty(primaryId) &&
                                 (styleId == primaryId || styleDef.CityStyleId == primaryId);
                int targetDeclCnt = 0;
                bool hasPlannedRepeat = boardPlan?.TargetDeclareCounts != null &&
                                        boardPlan.TargetDeclareCounts.TryGetValue(styleDef.CityStyleId, out targetDeclCnt) &&
                                        alreadyDeclaredForStyle < targetDeclCnt;

                // 1. 直接复用官方只读 CityStylePatternMatcher 判定是否“本次落子立即满足宣告”（同时校验玩家影响力库存 > 0，与 DeclareCityStyleService 一致）
                var beforeMatch = matcher.Match(beforeState, playerId, styleDef);
                var afterMatch = matcher.Match(afterState, playerId, styleDef);
                if (hasInfluenceToDeclare && !beforeMatch.Succeeded && afterMatch.Succeeded)
                {
                    bool suppressedByProtectedPlan = false;
                    if (boardPlan != null &&
                        boardPlan.ProtectBoardFromSmallConsume &&
                        !isPrimary &&
                        !hasPlannedRepeat &&
                        styleDef.Score <= 3 &&
                        boardPlan.ReservedPrimarySlots != null &&
                        boardPlan.ReservedPrimarySlots.Count > 0 &&
                        afterMatch.UsedCityBoardSlotIndexes != null &&
                        afterMatch.UsedCityBoardSlotIndexes.Any(s => boardPlan.ReservedPrimarySlots.Contains(s)))
                    {
                        var nonReservedAfter = FilterOutReservedSlots(afterState, boardPlan.ReservedPrimarySlots);
                        suppressedByProtectedPlan = !matcher.Match(nonReservedAfter, playerId, styleDef).Succeeded;
                    }

                    if (!suppressedByProtectedPlan)
                    {
                        result.ImmediateDeclarationReady = true;
                        if (styleDef.Score >= result.MatchedStyleScore)
                        {
                            result.MatchedStyleScore = styleDef.Score;
                            result.MatchedStyleId = styleId;
                        }
                    }
                }

                // 2. 计算图案缺口收窄增量（严格剔除已被旋转/异色占死而物理不可达的方位）
                int beforeFit = ComputePatternFit(view, beforeState.Map.Facilities, playerId, styleDef, -1, effectiveDefs, beforeBlockedSlots, allowOverlay);
                int afterFit = ComputePatternFit(view, afterState.Map.Facilities, playerId, styleDef, slotIndex, effectiveDefs, afterBlockedSlots, allowOverlay);
                bestBeforeFit = Math.Max(bestBeforeFit, beforeFit);
                bestAfterFit = Math.Max(bestAfterFit, afterFit);

                if (isPrimary)
                {
                    if ((!beforeMatch.Succeeded && afterMatch.Succeeded) || afterFit > beforeFit)
                        improvesPrimary = true;
                    int afterTotalPrimaryFit = ComputePatternFit(view, afterState.Map.Facilities, playerId, styleDef, -1, effectiveDefs, afterBlockedSlots, allowOverlay);
                    if (beforeFit > afterTotalPrimaryFit)
                        primaryFitDrop = beforeFit - afterTotalPrimaryFit;
                }

                double styleWeight = isPrimary ? ft.StylePrimaryDirectionMult : 1.0;
                if (hasPlannedRepeat && targetDeclCnt > 1)
                {
                    styleWeight = Math.Max(styleWeight, ft.StyleMultiDeclareMult);
                }

                if (afterFit > beforeFit)
                {
                    double scoreTilt = ft.StyleScoreTiltBase + Math.Min(ft.StyleScoreTiltCap, styleDef.Score * ft.StyleScoreTiltSlope);
                    double gapBonus = (afterFit - beforeFit) * ft.StyleGapBaseUnit * scoreTilt * styleWeight;
                    int reqCells = Math.Max(2, styleDef.DeclarationRequirement?.RequiredFacilityCount ?? 2);
                    if (isPrimary && reqCells >= 4 && boardPlan != null && boardPlan.ProtectBoardFromSmallConsume)
                    {
                        double progressRatio = Math.Min(1.0, Math.Max(0.0, (double)afterFit / reqCells));
                        gapBonus += (afterFit - beforeFit) * ((double)styleDef.Score / reqCells) * ft.StyleImmediateScoreMult * (0.28 + 0.32 * progressRatio);
                    }
                    result.BestGapReduction = Math.Max(result.BestGapReduction, afterFit - beforeFit);
                    result.BonusScore = Math.Max(result.BonusScore, gapBonus);
                }
            }

            if (result.ImmediateDeclarationReady)
            {
                string matchedDefId = result.MatchedStyleId;
                if (TryResolveCityStyleDefinition(view, matchedDefId, out var matchedStyleDef, effectiveDefs) && matchedStyleDef != null)
                    matchedDefId = matchedStyleDef.CityStyleId;
                int alreadyDecl = matchedStyleDef != null
                    ? CountPlayerDeclarations(view, self, matchedStyleDef)
                    : (self.DeclaredCityStyles?.Count(d =>
                        d != null && string.Equals(d.CityStyleId, result.MatchedStyleId, StringComparison.Ordinal)) ?? 0);
                int tgtCnt = 1;
                if (boardPlan?.TargetDeclareCounts != null && !string.IsNullOrEmpty(matchedDefId))
                    boardPlan.TargetDeclareCounts.TryGetValue(matchedDefId, out tgtCnt);

                bool withinPlannedRepeat = alreadyDecl > 0 && alreadyDecl < tgtCnt && view.Round <= 5;
                double flatBonus = (alreadyDecl == 0 || withinPlannedRepeat || result.MatchedStyleScore >= 5) ? ft.StyleImmediateFlatBonus : 0.0;
                double readyBoost = result.MatchedStyleScore * ft.StyleImmediateScoreMult + flatBonus;
                if (withinPlannedRepeat)
                {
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
                if (boardPlan.ProtectBoardFromSmallConsume && primaryFitDrop > 0)
                {
                    result.BonusScore -= primaryFitDrop * ft.StylePrimaryFitDropPenalty;
                }

                if (boardPlan.AdjacencyReserveSlots != null && boardPlan.AdjacencyReserveSlots.Contains(slotIndex))
                {
                    bool hasAdjSynergy =
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.CopyAdjacentEntryEffect, StringComparison.Ordinal) ||
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.GainGoldPerCoreAdjacentFacility, StringComparison.Ordinal) ||
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.SetupCoreCommandTower, StringComparison.Ordinal) ||
                        string.Equals(addedDef.EffectId, FacilityCardEffectIds.BuildExtensionHub, StringComparison.Ordinal);
                    result.BonusScore += hasAdjSynergy ? ft.StyleAdjReserveSynergyBonus : -ft.StyleAdjReserveMismatchPenalty;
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
            var best = new StyleMatchEvaluationResult { BonusScore = double.NegativeInfinity };
            bool anySlot = false;
            if (view == null || string.IsNullOrEmpty(facilityDefinitionId)) return new StyleMatchEvaluationResult();
            var effectiveDefs = contentDefs ?? defaultDefinitions;
            var topOccupied = CollectTopLayerFacilitiesBySlot(view, playerId);
            bool allOccupied = topOccupied.Count >= BuildFacilityService.CityBoardSlotCount;
            for (int slot = 0; slot < BuildFacilityService.CityBoardSlotCount; slot++)
            {
                if (!allOccupied && topOccupied.ContainsKey(slot)) continue;
                var eval = EvaluatePlacement(view, playerId, facilityDefinitionId, slot, preferredStyleId, effectiveDefs, boardPlan, formula);
                if (!anySlot || eval.BonusScore > best.BonusScore)
                {
                    best = eval;
                    anySlot = true;
                }
            }
            return anySlot ? best : new StyleMatchEvaluationResult();
        }

        public static PatternPlacementMatch FindBestPatternPlacement(
            GameStateView view,
            int playerId,
            CityStyleDefinition styleDef,
            GameContentDefinitions contentDefs = null,
            bool allowOverlay = false,
            HashSet<int> extraExcludedSlots = null,
            HashSet<string> extraExcludedInstanceIds = null)
        {
            var best = new PatternPlacementMatch { HasValidGeometry = false };
            var req = styleDef?.DeclarationRequirement;
            if (view == null || req == null) return best;

            var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            var usedSlots = new HashSet<int>(self?.CityStyleUsedSlotIndexes ?? new List<int>());
            if (extraExcludedSlots != null)
            {
                foreach (int s in extraExcludedSlots) usedSlots.Add(s);
            }
            var usedInstanceIds = CollectDeclaredFacilityInstanceIds(view, self, playerId);
            if (extraExcludedInstanceIds != null)
            {
                foreach (string iid in extraExcludedInstanceIds)
                {
                    if (!string.IsNullOrEmpty(iid)) usedInstanceIds.Add(iid);
                }
            }
            var undeclaredBySlot = new Dictionary<int, FacilityCardDefinition>();
            var declaredOnlySlots = new HashSet<int>();

            var topBySlot = CollectTopLayerFacilitiesBySlot(view, playerId);
            foreach (var kv in topBySlot)
            {
                var f = kv.Value;
                bool alreadyDeclared = !string.IsNullOrEmpty(f.ContentInstanceId)
                    ? usedInstanceIds.Contains(f.ContentInstanceId)
                    : usedSlots.Contains(f.CityBoardSlotIndex);
                if (alreadyDeclared)
                {
                    declaredOnlySlots.Add(f.CityBoardSlotIndex);
                    continue;
                }
                if (TryResolveFacilityDefinition(view, f.FacilityCardId, out var def, contentDefs) && def != null)
                    undeclaredBySlot[f.CityBoardSlotIndex] = def;
            }

            int cols = BuildFacilityService.CityBoardSlotCountPerRow;
            int rows = BuildFacilityService.CityBoardSlotCount / cols;

            if (req.RequiredPatternCells == null || req.RequiredPatternCells.Count == 0)
            {
                int need = Math.Max(1, req.RequiredFacilityCount);
                var reqSlotFilter = req.RequiredCityBoardSlotIndexes != null && req.RequiredCityBoardSlotIndexes.Count > 0
                    ? new HashSet<int>(req.RequiredCityBoardSlotIndexes.Where(s => s >= 0 && s < BuildFacilityService.CityBoardSlotCount))
                    : null;

                var candidatePools = new List<List<int>>();
                if (req.RequireSameCityBoardRow)
                {
                    for (int r = 0; r < rows; r++)
                    {
                        var rowPool = new List<int>(cols);
                        for (int c = 0; c < cols; c++)
                        {
                            int slot = r * cols + c;
                            if (reqSlotFilter == null || reqSlotFilter.Contains(slot))
                                rowPool.Add(slot);
                        }
                        candidatePools.Add(rowPool);
                    }
                }
                else
                {
                    var allPool = new List<int>(BuildFacilityService.CityBoardSlotCount);
                    for (int s = 0; s < BuildFacilityService.CityBoardSlotCount; s++)
                    {
                        if (reqSlotFilter == null || reqSlotFilter.Contains(s))
                            allPool.Add(s);
                    }
                    candidatePools.Add(allPool);
                }

                int bestPoolRank = int.MinValue;
                foreach (var pool in candidatePools)
                {
                    if (pool.Count < need) continue;

                    var matchedSlots = new List<int>();
                    int blockedInPool = 0;
                    for (int i = 0; i < pool.Count; i++)
                    {
                        int slot = pool[i];
                        if (undeclaredBySlot.TryGetValue(slot, out var facDef))
                        {
                            bool resOk = req.RequiredResourceTypes == null || req.RequiredResourceTypes.Count == 0 ||
                                         req.RequiredResourceTypes.Any(rt => facDef.ResourceCost != null && facDef.ResourceCost.Get(rt) > 0);
                            if (resOk)
                                matchedSlots.Add(slot);
                            else
                                blockedInPool++;
                        }
                        else if (declaredOnlySlots.Contains(slot))
                        {
                            blockedInPool++;
                        }
                    }

                    int matchedCnt = Math.Min(need, matchedSlots.Count);
                    int missingCnt = Math.Max(0, need - matchedCnt);
                    int blockedCnt = allowOverlay ? 0 : Math.Max(0, need - Math.Max(0, pool.Count - blockedInPool));
                    int overlayPenalty = allowOverlay ? Math.Max(0, need - Math.Max(0, pool.Count - blockedInPool)) : 0;
                    int rank = matchedCnt * 100 - blockedCnt * 2000 - overlayPenalty * 40;
                    if (rank > bestPoolRank)
                    {
                        bestPoolRank = rank;
                        best.HasValidGeometry = true;
                        best.Matched = matchedCnt;
                        best.Missing = missingCnt;
                        best.BlockedSlots = blockedCnt;
                        best.TargetSlots = matchedSlots;
                    }
                }

                if (!best.HasValidGeometry)
                {
                    best.Matched = 0;
                    best.Missing = need;
                    best.BlockedSlots = need;
                }
                return best;
            }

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
                        int blockedCount = 0;
                        int overlayPenalty = 0;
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
                                bool resOk = req.RequiredResourceTypes == null || req.RequiredResourceTypes.Count == 0 ||
                                             req.RequiredResourceTypes.Any(rt => existing.ResourceCost != null && existing.ResourceCost.Get(rt) > 0);
                                if (resOk && MatchesFacilityColors(existing, cell.AllowedFacilityColors))
                                    matched++;
                                else if (!allowOverlay)
                                    blockedCount++;
                                else
                                    overlayPenalty++;
                            }
                            else if (declaredOnlySlots.Contains(slot))
                            {
                                if (!allowOverlay)
                                    blockedCount++;
                                else
                                    overlayPenalty++;
                            }
                        }

                        if (!valid) continue;
                        if (req.RequiredCityBoardSlotIndexes != null && req.RequiredCityBoardSlotIndexes.Count > 0 &&
                            !req.RequiredCityBoardSlotIndexes.All(reqSlot => slots.Contains(reqSlot)))
                        {
                            continue;
                        }

                        int complementEdges = CountComplementOrthogonalEdges(rows, cols, slots, declaredOnlySlots);
                        int rankScore = matched * 100 - blockedCount * 2000 - overlayPenalty * 40 + complementEdges;
                        if (rankScore > bestScore)
                        {
                            bestScore = rankScore;
                            best.HasValidGeometry = true;
                            best.Matched = matched;
                            best.Missing = Math.Max(0, totalCells - matched);
                            best.BlockedSlots = blockedCount;
                            best.RotationDegrees = rot * 90;
                            best.TargetSlots = slots;
                        }
                    }
                }
            }

            if (bestScore == int.MinValue)
            {
                best.HasValidGeometry = false;
                best.Missing = totalCells;
                best.BlockedSlots = totalCells;
            }
            return best;
        }

        private static int CountComplementOrthogonalEdges(int rows, int cols, List<int> usedPatternSlots, HashSet<int> declaredOnlySlots)
        {
            int edges = 0;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int s = r * cols + c;
                    if (declaredOnlySlots.Contains(s) || usedPatternSlots.Contains(s)) continue;
                    if (c + 1 < cols)
                    {
                        int right = r * cols + (c + 1);
                        if (!declaredOnlySlots.Contains(right) && !usedPatternSlots.Contains(right))
                            edges++;
                    }
                    if (r + 1 < rows)
                    {
                        int down = (r + 1) * cols + c;
                        if (!declaredOnlySlots.Contains(down) && !usedPatternSlots.Contains(down))
                            edges++;
                    }
                }
            }
            return edges;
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
                        .Where(z => z?.Zone != null &&
                                    (z.Zone.TemplateId == "core.zone.city_style_supply" ||
                                     z.Zone.TemplateId == "core.zone.city_style_display" ||
                                     (z.Zone.LocalZoneId ?? string.Empty).Contains("city_style_supply") ||
                                     (z.Zone.LocalZoneId ?? string.Empty).Contains("city_style_display")))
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

        /// <summary>
        /// 统一只读顶层设施收集函数：按槽位合法边界 [0, CityBoardSlotCount) 筛选指定玩家设施，
        /// 同一槽位若存在叠放，仅保留最后出现的顶层设施，供立即匹配、未来补建与阻塞槽位统计共用。
        /// </summary>
        internal static Dictionary<int, FacilityPlacementView> CollectTopLayerFacilitiesBySlot(
            GameStateView view,
            int playerId)
        {
            var topBySlot = new Dictionary<int, FacilityPlacementView>();
            if (view?.Map?.Facilities == null) return topBySlot;
            for (int i = 0; i < view.Map.Facilities.Count; i++)
            {
                var f = view.Map.Facilities[i];
                if (f == null || f.PlayerId != playerId ||
                    f.CityBoardSlotIndex < 0 || f.CityBoardSlotIndex >= BuildFacilityService.CityBoardSlotCount)
                {
                    continue;
                }
                topBySlot[f.CityBoardSlotIndex] = f;
            }
            return topBySlot;
        }

        private static bool IsEntityProjectionActive(GameStateView view)
        {
            return view?.ItemZones != null &&
                   ((view.ItemZones.Zones != null && view.ItemZones.Zones.Count > 0) ||
                    (view.ItemZones.Items != null && view.ItemZones.Items.Count > 0));
        }

        internal static int CountPlayerDeclarations(GameStateView view, PlayerStateView self, CityStyleDefinition styleDef)
        {
            if (self?.DeclaredCityStyles == null || styleDef == null || string.IsNullOrEmpty(styleDef.CityStyleId))
                return 0;
            bool entityMode = IsEntityProjectionActive(view);
            int count = 0;
            for (int i = 0; i < self.DeclaredCityStyles.Count; i++)
            {
                var rec = self.DeclaredCityStyles[i];
                if (rec == null || !string.Equals(rec.CityStyleId, styleDef.CityStyleId, StringComparison.Ordinal))
                    continue;
                // 与 DeclareCityStyleService.cs:170 严格一致：实体模式下仅统计 MarkerArea 非空的已宣告记录
                if (entityMode && string.IsNullOrEmpty(rec.MarkerArea))
                    continue;
                count++;
            }
            return count;
        }

        private static HashSet<string> CollectAvailableStyleSupplySet(GameStateView view, out bool hasSupplyFacts)
        {
            var available = new HashSet<string>(StringComparer.Ordinal);
            hasSupplyFacts = false;
            if (view == null) return available;

            if (view.Decks?.PublicCityStyleSupplyIds != null && view.Decks.PublicCityStyleSupplyIds.Count > 0)
            {
                hasSupplyFacts = true;
                foreach (string styleId in view.Decks.PublicCityStyleSupplyIds)
                {
                    if (!string.IsNullOrEmpty(styleId))
                        available.Add(styleId);
                }
                return available;
            }

            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var styleSupplyZoneIds = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    (z.Zone.TemplateId == "core.zone.city_style_supply" ||
                                     z.Zone.TemplateId == "core.zone.city_style_display" ||
                                     (z.Zone.LocalZoneId != null &&
                                      (z.Zone.LocalZoneId.IndexOf("city_style_supply", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       z.Zone.LocalZoneId.IndexOf("city_style_display", StringComparison.OrdinalIgnoreCase) >= 0))))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                if (styleSupplyZoneIds.Count > 0)
                {
                    hasSupplyFacts = true;
                    foreach (var it in view.ItemZones.Items)
                    {
                        if (it != null && styleSupplyZoneIds.Contains(it.ZoneId) && !string.IsNullOrEmpty(it.DefinitionId))
                            available.Add(it.DefinitionId);
                    }
                }
            }
            return available;
        }

        private static HashSet<int> CollectDeclaredOnlySlots(
            GameStateView view,
            int playerId,
            HashSet<int> usedSlots,
            HashSet<string> usedInstanceIds,
            int extraOverlaySlotIndex)
        {
            var declaredOnly = new HashSet<int>();
            var topBySlot = CollectTopLayerFacilitiesBySlot(view, playerId);
            foreach (var kv in topBySlot)
            {
                int slot = kv.Key;
                if (extraOverlaySlotIndex >= 0 && slot == extraOverlaySlotIndex) continue;
                var f = kv.Value;
                bool alreadyDeclared = !string.IsNullOrEmpty(f.ContentInstanceId)
                    ? usedInstanceIds.Contains(f.ContentInstanceId)
                    : usedSlots.Contains(slot);
                if (alreadyDeclared)
                    declaredOnly.Add(slot);
            }
            return declaredOnly;
        }

        private static GameState FilterOutReservedSlots(GameState sourceProbe, List<int> reservedSlots)
        {
            var filtered = new GameState
            {
                GameId = sourceProbe.GameId,
                MapId = sourceProbe.MapId,
                ContentDefinitions = sourceProbe.ContentDefinitions
            };
            foreach (var pl in sourceProbe.Players)
                filtered.Players.Add(new PlayerState { PlayerId = pl.PlayerId });
            var reservedSet = new HashSet<int>(reservedSlots);
            foreach (var f in sourceProbe.Map.Facilities)
            {
                if (f != null && !reservedSet.Contains(f.CityBoardSlotIndex))
                    filtered.Map.Facilities.Add(f);
            }
            return filtered;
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
            var selfView = view.Players?.FirstOrDefault(pl => pl != null && pl.PlayerId == playerId);
            if (selfView?.DeclaredCityStyles != null)
            {
                foreach (var decl in selfView.DeclaredCityStyles)
                {
                    if (decl == null || string.IsNullOrEmpty(decl.CityStyleId)) continue;
                    p.DeclaredCityStyles.Add(new CityStyleDeclarationState
                    {
                        CityStyleId = decl.CityStyleId,
                        LegacyMarkerArea = decl.MarkerArea ?? string.Empty
                    });
                }
            }
            probe.Players.Add(p);

            var topBySlot = CollectTopLayerFacilitiesBySlot(view, playerId);
            foreach (var kv in topBySlot)
            {
                var f = kv.Value;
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
            GameContentDefinitions contentDefs,
            HashSet<int> blockedDeclaredSlots = null,
            bool allowOverlay = false)
        {
            var req = styleDef?.DeclarationRequirement;
            if (req == null) return 0;

            var undeclaredBySlot = new Dictionary<int, FacilityCardDefinition>();
            var eligible = new List<(int Slot, FacilityCardDefinition Card)>();
            foreach (var f in facilities)
            {
                if (f.PlayerId != playerId || f.CityBoardSlotIndex < 0) continue;
                if (!TryResolveFacilityDefinition(view, f.FacilityCardId, out var def, contentDefs) || def == null) continue;
                undeclaredBySlot[f.CityBoardSlotIndex] = def;
                if (req.RequiredCityBoardSlotIndexes.Count > 0 && !req.RequiredCityBoardSlotIndexes.Contains(f.CityBoardSlotIndex)) continue;
                if (req.RequiredResourceTypes.Count > 0 && !req.RequiredResourceTypes.Any(r => def.ResourceCost != null && def.ResourceCost.Get(r) > 0)) continue;
                eligible.Add((f.CityBoardSlotIndex, def));
            }

            if (eligible.Count == 0) return 0;
            if (req.RequiredPatternCells == null || req.RequiredPatternCells.Count == 0)
            {
                if (requiredSlot >= 0 && !eligible.Any(e => e.Slot == requiredSlot)) return 0;
                if (!req.RequireSameCityBoardRow)
                    return eligible.Count;
                int rowCols = BuildFacilityService.CityBoardSlotCountPerRow;
                if (requiredSlot >= 0)
                {
                    int targetRow = requiredSlot / rowCols;
                    return eligible.Count(e => e.Slot / rowCols == targetRow);
                }
                int maxRowCount = 0;
                int rowCountTotal = BuildFacilityService.CityBoardSlotCount / rowCols;
                for (int r = 0; r < rowCountTotal; r++)
                {
                    int cnt = eligible.Count(e => e.Slot / rowCols == r);
                    if (cnt > maxRowCount) maxRowCount = cnt;
                }
                return maxRowCount;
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
                            if (!allowOverlay && blockedDeclaredSlots != null && blockedDeclaredSlots.Contains(targetSlot))
                            {
                                valid = false;
                                break;
                            }
                            if (undeclaredBySlot.TryGetValue(targetSlot, out var occCard))
                            {
                                bool slotOk = req.RequiredCityBoardSlotIndexes.Count == 0 || req.RequiredCityBoardSlotIndexes.Contains(targetSlot);
                                bool resOk = req.RequiredResourceTypes.Count == 0 || req.RequiredResourceTypes.Any(rt => occCard.ResourceCost != null && occCard.ResourceCost.Get(rt) > 0);
                                if (slotOk && resOk && MatchesFacilityColors(occCard, cell.AllowedFacilityColors))
                                {
                                    matched++;
                                    if (targetSlot == requiredSlot) includesAdded = true;
                                }
                                else if (!allowOverlay)
                                {
                                    valid = false;
                                    break;
                                }
                            }
                        }
                        if (valid && includesAdded) best = Math.Max(best, matched);
                    }
                }
            }
            return best;
        }

        public sealed class MutuallyExclusiveStyleEvaluation
        {
            public string StyleId = string.Empty;
            public bool ImmediateReady;
            public int MissingCells;
            public double DirectScoreValue;
            public double RemainingAlternativeValue;
            public double NetOpportunityValue;
            public string ForegoneAlternativeStyleId = string.Empty;
            public double ForegoneAlternativeValue;
            public double OpportunityCostDelta;
            public List<string> RemainingReachableStyleIds = new List<string>();
            public List<int> ConsumedSlots = new List<int>();
            public List<string> ConsumedInstanceIds = new List<string>();
            public bool RequiresUnavailableBuild;
        }

        /// <summary>
        /// 统一约束下比较同一批设施可拼的互斥样式方案（T10 / 正式评分接入）：
        /// 1. 同一设施实例不可二次使用（同时按实际 ContentInstanceId 与无编号槽位更新占用）；
        /// 2. 立即宣告某样式时，扣除其占用实例后再计算剩余实例的替代布局与剩余可达样式集合；
        /// 3. 计算消耗该批设施对所有竞争样式（含另一立即可宣样式或可补建到达的更高分样式）造成的精确机会成本 ForegoneAlternativeValue；
        /// 4. 无可用建设机会时彻底删除依赖补格的样式价值（不将不可达高分当损失，也不双计互斥样式）。
        /// </summary>
        public List<MutuallyExclusiveStyleEvaluation> EvaluateMutuallyExclusiveStyleChoices(
            GameStateView view,
            int playerId,
            IReadOnlyList<string> candidateStyleIds,
            double scoreUnitValue,
            int remainingBuildOpportunities,
            double estimatedSingleBuildNetCost,
            GameContentDefinitions contentDefs = null,
            bool allowOverlay = false,
            IReadOnlyDictionary<string, IReadOnlyList<int>> explicitMatchedSlotsByStyleId = null,
            IReadOnlyDictionary<string, double> firstUnlockEngineBonusesByStyleId = null,
            int maxFeasibleLargeStyleMissing = 99)
        {
            var results = new List<MutuallyExclusiveStyleEvaluation>();
            if (view == null || candidateStyleIds == null || candidateStyleIds.Count == 0)
                return results;

            var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            if (self == null) return results;

            var effectiveDefs = contentDefs ?? defaultDefinitions;
            var usedSlots = new HashSet<int>(self.CityStyleUsedSlotIndexes ?? new List<int>());
            var usedInstanceIds = CollectDeclaredFacilityInstanceIds(view, self, playerId);
            var availableSupply = CollectAvailableStyleSupplySet(view, out bool hasSupplyFacts);
            var probeState = BuildLightweightProbeState(view, playerId, usedSlots, usedInstanceIds, null, -1, effectiveDefs);

            var uniqueIds = candidateStyleIds
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            var defsById = new Dictionary<string, CityStyleDefinition>(StringComparer.Ordinal);
            var declaredCountByStyle = new Dictionary<string, int>(StringComparer.Ordinal);
            var baseReachableVal = new Dictionary<string, double>(StringComparer.Ordinal);
            var baseMatchById = new Dictionary<string, CityStyleMatchResult>(StringComparer.Ordinal);
            var basePlacementById = new Dictionary<string, PatternPlacementMatch>(StringComparer.Ordinal);

            bool IsStyleEligible(CityStyleDefinition styleDef, int extraDeclaredOnThisStyle, int totalExtraDeclarations)
            {
                if (styleDef == null) return false;
                if (hasSupplyFacts && !availableSupply.Contains(styleDef.CityStyleId))
                    return false;
                int alreadyDeclared = declaredCountByStyle.TryGetValue(styleDef.CityStyleId, out int c) ? c : CountPlayerDeclarations(view, self, styleDef);
                if (alreadyDeclared + extraDeclaredOnThisStyle >= styleDef.MaxDeclarationsPerPlayer)
                    return false;
                if (self.InfluenceSupply - totalExtraDeclarations <= 0)
                    return false;
                return true;
            }

            double EvaluateStyleReachableValue(
                GameState stateProbe,
                GameStateView viewRef,
                HashSet<int> excludedSlots,
                HashSet<string> excludedInstanceIds,
                CityStyleDefinition styleDef,
                int extraDeclaredOnThisStyle,
                int totalExtraDeclarations,
                out bool isImmediate,
                out int missingCells,
                out bool unavailable,
                out CityStyleMatchResult matchOut,
                out PatternPlacementMatch placementOut)
            {
                if (!IsStyleEligible(styleDef, extraDeclaredOnThisStyle, totalExtraDeclarations))
                {
                    isImmediate = false;
                    missingCells = 99;
                    unavailable = true;
                    matchOut = null;
                    placementOut = null;
                    return 0.0;
                }

                double ResolveFirstUnlockEngineBonus(CityStyleDefinition sDef, int extraDeclOnThis)
                {
                    if (sDef == null || firstUnlockEngineBonusesByStyleId == null || string.IsNullOrEmpty(sDef.CityStyleId))
                        return 0.0;
                    int alreadyDecl = declaredCountByStyle.TryGetValue(sDef.CityStyleId, out int c) ? c : CountPlayerDeclarations(view, self, sDef);
                    if (alreadyDecl + extraDeclOnThis > 0)
                        return 0.0;
                    return firstUnlockEngineBonusesByStyleId.TryGetValue(sDef.CityStyleId, out double b) && b > 0.0 ? b : 0.0;
                }

                matchOut = matcher.Match(stateProbe, playerId, styleDef);
                if (matchOut.Succeeded)
                {
                    isImmediate = true;
                    missingCells = 0;
                    unavailable = false;
                    placementOut = null;
                    return styleDef.Score * scoreUnitValue + ResolveFirstUnlockEngineBonus(styleDef, extraDeclaredOnThisStyle);
                }

                isImmediate = false;
                placementOut = FindBestPatternPlacementWithExcludedSlots(viewRef, playerId, styleDef, effectiveDefs, allowOverlay, excludedSlots, excludedInstanceIds);
                missingCells = placementOut != null ? placementOut.Missing : 99;
                bool blocked = placementOut == null || !placementOut.HasValidGeometry || (!allowOverlay && placementOut.BlockedSlots > 0);
                bool isLargeOrL2 = styleDef.Level >= 2 || (styleDef.DeclarationRequirement?.RequiredFacilityCount ?? 0) >= 4;
                bool withinWindow = !isLargeOrL2 || missingCells <= maxFeasibleLargeStyleMissing;
                bool enoughBuilds = withinWindow && remainingBuildOpportunities >= missingCells && missingCells > 0;
                if (blocked || !enoughBuilds)
                {
                    unavailable = true;
                    return 0.0;
                }
                unavailable = false;
                return Math.Max(0.0, styleDef.Score * scoreUnitValue + ResolveFirstUnlockEngineBonus(styleDef, extraDeclaredOnThisStyle) - missingCells * Math.Max(0.0, estimatedSingleBuildNetCost));
            }

            // 第一遍：计算未消耗任何新设施前的各样式基准可达净值（纳入已有宣告次数上限、本局供应集合与玩家影响力库存）
            foreach (string styleId in uniqueIds)
            {
                if (!TryResolveCityStyleDefinition(view, styleId, out var def, effectiveDefs) || def == null)
                    continue;
                defsById[def.CityStyleId] = def;
                declaredCountByStyle[def.CityStyleId] = CountPlayerDeclarations(view, self, def);
                double baseVal = EvaluateStyleReachableValue(
                    probeState, view, usedSlots, usedInstanceIds, def, 0, 0,
                    out _, out _, out _, out var m, out var p);
                baseReachableVal[def.CityStyleId] = baseVal;
                if (m != null) baseMatchById[def.CityStyleId] = m;
                if (p != null) basePlacementById[def.CityStyleId] = p;
            }

            // 第二遍：逐一计算选择该样式（消耗其占用实例与槽位）后，其余样式的剩余可达集合与被挤掉的精确机会成本
            foreach (var kv in defsById.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var def = kv.Value;
                var eval = new MutuallyExclusiveStyleEvaluation
                {
                    StyleId = def.CityStyleId
                };

                if (!IsStyleEligible(def, 0, 0))
                {
                    eval.ImmediateReady = false;
                    eval.MissingCells = 99;
                    eval.RequiresUnavailableBuild = true;
                    eval.NetOpportunityValue = 0.0;
                    results.Add(eval);
                    continue;
                }

                var match = baseMatchById.TryGetValue(def.CityStyleId, out var bm) ? bm : matcher.Match(probeState, playerId, def);
                IReadOnlyList<int> explicitSlots = null;
                bool hasExplicitSlotsEntry = explicitMatchedSlotsByStyleId != null &&
                                             explicitMatchedSlotsByStyleId.TryGetValue(def.CityStyleId, out explicitSlots);
                CityStyleMatchResult activeMatch = match;
                if (hasExplicitSlotsEntry)
                {
                    if (explicitSlots == null || explicitSlots.Count == 0)
                    {
                        eval.ImmediateReady = false;
                        eval.MissingCells = 99;
                        eval.RequiresUnavailableBuild = true;
                        eval.NetOpportunityValue = 0.0;
                        results.Add(eval);
                        continue;
                    }
                    var explicitMatch = matcher.MatchSelected(probeState, playerId, def, explicitSlots);
                    if (!explicitMatch.Succeeded)
                    {
                        eval.ImmediateReady = false;
                        eval.MissingCells = 99;
                        eval.RequiresUnavailableBuild = true;
                        eval.NetOpportunityValue = 0.0;
                        results.Add(eval);
                        continue;
                    }
                    activeMatch = explicitMatch;
                }
                if (activeMatch.Succeeded)
                {
                    eval.ImmediateReady = true;
                    eval.MissingCells = 0;
                    eval.DirectScoreValue = def.Score * scoreUnitValue;
                    eval.ConsumedSlots = activeMatch.UsedCityBoardSlotIndexes != null
                        ? new List<int>(activeMatch.UsedCityBoardSlotIndexes)
                        : new List<int>();

                    var afterUsedSlots = new HashSet<int>(usedSlots);
                    var afterUsedInstanceIds = new HashSet<string>(usedInstanceIds, StringComparer.Ordinal);
                    foreach (int s in eval.ConsumedSlots)
                    {
                        var matchedFac = probeState.Map.Facilities.FirstOrDefault(f =>
                            f != null && f.PlayerId == playerId && f.CityBoardSlotIndex == s);
                        if (matchedFac != null && !string.IsNullOrEmpty(matchedFac.ContentInstanceId))
                        {
                            eval.ConsumedInstanceIds.Add(matchedFac.ContentInstanceId);
                            afterUsedInstanceIds.Add(matchedFac.ContentInstanceId);
                        }
                        afterUsedSlots.Add(s);
                    }
                    eval.ConsumedInstanceIds.Sort(StringComparer.Ordinal);

                    var afterState = BuildLightweightProbeState(view, playerId, afterUsedSlots, afterUsedInstanceIds, null, -1, effectiveDefs);

                    double bestAltImmediate = 0.0;
                    string worstForegoneId = string.Empty;
                    double worstForegoneLoss = 0.0;

                    foreach (var otherKv in defsById)
                    {
                        var otherDef = otherKv.Value;
                        int extraDeclOnOther = string.Equals(otherDef.CityStyleId, def.CityStyleId, StringComparison.Ordinal) ? 1 : 0;

                        // 不可提前跳过消耗后因影响力耗尽/达上限而不可再宣告的竞争样式：
                        // EvaluateStyleReachableValue 会在资格失效时返回 afterOther=0、afterUnavail=true，
                        // 从而将消耗最后一枚影响力导致放弃另一合法样式的真实机会损失 (beforeOther - 0) 精确计入！
                        double beforeOther = baseReachableVal.TryGetValue(otherDef.CityStyleId, out double bv) ? bv : 0.0;
                        double afterOther = EvaluateStyleReachableValue(
                            afterState, view, afterUsedSlots, afterUsedInstanceIds, otherDef, extraDeclOnOther, 1,
                            out bool afterImm, out _, out bool afterUnavail, out _, out _);

                        if (!afterUnavail && afterOther > 1e-6)
                        {
                            eval.RemainingReachableStyleIds.Add(otherDef.CityStyleId);
                        }
                        if (afterImm)
                        {
                            bestAltImmediate = Math.Max(bestAltImmediate, afterOther);
                        }

                        // 若消耗本次设施导致另一可达样式的价值下降（或完全失去），记录被放弃的替代目标与精确净损失
                        double loss = Math.Max(0.0, beforeOther - afterOther);
                        if (otherDef.CityStyleId != def.CityStyleId && loss > worstForegoneLoss + 1e-6)
                        {
                            worstForegoneLoss = loss;
                            worstForegoneId = otherDef.CityStyleId;
                        }
                    }

                    eval.RemainingReachableStyleIds.Sort(StringComparer.Ordinal);
                    eval.RemainingAlternativeValue = bestAltImmediate;
                    eval.NetOpportunityValue = eval.DirectScoreValue + bestAltImmediate;
                    eval.ForegoneAlternativeStyleId = worstForegoneId;
                    eval.ForegoneAlternativeValue = worstForegoneLoss;
                    eval.OpportunityCostDelta = -worstForegoneLoss;
                }
                else
                {
                    var placement = basePlacementById.TryGetValue(def.CityStyleId, out var bp)
                        ? bp
                        : FindBestPatternPlacementWithExcludedSlots(view, playerId, def, effectiveDefs, allowOverlay, usedSlots, usedInstanceIds);
                    eval.ImmediateReady = false;
                    eval.MissingCells = placement != null ? placement.Missing : 99;
                    bool blocked = placement == null || !placement.HasValidGeometry || (!allowOverlay && placement.BlockedSlots > 0);
                    bool isLargeOrL2 = def.Level >= 2 || (def.DeclarationRequirement?.RequiredFacilityCount ?? 0) >= 4;
                    bool withinWindow = !isLargeOrL2 || eval.MissingCells <= maxFeasibleLargeStyleMissing;
                    bool enoughBuilds = withinWindow && remainingBuildOpportunities >= eval.MissingCells && eval.MissingCells > 0;
                    if (blocked || !enoughBuilds)
                    {
                        eval.RequiresUnavailableBuild = true;
                        eval.NetOpportunityValue = 0.0;
                    }
                    else
                    {
                        double firstBonus = 0.0;
                        if (firstUnlockEngineBonusesByStyleId != null &&
                            !string.IsNullOrEmpty(def.CityStyleId) &&
                            (declaredCountByStyle.TryGetValue(def.CityStyleId, out int dCnt) ? dCnt : CountPlayerDeclarations(view, self, def)) == 0 &&
                            firstUnlockEngineBonusesByStyleId.TryGetValue(def.CityStyleId, out double eb) &&
                            eb > 0.0)
                        {
                            firstBonus = eb;
                        }
                        double expectedGain = def.Score * scoreUnitValue + firstBonus - eval.MissingCells * Math.Max(0.0, estimatedSingleBuildNetCost);
                        eval.NetOpportunityValue = Math.Max(0.0, expectedGain);
                    }
                }

                results.Add(eval);
            }

            return results;
        }

        private static PatternPlacementMatch FindBestPatternPlacementWithExcludedSlots(
            GameStateView view,
            int playerId,
            CityStyleDefinition style,
            GameContentDefinitions contentDefs,
            bool allowOverlay,
            HashSet<int> extraExcludedSlots,
            HashSet<string> extraExcludedInstanceIds = null)
        {
            return FindBestPatternPlacement(
                view, playerId, style, contentDefs, allowOverlay,
                extraExcludedSlots, extraExcludedInstanceIds);
        }
    }
}
