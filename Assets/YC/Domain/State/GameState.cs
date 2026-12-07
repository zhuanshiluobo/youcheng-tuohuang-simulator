using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using YC.Domain.CityStyles;
using YC.Domain.Rules;
using YC.Domain.SpecialActions;
using YC.Domain.Items;
using YC.Domain.Cards;

namespace YC.Domain.State
{
    [Serializable]
    public sealed class GameState
    {
        public string GameId = string.Empty;
        public int EntitySchemaVersion = GameProtocolVersions.Entity;
        public ItemZoneRuntimeState ItemZones = new ItemZoneRuntimeState();
        public List<CharacterUseRuntimeState> CharacterUses = new List<CharacterUseRuntimeState>();
        public List<CoverSlotState> CharacterCoverSlots = new List<CoverSlotState>();
        public List<FacilityCharacterBindingState> FacilityCharacterBindings = new List<FacilityCharacterBindingState>();
        public List<YC.Domain.Influence.InfluenceLockState> InfluenceLocks = new List<YC.Domain.Influence.InfluenceLockState>();
        public List<CharacterActionRoundPermission> CharacterActionRoundPermissions = new List<CharacterActionRoundPermission>();
        public string ContentPackHash = string.Empty;
        public GameRuleConfiguration RuleConfiguration;
        public GameSetupRecipe SetupRecipe;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public PreparationRuntimeState PreparationRuntime;
        public EntrepreneurSetupState EntrepreneurSetup;
        public GameContentDefinitions ContentDefinitions;
        public GamePhase Phase = GamePhase.Setup;
        public int Round = 0;
        public int MaxRounds = 8;
        public int StartPlayerId = -1;
        public int LastFederalCouncilBuilderThisRoundPlayerId = -1;
        public int CurrentPlayerId = -1;
        public int ActionRound = 0;
        public bool UseSeatTurnOrder;
        public List<int> LaunchPlayerOrder = new List<int>();
        public string MapId = string.Empty;
        public int EventDeckSeed = YC.Domain.Cards.EventDeckService.DefaultSeed;
        // null 表示旧档没有可恢复的随机游标，不能据此重新播种或重洗。
        public GameplayRandomState RandomRuntime;
        public List<PlayerState> Players = new List<PlayerState>();
        public MapRuntimeState Map = new MapRuntimeState();
        public DeckRuntimeState Decks = new DeckRuntimeState();
        public GameBoxState GameBox = new GameBoxState();
        public PendingChoiceState PendingChoice;
        public PendingCardSessionState PendingCardSession;
        public PendingCharacterEffectState PendingCharacterEffect;
        public PendingSpecialActionState PendingSpecialAction;
        public List<DelayedCharacterEffectState> DelayedCharacterEffects = new List<DelayedCharacterEffectState>();
        public FinalScoringState FinalScoring;
        public List<GameLogEntry> Logs = new List<GameLogEntry>();
        public EffectRuntimeState EffectRuntime = new EffectRuntimeState();

        // 仅供封闭物品转移预检、历史收据重演及实体工厂的物品/区域创建事务。
        // 写集完整脱离；规则历史等其它字段只读借用，预览不得发布或交给规则处理器。
        // 普通深克隆及事务执行/提交仍使用GameStateCloneService。
        internal GameState CreateItemTransferPreview()
        {
            using var diagnostic=GameStateCloneService.MeasureDiagnostic("transfer.preview");
            var preview=(GameState)MemberwiseClone();
            preview.ItemZones=GameStateCloneService.DeepClone(ItemZones);
            preview.CharacterUses=GameStateCloneService.DeepClone(CharacterUses);
            preview.CharacterCoverSlots=GameStateCloneService.DeepClone(CharacterCoverSlots);
            preview.FacilityCharacterBindings=GameStateCloneService.DeepClone(FacilityCharacterBindings);
            // Bind只改这三组兼容投影对象；不能让其闭包重新绑定到原状态。
            preview.Players=GameStateCloneService.DeepClone(Players);
            preview.Map=GameStateCloneService.DeepClone(Map);
            preview.Decks=GameStateCloneService.DeepClone(Decks);
            ItemZoneLegacyProjection.Bind(preview);
            return preview;
        }

