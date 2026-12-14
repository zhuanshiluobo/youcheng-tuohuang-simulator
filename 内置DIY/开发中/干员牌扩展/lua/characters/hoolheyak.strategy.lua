local function eligible(p)
    local ids,seen={},{}
    for _,candidate in ipairs(PlayerData.Get(p).enterpriseSpecials) do
        local id=candidate.enterpriseItemId
        if not seen[id] then ids[#ids+1]=id seen[id]=true end
    end
    table.sort(ids)
    return ids
end

return function(ctx)
    local R,p=Shared.Rules,ctx.playerId
    if ctx.eventType=='CharacterEffectActivated' then
        if #eligible(p)==0 then return {} end
        local function fee(resource,amount)
            local key = resource=='gold_voucher' and 'condition.hoolheyak_strategy_voucher' or 'condition.hoolheyak_strategy_pure'
            return Effect.WithContext(R.cost(R.pay(p,resource,amount),{},key),{stage='paid'})
        end
        return {R.menu(p,'diy.operator_cards:payment',{
            {id='voucher',effects={fee('gold_voucher',16)}},
            {id='pure',effects={fee('pure_originium',1)}}},true)}
    end
    local c=R.context(ctx)
    if c and c.stage=='paid' then
        local result=ctx.payload.normalizedResult
        if type(result)~='table' or result.outcome~='condition_met' then return {} end
        local ids=eligible(p)
        if #ids>0 then return {R.pick(p,ids,'diy.operator_cards:enterprise',1,1,{stage='enterprise'})} end
    elseif c and c.stage=='enterprise' then
        local id=ctx.payload.normalizedResult
        for _,candidate in ipairs(eligible(p)) do
            if candidate==id then return {R.special(p,id),R.special(p,id)} end
        end
    end
    return {}
end
