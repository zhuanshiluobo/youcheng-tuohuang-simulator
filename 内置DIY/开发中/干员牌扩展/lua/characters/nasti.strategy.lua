-- 施工标记留在本牌的施工区，用已公开的设施实例记录它对应哪张牌。
local function supplyCards()
    local ids,set={},{}
    for _,slot in ipairs(Global.Facilities.GetSupplyLayers()) do
        for _,id in ipairs(slot.itemIds) do
            set[id]=true
            if Global.Content.GetInstance(id) then ids[#ids+1]=id end
        end
    end
    return ids,set
end

local function load(p,remaining)
    local R=Shared.Rules
    local cards=R.persistent(p)
    if #cards==0 or #R.inventory(R.supply(p),p)==0 then return {} end
    return {R.pick(p,cards,'diy.operator_cards:nasti_load',0,1,{stage='load',remaining=remaining})}
end

local function release(ctx,source,holding)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    local sites=m[source]
    if not sites or not holding then return {effects={},memory=m} end
    local _,stillInSupply=supplyCards()
    local stock={}
    for _,id in ipairs(R.inventory(holding,p)) do stock[id]=true end
    local departed={}
    for marker,record in pairs(sites) do
        if not record.releasing and (not stillInSupply[record.facility] or not stock[marker]) then
            departed[#departed+1]=marker
        end
    end
    table.sort(departed)
    local effects={}
    for _,marker in ipairs(departed) do
        if stock[marker] then
            sites[marker].releasing=true
            effects[#effects+1]=Effect.WithContext(R.transfer(p,{marker},holding,nil),
                {stage='release',source=source,marker=marker})
        else
            sites[marker]=nil
        end
    end
    if not next(sites) then m[source]=nil end
    return {effects=effects,memory=m}
end

return function(ctx)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    local c=R.context(ctx)
    local ended=ctx.payload.continuationContext
    if ctx.eventType=='EffectCompleted' and ended and ended.stage=='release' then
        local sites=m[ended.source]
        if not sites or not sites[ended.marker] then return {} end
        local r=ctx.payload.normalizedResult
        if not c or type(r)~='table' or not r.changed or r.movedCount~=1 or r.movedItemIds[1]~=ended.marker then
            sites[ended.marker].releasing=nil
            return {effects={},memory=m}
        end
        sites[ended.marker]=nil
        if not next(sites) then m[ended.source]=nil end
        return {effects={Effect.WithContext(R.place(p),{stage='influence'})},memory=m}
    elseif ctx.eventType=='EffectCompleted' and ctx.payload.continuationContext
        and ctx.payload.continuationContext.stage=='influence' then
        -- 两句各自结算；影响力操作收口后才按此时的牌和供应列补标记候选。
        return load(p,2)
    elseif c and c.stage=='load' then
        local target=ctx.payload.normalizedResult
        for _,card in ipairs(R.persistent(p)) do
            if card==target then
                local supply=R.supply(p)
                local id=R.inventory(supply,p)[1]
                if not id then return {} end
                return {Effect.WithContext(R.transfer(p,{id},supply,R.storage(card)),
                    {stage='loaded',remaining=c.remaining-1,marker=id})}
            end
        end
        return {}
    elseif c and c.stage=='loaded' then
        local r=ctx.payload.normalizedResult
        if c.remaining>0 and r.changed and r.movedItemIds[1]==c.marker then return load(p,c.remaining) end
        return {}
    end
    local source=c and c.source or ctx.payload.sourceItemId or ctx.payload.cardInstanceRef
    if not source then return {} end
    if not c and ctx.eventType~='CharacterEffectActivated' and not m[source] then return {} end
    local holding=R.zone({parentId=source,localZoneId='construction'})
    if ctx.eventType=='CharacterEffectActivated' then
        local tableZone=R.zone({templateId='core.zone.enterprise_display'})
        if tableZone and #Global.Content.FindInstances({zoneId=tableZone,contentType='enterprise'})>0 then
            -- 两句独立。升级的子节点只记录企业，选设施接在外层收口后。
            local attempt=Effect.Condition({ruleCondition=false,leftEffects={R.upgrade(p)},rightEffects={}})
            return {Effect.WithContext(attempt,{stage='upgraded',source=source})}
        end
    end
    if ctx.eventType=='CharacterEffectActivated' or (c and c.stage=='upgraded') then
        local ids=supplyCards()
        if holding and #ids>0 and #R.inventory(R.supply(p),p)>0 then
            return {R.pick(p,ids,'diy.operator_cards:nasti_site',1,1,{stage='pick',source=source})}
        end
    elseif c and c.stage=='pick' then
        local selected=ctx.payload.normalizedResult
        local _,inSupply=supplyCards()
        local supply=R.supply(p)
        local marker=R.inventory(supply,p)[1]
        if holding and inSupply[selected] and marker then
            return {Effect.WithContext(R.transfer(p,{marker},supply,holding),
                {stage='marked',source=source,facility=selected,marker=marker})}
        end
    elseif c and c.stage=='marked' then
        local r=ctx.payload.normalizedResult
        if not r.changed or r.movedCount~=1 or r.movedItemIds[1]~=c.marker then return {} end
        m[source]=m[source] or {}
        m[source][c.marker]={facility=c.facility}
        return release(ctx,source,holding)
    elseif m[source] and (ctx.eventType=='FacilityPlaced' or
        (ctx.eventType=='EffectCompleted' and ctx.payload.triggerEventType=='EffectCompleted')) then
        return release(ctx,source,holding)
    end
    return {}
end
