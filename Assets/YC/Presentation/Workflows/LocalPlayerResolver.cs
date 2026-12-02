using System;
using YC.Domain.CardFlows;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Presentation.Workflows
{
    /// <summary>
    /// Owns the single hotseat rule for deciding which player is controlled locally.
    /// Networked contexts keep their configured local player unchanged.
    /// </summary>
    public sealed class LocalPlayerResolver
    {
        private readonly TurnOrderService turnOrderService = new TurnOrderService();

        public int Resolve(
            GameState state,
            int configuredLocalPlayerId,
            bool controlsCurrentPlayerLocally,
            Func<int, bool> isBotPlayer = null)
        {
            if (!controlsCurrentPlayerLocally || state == null)
            {
                return configuredLocalPlayerId;
            }

            bool IsHuman(int playerId) => playerId > 0 && (isBotPlayer == null || !isBotPlayer(playerId));

            int FallbackHumanPlayerId()
            {
                if (IsHuman(configuredLocalPlayerId)) return configuredLocalPlayerId;
                for (var i = 0; i < state.Players.Count; i++)
                {
                    var p = state.Players[i];
                    if (p != null && IsHuman(p.PlayerId)) return p.PlayerId;
                }
                return configuredLocalPlayerId;
            }

            // 当前玩家的真实未完成交互优先；请求插入顺序不能抢走热座页面。
            if (state.EffectRuntime != null && state.EffectRuntime.InteractionRequests != null)
            {
                var requestTurnOrder = turnOrderService.GetTurnOrder(state);
                int fallbackPlayer = -1, fallbackOrder = int.MaxValue;
                for (var i = 0; i < state.EffectRuntime.InteractionRequests.Count; i++)
                {
                    var request = state.EffectRuntime.InteractionRequests[i];
                    if (request != null && request.Status == "open" &&
                        !request.IsInternalMainlineInteraction() && IsHuman(request.AnsweringPlayerId))
                    {
                        if (request.AnsweringPlayerId == state.CurrentPlayerId) return request.AnsweringPlayerId;
                        int playerOrder = requestTurnOrder.Count;
                        for (int index = 0; index < requestTurnOrder.Count; index++)
                            if (requestTurnOrder[index] == request.AnsweringPlayerId) { playerOrder = index; break; }
                        if (fallbackPlayer < 0 || playerOrder < fallbackOrder)
                        { fallbackPlayer = request.AnsweringPlayerId; fallbackOrder = playerOrder; }
                    }
                }
                // 当前玩家没有自己的输入时，真实跨玩家必要响应仍可接管本机。
                if (fallbackPlayer > 0) return fallbackPlayer;
            }

            // 待选所属玩家可能不是当前行动玩家（例如多人雷蛇收尾）。
            // 只切换同机控制权，不改动共享回合顺序；联机身份在上方保持不变。
            var pendingChoice = CardFlowStateAdapter.GetPendingChoiceView(state);
            if (pendingChoice != null && IsHuman(pendingChoice.PlayerId))
            {
                return pendingChoice.PlayerId;
            }

            var pendingCharacter = state.PendingCharacterEffect;
            if (pendingCharacter != null && pendingCharacter.IsValid() && IsHuman(pendingCharacter.PlayerId))
            {
                return pendingCharacter.PlayerId;
            }

            if (state.Phase != GamePhase.ResourceCollection)
            {
                return IsHuman(state.CurrentPlayerId) ? state.CurrentPlayerId : FallbackHumanPlayerId();
            }

            var order = turnOrderService.GetTurnOrder(state);
            for (var i = 0; i < order.Count; i++)
            {
                var player = state.FindPlayer(order[i]);
                if (player != null && IsHuman(player.PlayerId) && !player.HasCollectedResourcesThisRound)
                {
                    return player.PlayerId;
                }
            }

            for (var i = 0; i < state.Players.Count; i++)
            {
                var player = state.Players[i];
                if (player != null && IsHuman(player.PlayerId) && !player.HasCollectedResourcesThisRound)
                {
                    return player.PlayerId;
                }
            }

            return FallbackHumanPlayerId();
        }

        public int ResolveAndApply(IWritableGameplayContext context)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            var resolvedPlayerId = Resolve(
                context.CurrentState,
                context.LocalPlayerId,
                context.ControlsCurrentPlayerLocally);
            if (resolvedPlayerId > 0 && resolvedPlayerId != context.LocalPlayerId)
            {
                context.SetLocalPlayerId(resolvedPlayerId);
            }

            return resolvedPlayerId;
        }
    }
}
