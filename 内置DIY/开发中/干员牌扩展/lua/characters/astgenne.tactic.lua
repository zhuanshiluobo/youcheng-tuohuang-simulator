return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    if ctx.eventType=='PlayerCleanupStarted' then
        return R.spend(p,ctx.payload.cardInstanceRef or ctx.payload.sourceItemId,3,'astgenne')
    end
    if ctx.eventType=='EffectCompleted' and ctx.payload.effectTypeId=='effect.enterprise.activate_special' then
        if not ctx.payload.sourceItemId or ctx.payload.triggeringPlayerId~=ctx.payload.authorizedPlayerId then return {} end
        local result=ctx.payload.normalizedResult
        if ctx.payload.outcome~='completed' or type(result)~='table' or not result.selectedSpecialId or result.selectedSpecialId=='' then return {} end
        return R.initial(p,ctx.payload.sourceItemId,1)
    end
    return {}
end