        // 兼容后续内核代码的语义名称；真正的持久化字段只有 EffectRuntime。
        public EffectRuntimeState EffectRuntimeState
        {
            get { return EffectRuntime; }
            set { EffectRuntime = value; }
        }

        public PlayerState FindPlayer(int playerId)
        {
            return Players.Find(player => player.PlayerId == playerId);
        }

        public bool HasPendingChoice()
        {
            return (PendingChoice != null && PendingChoice.IsValid()) ||
                   (PendingCardSession != null && PendingCardSession.IsValid()) ||
                     (PendingCharacterEffect != null && PendingCharacterEffect.IsValid()) ||
                     (PendingSpecialAction != null && PendingSpecialAction.IsValid(this)) ||
                     HasOpenActionableInteraction();
        }

        public bool HasPendingChoiceForActiveOperation()
        {
            if (EffectRuntime?.CurrentOperationContext != null) return HasPendingChoiceForCommand(EffectRuntime.CurrentOperationContext);
            if (PendingChoice != null && PendingChoice.IsValid() || PendingCardSession != null && PendingCardSession.IsValid() ||
                PendingCharacterEffect != null && PendingCharacterEffect.IsValid() || PendingSpecialAction != null && PendingSpecialAction.IsValid(this)) return true;
            return EffectRuntime?.InteractionRequests?.Exists(request => request.Status == "open" && !request.IsInternalMainlineInteraction() &&
                !(RuleConfiguration?.PlayerStageSchedulingMode == YC.Domain.Rules.PlayerStageSchedulingMode.Concurrent &&
                    YC.Domain.Effects.EffectTreeExecutor.TryFindDeferredResponse(this, request.OwnerEffectId, out var response) && (response.ProtocolVersion == 0 || response.IsBypass))) == true;
        }
        public bool HasPendingChoiceForCommand(OperationCommandContext context)
        {
            if (PendingChoice != null && PendingChoice.IsValid() || PendingCardSession != null && PendingCardSession.IsValid() ||
                PendingCharacterEffect != null && PendingCharacterEffect.IsValid() || PendingSpecialAction != null && PendingSpecialAction.IsValid(this)) return true;
            return EffectRuntime?.InteractionRequests?.Exists(request => YC.Domain.Effects.EffectTreeExecutor.BlocksCommand(this, request, context)) == true;
        }

        /// <summary>
        /// 返回会阻止玩家提交普通行动的开放交互。
        /// 回合主链完成请求是执行器内部 blocker，由 EndAction/主链服务消费，不能
        /// 被表现层或普通命令守卫当成待选择项。
        /// </summary>
        public bool HasOpenActionableInteraction()
        {
            if (EffectRuntime == null || EffectRuntime.InteractionRequests == null) return false;
            for (int i = 0; i < EffectRuntime.InteractionRequests.Count; i++)
            {
                InteractionRequest request = EffectRuntime.InteractionRequests[i];
                if (request != null && request.Status == "open" && !request.IsInternalMainlineInteraction())
                {
                    return true;
                }
            }

            return false;
        }

        public bool HasOpenInteraction()
        {
            if (EffectRuntime == null || EffectRuntime.InteractionRequests == null) return false;
            for (int i = 0; i < EffectRuntime.InteractionRequests.Count; i++)
            {
                InteractionRequest request = EffectRuntime.InteractionRequests[i];
                if (request != null && request.Status == "open") return true;
            }

            return false;
        }
    }

    [Serializable]
    public sealed class PendingSpecialActionState
    {
        public string SessionId = string.Empty;
        public int PlayerId;
        public string SpecialActionId = string.Empty;
        public string DeclarationMarkerId = string.Empty;
        public string SourceCommandId = string.Empty;
        public string Step = string.Empty;
        public int RemainingRepetitions;
        public string TraversedRouteId = string.Empty;
        public int PaidOriginium;
        public int PaidOriginiumShard;
        public int PaidIron;
        public int PaidGoldVoucher;
        public List<string> ResolvedTargetIds = new List<string>();

