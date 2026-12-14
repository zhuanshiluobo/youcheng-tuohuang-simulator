return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    if ctx.eventType~='CharacterEffectActivated' then return {} end
    return {
        R.replace(p),
        R.cost(R.remove(p,'self',1),{R.gain(p,'gold_voucher',10)},'condition.aak_strategy_voucher'),
        R.cost(R.remove(p,'self',1),{R.upgrade(p)},'condition.aak_strategy_upgrade'),
        R.cost(R.remove(p,'self',2),{R.special(p)},'condition.aak_strategy_special')
    }
end
