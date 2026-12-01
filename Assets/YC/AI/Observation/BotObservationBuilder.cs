using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.Domain.State;

namespace YC.AI.Observation
{
    /// <summary>
    /// 观察构造器：强制只接收对应席位的 GameStateView 玩家投影，隔离其他席位隐藏信息。
    /// </summary>
    public static class BotObservationBuilder
    {
        public static BotObservation Build(GameStateView view, int seatPlayerId)
        {
            if (view == null) throw new ArgumentNullException(nameof(view));
            if (view.ViewerRole != GameStateViewerRole.Player || view.ViewerPlayerId != seatPlayerId)
            {
                throw new InvalidOperationException(
                    $"人机只能读取本人玩家投影（期望 Player {seatPlayerId}，实际 {view.ViewerRole}:{view.ViewerPlayerId}）。");
            }

            var self = view.Players?.FirstOrDefault(p => p.PlayerId == seatPlayerId);
            if (self == null)
            {
                throw new InvalidOperationException($"玩家投影中找不到席位 {seatPlayerId}。");
            }

            var observation = new BotObservation
            {
                GameId = view.GameId ?? string.Empty,
                SeatPlayerId = seatPlayerId,
                ContentPackHash = view.ContentPackHash ?? string.Empty,
                RuleConfiguration = view.RuleConfiguration,
                Round = view.Round,
                MaxRounds = view.MaxRounds,
                Phase = view.Phase,
                ActionRound = view.ActionRound,
                StateRevision = view.StateRevision,
                CurrentPlayerId = view.CurrentPlayerId,
                View = view,
                Self = self
            };

            if (view.Interactions != null)
            {
                foreach (var req in view.Interactions)
                {
                    if (req == null || req.Status != "open" || req.AnsweringPlayerId != seatPlayerId)
                        continue;
                    if (req.Kind.StartsWith(InteractionRequest.MainlineCompletionInteractionPrefix, StringComparison.Ordinal) ||
                        req.Kind == "collection.task")
                        continue;

                    observation.OpenRequests.Add(req);
                    if (!BotRequestRegistry.TryGet(req.Kind, out _))
                    {
                        observation.MissingDiagnostics.Add($"unregistered_request:{req.Kind}/{req.AnswerSchema}");
                    }
                }
            }

            if (view.CharacterSettlementOptions != null)
            {
                foreach (var opt in view.CharacterSettlementOptions)
                {
                    if (opt != null && opt.VisibleToViewer && opt.IsEnabled && opt.AnsweringPlayerId == seatPlayerId)
                    {
                        observation.SettlementOptions.Add(opt);
                    }
                }
            }

            if (view.AbilityActions != null)
            {
                foreach (var action in view.AbilityActions)
                {
                    if (action != null && action.Enabled)
                    {
                        observation.AbilityActions.Add(action);
                    }
                }
            }

            return observation;
        }
    }
}
