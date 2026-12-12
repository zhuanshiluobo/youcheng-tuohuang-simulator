using System;
using System.Collections.Generic;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Events;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Items;
using System.Linq;

namespace YC.Application.Gameplay
{
    public sealed class BuildFacilityCommandHandler : IGameCommandHandler, IPreparedActionConfirmationProvider
    {
        public const string FacilityIdParameter = "facilityId";
        public const string CityBoardSlotIndexParameter = "cityBoardSlotIndex";
        public const string PaymentModeParameter = "paymentMode";
        public const string ExpectedSourceZoneIdParameter = "expectedSourceZoneId";
        public const string PaymentPreparationOwnerEffectIdParameter = "paymentPreparationOwnerEffectId";
        public const string ExpectedTopItemIdParameter = "expectedTopItemId";
        public const string ExpectedLayerDigestParameter = "expectedLayerDigest";
        public const string BeginEffectSelectionParameter = "beginEffectSelection";

        private readonly BuildFacilityService buildFacilityService;
        private readonly RoundAdvanceService roundAdvanceService;
        private readonly EffectRegistry effectRegistry;

        public BuildFacilityCommandHandler()
            : this(new BuildFacilityService(), new RoundAdvanceService(), null)
        {
        }

        public BuildFacilityCommandHandler(BuildFacilityService buildFacilityService, RoundAdvanceService roundAdvanceService)
            : this(buildFacilityService, roundAdvanceService, null)
        {
        }

        public BuildFacilityCommandHandler(
            BuildFacilityService buildFacilityService,
            RoundAdvanceService roundAdvanceService,
            EffectRegistry effectRegistry)
        {
            this.buildFacilityService = buildFacilityService ?? throw new ArgumentNullException(nameof(buildFacilityService));
            this.roundAdvanceService = roundAdvanceService ?? throw new ArgumentNullException(nameof(roundAdvanceService));
            this.effectRegistry = effectRegistry;
            if (effectRegistry != null)
            {
                effectRegistry.FacilityBuildCandidates.UseQueries(effectRegistry.FacilityBuildQueries);
                this.buildFacilityService.UseQueries(effectRegistry.FacilityBuildQueries);
            }
        }

        EffectRegistry IPreparedActionConfirmationProvider.PaymentRegistry => effectRegistry;

        bool IPreparedActionConfirmationProvider.IsPreparedActionConfirmation(GameState state, GameCommand command) =>
            effectRegistry != null && MainActionCommandGuard.IsPreparedActionConfirmation(state, command, effectRegistry);

        public bool CanHandle(GameCommand command)
        {
            return command != null && command.Kind == GameCommandKind.BuildFacility;
        }

        public CommandResult Handle(GameState state, GameCommand command)
            => HandleCore(state, command, commandOwnsWork: false);

        internal CommandResult HandleInCommandWork(GameState state, GameCommand command)
            => HandleCore(state, command, commandOwnsWork: true);

        internal bool UsesEffectBasedBuild => effectRegistry != null;

        private CommandResult HandleCore(GameState state, GameCommand command, bool commandOwnsWork)
        {
            if (ItemZoneLegacyProjection.IsActive(state) && effectRegistry == null)
                return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "实体建设需要正式效果宿主。"));
            var guard = MainActionCommandGuard.Validate(state, command, effectRegistry);
            if (!guard.IsValid)
            {
                return CommandResult.Invalid(guard);
            }

