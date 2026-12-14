local function finish(ctx, card)
    local R,p=Shared.Rules,ctx.playerId
    local item=Global.Content.GetInstance(card)
    if not item or item.controller~=p or item.zoneId~=R.zone({templateId='core.zone.character_persistent',owner=p}) then return {} end
    local zone=R.storage(card)
    local ids=R.inventory(zone,p)
    if #ids<5 then return {} end
    local pay={}
    for i=1,5 do pay[i]=ids[i] end
    return {Effect.WithContext(R.transfer(p,pay,zone,nil),{stage='spent',source=card})}
end

return function(ctx)
    local R,p=Shared.Rules,ctx.playerId
    local c=R.context(ctx)
    local m=ctx.memory
    local completed=ctx.payload.continuationContext
    if ctx.eventType=='EffectCompleted' and completed and completed.stage=='after_discard' then
        return finish(ctx,completed.card)
    elseif ctx.eventType=='EffectCompleted' and completed and completed.stage=='threshold_remove' then
        if m[completed.card] then m[completed.card].busy=nil end
        return {memory=m,effects={}}
    elseif ctx.eventType=='InfluenceRemoved' or ctx.eventType=='InfluenceReplaced' then
        local event=ctx.payload
        if not event.sourceItemId then return {} end
        local record=m[event.sourceItemId] or {}
        if event.eventProtocolVersion~=2 or not event.departureId or record.last==event.departureId or
            event.triggeringPlayerId~=event.authorizedPlayerId then return {} end
        local origin=GameData.GetMainlineOrigin()
        if not origin or origin.actionType~='use_character_card' or not origin.cardInstanceId or
            origin.cardInstanceId==event.sourceItemId or record.busy==origin.effectId then return {} end
        record.last=event.departureId
        m[event.sourceItemId]=record
        return {effects=R.initial(p,event.sourceItemId,1),memory=m}
    elseif ctx.eventType=='PlayerCleanupStarted' then
        local card=ctx.payload.cardInstanceRef or ctx.payload.sourceItemId
        local supply=R.supply(p)
        local ids=R.inventory(supply,p)
        if #ids<2 then return {} end
        local move=R.transfer(p,{ids[1],ids[2]},supply,R.storage(card))
        return {R.menu(p,'diy.operator_cards:silverash_the_reignfrost_load',{{id='load_two',effects={move}}},true)}
    elseif ctx.eventType=='EffectCompleted' and ctx.payload.triggerEventType=='EffectCompleted' then
        local card=ctx.payload.sourceItemId
        local r=ctx.payload.normalizedResult
        if type(r)~='table' or not r.changed then return {} end
        local zone=R.storage(card)
        for _,id in ipairs(r.movedItemIds or {}) do
            local item=Global.Content.GetInstance(id)
            if item and item.zoneId==zone then return finish(ctx,card) end
        end
    elseif c and c.stage=='spent' then
        if ctx.payload.normalizedResult.movedCount~=5 then return {} end
        local colors,n={},0
        for _,item in ipairs(Global.Map.FindInfluences({})) do
            local key=item.ownerSubject or item.owner
            if key and not colors[key] then colors[key]=true n=n+1 end
        end
        local effects={}
        if n>0 then
            m[c.source]=m[c.source] or {}
            local origin=GameData.GetMainlineOrigin()
            m[c.source].busy=origin and origin.effectId
            -- 每种颜色只移除一枚。某种颜色全部受保护时，仍须处理其余合法颜色。
            effects[1]=Effect.WithContext(Effect.RemoveInfluence({apiVersion=3,targetMode='select',executingPlayer=p,
                subjectFilter='any',distinctPolicy='subject',count=n,requiredCount=0,allowDecline=false}),
                {stage='threshold_remove',card=c.source})
        end
        effects[#effects+1]=R.place(p)
        local item=Global.Content.GetInstance(c.source)
        local discard=R.zone({localZoneId='discard',owner=p})
        if item and discard then
            local choice=R.menu(p,'diy.operator_cards:silverash_the_reignfrost_discard',{{id='discard',
                effects={R.transfer(p,{c.source},item.zoneId,discard,'core.character_card_transfer')}}},true)
            effects[#effects+1]=Effect.WithContext(choice,{stage='after_discard',card=c.source})
        end
        return {effects=effects,memory=m}
    end
    return {}
end
