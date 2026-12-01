using System.Collections.Generic;
using System;
using System.Globalization;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Events;
using YC.Domain.Rules;
using YC.Domain.Scoring;
using YC.Domain.State;

namespace YC.Application.Gameplay
{
    public sealed class EndActionCommandHandler : IGameCommandHandler
    {
        private readonly RoundAdvanceService roundAdvanceService;
        private readonly FinalScoringService finalScoringService;
        private readonly EffectRegistry registry;
        private readonly RoundExecutionService roundExecutionService;
        private readonly Func<GameState, ValidationResult> advanceFinalScoring;

        public EndActionCommandHandler()
            : this(new RoundAdvanceService())
        {
        }

        public EndActionCommandHandler(RoundAdvanceService roundAdvanceService)
            : this(roundAdvanceService, null)
        {
        }

        public EndActionCommandHandler(RoundAdvanceService roundAdvanceService, FinalScoringService finalScoringService,
            EffectRegistry registry = null, RoundExecutionService roundExecutionService = null)
        {
            this.roundAdvanceService = roundAdvanceService;
            this.finalScoringService = finalScoringService;
            this.registry = registry; this.roundExecutionService = roundExecutionService;
        }

        public EndActionCommandHandler(RoundAdvanceService roundAdvanceService, FinalScoringService finalScoringService,
            EffectRegistry registry, RoundExecutionService roundExecutionService, Func<GameState, ValidationResult> advanceFinalScoring)
            : this(roundAdvanceService, finalScoringService, registry, roundExecutionService)
        { this.advanceFinalScoring = advanceFinalScoring ?? throw new ArgumentNullException(nameof(advanceFinalScoring)); }

        public bool CanHandle(GameCommand command)
        {
            return command != null && command.Kind == GameCommandKind.EndAction;
        }

        public CommandResult Handle(GameState state, GameCommand command)
            => HandleCore(state, command, false);

        internal CommandResult HandleInCommandWork(GameState state, GameCommand command)
            => HandleCore(state, command, true);

        private CommandResult HandleCore(GameState state, GameCommand command, bool commandOwnsWork)
        {
            if (!string.IsNullOrEmpty(state?.EffectRuntime?.ActiveSettlementWindowId) || !string.IsNullOrEmpty(Parameter(command, "windowId")))
            {
                if (commandOwnsWork) ExecutionWorkRetentionScope.Expose(state);
                if (registry == null) return Invalid(CommandErrorCode.UnknownCommand, "settlement_registry_missing");
                if (!int.TryParse(Parameter(command, "expectedRevision"), NumberStyles.None, CultureInfo.InvariantCulture, out int revision))
                    return Invalid(CommandErrorCode.InvalidTarget, "settlement_revision_missing");
                var executor = roundExecutionService == null ? new EffectTreeExecutor(state, registry) : roundExecutionService.CreateCommandExecutor(state);
                if (!executor.TryEndSettlementAction(command.PlayerId, Parameter(command, "windowId"), Parameter(command, "currentNodeEffectId"),
                    Parameter(command, "interactionId"), revision, command.CommandId, out var reason)) return Invalid(SettlementHostProtocol.ErrorCode(reason), reason);
                var report = commandOwnsWork ? executor.RunInCommandWorkUntilQuiescent() : executor.RunUntilQuiescent();
                if (report.Faulted) return Invalid(CommandErrorCode.UnknownCommand, report.FaultCode);
                if (roundExecutionService != null)
                {
                    var advance = commandOwnsWork ? roundExecutionService.AdvanceInCommandWork(state) : roundExecutionService.Advance(state);
                    if (!advance.IsValid) return CommandResult.Invalid(advance);
                }
                else new RoundExecutionProjector().Project(state);
                return CommandResult.SuccessResult(new List<GameEvent>(), "结算结束请求已处理。");
            }

            if (FinalScoringSessionService.IsActiveOwner(state))
            {
                if (command?.Kind != GameCommandKind.EndAction || state.FindPlayer(command.PlayerId) == null) return Invalid(CommandErrorCode.InvalidTarget, "final_scoring_command_invalid");
                if (advanceFinalScoring == null) return Invalid(CommandErrorCode.PendingChoiceRequired, "final_scoring_progress_connector_required");
                if (commandOwnsWork) ExecutionWorkRetentionScope.Expose(state);
                var progress = advanceFinalScoring(state);
                if (progress == null) return Invalid(CommandErrorCode.UnknownCommand, "final_scoring_progress_result_missing");
                if (!progress.IsValid) return CommandResult.Invalid(progress);
                return CommandResult.SuccessResult(new List<GameEvent>(), "终局流程已推进或保持等待。");
            }
            var phaseValidation = CommandPhasePolicy.ValidatePhase(state, command.Kind);
            if (!phaseValidation.IsValid)
            {
                return CommandResult.Invalid(phaseValidation);
            }

            var validation = commandOwnsWork
                ? roundAdvanceService.EndCompletedActionInCommandWork(state, command.PlayerId)
                : roundAdvanceService.EndCompletedAction(state, command.PlayerId);
            if (!validation.IsValid)
            {
                return CommandResult.Invalid(validation);
            }

            if (state.Phase == GamePhase.FinalScoring && finalScoringService != null)
            {
                if (commandOwnsWork) ExecutionWorkRetentionScope.Expose(state);
                var scoring = finalScoringService.Resolve(state);
                if (!scoring.Succeeded)
                {
                    return CommandResult.Invalid(scoring.Validation);
                }
            }

            var message = "玩家" + command.PlayerId + "已结束行动。";
            return CommandResult.SuccessResult(new List<GameEvent>
            {
                new GameEvent
                {
                    Kind = GameEventKind.PlayerAdvanced,
                    PlayerId = command.PlayerId,
                    Message = message
                }
            }, message);
        }
        private static string Parameter(GameCommand command, string key) => command?.Parameters != null && command.Parameters.TryGetValue(key, out var value) ? value ?? string.Empty : string.Empty;
        private static CommandResult Invalid(CommandErrorCode code, string reason) => CommandResult.Invalid(ValidationResult.Failure(code, reason));
    }
}
