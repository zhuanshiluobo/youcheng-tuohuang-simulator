return function(ctx)
    local sequence = (GameData.GetRound() - 1) * 2 + GameData.GetActionRound()
    return { Effect.SetCharacterDoubleUseRule({ apiVersion = 1, player = ctx.playerId, scope = 'action_round',
            expiresActionRoundSequence = sequence }),
        Effect.ExecuteMainAction({ player = ctx.playerId, executionMode = 'immediate',
            allowedActionTypes = { 'deploy', 'dispatch', 'explore', 'move_city', 'build' } }) }
end