            if (string.Equals(GetParameter(command, BeginEffectSelectionParameter), "true", StringComparison.OrdinalIgnoreCase))
            {
                if (effectRegistry == null || !ItemZoneLegacyProjection.IsActive(state))
                    return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "权威建设选牌需要正式效果宿主。"));
                var selectionExecutor = new EffectTreeExecutor(state, effectRegistry);
                var selectionSpec = EffectSpec.Create(
                    FacilityEntryEffectTypeIds.Build,
                    ItemTransferEffectExecutor.Object(
                        "allowDecline", NormalizedValue.CreateBoolean(true),
                        "apiVersion", NormalizedValue.CreateInteger(3),
                        "consumeMainAction", NormalizedValue.CreateBoolean(true),
                        "includeStoredFacilities", NormalizedValue.CreateBoolean(true),
                        "paymentMode", NormalizedValue.CreateString("auto"),
                        "player", NormalizedValue.CreateString(command.PlayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        "sourceKind", NormalizedValue.CreateString("supply"),
                        "targetMode", NormalizedValue.CreateString("select")),
                    command.PlayerId);
                selectionSpec.SourceId = command.CommandId ?? string.Empty;
                selectionSpec.DefinitionVersion = FacilityBuildEffectExecutor.DefinitionVersion;
                if (!selectionExecutor.TryCreatePlayerActionEffect(
                        command.PlayerId,
                        selectionSpec,
                        state.EffectRuntime.CurrentRoundExecutionId ?? string.Empty,
                        command.CommandId ?? string.Empty,
                        out string selectionEffectId,
                        commandOwnsWork))
                {
                    return CommandResult.Invalid(ValidationResult.Failure(
                        CommandErrorCode.UnknownCommand,
                        "建设选牌 Effect 创建失败：" + selectionExecutor.LastDiagnostic));
                }
                EffectRunReport selectionReport = commandOwnsWork
                    ? selectionExecutor.RunInCommandWorkUntilQuiescent()
                    : selectionExecutor.RunUntilQuiescent();
                if (selectionReport.Faulted)
                {
                    return CommandResult.Invalid(ValidationResult.Failure(
                        CommandErrorCode.UnknownCommand,
                        "建设选牌 Effect 执行失败：" + selectionReport.FaultCode + "：" + state.EffectRuntime.LastFaultMessage));
                }
                var selectionNode = selectionExecutor.GetNode(selectionEffectId);
                if (selectionNode == null || (selectionNode.Status != EffectNodeStatus.Completed &&
                    !(selectionNode.Status == EffectNodeStatus.Blocked && state.HasOpenActionableInteraction())))
                {
                    return CommandResult.Invalid(ValidationResult.Failure(
                        CommandErrorCode.UnknownCommand,
                        "建设选牌 Effect 尚未就绪。"));
                }
                return CommandResult.SuccessResult(new List<GameEvent>(), "已开启主要行动建设选牌。");
            }

            var facilityId = GetFacilityId(command);
            int cityBoardSlotIndex;
            var slotValidation = ResolveCityBoardSlotIndex(command, out cityBoardSlotIndex);
            if (!slotValidation.IsValid && !(effectRegistry != null && cityBoardSlotIndex == -1 && string.IsNullOrEmpty(GetParameter(command, CityBoardSlotIndexParameter))))
            {
                return CommandResult.Invalid(slotValidation);
            }

            string paymentMode;
            var paymentModeValidation = ResolvePaymentMode(command, out paymentMode);
            if (!paymentModeValidation.IsValid)
            {
                return CommandResult.Invalid(paymentModeValidation);
            }

            string expectedSourceZoneId = "", sourceKey = "";
            if (effectRegistry != null && ItemZoneLegacyProjection.IsActive(state))
            {
                var snapshot = effectRegistry.FacilityBuildCandidates.Resolve(state, command.PlayerId, stateRevision: state.EffectRuntime.StateRevision);
                var candidate = snapshot.Candidates.FirstOrDefault(value => value.ItemId == facilityId);
                // 旧命令只在唯一公共实例时解析定义，不能把牌下同名牌替换成公共牌。
                if (candidate == null && !state.ItemZones.Items.Any(item => item.ItemId == facilityId))
                {
                    var matches = snapshot.Candidates.Where(value => value.DefinitionId == facilityId && value.CarrierItemId.Length == 0).ToList();
                    if (matches.Count == 1) candidate = matches[0];
                }
                if (candidate == null) return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "该设施不在本人当前可选建设范围内。"));
                expectedSourceZoneId = candidate.SourceZoneId;
                sourceKey = candidate.Authorization?.SourceKey ?? "";
                string declaredSource = GetParameter(command, ExpectedSourceZoneIdParameter);
                if (declaredSource.Length > 0 && declaredSource != expectedSourceZoneId)
                    return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "设施来源已变化，请重新选择。"));
                facilityId = candidate.ItemId;
            }
            BuildFacilityResult result;
            if (effectRegistry == null)
            {
                result = buildFacilityService.Build(
                    state,
                    command.PlayerId,
                    facilityId,
                    cityBoardSlotIndex,
                    paymentMode);
                if (!result.Succeeded)
                {
                    return CommandResult.Invalid(result.Validation);
                }
                roundAdvanceService.MarkMainActionComplete(state, command.PlayerId, YC.Domain.Rules.MainActionBudgetService.Build);
            }
            else
            {
                var executor = new EffectTreeExecutor(state, effectRegistry);
                var buildSpec = FacilityBuildEffectSpecFactory.Build(
                    command.PlayerId,
                    facilityId,
                    cityBoardSlotIndex,
                    paymentMode,
                    false,
                    command.CommandId ?? string.Empty, true, expectedSourceZoneId, "supply", sourceKey);
                if (ItemZoneLegacyProjection.IsActive(state) && cityBoardSlotIndex >= 0)
                {
                    var observed = effectRegistry.FacilityBuildQueries.ResolveSlots(state, command.PlayerId, facilityId, command.CommandId)
                        .SingleOrDefault(c => c.SlotIndex == cityBoardSlotIndex);
                    if (observed == null || observed.IsOverlay &&
                        (GetParameter(command, ExpectedTopItemIdParameter) != observed.ExpectedTopItemId ||
                         GetParameter(command, ExpectedLayerDigestParameter) != observed.OrderDigest))
                        return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "设施格候选已变化，请重新选择。"));
                    buildSpec.NormalizedArguments.Properties.Add(new NormalizedValueEntry { Name = "slotObservation", Value = FacilityBuildJournal.EncodeSlot(observed) });
                    buildSpec.NormalizedArguments.Properties.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                }
                string buildEffectId;
                string preparationId = GetParameter(command, PaymentPreparationOwnerEffectIdParameter);
                string preparationDiagnostic = "";
                bool created = preparationId.Length > 0 ? executor.TryCreatePreparedPlayerActionEffect(command.PlayerId, preparationId,
                    buildSpec, state.EffectRuntime.CurrentRoundExecutionId ?? "", command.CommandId, out buildEffectId, out preparationDiagnostic, commandOwnsWork) :
                    executor.TryCreatePlayerActionEffect(
                        command.PlayerId,
                        buildSpec,
                        state.EffectRuntime.CurrentRoundExecutionId ?? string.Empty,
                        command.CommandId ?? string.Empty,
                        out buildEffectId, commandOwnsWork);
                if (!created)
                {
                    return CommandResult.Invalid(ValidationResult.Failure(
                        preparationId.Length > 0 ? SettlementHostProtocol.ErrorCode(preparationDiagnostic) : CommandErrorCode.UnknownCommand,
                        "建设 Effect 创建失败：" + (preparationId.Length > 0 ? preparationDiagnostic : executor.LastDiagnostic)));
                }

                EffectRunReport report = commandOwnsWork ? executor.RunInCommandWorkUntilQuiescent() : executor.RunUntilQuiescent();
                if (report.Faulted)
                {
                    return CommandResult.Invalid(ValidationResult.Failure(
                        CommandErrorCode.UnknownCommand,
                        "建设 Effect 执行失败：" + report.FaultCode + "：" + state.EffectRuntime.LastFaultMessage));
                }

                var builtNode = executor.GetNode(buildEffectId);
                if (builtNode == null)
                {
                    return CommandResult.Invalid(ValidationResult.Failure(
                        CommandErrorCode.UnknownCommand,
                        "建设 Effect 尚未完成。"));
                }

                if (builtNode.Status != EffectNodeStatus.Completed &&
                    !(builtNode.Status == EffectNodeStatus.Blocked && state.HasOpenActionableInteraction()))
                {
                    return CommandResult.Invalid(ValidationResult.Failure(
                        CommandErrorCode.UnknownCommand,
                        "建设 Effect 尚未完成。"));
                }

                result = BuildFacilityResult.Success(
                    FacilityCardDatabase.Get(state, facilityId),
                    cityBoardSlotIndex,
                    paymentMode);
            }

            if (effectRegistry != null && cityBoardSlotIndex < 0)
                return CommandResult.SuccessResult(new List<GameEvent>
                {
                    new GameEvent { Kind = GameEventKind.ResourceChanged, PlayerId = command.PlayerId,
                        SubjectId = facilityId, Message = "建设已支付并补充设施供应区，等待放置。" }
                }, "建设已支付，等待放入城市面板。");

            var message = "Player " + command.PlayerId + " built " + result.Facility.Name + ".";
            return CommandResult.SuccessResult(new List<GameEvent>
            {
                new GameEvent
                {
                    Kind = GameEventKind.FacilityBuilt,
                    PlayerId = command.PlayerId,
                    SubjectId = result.Facility.FacilityId,
                    Message = message,
                    Data =
                    {
                        { "facilityName", result.Facility.Name },
                        { "cityBoardSlotIndex", result.CityBoardSlotIndex.ToString() },
                        { "paymentMode", result.PaymentMode },
                        { "score", result.Facility.Score.ToString() },
                        { "effectType", result.Facility.EffectType }
                    }
                },
                new GameEvent
                {
                    Kind = GameEventKind.ResourceChanged,
                    PlayerId = command.PlayerId,
                    SubjectId = result.Facility.FacilityId,
                    Message = "Build facility paid cost and applied on-build reward."
                },
                new GameEvent
                {
                    Kind = GameEventKind.ScoreChanged,
                    PlayerId = command.PlayerId,
                    SubjectId = result.Facility.FacilityId,
                    Message = "Build facility changed score."
                }
            }, message);
        }

        private static ValidationResult ResolveCityBoardSlotIndex(GameCommand command, out int cityBoardSlotIndex)
        {
            cityBoardSlotIndex = -1;
            var encoded = GetParameter(command, CityBoardSlotIndexParameter);
            if (string.IsNullOrEmpty(encoded))
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "正式建设命令必须指定城市面板槽位。");
            }

            if (!int.TryParse(encoded, out cityBoardSlotIndex))
            {
                return ValidationResult.Failure(CommandErrorCode.InvalidTarget, "城市面板槽位必须是数字。");
            }

            return ValidationResult.Success;
        }

        private static ValidationResult ResolvePaymentMode(GameCommand command, out string paymentMode)
        {
            paymentMode = GetParameter(command, PaymentModeParameter).Trim().ToLowerInvariant();
            if (paymentMode != BuildFacilityService.PaymentModeResources &&
                paymentMode != BuildFacilityService.PaymentModeGold)
            {
                return ValidationResult.Failure(
                    CommandErrorCode.InvalidTarget,
                    "正式建设命令必须指定资源或金券支付方式。");
            }

            return ValidationResult.Success;
        }

        private static string GetFacilityId(GameCommand command)
        {
            var facilityId = GetParameter(command, FacilityIdParameter);
            return string.IsNullOrEmpty(facilityId) ? command.TargetId : facilityId;
        }

        private static string GetParameter(GameCommand command, string key)
        {
            if (command.Parameters == null)
            {
                return string.Empty;
            }

            string value;
            return command.Parameters.TryGetValue(key, out value) ? value : string.Empty;
        }

        private static FacilityPlacement FindPlacement(GameState state, int playerId, string facilityId, int slotIndex)
        {
            if (state == null || state.Map == null || state.Map.Facilities == null) return null;
            for (int i = state.Map.Facilities.Count - 1; i >= 0; i--)
            {
                FacilityPlacement placement = state.Map.Facilities[i];
                if (placement != null && placement.PlayerId == playerId &&
                    placement.FacilityCardId == facilityId && placement.CityBoardSlotIndex == slotIndex)
                    return placement;
            }
            return null;
        }
    }
}
