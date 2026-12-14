return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    local id=ctx.payload.cardInstanceRef or ctx.payload.sourceItemId
    local c=R.context(ctx)
    if ctx.eventType=='CharacterEffectActivated' then return R.initial(p,id,1) end
    if ctx.eventType=='PlayerCleanupStarted' then
        local cards=R.persistent(p)
        local maximum=#R.inventory(R.supply(p),p)
        if maximum>#cards then maximum=#cards end
        if maximum>0 then return {R.pick(p,cards,'diy.operator_cards:ptilopsis_targets',0,maximum,{stage='targets',source=id})} end
        return R.spend(p,id,2,'ptilopsis')
    end
    if ctx.eventType=='EffectCompleted' and not c then
        local ended=ctx.payload.continuationContext
        if ended and (ended.stage=='placed' or ended.stage=='targets') then return R.spend(p,ended.source,2,'ptilopsis') end
    end
    if c and c.stage=='targets' then
        local answer=ctx.payload.normalizedResult
        if type(answer)=='string' then answer=answer~='' and {answer} or {} end
        local supply=R.supply(p)
        local stock=R.inventory(supply,p)
        local eligible={}
        for _,card in ipairs(R.persistent(p)) do eligible[card]=true end
        local transfers={}
        for i,card in ipairs(answer or {}) do
            if not eligible[card] or not stock[i] then return R.spend(p,c.source,2,'ptilopsis') end
            eligible[card]=nil
            transfers[#transfers+1]=R.transfer(p,{stock[i]},supply,R.storage(card))
        end
        if #transfers==0 then return R.spend(p,c.source,2,'ptilopsis') end
        transfers[#transfers]=Effect.WithContext(transfers[#transfers],{stage='placed',source=c.source})
        return transfers
    elseif c and c.stage=='placed' then return R.spend(p,c.source,2,'ptilopsis') end
    return {}
end