        public bool IsValid()
        {
            var definition = SpecialActionDatabase.Get(SpecialActionId);
            return !string.IsNullOrEmpty(SessionId) &&
                   PlayerId > 0 &&
                   definition != null &&
                   !string.IsNullOrEmpty(DeclarationMarkerId) &&
                   SpecialActionPendingSteps.IsCompatible(definition.EffectKind, Step);
        }

        public bool IsValid(GameState state)
        {
            if (!IsValid() || state == null)
            {
                return false;
            }

            var definition = SpecialActionDatabase.Get(SpecialActionId);
            var player = state.FindPlayer(PlayerId);
            var declaration = FindDeclaration(player, DeclarationMarkerId);
            if (definition == null || declaration == null ||
                declaration.CityStyleId != definition.CityStyleId ||
                declaration.UnlockedSpecialActionId != definition.SpecialActionId ||
                !IsActivatedMarkerArea(definition, declaration))
            {
                return false;
            }

            switch (Step)
            {
                case SpecialActionPendingSteps.AwaitMilitaryTargets:
                case SpecialActionPendingSteps.AwaitMobilizationTarget:
                    return RemainingRepetitions == 0;

                case SpecialActionPendingSteps.AwaitFreeMoveTarget:
                    return definition.EffectKind == SpecialActionEffectKind.CompositePowerMove
                        ? RemainingRepetitions == 1 && HasCompositePayment()
                        : RemainingRepetitions > 0 && RemainingRepetitions <= definition.FreeMoveCount;

                case SpecialActionPendingSteps.AwaitMoveEvent:
                    return !string.IsNullOrEmpty(TraversedRouteId) &&
                           (definition.EffectKind == SpecialActionEffectKind.CompositePowerMove
                               ? RemainingRepetitions == 0 && HasCompositePayment()
                               : RemainingRepetitions >= 0 && RemainingRepetitions < definition.FreeMoveCount);

                case SpecialActionPendingSteps.AwaitRouteInfluence:
                    return definition.EffectKind == SpecialActionEffectKind.CompositePowerMove &&
                           RemainingRepetitions == 0 &&
                           !string.IsNullOrEmpty(TraversedRouteId) &&
                           HasCompositePayment();

                default:
                    return false;
            }
        }

        private bool HasCompositePayment()
        {
            return PaidOriginium >= 0 &&
                   PaidIron >= 0 &&
                   PaidOriginium + PaidIron == 3 &&
                   PaidOriginiumShard == 1;
        }

        private static CityStyleDeclarationState FindDeclaration(PlayerState player, string markerId)
        {
            if (player == null || player.DeclaredCityStyles == null)
            {
                return null;
            }

            for (var i = 0; i < player.DeclaredCityStyles.Count; i++)
            {
                var declaration = player.DeclaredCityStyles[i];
                if (declaration != null && declaration.InfluenceMarkerId == markerId)
                {
                    return declaration;
                }
            }

            return null;
        }

        private static bool IsActivatedMarkerArea(
            SpecialActionDefinition definition,
            CityStyleDeclarationState declaration)
        {
            if (definition.Level < 2)
            {
                return declaration.MarkerArea == CityStyleMarkerAreas.Used;
            }

            if (declaration.MarkerArea == SpecialActionMarkerAreas.UsedFromTwo)
            {
                return declaration.RemainingSpecialActionUses >= 2;
            }

            if (declaration.MarkerArea == SpecialActionMarkerAreas.UsedFromOne)
            {
                return declaration.RemainingSpecialActionUses == 1;
            }

            return declaration.MarkerArea == CityStyleMarkerAreas.Used &&
                   declaration.RemainingSpecialActionUses > 0;
        }
    }

    [Serializable]
    public sealed class PendingCharacterEffectState
    {
        public string ChoiceType = string.Empty;
        public int PlayerId;
        public string CardId = string.Empty;
        public string SourceCommandId = string.Empty;
        public List<string> RemainingCardIds = new List<string>();
        public List<string> ResolvedCardIds = new List<string>();
        public List<string> OptionIds = new List<string>();
        public bool ResolveTinManStrategyAfterRecall;
        public bool ResolveTinManTacticAfterStrategy;
        public bool TinManPurchasePureOriginium12;
        public bool TinManPurchasePureOriginium15;
        public string RemainingEffectMode = string.Empty;
        public bool IsSecondEffect;

