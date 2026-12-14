return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    local c=R.context(ctx)
    if ctx.eventType=='CharacterEffectActivated' then
        local effects={R.cost(R.pay(p,'originium_shard',3),{R.place(p),R.place(p)},'condition.saria_strategy_place')}
        local ids=R.enterprises(p)
        if #ids>0 then effects[#effects+1]=R.pick(p,ids,'diy.operator_cards:enterprise',1,1,{stage='first'}) end
        return effects
    elseif c and c.stage=='first' then
        local id=ctx.payload.normalizedResult
        if not R.enterpriseLevel(p,id) then return {} end
        local effects={}
        local special=R.lowest(p,id,false)
        if special then effects[1]=special end
        local others=R.enterprises(p,id)
        if #others>0 then
            effects[#effects+1]=R.cost(R.remove(p,'self',2),{
                Effect.ActivateEnterpriseSpecial({apiVersion=1,player=p,unlockedByPlayer=p,enterpriseItemIds=others})
            },'condition.saria_strategy_special')
        end
        return effects
    end
    return {}
end
