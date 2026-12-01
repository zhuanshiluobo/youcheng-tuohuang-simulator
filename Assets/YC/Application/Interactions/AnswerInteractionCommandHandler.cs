using System;
using System.Collections.Generic;
using System.Globalization;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Application.Sessions;

namespace YC.Application.Interactions
{
    /// <summary>
    /// Host 侧唯一的通用交互回答入口。命令只携带稳定交互 ID、稳定候选 ID/选项值和
    /// 提交时看到的 stateRevision；候选正文永远不从客户端进入规则层。
    /// </summary>
    public sealed class AnswerInteractionCommandHandler : IGameCommandHandler, IOrderedInteractionCommandHandler
    {
        public const string InteractionIdParameter = "interactionId";
        public const string ExpectedRevisionParameter = "expectedRevision";
        public const string AnswerValueParameter = "answerValue";

        private readonly EffectRegistry registry;
        private readonly RoundExecutionService roundExecutionService;

        public AnswerInteractionCommandHandler(
            EffectRegistry registry,
            RoundExecutionService roundExecutionService = null)
        {
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            this.roundExecutionService = roundExecutionService;
        }

        public bool CanHandle(GameCommand command)
        {
            return command != null && command.Kind == GameCommandKind.AnswerInteraction;
        }

        public CommandResult Handle(GameState state, GameCommand command)
            => HandleCore(state, command, null);

        CommandResult IOrderedInteractionCommandHandler.HandleOrdered(GameState state, GameCommand command, string expectedRequestContractDigest)
            => HandleCore(state, command, expectedRequestContractDigest);

        internal CommandResult HandleInCommandWork(GameState work, GameCommand command, string expectedRequestContractDigest)
            => HandleCore(work, command, expectedRequestContractDigest, commandOwnsWork: true);

        private CommandResult HandleCore(GameState state, GameCommand command, string expectedRequestContractDigest,
            bool commandOwnsWork = false)
        {
            if (state == null || command == null)
            {
                return Invalid(CommandErrorCode.UnknownCommand, "交互回答命令为空。");
            }

            string interactionId = GetParameter(command, InteractionIdParameter);
            if (string.IsNullOrEmpty(interactionId)) interactionId = command.SourceId;
            if (string.IsNullOrEmpty(interactionId)) interactionId = command.TargetId;

            int expectedRevision;
            if (!int.TryParse(
                    GetParameter(command, ExpectedRevisionParameter),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out expectedRevision) || expectedRevision < 0)
            {
                return Invalid(CommandErrorCode.InvalidTarget, "交互回答缺少有效的 expectedRevision。");
            }

            NormalizedValue answer;
            string answerDiagnostic;
            if (!TryBuildAnswer(state, interactionId, command, out answer, out answerDiagnostic))
            {
                return Invalid(CommandErrorCode.InvalidTarget, answerDiagnostic);
            }

            string diagnostic;
            var isCollectionTask = false;
            string paidFacilityId = null;
            if (state.EffectRuntime != null && state.EffectRuntime.InteractionRequests != null)
            {
                var request = state.EffectRuntime.InteractionRequests.Find(candidate =>
                    candidate != null && candidate.Status == "open" &&
                    (candidate.RequestId == interactionId || candidate.GetStableInteractionId() == interactionId));
                if (request != null && request.InteractionTypeId == ExpansionSetupFlow.LegacyBasicCharacterKeepInteraction)
                    return Invalid(CommandErrorCode.InvalidTarget,
                        "legacy_basic_character_keep_request_unsupported：此存档仍使用旧版保留牌选择，请重新开局后选择要弃掉的角色牌。");
                isCollectionTask = request != null && request.InteractionTypeId == "collection.task";
                if (request != null && request.InteractionTypeId == FacilityBuildEffectExecutor.PlacementInteractionType &&
                    request.PromptParameters?.Properties != null)
                    foreach (var entry in request.PromptParameters.Properties)
                        if (entry.Name == "facilityId") paidFacilityId = entry.Value?.StringValue;
            }
            var executor = roundExecutionService == null
                ? new EffectTreeExecutor(state, registry)
                : roundExecutionService.CreateCommandExecutor(state);
            CommandErrorCode errorCode;
            bool submitted = executor.TrySubmitAndAdvanceInteraction(command, interactionId, expectedRevision, answer,
                expectedRequestContractDigest, out diagnostic, out errorCode, out EffectRunReport report, commandOwnsWork);
            if (!submitted)
            {
                return Invalid(errorCode, diagnostic);
            }

            if (report.Faulted)
            {
                if (AbilityActionCommand.IsNativeFault(state)) return AbilityActionCommand.Paused(state);
                string faultMessage = state.EffectRuntime == null
                    ? string.Empty
                    : state.EffectRuntime.LastFaultMessage ?? string.Empty;
                return Invalid(
                    CommandErrorCode.UnknownCommand,
                    "交互回答后 Effect 无法继续：" + report.FaultCode +
                    (string.IsNullOrEmpty(faultMessage) ? string.Empty : "（" + faultMessage + "）"));
            }

            if (roundExecutionService != null && !isCollectionTask)
            {
                ValidationResult advance = commandOwnsWork
                    ? roundExecutionService.AdvanceInCommandWork(state)
                    : roundExecutionService.Advance(state);
                if (!advance.IsValid)
                {
                    return Invalid(
                        advance.ErrorCode,
                        "交互回答后回合主链无法继续：" + advance.Reason);
                }
            }

            // 通用回答入口也可能恢复回合主链的子交互。让同一份持久化主链
            // 立即投影回兼容的阶段/当前玩家字段，避免回答成功但外层仍停在旧阶段。
            new RoundExecutionProjector().Project(state);

            var events = new List<YC.Domain.Events.GameEvent>();
            if (!string.IsNullOrEmpty(paidFacilityId))
            {
                var placement = state.Map.Facilities.Find(item => item.PlayerId == command.PlayerId && item.FacilityCardId == paidFacilityId);
                var facility = YC.Domain.Facilities.FacilityCardDatabase.Get(state, paidFacilityId);
                if (placement != null && facility != null)
                {
                    events.Add(new YC.Domain.Events.GameEvent
                    {
                        Kind = YC.Domain.Rules.GameEventKind.FacilityBuilt, PlayerId = command.PlayerId,
                        SubjectId = paidFacilityId, Message = "已将 " + facility.Name + " 放入城市面板。",
                        Data = { { "facilityName", facility.Name },
                            { "cityBoardSlotIndex", placement.CityBoardSlotIndex.ToString(CultureInfo.InvariantCulture) },
                            { "score", facility.Score.ToString(CultureInfo.InvariantCulture) }, { "effectType", facility.EffectType } }
                    });
                    events.Add(new YC.Domain.Events.GameEvent
                    {
                        Kind = YC.Domain.Rules.GameEventKind.ScoreChanged, PlayerId = command.PlayerId,
                        SubjectId = paidFacilityId, Message = "设施放置完成，获得牌面分数。"
                    });
                }
            }
            return CommandResult.SuccessResult(events, "交互回答已提交。");
        }