        public bool IsValid()
        {
            return PlayerId > 0 &&
                   !string.IsNullOrEmpty(ChoiceType) &&
                   !string.IsNullOrEmpty(CardId) &&
                   OptionIds != null &&
                   OptionIds.Count > 0 &&
                   (ChoiceType != YC.Domain.Cards.CharacterPendingChoiceTypes.TinManDiscard ||
                    (RemainingCardIds != null && RemainingCardIds.Count > 0));
        }
    }

    [Serializable]
    public sealed class DelayedCharacterEffectState
    {
        public string EffectType = string.Empty;
        public int PlayerId;
        public string CardId = string.Empty;
    }

    [Serializable]
    public sealed class MainActionBudgetBatch
    {
        public int Remaining;
        // 空集合表示该批额度可用于所有主要行动。
        public List<string> AllowedActionTypes = new List<string>();
    }

    [Serializable]
    public sealed class PlayerState
    {
        public int PlayerId;
        public string Name = string.Empty;
        public PlayerColor Color;
        public int Score;
        public int LegacyInfluenceSupply = 30;
        [NonSerialized] private GameState itemZoneState;
        public int InfluenceSupply
        {
            get => itemZoneState == null ? LegacyInfluenceSupply : itemZoneState.ItemZones.Items.FindAll(item => item.TypeId == "core.player_marker" && item.OwnerSubject.PlayerId == PlayerId && itemZoneState.ItemZones.Zones.Find(zone => zone.ZoneId == item.ZoneId)?.TemplateId == "core.zone.player_supply").Count;
            set { if (itemZoneState != null) throw new InvalidOperationException("legacy_position_write_rejected: InfluenceSupply"); LegacyInfluenceSupply = value; }
        }
        public bool LegacyHasScoreTrackMarker;
        public bool HasScoreTrackMarker
        {
            get => itemZoneState == null ? LegacyHasScoreTrackMarker : itemZoneState.ItemZones.Items.Exists(item => item.OwnerSubject.PlayerId == PlayerId && itemZoneState.ItemZones.Zones.Find(zone => zone.ZoneId == item.ZoneId)?.TemplateId == "core.zone.score_track");
            set { if (itemZoneState != null) throw new InvalidOperationException("legacy_position_write_rejected: HasScoreTrackMarker"); LegacyHasScoreTrackMarker = value; }
        }
        public string LegacyCityLocationId = string.Empty;
        public string CityLocationId
        {
            get
            {
                if (itemZoneState == null) return LegacyCityLocationId;
                var city = itemZoneState.ItemZones.Items.Find(item => item.PhysicalKind == ItemPhysicalKind.MobileCity && item.OwnerSubject.PlayerId == PlayerId);
                var zone = city == null ? null : itemZoneState.ItemZones.Zones.Find(value => value.ZoneId == city.ZoneId);
                var location = zone == null ? null : itemZoneState.ItemZones.Zones.Find(value => value.ZoneId == zone.ParentId);
                return location?.TemplateId == "core.zone.map_location" ? location.LocalZoneId : string.Empty;
            }
            set { if (itemZoneState != null) throw new InvalidOperationException("legacy_position_write_rejected: CityLocationId"); LegacyCityLocationId = value ?? string.Empty; }
        }
        public bool HasMovedCityThisRound;
        public bool HasCollectedResourcesThisRound;
        public int ResourceCollectionStartGoldVoucher = -1;
        public bool ActedMainActionThisTurn;
        public int RemainingMainActionsThisTurn = 1;
        public int RestrictedMainActionsThisTurn;
        // null 表示旧存档，按旧的总数与限制计数迁移。
        public List<MainActionBudgetBatch> MainActionBudgetBatches;
        public int CompletedMainActionsThisTurn;
        public bool UsedCharacterThisRound;
        public bool UsedCharacterThisTurn;
        public bool CharacterCardLockedThisTurn;
        public ResourceSet Resources = new ResourceSet();
        public LegacyPositionList<string> HandCardIds = new LegacyPositionList<string>();
        public LegacyPositionList<string> DiscardCardIds = new LegacyPositionList<string>();
        public LegacyPositionList<string> BuiltFacilityIds = new LegacyPositionList<string>();
        public List<CityStyleDeclarationState> DeclaredCityStyles = new List<CityStyleDeclarationState>();
        public List<string> UsedSpecialActionIdsThisRound = new List<string>();
        public string LegacyCoveredCharacterCardId = string.Empty;
        public string CoveredCharacterCardId
        {
            get => itemZoneState == null ? LegacyCoveredCharacterCardId : ItemZoneLegacyProjection.Cards(itemZoneState, "covered", PlayerId).Find(_ => true) ?? string.Empty;
            set { if (itemZoneState != null) throw new InvalidOperationException("legacy_position_write_rejected: CoveredCharacterCardId"); LegacyCoveredCharacterCardId = value ?? string.Empty; }
        }
        internal void BindItemZones(GameState state, bool clearLegacy)
        {
            if (!clearLegacy && (LegacyInfluenceSupply != 0 || LegacyHasScoreTrackMarker || !string.IsNullOrEmpty(LegacyCityLocationId) || !string.IsNullOrEmpty(LegacyCoveredCharacterCardId)))
                throw new InvalidOperationException("legacy_position_write_rejected: PlayerState");
            itemZoneState = state;
            LegacyInfluenceSupply = 0;
            LegacyCityLocationId = string.Empty;
            LegacyCoveredCharacterCardId = string.Empty;
            LegacyHasScoreTrackMarker = false;
        }
    }

