return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    return R.upgradeSpecial(ctx,false)
end
