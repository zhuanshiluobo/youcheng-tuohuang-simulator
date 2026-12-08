using System;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Execution
{
    public sealed class BotCommandSubmissionOutcome
    {
        public bool Submitted;
        public bool Accepted;
        public bool NeedsRefresh;
        public CommandErrorCode ErrorCode = CommandErrorCode.None;
        public string Reason = string.Empty;
        public GameCommand ExecutedCommand;
    }

    /// <summary>
    /// 正式命令适配器：提交前用最新投影复验 revision、请求存在性与候选合法性；
    /// 过期或被拒时放弃旧意图并重新读取观察，绝不直接改 CommandId 重发旧意图。
    /// </summary>
    public static class BotCommandAdapter
    {
        public static bool PreVerifyCandidate(BotObservation observation, BotCandidate candidate, out string reason)
        {
            reason = string.Empty;
            if (observation == null || candidate?.Command == null)
            {
                reason = "observation_or_command_null";
                return false;
            }

            var view = observation.View;
            if (candidate.Command.PlayerId != observation.SeatPlayerId)
            {
                reason = "player_mismatch";
                return false;
            }

            if (candidate.CommandKind == GameCommandKind.AnswerInteraction)
            {
                if (!candidate.Command.Parameters.TryGetValue(AnswerInteractionCommandHandler.InteractionIdParameter, out string reqId))
                {
                    reason = "missing_interaction_id";
                    return false;
                }

                var open = observation.OpenRequests.FirstOrDefault(r => r.InteractionId == reqId);
                if (open == null || open.Status != "open")
                {
                    reason = "interaction_not_open";
                    return false;
                }

                if (!candidate.Command.Parameters.TryGetValue(AnswerInteractionCommandHandler.ExpectedRevisionParameter, out string revText) ||
                    !int.TryParse(revText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int expectedRev) ||
                    expectedRev != open.StateRevision)
                {
                    reason = "interaction_revision_stale";
                    return false;
                }

                if (candidate.Command.OptionIds.Any(id => !open.CandidateIds.Contains(id)))
                {
                    reason = "candidate_not_in_open_request";
                    return false;
                }

                bool hasAllocation = candidate.Command.Parameters.TryGetValue(AllocationSequenceAnswerJson.Parameter, out string allocJson) &&
                                     !string.IsNullOrEmpty(allocJson);
                bool hasAnswerValue = candidate.Command.Parameters.TryGetValue(AnswerInteractionCommandHandler.AnswerValueParameter, out string ansVal) &&
                                      !string.IsNullOrEmpty(ansVal);
                bool hasOptionIds = candidate.Command.OptionIds != null && candidate.Command.OptionIds.Count > 0;
                bool hasTargetId = !string.IsNullOrEmpty(candidate.Command.TargetId);
                if (!hasAllocation && !hasAnswerValue && !hasOptionIds && !hasTargetId)
                {
                    reason = "missing_interaction_answer_payload";
                    return false;
                }
            }
            else if (candidate.CommandKind == GameCommandKind.EndAction && !string.IsNullOrEmpty(view.ActiveSettlementWindowId))
            {
                if (view.SettlementEndAction == null || view.SettlementEndAction.StateRevision != view.StateRevision)
                {
                    reason = "settlement_end_action_stale";
                    return false;
                }
            }

            return true;
        }

        public static BotCommandSubmissionOutcome SubmitWithRevalidation(
            GameSession session,
            BotObservation observation,
            BotCandidate candidate,
            GameCommand preMintedCommand = null)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (!PreVerifyCandidate(observation, candidate, out string preReason))
            {
                bool isStale = preReason == "interaction_not_open" ||
                               preReason == "interaction_revision_stale" ||
                               preReason == "settlement_end_action_stale";
                return new BotCommandSubmissionOutcome
                {
                    Submitted = false,
                    Accepted = false,
                    NeedsRefresh = isStale,
                    ErrorCode = isStale ? CommandErrorCode.StateRevisionMismatch : CommandErrorCode.InvalidTarget,
                    Reason = preReason
                };
            }

            var cmd = preMintedCommand != null
                ? GameCommandDto.FromCommand(preMintedCommand).ToCommand()
                : GameCommandDto.FromCommand(candidate.Command).ToCommand();
            if (string.IsNullOrEmpty(cmd.CommandId))
            {
                cmd.CommandId = Guid.NewGuid().ToString("N");
            }
            var result = session.Submit(cmd);
            if (result.Succeeded)
            {
                return new BotCommandSubmissionOutcome
                {
                    Submitted = true,
                    Accepted = true,
                    ExecutedCommand = cmd
                };
            }

            var code = result.Validation?.ErrorCode ?? CommandErrorCode.UnknownCommand;
            return new BotCommandSubmissionOutcome
            {
                Submitted = true,
                Accepted = false,
                NeedsRefresh = code == CommandErrorCode.StateRevisionMismatch ||
                               code == CommandErrorCode.PendingChoiceRequired ||
                               code == CommandErrorCode.NotCurrentPlayer,
                ErrorCode = code,
                Reason = result.Validation?.Reason ?? string.Empty,
                ExecutedCommand = cmd
            };
        }
    }
}