        private static bool TryBuildAnswer(
            GameState state, string interactionId,
            GameCommand command,
            out NormalizedValue answer,
            out string diagnostic)
        {
            answer = null;
            diagnostic = string.Empty;

            if(command.Parameters!=null && command.Parameters.ContainsKey(AllocationSequenceAnswerJson.Parameter))
            {
                var request=state.EffectRuntime?.InteractionRequests.Find(q=>q.GetStableInteractionId()==interactionId);
                if(request?.InteractionTypeId!=AllocationEffects.InteractionType || request.AnswerSchema!=AllocationEffects.AnswerSchema ||
                    command.Parameters.ContainsKey(AnswerValueParameter) || command.OptionIds?.Count>0 || !string.IsNullOrEmpty(command.TargetId) ||
                    !AllocationSequenceAnswerJson.TryDecode(GetParameter(command,AllocationSequenceAnswerJson.Parameter),out answer))
                {diagnostic="有序分配答案格式或当前交互不匹配。";return false;}
                return true;
            }

            string answerValue = GetParameter(command, AnswerValueParameter);
            if (!string.IsNullOrEmpty(answerValue))
            {
                bool booleanValue;
                if (bool.TryParse(answerValue, out booleanValue))
                {
                    answer = NormalizedValue.CreateBoolean(booleanValue);
                }
                else
                {
                    answer = NormalizedValue.CreateString(answerValue);
                }

                return true;
            }

            if (command.OptionIds != null && command.OptionIds.Count > 0)
            {
                var values = new List<NormalizedValue>();
                for (int i = 0; i < command.OptionIds.Count; i++)
                {
                    if (string.IsNullOrEmpty(command.OptionIds[i]))
                    {
                        diagnostic = "交互回答包含空的候选 ID。";
                        return false;
                    }

                    values.Add(NormalizedValue.CreateStableReference("candidate", command.OptionIds[i]));
                }

                answer = NormalizedValue.CreateArray(values);
                return true;
            }

            if (!string.IsNullOrEmpty(command.TargetId))
            {
                answer = NormalizedValue.CreateStableReference("candidate", command.TargetId);
                return true;
            }

            diagnostic = "交互回答必须包含 answerValue、稳定候选 ID 或选项 ID。";
            return false;
        }

        private static string GetParameter(GameCommand command, string key)
        {
            if (command == null || command.Parameters == null) return string.Empty;
            string value;
            return command.Parameters.TryGetValue(key, out value) ? value ?? string.Empty : string.Empty;
        }

        private static CommandResult Invalid(CommandErrorCode code, string reason)
        {
            return CommandResult.Invalid(ValidationResult.Failure(code, reason));
        }
    }
}
