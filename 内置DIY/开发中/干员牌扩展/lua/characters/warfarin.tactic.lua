local prompt='diy.operator_cards:warfarin_replace'
local pageSize=16

local function minimum(a,b)
    if a<b then return a end
    return b
end

local function paidZones(p,payload)
    local result=payload.normalizedResult
    if payload.triggeringPlayerId~=payload.authorizedPlayerId or payload.outcome~='completed' or
        type(result)~='table' or not result.changed or not payload.movedItemOrigins or #payload.movedItemOrigins==0 then return {} end
    local R=Shared.Rules
    local supply=R.supply(p)
    if not supply then return {} end
    local returned={}
    for _,marker in ipairs(Global.Content.FindInstances({zoneId=supply,typeId='core.player_marker'})) do
        if marker.ownerSubject==p then returned[marker.id]=true end
    end
    local zones={}
    for _,row in ipairs(payload.movedItemOrigins) do
        if returned[row.itemId] then
            returned[row.itemId]=nil
            zones[#zones+1]=row.fromZoneId
        end
    end
    return zones
end

local function paymentCard(p,zone,source)
    local storage=Global.Content.FindZones({id=zone})[1]
    local card=storage and storage.parentKind=='Item' and Global.Content.GetInstance(storage.parentId)
    if not card or card.id==source or card.contentType~='character' or card.controller~=p then return nil end
    local location=Global.Content.FindZones({id=card.zoneId})[1]
    if not location or location.owner~=p then return nil end
    if location.templateId=='core.zone.character_discard' then
        return card.id,location.id
    end
    if location.templateId=='core.zone.character_persistent' or location.templateId=='core.zone.character_covered' then
        return card.id
    end
end

local function replenishReturnedCard(p,c,result)
    if type(result)~='table' or not result.changed or result.movedCount~=1 or
        not result.movedItemIds or result.movedItemIds[1]~=c.card then return {} end
    local card=Global.Content.GetInstance(c.card)
    local donor=Global.Content.GetInstance(c.source)
    if not card or card.controller~=p or card.zoneId~=c.persistent or
        not donor or donor.controller~=p or donor.zoneId~=c.persistent then return {} end
    return {Shared.Rules.transfer(p,c.markers,c.from,c.zone,'core.item_transfer')}
end

local function offer(p,source,zones,first)
    local R=Shared.Rules
    local donor=Global.Content.GetInstance(source)
    if not donor or donor.controller~=p or donor.zoneId~=R.zone({templateId='core.zone.character_persistent',owner=p}) then return {} end
    local from=R.storage(source)
    local stock=R.inventory(from,p)
    if #stock==0 then return {} end
    while #zones>0 do
        local zone,remaining,count=zones[1],{},0
        for _,id in ipairs(zones) do
            if id==zone then count=count+1 else remaining[#remaining+1]=id end
        end
        local card,discard=paymentCard(p,zone,source)
        local maximum=minimum(count,#stock)
        if card and (not first or first<=maximum) then
            if maximum>pageSize and not first then
                local ids,labels={},{}
                for low=1,maximum,pageSize do
                    local key=tostring(low)
                    ids[#ids+1]=key
                    labels[#labels+1]={candidateId=key,label=Text.Ref('diy.operator_cards:warfarin_range',
                        {card=Text.Item(card),minimum=low,maximum=minimum(low+pageSize-1,maximum)})}
                end
                local pages=Effect.WithPresentation(Effect.Choice({player=p,options=ids,minSelections=0,maxSelections=1,
                    promptKey=prompt}),{interaction={prompt=Text.Ref(prompt),options=labels}})
                return {Effect.WithContext(pages,{stage='range',source=source,zones=zones})}
            end
            local choices={}
            for n=first or 1,minimum((first or 1)+pageSize-1,maximum) do
                local ids={}
                for i=1,n do ids[i]=stock[i] end
                local transfer
                if discard then
                    transfer=Effect.WithContext(R.transfer(p,{card},discard,donor.zoneId,'core.character_card_transfer'),
                        {stage='returned',source=source,card=card,persistent=donor.zoneId,markers=ids,from=from,zone=zone})
                else
                    transfer=R.transfer(p,ids,from,zone,'core.item_transfer')
                end
                choices[#choices+1]={id=tostring(n),label=Text.Ref('diy.operator_cards:warfarin_amount',{card=Text.Item(card),count=n}),
                    effects={transfer}}
            end
            local menu=R.menu(p,prompt,choices,true)
            if #remaining>0 then menu=Effect.WithContext(menu,{stage='next',source=source,zones=remaining}) end
            return {menu}
        end
        zones=remaining
        first=nil
    end
    return {}
end

return function(ctx)
    local R,p=Shared.Rules,ctx.playerId
    local source=ctx.payload.sourceItemId or ctx.payload.cardInstanceRef
    if ctx.eventType=='CharacterEffectActivated' then
        local effects=R.initial(p,source,5)
        if #effects>0 then return {Effect.WithContext(effects[1],{stage='initialized',source=source})} end
    elseif ctx.eventType=='PlayerCleanupStarted' then
        return R.spend(p,source,3,'warfarin')
    elseif ctx.eventType=='EffectCompleted' then
        local c=R.context(ctx)
        if c and c.stage=='returned' then return replenishReturnedCard(p,c,ctx.payload.normalizedResult) end
        if c and c.stage=='next' then return offer(p,c.source,c.zones) end
        if c and c.stage=='range' then
            local answer=ctx.payload.normalizedResult
            local first=type(answer)=='string' and tonumber(answer)
            if first then return offer(p,c.source,c.zones,first) end
            local rest={}
            for _,zone in ipairs(c.zones) do if zone~=c.zones[1] then rest[#rest+1]=zone end end
            return offer(p,c.source,rest)
        end
        if c and c.stage=='initialized' then source=c.source
        elseif not source or ctx.payload.triggerEventType~='EffectCompleted' or ctx.payload.effectTypeId~='effect.item.move' then
            return {}
        elseif #R.inventory(R.storage(source),p)>0 then
            local zones=paidZones(p,ctx.payload)
            if #zones>0 then return offer(p,source,zones) end
            return {}
        end
    else return {} end
    if not source or #R.inventory(R.storage(source),p)>0 then return {} end
    local card=Global.Content.GetInstance(source)
    local box=R.box()
    if card and box and card.zoneId~=box then return {R.transfer(p,{source},card.zoneId,box,'core.character_card_transfer')} end
    return {}
end
