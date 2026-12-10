using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Commands;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Domain.Facilities
{
    public interface IFacilityEntryEffectResolver
    {
        void Resolve(GameState state, PlayerState player, FacilityCardDefinition facility, int cityBoardSlotIndex);
    }

    public sealed class FacilityEntryEffectResolver : IFacilityEntryEffectResolver
    {
        private readonly FacilityEntryEffectService service;

        public FacilityEntryEffectResolver()
            : this(new FacilityEntryEffectService())
        {
        }

        public FacilityEntryEffectResolver(FacilityEntryEffectService service)
        {
            this.service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public void Resolve(GameState state, PlayerState player, FacilityCardDefinition facility, int cityBoardSlotIndex)
        {
            service.Resolve(state, player, facility, cityBoardSlotIndex);
        }
    }

    public sealed class BuildFacilityService
    {
        public const int CityBoardSlotCount = 12;
        public const int CityBoardSlotCountPerRow = 3;
        public const int CoreCommandTowerCityBoardSlotIndex = 7;
        public const string PaymentModeAuto = "auto";
        public const string PaymentModeResources = "resources";
        public const string PaymentModeGold = "gold";
        public const string PaymentModeFree = "free";

        private readonly IFacilityEntryEffectResolver entryEffectResolver;
        private readonly FacilityBuildCostService buildCostService;
        private FacilityBuildQueryService facilityQueries = new FacilityBuildQueryService();
        public BuildFacilityService UseQueries(FacilityBuildQueryService queries)
        { facilityQueries = queries ?? throw new ArgumentNullException(nameof(queries)); return this; }

        public BuildFacilityService()
            : this(new FacilityEntryEffectResolver(), new FacilityBuildCostService())
        {
        }

        public BuildFacilityService(IFacilityEntryEffectResolver entryEffectResolver)
            : this(entryEffectResolver, new FacilityBuildCostService())
        {
        }

        public static BuildFacilityService CreateForEffectTree()
        {
            return new BuildFacilityService(new NoEntryEffectResolver(), new FacilityBuildCostService());
        }

        public BuildFacilityService(
            IFacilityEntryEffectResolver entryEffectResolver,
            FacilityBuildCostService buildCostService)
        {
            this.entryEffectResolver = entryEffectResolver ?? throw new ArgumentNullException(nameof(entryEffectResolver));
            this.buildCostService = buildCostService ?? throw new ArgumentNullException(nameof(buildCostService));
        }

        public BuildFacilityResult Build(
            GameState state,
            int playerId,
            string facilityId,
            int cityBoardSlotIndex,
            string paymentMode)
        {
            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
                return BuildFacilityResult.Failure(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "实体建设必须由正式效果树受理。"));
            var validation = Validate(state, playerId, facilityId, cityBoardSlotIndex, paymentMode);
            if (!validation.IsValid)
            {
                return BuildFacilityResult.Failure(validation);
            }

            var player = state.FindPlayer(playerId);
            var facility = FacilityCardDatabase.Get(state, facilityId);
            var effectiveResourceCost = buildCostService.GetEffectiveResourceCost(state, player, facility);
            var resolvedPaymentMode = ResolvePaymentMode(player, facility, effectiveResourceCost, paymentMode);
            var cost = resolvedPaymentMode == PaymentModeGold
                ? new ResourceSet { GoldVoucher = facility.GoldVoucherCost }
                : effectiveResourceCost;

            // 建设顺序：支付 -> 取走并补充供应区 -> 放置 -> 得分 -> 入场效果。
            player.Resources.TryPay(cost);
            ReplaceBuiltFacilityInSupply(state, facility.FacilityId);
            PlaceAndScore(state, player, facility, cityBoardSlotIndex);
            entryEffectResolver.Resolve(state, player, facility, cityBoardSlotIndex);

            return BuildFacilityResult.Success(facility, cityBoardSlotIndex, resolvedPaymentMode);
        }

        /// <summary>
        /// 两阶段建设的第一步：扣费并补供应牌。待放置牌由建设 Effect 持久化，
        /// 后续只能放置，不允许再次支付或取消。
        /// </summary>
        public BuildFacilityResult PayAndRefillForPlacement(GameState state, int playerId, string facilityId, string paymentMode)
        {
            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
                return BuildFacilityResult.Failure(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "实体建设必须由正式效果树受理。"));
            var validation = ValidatePaymentMode(state, playerId, facilityId, paymentMode);
            if (!validation.IsValid) return BuildFacilityResult.Failure(validation);
            if (FindFirstEmptyCityBoardSlot(state, playerId) < 0)
                return BuildFacilityResult.Failure(ValidationResult.Failure(CommandErrorCode.OccupiedSlot, "城市面板没有可放置槽位。"));
            var player = state.FindPlayer(playerId);
            var facility = FacilityCardDatabase.Get(state, facilityId);
            var resourceCost = buildCostService.GetEffectiveResourceCost(state, player, facility);
            var mode = ResolvePaymentMode(player, facility, resourceCost, paymentMode);
            var cost = mode == PaymentModeGold ? new ResourceSet { GoldVoucher = facility.GoldVoucherCost } : resourceCost;
            if (!player.Resources.TryPay(cost))
                return BuildFacilityResult.Failure(ValidationResult.Failure(CommandErrorCode.InsufficientResource, "支付资源已变化。"));
            ReplaceBuiltFacilityInSupply(state, facilityId);
            return BuildFacilityResult.Success(facility, -1, mode);
        }

        // 仅供已完成支付的持久化建设 Effect 调用；不再要求卡牌仍位于供应区。
        public ValidationResult ValidatePaidPlacement(GameState state, int playerId, string facilityId, int slot)
            => ValidatePaidPlacementCore(state, playerId, facilityId, slot, null);

        private ValidationResult ValidatePaidPlacementCore(GameState state, int playerId, string facilityId, int slot, ReadOnlyQuery query)
        {
            var player = state.FindPlayer(playerId);
            if (player == null || !FacilityCardDatabase.TryGet(state, facilityId, out var facility))
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "待放置设施不存在。" );
            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
            {
                if (FacilityCardDatabase.PlayerHasBuiltUniqueFacilityForInstances(state, player, facility, query == null ? facilityQueries.ResolveBuiltFacts(state, playerId).ItemIds : query.GetBuiltFacilityIds(player)))
                    return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "该唯一设施已经建设过。");
                if (!(query == null ? facilityQueries.ResolveSlots(state, playerId, facilityId).Any(c => c.SlotIndex == slot) : query.HasLegalCityBoardSlot(facilityId, slot)))
                    return ValidationResult.Failure(CommandErrorCode.OccupiedSlot, "城市面板槽位不可用。");
                return ValidationResult.Success;
            }
            if (FacilityCardDatabase.PlayerHasBuiltUniqueFacility(state, player, facility))
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "该唯一设施已经建设过。" );
            if (slot < 0 || slot >= CityBoardSlotCount || IsCityBoardSlotOccupied(state, playerId, slot))
                return ValidationResult.Failure(CommandErrorCode.OccupiedSlot, "城市面板槽位不可用。" );
            return ValidationResult.Success;
        }

        public BuildFacilityResult PlacePaidFacility(GameState state, int playerId, string facilityId, int slot, string paymentMode)
        {
            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
                return BuildFacilityResult.Failure(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "实体建设必须由正式效果树受理。"));
            var validation = ValidatePaidPlacement(state, playerId, facilityId, slot);
            if (!validation.IsValid) return BuildFacilityResult.Failure(validation);
            var facility = FacilityCardDatabase.Get(state, facilityId);
            PlaceAndScore(state, state.FindPlayer(playerId), facility, slot);
            return BuildFacilityResult.Success(facility, slot, paymentMode);
        }

        /// <summary>已指定槽位的建设：支付、补牌、放置、得分；入场效果由 Effect 主链负责。</summary>
        public BuildFacilityResult BuildForEffectTree(
            GameState state,
            int playerId,
            string facilityId,
            int cityBoardSlotIndex,
            string paymentMode)
        {
            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
                return BuildFacilityResult.Failure(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "实体建设必须由正式效果树受理。"));
            var validation = Validate(state, playerId, facilityId, cityBoardSlotIndex, paymentMode);
            if (!validation.IsValid)
            {
                return BuildFacilityResult.Failure(validation);
            }

            var player = state.FindPlayer(playerId);
            var facility = FacilityCardDatabase.Get(state, facilityId);
            var effectiveResourceCost = buildCostService.GetEffectiveResourceCost(state, player, facility);
            var resolvedPaymentMode = ResolvePaymentMode(player, facility, effectiveResourceCost, paymentMode);
            var cost = resolvedPaymentMode == PaymentModeGold
                ? new ResourceSet { GoldVoucher = facility.GoldVoucherCost }
                : effectiveResourceCost;

            player.Resources.TryPay(cost);
            ReplaceBuiltFacilityInSupply(state, facility.FacilityId);
            PlaceAndScore(state, player, facility, cityBoardSlotIndex);
            return BuildFacilityResult.Success(facility, cityBoardSlotIndex, resolvedPaymentMode);
        }

        /// <summary>
        /// 结算由建设牌效果授予的免费备用设施建设。该入口复用标准建设的槽位、
        /// 放置与得分规则，但不支付费用、不触发入场效果，也不改动公共供应区。
        /// </summary>
        public BuildFacilityResult BuildReserveForFree(
            GameState state,
            int playerId,
            string facilityId,
            int cityBoardSlotIndex)
        {
            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
                return BuildFacilityResult.Failure(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "实体建设必须由正式效果树受理。"));
            var validation = ValidateReserveBuild(state, playerId, facilityId, cityBoardSlotIndex);
            if (!validation.IsValid)
            {
                return BuildFacilityResult.Failure(validation);
            }

            var player = state.FindPlayer(playerId);
            var facility = FacilityCardDatabase.Get(state, facilityId);
            PlaceAndScore(state, player, facility, cityBoardSlotIndex);
            return BuildFacilityResult.Success(facility, cityBoardSlotIndex, PaymentModeFree);
        }

        public ValidationResult ValidateReserveBuild(
            GameState state,
            int playerId,
            string facilityId,
            int cityBoardSlotIndex)
        {
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }

            var player = state.FindPlayer(playerId);
            if (player == null)
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidPlayer, "建设玩家不存在。");
            }

            var facility = FacilityCardDatabase.Get(state, facilityId);
            if (facility == null || !facility.ReserveOnly)
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "所选备用设施不存在。");
            }

            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
            {
                var item = state.ItemZones.Items.SingleOrDefault(i => i.ItemId == facilityId);
                if (item == null || !facilityQueries.ResolveSlots(state, playerId, item.ItemId).Any(c => c.SlotIndex == cityBoardSlotIndex))
                    return ValidationResult.Failure(CommandErrorCode.OccupiedSlot, "城市面板槽位不可用。");
                return FacilityCardDatabase.PlayerHasBuiltUniqueFacilityForInstances(state, player, facility,
                    facilityQueries.ResolveBuiltFacts(state, playerId).ItemIds)
                    ? ValidationResult.Failure(CommandErrorCode.InvalidTarget, "该唯一设施已经建设过。") : ValidationResult.Success;
            }
            if (cityBoardSlotIndex < 0 || cityBoardSlotIndex >= CityBoardSlotCount)
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "城市面板槽位无效。");
            }

            if (IsCityBoardSlotOccupied(state, playerId, cityBoardSlotIndex))
            {
                return ValidationResult.Failure(CommandErrorCode.OccupiedSlot, "城市面板槽位已被占用。");
            }

            for (var i = 0; i < state.Map.Facilities.Count; i++)
            {
                if (state.Map.Facilities[i].FacilityCardId == facilityId)
                {
                    return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "该备用设施已经被建设。");
                }
            }

            return ValidationResult.Success;
        }

        private static void ReplaceBuiltFacilityInSupply(GameState state, string facilityId)
        {
            FacilitySupplyService.ReplaceBuiltCard(
                state.Decks.FacilitySupply,
                state.Decks.FacilityDeck,
                facilityId);
        }

        private static void PlaceAndScore(
            GameState state,
            PlayerState player,
            FacilityCardDefinition facility,
            int cityBoardSlotIndex)
        {
            player.BuiltFacilityIds.Add(facility.FacilityId);
            state.Map.Facilities.Add(new FacilityPlacement
            {
                PlayerId = player.PlayerId,
                FacilityCardId = facility.FacilityId,
                CityBoardSlotIndex = cityBoardSlotIndex
            });
            FacilityInstanceStateService.EnsureIdentity(state, state.Map.Facilities[state.Map.Facilities.Count - 1]);
            player.Score += facility.Score;
        }

        public static void EnsureInitialCoreCommandTowers(GameState state)
        {
            if (state == null)
            {
                return;
            }

            for (var i = 0; i < state.Players.Count; i++)
            {
                EnsureInitialCoreCommandTower(state, state.Players[i]);
            }
        }

        public static void EnsureInitialCoreCommandTower(GameState state, PlayerState player)
        {
            if (state == null || player == null)
            {
                return;
            }

            if (!player.BuiltFacilityIds.Contains(FacilityCardDatabase.CoreCommandTower))
            {
                player.BuiltFacilityIds.Add(FacilityCardDatabase.CoreCommandTower);
            }

            if (HasFacilityAtCityBoardSlot(state, player.PlayerId, CoreCommandTowerCityBoardSlotIndex))
            {
                return;
            }

            state.Map.Facilities.Add(new FacilityPlacement
            {
                PlayerId = player.PlayerId,
                FacilityCardId = FacilityCardDatabase.CoreCommandTower,
                CityBoardSlotIndex = CoreCommandTowerCityBoardSlotIndex
            });
            FacilityInstanceStateService.EnsureIdentity(state, state.Map.Facilities[state.Map.Facilities.Count - 1]);
        }

        public ValidationResult Validate(
            GameState state,
            int playerId,
            string facilityId,
            int cityBoardSlotIndex,
            string paymentMode)
        {
            var facilityValidation = ValidateFacility(state, playerId, facilityId);
            if (!facilityValidation.IsValid)
            {
                return facilityValidation;
            }

            var slotValidation = ValidateCityBoardSlot(state, playerId, facilityId, cityBoardSlotIndex);
            if (!slotValidation.IsValid)
            {
                return slotValidation;
            }

            return ValidatePaymentMode(state, playerId, facilityId, paymentMode);
        }

        public ValidationResult ValidateFacility(GameState state, int playerId, string facilityId)
        {
            return WithReadOnlyQuery(state, playerId, null, q => ValidateFacilityCore(state, playerId, facilityId, q));
        }

        private ValidationResult ValidateFacilityCore(GameState state, int playerId, string facilityId, ReadOnlyQuery query)
        {
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }

            var player = state.FindPlayer(playerId);
            if (player == null)
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidPlayer, "建设玩家不存在。");
            }

            FacilityCardDefinition facility;
            if (!(query == null
                ? FacilityCardDatabase.TryGet(state, facilityId, out facility)
                : query.TryGetFacility(facilityId, out facility)))
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "未知设施牌。");
            }

            var selected = state.ItemZones.Items.Find(item => item.ItemId == facilityId);
            bool stored = selected != null && FacilityBuildCandidateQuery.IsActiveStoredFacility(state, state.ItemZones.Zones.Find(z => z.ZoneId == selected.ZoneId), playerId);
            bool granted = selected != null && query != null && query.IsAuthorizedSource(selected.ItemId);
            bool inSupply = selected == null
                ? (query == null ? state.Decks.FacilitySupply.Contains(facility.FacilityId) : query.SupplyContains(facility.FacilityId))
                : state.ItemZones.Zones.Find(z => z.ZoneId == selected.ZoneId)?.TemplateId == "core.zone.facility_supply_slot" && FacilityLayerQuery.IsSupplyTop(state, selected.ItemId);
            if (!stored && !inSupply && !granted)
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "设施供应区没有这张设施牌。");
            }

            if (FacilityCardDatabase.PlayerHasBuiltUniqueFacility(state, player, facility, query))
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "该唯一设施已经建设过。");
            }

            return ValidationResult.Success;
        }

        public ValidationResult ValidateCityBoardSlot(
            GameState state,
            int playerId,
            string facilityId,
            int cityBoardSlotIndex)
        {
            return WithReadOnlyQuery(state, playerId, null, q => ValidateCityBoardSlotCore(state, playerId, facilityId, cityBoardSlotIndex, q));
        }

        private ValidationResult ValidateCityBoardSlotCore(
            GameState state, int playerId, string facilityId, int cityBoardSlotIndex, ReadOnlyQuery query)
        {
            var facilityValidation = ValidateFacilityCore(state, playerId, facilityId, query);
            if (!facilityValidation.IsValid)
            {
                return facilityValidation;
            }

            if (cityBoardSlotIndex < 0 || cityBoardSlotIndex >= CityBoardSlotCount)
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "城市面板槽位无效。");
            }

            if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state))
                return (query == null
                    ? facilityQueries.ResolveSlots(state, playerId, facilityId).Any(c => c.SlotIndex == cityBoardSlotIndex)
                    : query.HasLegalCityBoardSlot(facilityId, cityBoardSlotIndex))
                    ? ValidationResult.Success : ValidationResult.Failure(CommandErrorCode.OccupiedSlot, "城市面板槽位不可用。");
            if (HasFacilityAtCityBoardSlot(state, playerId, cityBoardSlotIndex, query))
            {
                return ValidationResult.Failure(CommandErrorCode.OccupiedSlot, "城市面板槽位已被占用。");
            }

            return ValidationResult.Success;
        }

        public ValidationResult ValidatePaymentMode(
            GameState state,
            int playerId,
            string facilityId,
            string paymentMode)
        {
            return WithReadOnlyQuery(state, playerId, null, q => ValidatePaymentModeCore(state, playerId, facilityId, paymentMode, q));
        }

        private ValidationResult ValidatePaymentModeCore(
            GameState state, int playerId, string facilityId, string paymentMode, ReadOnlyQuery query)
        {
            var facilityValidation = ValidateFacilityCore(state, playerId, facilityId, query);
            if (!facilityValidation.IsValid)
            {
                return facilityValidation;
            }

            var normalized = NormalizePaymentMode(paymentMode);
            if (normalized != PaymentModeAuto &&
                normalized != PaymentModeResources &&
                normalized != PaymentModeGold)
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "建设支付方式无效。");
            }

            var player = state.FindPlayer(playerId);
            var facility = query == null ? FacilityCardDatabase.Get(state, facilityId) : query.GetFacility(facilityId);

            var effectiveResourceCost = buildCostService.GetEffectiveResourceCost(state, player, facility, query);
            if (string.IsNullOrEmpty(ResolvePaymentMode(state, player, facility, effectiveResourceCost, normalized)))
            {
                var reason = normalized == PaymentModeResources
                    ? "资源不足，无法按所选方式建设该设施。"
                    : normalized == PaymentModeGold
                        ? "金券不足，无法按所选方式建设该设施。"
                        : "资源或金券不足，无法建设该设施。";
                return ValidationResult.Failure(CommandErrorCode.InsufficientResource, reason);
            }

            return ValidationResult.Success;
        }

        public ResourceSet GetEffectiveResourceCost(GameState state, int playerId, string facilityId)
        {
            return WithReadOnlyQuery(state, playerId, null, q => GetEffectiveResourceCostCore(state, playerId, facilityId, q));
        }

        private ResourceSet GetEffectiveResourceCostCore(GameState state, int playerId, string facilityId, ReadOnlyQuery query)
        {
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }

            var player = state.FindPlayer(playerId);
            var facility = query == null ? FacilityCardDatabase.Get(state, facilityId) : query.GetFacility(facilityId);
            if (player == null || facility == null)
            {
                return new ResourceSet();
            }

            return buildCostService.GetEffectiveResourceCost(state, player, facility, query);
        }

        public static int FindFirstEmptyCityBoardSlot(GameState state, int playerId)
        {
            if (state == null)
            {
                return -1;
            }

            for (var i = 0; i < CityBoardSlotCount; i++)
            {
                if (!IsCityBoardSlotOccupied(state, playerId, i))
                {
                    return i;
                }
            }

            return -1;
        }

        internal static string ResolvePaymentMode(GameState state, PlayerState player, FacilityCardDefinition facility, ResourceSet effectiveResourceCost, string paymentMode)
        {
            string normalized = NormalizePaymentMode(paymentMode);
            if ((normalized == PaymentModeResources || normalized == PaymentModeAuto) && YC.Domain.Effects.ResourceEffectExecutor.CanPayWithStoredMarkers(state, player.PlayerId, effectiveResourceCost)) return PaymentModeResources;
            return ResolvePaymentMode(player, facility, effectiveResourceCost, paymentMode);
        }
        internal static string ResolvePaymentMode(
            PlayerState player,
            FacilityCardDefinition facility,
            ResourceSet effectiveResourceCost,
            string paymentMode)
        {
            var normalized = NormalizePaymentMode(paymentMode);
            if (normalized == PaymentModeResources)
            {
                return player.Resources.CanPay(effectiveResourceCost) ? PaymentModeResources : string.Empty;
            }

            if (normalized == PaymentModeGold)
            {
                return player.Resources.GoldVoucher >= facility.GoldVoucherCost ? PaymentModeGold : string.Empty;
            }

            if (normalized != PaymentModeAuto)
            {
                return string.Empty;
            }

            if (player.Resources.CanPay(effectiveResourceCost))
            {
                return PaymentModeResources;
            }

            return player.Resources.GoldVoucher >= facility.GoldVoucherCost ? PaymentModeGold : string.Empty;
        }

        private static string NormalizePaymentMode(string paymentMode)
        {
            return string.IsNullOrEmpty(paymentMode)
                ? PaymentModeAuto
                : paymentMode.Trim().ToLowerInvariant();
        }

        private static bool IsCityBoardSlotOccupied(GameState state, int playerId, int cityBoardSlotIndex)
        {
            return HasFacilityAtCityBoardSlot(state, playerId, cityBoardSlotIndex);
        }

        private static bool HasFacilityAtCityBoardSlot(GameState state, int playerId, int cityBoardSlotIndex)
        {
            return HasFacilityAtCityBoardSlot(state, playerId, cityBoardSlotIndex, null);
        }

        private static bool HasFacilityAtCityBoardSlot(GameState state, int playerId, int cityBoardSlotIndex, ReadOnlyQuery query)
        {
            var facilities = query == null ? state.Map.Facilities.ToArray() : query.GetFacilities();
            for (var i = 0; i < facilities.Length; i++)
            {
                var placement = facilities[i];
                if (placement.PlayerId == playerId &&
                    placement.CityBoardSlotIndex == cityBoardSlotIndex)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>在一次同步只读查询内按首次触达顺序共享投影；回调不得修改状态，结束后门面失效。</summary>
        public TResult WithReadOnlyQuery<TResult>(
            GameState state, int playerId, string[] observedSupplyOrNull, Func<ReadOnlyQuery, TResult> read)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (read == null) throw new ArgumentNullException(nameof(read));
            using var projections = ReadOnlyStateQueryScope.Begin(state);
            using var payments = YC.Domain.Effects.ResourcePaymentCostPreview.BeginReadOnlyStoredMarkerQuery(state);
            var query = new ReadOnlyQuery(this, state, playerId, observedSupplyOrNull);
            try { return read(query); }
            finally { query.Close(); }
        }

        public sealed class ReadOnlyQuery
        {
            private readonly BuildFacilityService service;
            private readonly GameState state;
            private readonly int playerId;
            private readonly Dictionary<string, FacilityCardDefinition> definitions =
                new Dictionary<string, FacilityCardDefinition>(StringComparer.Ordinal);
            private string[] supply;
            private FacilityPlacement[] facilities;
            private string[] builtFacilityIds;
            private int builtColorCount;
            private bool hasBuiltColorCount;
            private bool open = true;
            private FacilityBuiltFacts builtFacts;
            private HashSet<string> authorizedSourceIds;
            private bool? hasSlotRuleSources;
            private IReadOnlyList<FacilityCellLayerSnapshot> cachedEmptyCells;
            private readonly Dictionary<string, ResourceSet> effectiveCosts =
                new Dictionary<string, ResourceSet>(StringComparer.Ordinal);
            private readonly Dictionary<string, IReadOnlyList<FacilityBuildSlotCandidate>> facilitySlots =
                new Dictionary<string, IReadOnlyList<FacilityBuildSlotCandidate>>(StringComparer.Ordinal);

            internal ReadOnlyQuery(BuildFacilityService service, GameState state, int playerId, string[] observedSupply)
            {
                this.service = service;
                this.state = state;
                this.playerId = playerId;
                supply = observedSupply;
            }

            public ValidationResult ValidateFacility(string rawFacilityId)
            {
                EnsureOpen();
                return service.ValidateFacilityCore(state, playerId, rawFacilityId, this);
            }

            public ValidationResult ValidateCityBoardSlot(string rawFacilityId, int slotIndex)
            {
                EnsureOpen();
                return service.ValidateCityBoardSlotCore(state, playerId, rawFacilityId, slotIndex, this);
            }

            // 仅在已有同步只读作用域内复用真实built/slot事实；Close后不可访问。
            public ValidationResult ValidatePaidPlacement(string facilityId, int slot)
            {
                EnsureOpen();
                return service.ValidatePaidPlacementCore(state, playerId, facilityId, slot, this);
            }

            public IReadOnlyList<FacilityBuildSlotCandidate> GetLegalCityBoardSlots(string itemId)
            {
                EnsureOpen();
                // 同一次同步只读作用域固定state/player；按真实实例区分，不跨查询保留授权或层序。
                // ResolveSlots的输入不含单个槽号，一次已求出完整集合；最终执行仍走即时复验。
                if (!facilitySlots.TryGetValue(itemId, out var slots))
                {
                    if (!hasSlotRuleSources.HasValue)
                        hasSlotRuleSources = service.facilityQueries.TryGetHasSlotRuleSources(state, playerId);
                    slots = hasSlotRuleSources == false
                        ? service.facilityQueries.ResolveEmptySlotsFast(state, playerId, itemId, ref cachedEmptyCells)
                        : service.facilityQueries.ResolveSlots(state, playerId, itemId);
                    facilitySlots.Add(itemId, slots);
                }
                return slots;
            }

            internal bool HasLegalCityBoardSlot(string itemId, int slotIndex)
            {
                var slots = GetLegalCityBoardSlots(itemId);
                return slots.Any(candidate => candidate.SlotIndex == slotIndex);
            }

            public ValidationResult ValidatePaymentMode(string rawFacilityId, string paymentMode)
            {
                EnsureOpen();
                return service.ValidatePaymentModeCore(state, playerId, rawFacilityId, paymentMode, this);
            }

            public ResourceSet GetEffectiveResourceCost(string rawFacilityId)
            {
                EnsureOpen();
                var key = rawFacilityId ?? string.Empty;
                if (!effectiveCosts.TryGetValue(key, out var cost))
                {
                    cost = service.GetEffectiveResourceCostCore(state, playerId, rawFacilityId, this);
                    effectiveCosts.Add(key, cost);
                }
                return cost;
            }

            internal bool IsAuthorizedSource(string itemId)
            {
                EnsureOpen();
                if (authorizedSourceIds == null) authorizedSourceIds = new HashSet<string>(
                    service.facilityQueries.ResolveAuthorizedSources(state, playerId, "supply", "").Select(a => a.ItemId), StringComparer.Ordinal);
                return authorizedSourceIds.Contains(itemId);
            }
            internal bool SupplyContains(string facilityId)
            {
                EnsureOpen();
                if (supply == null) supply = state.Decks.FacilitySupply.ToArray();
                return Array.IndexOf(supply, facilityId) >= 0;
            }

            internal FacilityPlacement[] GetFacilities()
            {
                EnsureOpen();
                return facilities ?? (facilities = state.Map.Facilities.ToArray());
            }

            public bool HasBuiltUnique(FacilityCardDefinition facility)
            {
                EnsureOpen();
                return FacilityCardDatabase.PlayerHasBuiltUniqueFacility(state, state.FindPlayer(playerId), facility, this);
            }
            internal string[] GetBuiltFacilityIds(PlayerState player)
            {
                EnsureOpen();
                return builtFacilityIds ?? (builtFacilityIds = YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state)
                    ? (builtFacts ?? (builtFacts = service.facilityQueries.ResolveBuiltFacts(state, playerId))).ItemIds.ToArray()
                    : player.BuiltFacilityIds.ToArray());
            }

            internal bool TryGetFacility(string rawFacilityId, out FacilityCardDefinition facility)
            {
                EnsureOpen();
                var key = rawFacilityId ?? string.Empty;
                if (!definitions.TryGetValue(key, out facility))
                {
                    FacilityCardDatabase.TryGet(state, rawFacilityId, out facility);
                    definitions.Add(key, facility);
                }
                return facility != null;
            }

            internal FacilityCardDefinition GetFacility(string rawFacilityId)
            {
                TryGetFacility(rawFacilityId, out var facility);
                return facility;
            }

            internal int GetBuiltColorCount(PlayerState player)
            {
                EnsureOpen();
                if (!hasBuiltColorCount)
                {
                    builtColorCount = FacilityBuildCostService.CountBuiltColors(state, player, this);
                    hasBuiltColorCount = true;
                }
                return builtColorCount;
            }

            internal void Close() { open = false; }

            private void EnsureOpen()
            {
                if (!open) throw new InvalidOperationException("设施只读查询作用域已结束。");
            }
        }

        private sealed class NoEntryEffectResolver : IFacilityEntryEffectResolver
        {
            public void Resolve(GameState state, PlayerState player, FacilityCardDefinition facility, int cityBoardSlotIndex)
            {
                // 生产路径由 FacilityEntryEffectExecutor 负责；该实现只保留
                // 旧 Build API 的构造兼容性，不会被 Effect-tree 建设调用。
            }
        }
    }
}
