-- 隔离用策略入口。测试副本为逻各斯声明仅控制者可见的 inspected 设施储区。
local function top(player, context)
    return Effect.WithContext(Effect.MoveItem({
        apiVersion=4, player=player, operation='transfer',
        selector={mode='top', zoneId=context.deck, count=1, itemTypeId='core.facility_card'},
        destination={zoneId=context.holding}, insertion={kind='unordered'},
        operationProfileId='core.facility_card_transfer', requiredCount=1
    }), context)
end

local function restore(player, context, record)
    local ids={}
    for _,id in ipairs(record.inspected) do
        local item=Global.Content.GetInstance(id)
        if item and item.zoneId==context.holding then ids[#ids+1]=id end
    end
    if #ids==0 then return {} end
    return {Effect.WithContext(Effect.MoveItem({
        apiVersion=4, player=player, operation='transfer',
        selector={mode='explicit', itemIds=ids, expectedSource={zoneId=context.holding}},
        destination={zoneId=context.deck}, insertion={kind='top'},
        operationProfileId='core.facility_card_transfer', requiredCount=#ids
    }),{stage='restored',holding=context.holding,expected=#ids})}
end

return function(ctx)
    local player, memory = ctx.playerId, ctx.memory
    if ctx.eventType=='CharacterEffectActivated' then
        local deck=Global.Content.FindZones({localZoneId='facility_deck'})[1]
        local holding=Global.Content.FindZones({parentId=ctx.payload.cardInstanceRef, localZoneId='inspected'})[1]
        -- 隔离验证用一笔 MoveItem 原序归还所有看过的牌。
        if not deck or deck.itemCount>99 or not holding or holding.itemCount~=0 then return {} end
        local colors={'blue','red','yellow','rainbow'}
        local labels={}
        for _,color in ipairs(colors) do
            labels[#labels+1]={candidateId=color,label=Text.Ref('diy.operator_cards:inspect_'..color)}
        end
        local choice=Effect.WithPresentation(Effect.Choice({player=player,options=colors,minSelections=1,maxSelections=1}),
            {interaction={prompt=Text.Ref('diy.operator_cards:inspect_color'),options=labels}})
        return {Effect.WithContext(choice,{stage='color',deck=deck.id,holding=holding.id})}
    end
    local payload=ctx.payload
    local c=payload.continuationContext
    if ctx.eventType~='EffectCompleted' or not c then return {} end
    local record=memory[player]
    if c.stage~='color' and (not record or record.holding~=c.holding or not record.inspected) then return {} end
    if payload.outcome~='completed' then
        if c.stage=='inspect' then return restore(player,c,record) end
        return {}
    end
    if c.stage=='color' then
        local color=payload.normalizedResult
        if color~='blue' and color~='red' and color~='yellow' and color~='rainbow' then return {} end
        local deck=Global.Content.FindZones({id=c.deck})[1]
        if not deck or deck.itemCount>99 then return {} end
        memory[player]={color=color,skipped=0,inspected={},holding=c.holding}
        if deck.itemCount==0 then return {effects={},memory=memory} end
        return {effects={top(player,{stage='inspect',deck=c.deck,holding=c.holding})},memory=memory}
    end
    if c.stage=='restored' then
        local r=payload.normalizedResult
        if r.changed and r.movedCount==c.expected then
            memory[player].inspected=nil
            return {effects={},memory=memory}
        end
        return {}
    end
    if c.stage~='inspect' then return {} end
    local r=payload.normalizedResult
    if type(r)~='table' or not r.changed or r.movedCount~=1 or not r.movedItemIds
        or not r.receiptId or record.lastReceipt==r.receiptId then return {} end
    local id=r.movedItemIds[1]
    local item=Global.Content.GetInstance(id)
    record.lastReceipt=r.receiptId
    record.inspected[#record.inspected+1]=id
    if not item or item.zoneId~=c.holding or not item.color then
        return {effects=restore(player,c,record),memory=memory}
    end
    if item.color==record.color then
        record.target=id
    else
        record.skipped=record.skipped+1
        local deck=Global.Content.FindZones({id=c.deck})[1]
        if deck and deck.itemCount>0 then
            return {effects={top(player,c)},memory=memory}
        end
    end
    return {effects=restore(player,c,record),memory=memory}
end
