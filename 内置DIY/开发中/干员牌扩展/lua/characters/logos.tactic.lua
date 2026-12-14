local function facilities()
    local ids, colors={},{}
    for _,owner in ipairs(GameData.GetPlayers()) do
        for _,cell in ipairs(Global.Facilities.GetCityLayers(owner.playerId)) do
            for _,id in ipairs(cell.allItemIds) do
                local item=Global.Content.GetInstance(id)
                if item and item.color and not Global.Facilities.IsDeclared(id) then
                    ids[#ids+1]=id
                    colors[id]=item.color
                end
            end
        end
    end
    return ids,colors
end

return function(ctx)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    local c=R.context(ctx)
    if ctx.eventType=='EffectCompleted' and not c then return {} end
    if ctx.eventType=='CharacterEffectActivated' or ctx.eventType=='PlayerCleanupStarted' then return {} end
    local card=c and c.card or ctx.payload.sourceItemId
    if not card then return {} end
    local round=GameData.GetRound()
    local used=m[card]
    if used and used.player==p and used.round==round then return {} end
    if not c then
        local ids=facilities()
        if #ids==0 then return {} end
        return {R.pick(p,ids,'diy.operator_cards:logos_rotate',0,1,{stage='pick',card=card})}
    elseif c.stage=='pick' then
        local id=ctx.payload.normalizedResult
        if type(id)~='string' then return {} end
        local _,colors=facilities()
        if not colors[id] then return {} end
        return {Effect.WithContext(Effect.RotateFacilityCard({player=p,itemId=id}),
            {stage='rotated',card=card,id=id,color=colors[id]})}
    elseif c.stage=='rotated' and Global.Facilities.IsDeclared(c.id) then
        m[card]={player=p,round=round}
        local effects={}
        if c.color=='red' then effects={R.place(p),R.place(p)}
        elseif c.color=='yellow' then effects={Effect.ChooseResources({player=p,amount=6})}
        elseif c.color=='blue' then effects={Flow.UpgradeDistinctEnterprises({apiVersion=1,player=p,count=2,levels=1})}
        elseif c.color=='rainbow' then effects={R.special(p)} end
        return {effects=effects,memory=m}
    end
    return {}
end
