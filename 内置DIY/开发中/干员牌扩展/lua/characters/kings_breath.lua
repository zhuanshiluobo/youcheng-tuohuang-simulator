return function(ctx)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    local c=R.context(ctx)
    if c and c.stage=='paid' then
        local r=ctx.payload.normalizedResult
        if r and r.changed and r.actualRemovedCount==1 then
            if not m[p] or m[p].round~=GameData.GetRound() then m[p]={round=GameData.GetRound(),used={}} end
            m[p].used[c.source]=true
            return {memory=m,effects={}}
        end
        return {}
    end
    if ctx.eventType=='EffectCompleted' then return {} end
    local id=ctx.payload.sourceItemId
    if not id or m[p] and m[p].round==GameData.GetRound() and m[p].used[id] then return {} end
    local cost=Effect.WithContext(R.remove(p,'self',1),{stage='paid',source=id})
    local choice=R.menu(p,'diy.operator_cards:kings_menu',{
        {id='remove',effects={R.remove(p,'any',1)}},
        {id='three',effects={Effect.ChooseResources({player=p,amount=3})}},{id='upgrade',effects={R.upgrade(p)}}},false)
    return {R.cost(cost,{R.gain(p,'gold_voucher',2),choice},'condition.kings_breath')}
end
