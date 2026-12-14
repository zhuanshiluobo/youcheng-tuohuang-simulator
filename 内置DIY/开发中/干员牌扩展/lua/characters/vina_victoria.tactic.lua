return function(ctx)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    local c=R.context(ctx)
    if c and c.stage=='vina_victoria_marker_paid' then
        local receipt=ctx.payload.normalizedResult
        if receipt and receipt.changed and receipt.movedCount==1 and receipt.movedItemIds[1]==c.marker then
            m[c.source]={player=p,round=GameData.GetRound()}
            return {effects={},memory=m}
        end
        return {}
    end
    local id=ctx.payload.sourceItemId or ctx.payload.cardInstanceRef
    if ctx.eventType=='CharacterEffectActivated' then return R.initial(p,id,8) end
    local used=m[id]
    if ctx.eventType~='EffectCompleted' or ctx.payload.triggeringPlayerId~=ctx.payload.authorizedPlayerId or
        ctx.payload.outcome~='completed' or (used and used.player==p and used.round==GameData.GetRound()) then return {} end
    local r=ctx.payload.normalizedResult
    if type(r)~='table' or r.changed~=true or not r.affectedItemIds or #r.affectedItemIds==0 then return {} end
    return R.spend(p,id,1,'vina_victoria')
end