    [Serializable]
    public sealed class CityStyleDeclarationState
    {
        public string DeclarationId = string.Empty;
        public string CityStyleItemId = string.Empty;
        public string InfluenceMarkerId = string.Empty;
        public string CityStyleId = string.Empty;
        public string LegacyMarkerArea = "declared";
        public string UnlockedSpecialActionId = string.Empty;
        public int LegacyRemainingSpecialActionUses;
        [NonSerialized] private GameState itemZoneState;
        [NonSerialized] internal string ProjectedCurrentMarkerItemId;
        public string GetCurrentMarkerItemId()
        {
            if (itemZoneState == null) return ProjectedCurrentMarkerItemId ?? InfluenceMarkerId;
            if (ProjectedCurrentMarkerItemId != null) return GetActualMarkerArea().Length == 0 ? "" : ProjectedCurrentMarkerItemId;
            return YC.Domain.Effects.UsageTracks.DeclarationMarker(itemZoneState, this)?.ItemId ?? "";
        }
        public string MarkerArea { get => itemZoneState == null ? LegacyMarkerArea : GetActualMarkerArea();
            set { if (itemZoneState != null) throw new InvalidOperationException("legacy_position_write_rejected: city_style_marker"); LegacyMarkerArea = value; } }
        public int RemainingSpecialActionUses { get => itemZoneState == null ? LegacyRemainingSpecialActionUses : MarkerArea == "2" || MarkerArea == "used_from_2" ? 2 : MarkerArea == "1" || MarkerArea == "unused" || MarkerArea == "used_from_1" ? 1 : 0;
            set { if (itemZoneState != null) throw new InvalidOperationException("legacy_position_write_rejected: city_style_marker"); LegacyRemainingSpecialActionUses = value; } }
        private string GetActualMarkerArea()
        {
            foreach (var player in itemZoneState.Players)
            {
                int index = 0;
                foreach (var declaration in player.DeclaredCityStyles)
                {
                    if (declaration.CityStyleId != CityStyleId) continue;
                    if (ReferenceEquals(declaration, this))
                    {
                        if (ProjectedCurrentMarkerItemId != null)
                        {
                            var projected = itemZoneState.ItemZones.Items.Find(i => i.ItemId == ProjectedCurrentMarkerItemId);
                            var projectedZone = projected == null ? null : itemZoneState.ItemZones.Zones.Find(z => z.ZoneId == projected.ZoneId);
                            if (projected?.TypeId != "core.player_marker" || projected.OwnerSubject?.Kind != YC.Domain.Items.ItemSubjectKind.Player ||
                                projected.OwnerSubject.PlayerId != player.PlayerId || projectedZone?.ParentId != CityStyleItemId ||
                                projectedZone.TemplateId != "core.zone.board_marker_track") return "";
                            bool declarationArea = projectedZone.LocalZoneId == "declaration_" + player.PlayerId + "_" + index;
                            var carrier = itemZoneState.ItemZones.Items.Find(item => item.ItemId == CityStyleItemId);
                            bool usageArea = index == 0 && carrier != null && itemZoneState.ContentDefinitions?.UsageTracks?.Any(track =>
                                track.DefinitionId == carrier.DefinitionId && YC.Domain.Items.PlayerMarkerTrackPolicy.IsUsageArea(projectedZone, CityStyleItemId, track, player.PlayerId)) == true;
                            return declarationArea || usageArea ? projected.SlotId ?? "" : "";
                        }
                        // 首次宣告的初始化实例是历史凭证；当前权限/次数读取同域的真实成员。
                        var binding = index == 0 ? itemZoneState.EffectRuntime?.UsageTrackBindings?.SingleOrDefault(b =>
                            b.SourceItemId == CityStyleItemId && b.PlayerId == player.PlayerId) : null;
                        if (binding != null) return YC.Domain.Effects.UsageTracks.CurrentMarker(itemZoneState, binding)?.SlotId ?? "";
                        var marker = itemZoneState.ItemZones.Items.Find(i => i.ItemId == InfluenceMarkerId);
                        var zone = marker == null ? null : itemZoneState.ItemZones.Zones.Find(z => z.ZoneId == marker.ZoneId);
                        return zone?.ParentId == CityStyleItemId && zone.TemplateId == "core.zone.board_marker_track" &&
                            zone.LocalZoneId == "declaration_" + player.PlayerId + "_" + index ? marker.SlotId : "";
                    }
                    index++;
                }
            }
            return "";
        }
        public void BindItemZones(GameState state) { if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(state) && !string.IsNullOrEmpty(CityStyleItemId)) { itemZoneState = state; LegacyMarkerArea = "declared"; LegacyRemainingSpecialActionUses = 0; } }
        public List<string> UsedFacilityIds = new List<string>();
        public List<int> UsedCityBoardSlotIndexes = new List<int>();
    }

    [Serializable]
    public sealed class MapRuntimeState
    {
        public List<string> OpenLocationIds = new List<string>();
        public LegacyPositionList<string> RoadRouteIds = new LegacyPositionList<string>();
        public LegacyPositionList<string> RemovedFromGameCardIds = new LegacyPositionList<string>();
        public LegacyPositionList<InfluencePlacement> Influences = new LegacyPositionList<InfluencePlacement>();
        public int NextInfluenceInstanceSequence;
        public LegacyPositionList<FacilityPlacement> Facilities = new LegacyPositionList<FacilityPlacement>();
        public List<FacilityInstanceRuntimeState> FacilityInstances = new List<FacilityInstanceRuntimeState>();
        public LegacyPositionList<ResourceTokenState> ResourceTokens = new LegacyPositionList<ResourceTokenState>();
    }

    [Serializable]
    public sealed class RuleSubjectReference
    {
        public string SubjectType = string.Empty;
        public string InstanceId = string.Empty;
        public string DefinitionId = string.Empty;
        public int PlayerId = -1;

        public static RuleSubjectReference ForPlayer(int playerId)
        {
            return new RuleSubjectReference
            {
                SubjectType = "player",
                InstanceId = playerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PlayerId = playerId
            };
        }
    }

    [Serializable]
    public sealed class InfluenceSourceReference
    {
        public string Kind = string.Empty;
        public string SourceId = string.Empty;
        public RuleSubjectReference Subject = new RuleSubjectReference();
    }

    [Serializable]
    public sealed class InfluencePlacement
    {
        // influenceId 是影响力实例的唯一权威 ID；SlotId 只表示当前所在位置。
        public string InfluenceId = string.Empty;
        public int PlayerId;
        public string SlotId = string.Empty;
        public string LocationId = string.Empty;
        public string RouteId = string.Empty;
        public RuleSubjectReference OwnerSubject = new RuleSubjectReference();
        public InfluenceSourceReference Source = new InfluenceSourceReference();

        // 兼容迁移期调用方的命名，不作为额外持久化字段。
        public string InfluenceInstanceId
        {
            get { return InfluenceId; }
            set { InfluenceId = value ?? string.Empty; }
        }
    }

    [Serializable]
    public sealed class FacilityPlacement
    {
        public int PlayerId;
        public string FacilityCardId = string.Empty;
        public string ContentInstanceId = string.Empty;
        public string LocationId = string.Empty;
        public int CityBoardSlotIndex = -1;
    }

    /// <summary>
    /// 设施实例的权威运行态。牌面静态定义不进入这里；这里只保存可恢复的
    /// 实例身份、版本和最小业务状态。任何扩展字段都必须保持 DTO + List 形状。
    /// </summary>
    [Serializable]
    public sealed class FacilityInstanceRuntimeState
    {
        public int SchemaVersion = 1;
        public string ContentInstanceId = string.Empty;
        public string FacilityCardId = string.Empty;
        public int LegacyOwnerPlayerId = -1;
        public int LegacyCityBoardSlotIndex = -1;
        [NonSerialized] private GameState itemZoneState;
        public int OwnerPlayerId
        {
            get => itemZoneState == null ? LegacyOwnerPlayerId : itemZoneState.ItemZones.Items.Find(item => item.ItemId == ContentInstanceId)?.ControllerSubject.PlayerId ?? -1;
            set { RejectPositionWrite(); LegacyOwnerPlayerId = value; }
        }
        public int CityBoardSlotIndex
        {
            get
            {
                if (itemZoneState == null) return LegacyCityBoardSlotIndex;
                var item = itemZoneState.ItemZones.Items.Find(value => value.ItemId == ContentInstanceId);
                var zone = itemZoneState.ItemZones.Zones.Find(value => value.ZoneId == item?.ZoneId);
                return YC.Domain.Facilities.FacilityLayerQuery.CitySlot(itemZoneState, ContentInstanceId);
            }
            set { RejectPositionWrite(); LegacyCityBoardSlotIndex = value; }
        }
        internal void BindItemZones(GameState state, bool clearLegacy)
        {
            if (!clearLegacy && (LegacyOwnerPlayerId != -1 || LegacyCityBoardSlotIndex != -1)) throw new InvalidOperationException("legacy_position_write_rejected: FacilityInstances");
            LegacyOwnerPlayerId = -1;
            LegacyCityBoardSlotIndex = -1;
            itemZoneState = state;
        }
        private void RejectPositionWrite() { if (itemZoneState != null) throw new InvalidOperationException("legacy_position_write_rejected: FacilityInstances"); }
        public int ActivationCount;
        public int LastActivatedRound = -1;
        public bool CleanupMarkerRegistered;
        public List<string> AppliedBehaviorIds = new List<string>();
    }

    [Serializable]
    public sealed class ResourceTokenState
    {
        public string LocationId = string.Empty;
        public ResourceType ResourceType;
        public int Amount = 1;
    }

    [Serializable]
    public sealed class DeckRuntimeState
    {
        // 仅玩家只读投影使用公开的事件牌堆数量，不公开未翻开的牌或顺序。
        [NonSerialized, JsonIgnore] internal bool HasProjectedEventCounts;
        [NonSerialized, JsonIgnore] internal int ProjectedEventGreenCount;
        [NonSerialized, JsonIgnore] internal int ProjectedEventYellowCount;
        [NonSerialized, JsonIgnore] internal int ProjectedEventRedCount;
        public LegacyPositionList<string> CharacterDeck = new LegacyPositionList<string>();
        public LegacyPositionList<string> CharacterDiscard = new LegacyPositionList<string>();
        public LegacyPositionList<string> EventDeckGreen = new LegacyPositionList<string>();
        public LegacyPositionList<string> EventDeckYellow = new LegacyPositionList<string>();
        public LegacyPositionList<string> EventDeckRed = new LegacyPositionList<string>();
        public List<CardPoolState> CardPools = new List<CardPoolState>();
        public LegacyPositionList<string> FacilityDeck = new LegacyPositionList<string>();
        public LegacyPositionList<string> FacilitySupply = new LegacyPositionList<string>();
        public LegacyPositionList<string> CityStyleSupply = new LegacyPositionList<string>();
    }

    [Serializable]
    public sealed class PendingChoiceState
    {
        public string ChoiceId = string.Empty;
        public int PlayerId;
        public string ChoiceType = string.Empty;
        public string CardId = string.Empty;
        public string TargetId = string.Empty;
        public List<string> OptionIds = new List<string>();
        public string SourceCommandId = string.Empty;

        public bool IsValid()
        {
            return PlayerId > 0 &&
                   !string.IsNullOrEmpty(ChoiceType) &&
                   !string.IsNullOrEmpty(CardId) &&
                   OptionIds != null &&
                   OptionIds.Count > 0;
        }
    }

    [Serializable]
    public sealed class CardPoolState
    {
        public string PoolId = string.Empty;
        public LegacyPositionList<string> RemainingCardIds = new LegacyPositionList<string>();
    }

    [Serializable]
    public sealed class PendingCardSessionState
    {
        public string SessionId = string.Empty;
        public string ScenarioId = string.Empty;
        public string ChoiceType = string.Empty;
        public string PoolId = string.Empty;
        public string CardId = string.Empty;
        public int PlayerId;
        public string TargetId = string.Empty;
        public List<string> OptionIds = new List<string>();
        public string SourceCommandId = string.Empty;
        public List<StringKeyValuePair> ContextData = new List<StringKeyValuePair>();

        public bool IsValid()
        {
            return PlayerId > 0 &&
                   !string.IsNullOrEmpty(ScenarioId) &&
                   !string.IsNullOrEmpty(ChoiceType) &&
                   !string.IsNullOrEmpty(CardId) &&
                   OptionIds != null &&
                   OptionIds.Count > 0;
        }
    }

    [Serializable]
    public sealed class StringKeyValuePair
    {
        public string Key = string.Empty;
        public string Value = string.Empty;
    }

    public static class GameLogKinds
    {
        public const string CharacterSettlement = "character_settlement";
        public const string CharacterCover = "character_cover";
        public const string BuildFacility = "build_facility";
        public const string DeployInfluence = "deploy_influence";
        public const string DispatchInfluence = "dispatch_influence";
        public const string Explore = "explore";
        public const string MoveCity = "move_city";
        public const string CollectResource = "collect_resource";
        public const string DeclareCityStyle = "declare_city_style";
        public const string UseSpecialAction = "use_special_action";
        public const string EndAction = "end_action";
    }

    [Serializable]
    public sealed class GameLogEntry
    {
        public int Sequence;
        public string CommandId = string.Empty;
        public int PlayerId = -1;
        public string Visibility = "public";
        public string Kind = string.Empty;
        public string Message = string.Empty;
    }

    [Serializable]
    public sealed class FinalScoringState
    {
        public FinalScoringSessionState Session;
        public bool IsResolved;
        public List<FinalPlayerScoreState> PlayerScores = new List<FinalPlayerScoreState>();
        public List<FinalRegionScoreState> RegionScores = new List<FinalRegionScoreState>();
        public List<int> WinnerPlayerIds = new List<int>();
        public string TiebreakSummary = string.Empty;
    }

    [Serializable]
    public sealed class FinalPlayerScoreState
    {
        public int PlayerId;
        public int BaseScore;
        public int SpecialScore;
        public int RegionScore;
        public int ResourceScore;
        public int FacilityScore;
        public int CityStyleScore;
        public int TotalScore;
        public int GoldVoucherTiebreaker;
        public int PureOriginiumTiebreaker;
        public ResourceSet RemainingResources = new ResourceSet();
        public List<string> ControlledRegionIds = new List<string>();
    }

    [Serializable]
    public sealed class FinalRegionScoreState
    {
        public string RegionId = string.Empty;
        public int ScoreValue;
        public int ControllerPlayerId = -1;
        public List<PlayerInfluenceCountState> InfluenceCounts = new List<PlayerInfluenceCountState>();
    }

    [Serializable]
    public sealed class PlayerInfluenceCountState
    {
        public int PlayerId;
        public int Count;
    }
}
