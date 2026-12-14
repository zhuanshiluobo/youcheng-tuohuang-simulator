local function take(p, c)
    return Effect.MoveItem({apiVersion=4,player=p,operation='transfer',
        selector={mode='top',zoneId=c.deck,count=1,itemTypeId='core.facility_card'},
        destination={zoneId=c.holding},insertion={kind='unordered'},
        operationProfileId='core.facility_card_transfer',requiredCount=1})
end

local function restore(p, c)
    local block=c.blocks[#c.blocks]
    if not block then return {} end
    local ids={}
    for id in string.gmatch(block,'[^,]+') do ids[#ids+1]=id end
    local remaining={}
    for i=1,#c.blocks-1 do remaining[i]=c.blocks[i] end
    c.blocks=remaining
    c.stage='restore'
    c.count=#ids
    return {Effect.WithContext(Effect.MoveItem({apiVersion=4,player=p,operation='transfer',
        selector={mode='explicit',itemIds=ids,expectedSource={zoneId=c.holding}},
        destination={zoneId=c.deck},insertion={kind='top'},operationProfileId='core.facility_card_transfer',
        requiredCount=#ids}),c)}
end

local function build(p,c)
    local spec={apiVersion=3,player=p,targetMode='explicit',facilityId=c.target,
        expectedSourceZoneId=c.deck,sourceKind='deck',paymentMode='auto',consumeMainAction=false}
    if c.skipped>0 then
        spec.paymentOptions={}
        local remaining=c.skipped
        while remaining>0 do
            local units=remaining
            if units>99 then units=99 end
            spec.paymentOptions[#spec.paymentOptions+1]={ruleId='diy.operator_cards.logos.discount'..#spec.paymentOptions,
                allowedResourceTypes={'Originium','OriginiumShard','Iron'},maxUnits=units,
                insertion={apiVersion=1,maxUses=1,presentation={label=Text.Ref('diy.operator_cards:logos_discount'),
                    ariaLabel=Text.Ref('diy.operator_cards:logos_discount'),description=Text.Ref('diy.operator_cards:logos_discount_description')}}}
            remaining=remaining-units
        end
    end
    return {Effect.Build(spec)}
end

return function(ctx)
    local R,p=Shared.Rules,ctx.playerId
    if ctx.eventType=='CharacterEffectActivated' then
        local deck=Global.Content.FindZones({localZoneId='facility_deck'})[1]
        local holding=Global.Content.FindZones({parentId=ctx.payload.cardInstanceRef,localZoneId='inspected'})[1]
        if not deck or deck.itemCount==0 or not holding or holding.itemCount~=0 then return {} end
        local c={stage='first',deck=deck.id,holding=holding.id,skipped=0,blocks={}}
        local choices={}
        for _,color in ipairs({'blue','red','yellow','rainbow'}) do
            choices[#choices+1]={id=color,label=Text.Ref('diy.operator_cards:inspect_'..color),effects={take(p,c)}}
        end
        return {Effect.WithContext(R.menu(p,'diy.operator_cards:inspect_color',choices,false),c)}
    end
    if ctx.eventType~='EffectCompleted' then return {} end
    local saved=ctx.payload.continuationContext
    if not saved then return {} end
    local c={stage=saved.stage,deck=saved.deck,holding=saved.holding,color=saved.color,
        skipped=saved.skipped,target=saved.target,count=saved.count,blocks={}}
    for _,block in ipairs(saved.blocks) do c.blocks[#c.blocks+1]=block end
    local result=ctx.payload.normalizedResult
    if c.stage=='restore' then
        if ctx.payload.outcome~='completed' or not result.changed or result.movedCount~=c.count then return {} end
        if #c.blocks>0 then return restore(p,c) end
        local holding=Global.Content.FindZones({id=c.holding})[1]
        if c.target and holding and holding.itemCount==0 then return build(p,c) end
        return {}
    end
    local id
    if c.stage=='first' then
        if ctx.payload.outcome~='completed' then return {} end
        c.color=result
        local items=Global.Content.FindInstances({zoneId=c.holding,typeId='core.facility_card'})
        if #items~=1 then return {} end
        id=items[1].id
    elseif c.stage=='inspect' then
        if ctx.payload.outcome~='completed' or type(result)~='table' or not result.changed or
            result.movedCount~=1 or not result.movedItemIds then return restore(p,c) end
        id=result.movedItemIds[1]
    else return {} end
    local item=Global.Content.GetInstance(id)
    if not item or item.zoneId~=c.holding then return restore(p,c) end
    -- 实例 ID 为宿主的稳定引用。每批长度受续接字符串上限约束，按后批先回、批内原序归还。
    local i=#c.blocks
    if i==0 or #c.blocks[i]+1+#id>960 then c.blocks[i+1]=id else c.blocks[i]=c.blocks[i]..','..id end
    if item.color==c.color then
        c.target=id
    elseif item.color then
        c.skipped=c.skipped+1
        local deck=Global.Content.FindZones({id=c.deck})[1]
        if deck and deck.itemCount>0 then
            c.stage='inspect'
            return {Effect.WithContext(take(p,c),c)}
        end
    end
    return restore(p,c)
end
