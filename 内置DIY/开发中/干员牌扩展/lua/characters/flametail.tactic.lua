return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    if ctx.eventType=='CharacterEffectActivated' then return {R.score(p,1)} end
    if ctx.eventType=='CharacterUseFinished' then return {R.gain(p,'gold_voucher',3),R.move(p,'any',1)} end
    return {}
end
