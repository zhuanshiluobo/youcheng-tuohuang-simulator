local resources={{'originium','originium'},{'originiumShard','originium_shard'},{'iron','iron'},
    {'pureOriginium','pure_originium'},{'goldVoucher','gold_voucher'}}

-- 单笔效果的规范化整数上限；余额本身可以大于该值。
local maxEffectAmount=1000000000
local function restore(p,snapshot,index)
    for i=index,#resources do
        local field,resource=resources[i][1],resources[i][2]
        local before=PlayerData.GetResources(p)[field]
        local delta=tonumber(snapshot[field])-before
        if delta~=0 then
            local amount=delta>0 and delta or -delta
            if amount>maxEffectAmount then amount=maxEffectAmount end
            local effect
            if delta>0 then
                effect=Shared.Rules.gain(p,resource,amount)
            else
                effect=Effect.LoseResource({apiVersion=1,player=p,targetPlayer=p,resourceType=resource,amount=amount})
            end
            return {Effect.WithContext(effect,{stage='restored',target=p,index=i,before=tostring(before),snapshot=snapshot})}
        end
    end
    return {}
end

return function(ctx)
    local p,m=ctx.playerId,ctx.memory
    if ctx.eventType=='CharacterEffectActivated' then
        local values={}
        local now=PlayerData.GetResources(p)
        for _,pair in ipairs(resources) do values[pair[1]]=tostring(now[pair[1]]) end
        m[p]={round=GameData.GetRound(),source=ctx.payload.cardInstanceRef,snapshot=values}
        return {effects={},memory=m}
    elseif ctx.eventType=='RoundEnded' then
        local entry=m[p]
        if not entry or entry.round~=GameData.GetRound() or entry.source~=ctx.payload.sourceItemId then return {} end
        m[p]=nil
        return {effects=restore(p,entry.snapshot,1),memory=m}
    else
        local c=Shared.Rules.context(ctx)
        if c and c.stage=='restored' then
            local field=resources[c.index][1]
            local current=PlayerData.GetResources(c.target)[field]
            local goal,before=tonumber(c.snapshot[field]),tonumber(c.before)
            local result=ctx.payload.normalizedResult
            if type(result)=='table' and (result.amount or 0)>0 and
                ((before<current and current<goal) or (goal<current and current<before)) then
                return restore(c.target,c.snapshot,c.index)
            end
            return restore(c.target,c.snapshot,c.index+1)
        end
    end
    return {}
end
