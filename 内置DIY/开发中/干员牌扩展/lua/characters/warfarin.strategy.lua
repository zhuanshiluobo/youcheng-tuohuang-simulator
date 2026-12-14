return function(ctx)
    local p, round, m = ctx.playerId, GameData.GetRound(), ctx.memory
    if ctx.eventType=='CharacterEffectActivated' then
        m[p]={due=round+1}
    elseif ctx.eventType=='CharacterUseStarting' then
        local record=m[p]
        local use=ctx.payload.useId
        if not record or not use then return {} end
        if record.due==round and record.use~=use then
            record.use=use
            return {memory=m,effects={Effect.SetCharacterDoubleUseRule({
                apiVersion=1,player=p,scope='current_use',useId=use,enabled=true})}}
        end
        if record.due>=round then return {} end
        m[p]=nil
    elseif ctx.eventType=='CharacterUseFinished' then
        if not m[p] or m[p].use~=ctx.payload.useId then return {} end
        m[p]=nil
    else return {} end
    return {memory=m,effects={}}
end
