local R = {}

function R.gain(p, resource, amount)
    return Effect.GainResource({recipient=p, resourceType=resource, amount=amount})
end

function R.pay(p, resource, amount)
    return Effect.PayResource({payer=p, resourceType=resource, amount=amount})
end

function R.score(p, amount)
    return Effect.GainScore({recipient=p, amount=amount})
end

function R.place(p)
    return Effect.PlaceInfluence({executingPlayer=p, ownerSubject=p, influenceSource='player_supply'})
end

function R.remove(p, filter, n)
    return Effect.RemoveInfluence({apiVersion=3, targetMode='select', executingPlayer=p,
        subjectFilter=filter, count=n, requiredCount=n, requireCompleteSelection=true})
end

function R.replace(p)
    return Effect.ReplaceInfluence({apiVersion=3, targetMode='select', executingPlayer=p,
        subjectFilter='any', count=1, requiredCount=1})
end

function R.move(p, filter, n)
    return Effect.MoveInfluence({apiVersion=3, targetMode='select', executingPlayer=p,
        subjectFilter=filter, count=n, requiredCount=n, distinctPolicy='instance'})
end

function R.cost(left, right, promptKey)
    local args = {leftEffects={left}, rightEffects=right, ruleCondition=true}
    if not promptKey or promptKey == '' then
        return Effect.Condition(args)
    end
    local fullKey = string.find(promptKey, ':', 1, true) and promptKey or ('diy.operator_cards:'..promptKey)
    args.declinePromptKey = fullKey
    return Effect.WithPresentation(Effect.Condition(args), {interaction={prompt=Text.Ref(fullKey)}})
end

function R.upgrade(p)
    return Flow.UpgradeDistinctEnterprises({apiVersion=1,player=p,count=1, levels=1})
end

function R.special(p, enterprise)
    local args={apiVersion=1, player=p, unlockedByPlayer=p}
    if enterprise then args.enterpriseItemIds={enterprise} end
    return Effect.ActivateEnterpriseSpecial(args)
end

function R.menu(p, key, choices, optional)
    local branches, labels = {}, {}
    for _, choice in ipairs(choices) do
        branches[#branches+1] = {id=choice.id, effects=choice.effects}
        labels[#labels+1] = {candidateId=choice.id, label=choice.label or Text.Ref('diy.operator_cards:'..choice.id)}
    end
    return Effect.WithPresentation(Effect.Choice({player=p, branches=branches, minSelections=optional and 0 or 1,
        maxSelections=1, promptKey=key}), {interaction={prompt=Text.Ref(key), options=labels}})
end

function R.pick(p, ids, key, minimum, maximum, context)
    local labels = {}
    for _, id in ipairs(ids) do
        labels[#labels+1] = {candidateId=id, label=Text.Ref('core:interaction.entity.item', {entity=Text.Item(id)})}
    end
    return Effect.WithContext(Effect.WithPresentation(Effect.Choice({player=p, options=ids,
        minSelections=minimum, maxSelections=maximum, promptKey=key}),
        {interaction={prompt=Text.Ref(key), options=labels}}), context)
end

function R.context(ctx)
    if ctx.eventType=='EffectCompleted' and ctx.payload.outcome=='completed' then
        return ctx.payload.continuationContext
    end
end

function R.zone(filter)
    local zones = Global.Content.FindZones(filter)
    if #zones == 1 then return zones[1].id end
end

function R.box()
    return R.zone({templateId='core.zone.box_retired'})
end

function R.inventory(zone, player)
    local ids = {}
    if zone then
        for _, item in ipairs(Global.Content.FindInstances({zoneId=zone, typeId='core.player_marker'})) do
            if item.ownerSubject==player then ids[#ids+1]=item.id end
        end
    end
    table.sort(ids)
    return ids
end

function R.storage(card)
    return R.zone({parentId=card, localZoneId='markers'})
end

function R.supply(p)
    return R.zone({templateId='core.zone.player_supply', owner=p})
end

function R.transfer(p, ids, from, to, profile)
    return Effect.MoveItem({apiVersion=4, operation='transfer', player=p,
        selector={mode='explicit', itemIds=ids, expectedSource={zoneId=from}},
        destination=to and {zoneId=to} or {kind='original_supply'},
        insertion={kind='unordered'}, operationProfileId=profile or 'core.player_marker_storage',
        requiredCount=#ids})
end

function R.initial(p, card, limit)
    local supply, storage = R.supply(p), R.storage(card)
    local ids = R.inventory(supply, p)
    if not storage or #ids==0 then return {} end
    local n = #ids
    if n>limit then n=limit end
    return {Effect.WithPresentation(
        Flow.ChooseTransferCount({apiVersion=1,player=p,itemIds=ids, sourceZoneId=supply, destinationZoneId=storage,
            operationProfileId='core.player_marker_storage', maximumCount=n, allowDecline=true}),
        {interaction={
            prompt=Text.Ref('diy.operator_cards:load_markers_prompt', {card=Text.Item(card), count=n}),
            candidateIntegerLabel={key='diy.operator_cards:load_markers_count', arguments={{name='count', multiplier=1}}}
        }}
    )}
end

-- 本牌自己的标记费用。跨牌替代须由宿主在实际移除前统一处理。
function R.spend(p, card, count, purpose)
    local zone=R.storage(card)
    local own=R.inventory(zone,p)
    if #own<count then return {} end
    local ids={}
    for i=1,count do ids[i]=own[i] end
    local cost=R.transfer(p,ids,zone,nil)
    local reward, promptKey
    if purpose=='vina_victoria' then
        cost=Effect.WithContext(cost,{stage='vina_victoria_marker_paid',source=card,marker=ids[1]})
        reward, promptKey = R.place(p), 'condition.vina_victoria_tactic'
    elseif purpose=='astgenne' then reward, promptKey = R.score(p,2), 'condition.astgenne_tactic'
    elseif purpose=='warfarin' then reward, promptKey = R.replace(p), 'condition.warfarin_tactic'
    else reward, promptKey = R.place(p), 'condition.ptilopsis_tactic' end
    return {R.cost(cost,{reward},promptKey)}
end

-- 精确权限与定义中的 carrier 声明配套。其他包即使同名储区也不会成为候选。
local markerCards={
    ['operator.passenger']=true, ['infected.character.lin']=true, ['infected.character.swire']=true,
    ['diy.operator_cards.fartooth']=true, ['diy.operator_cards.warfarin']=true,
    ['diy.operator_cards.astgenne']=true, ['diy.operator_cards.vina_victoria']=true,
    ['diy.operator_cards.silverash_the_reignfrost']=true, ['diy.operator_cards.ptilopsis']=true
}

function R.persistent(p)
    local cards={}
    for _, zone in ipairs(Global.Content.FindZones({templateId='core.zone.character_persistent',owner=p})) do
        for _, item in ipairs(Global.Content.FindInstances({zoneId=zone.id})) do
            if item.controller==p and markerCards[item.definitionId] and R.storage(item.id) then cards[#cards+1]=item.id end
        end
    end
    table.sort(cards)
    return cards
end

function R.enterpriseLevel(p,id)
    for _, zone in ipairs(Global.Content.FindZones({parentId=id,templateId='core.zone.board_marker_track',owner=p})) do
        for _, marker in ipairs(Global.Content.FindInstances({zoneId=zone.id,typeId='core.player_marker'})) do
            if marker.ownerSubject==p then
                for level=0,5 do
                    if marker.slotId=='level_'..level then return level end
                end
            end
        end
    end
end

function R.enterprises(p,excluded)
    local ids={}
    for _, zone in ipairs(Global.Content.FindZones({templateId='core.zone.enterprise_display'})) do
        for _, board in ipairs(Global.Content.FindInstances({zoneId=zone.id,contentType='enterprise'})) do
            if board.id~=excluded and R.enterpriseLevel(p,board.id) then ids[#ids+1]=board.id end
        end
    end
    table.sort(ids)
    return ids
end

function R.lowest(p,id,includeCurrent)
    -- 全部印刷特效包含高于当前合作等级的候选。只有“当前级”分支读取玩家等级。
    local all=PlayerData.Get(p).enterpriseSpecialCandidates
    local minimum, current
    if includeCurrent then current=R.enterpriseLevel(p,id) end
    for _, item in ipairs(all) do
        if item.enterpriseItemId==id and (not minimum or item.level<minimum) then minimum=item.level end
    end
    local ids,seen={},{}
    local singleSpecial
    for _, item in ipairs(all) do
        if item.enterpriseItemId==id and (item.level==minimum or item.level==current) and not seen[item.specialId] then
            ids[#ids+1]=item.candidateId
            seen[item.specialId]=true
            singleSpecial=item.specialId
        end
    end
    if #ids>0 then
        local args={apiVersion=1,player=p,unlockedByPlayer=p,enterpriseItemIds={id},candidateIds=ids}
        if #ids==1 then args.specialId=singleSpecial end
        return Effect.ActivateEnterpriseSpecial(args)
    end
end

function R.upgradeSpecial(ctx,includeCurrent)
    local p, c=ctx.playerId, R.context(ctx)
    if ctx.eventType=='CharacterEffectActivated' then
        local ids=R.enterprises(p)
        if #ids>0 then return {R.pick(p,ids,'diy.operator_cards:enterprise',1,1,{stage='enterprise'})} end
    elseif c and c.stage=='enterprise' then
        local id=ctx.payload.normalizedResult
        local level=R.enterpriseLevel(p,id)
        if level==5 then
            local special=includeCurrent and R.lowest(p,id,true) or R.special(p,id)
            return special and {special} or {}
        elseif level then
            return {Effect.WithContext(Effect.UpgradeEnterprise({apiVersion=1,player=p,enterpriseItemId=id,levels=1}),
                {stage='upgraded',id=id,previous=level})}
        end
    elseif c and c.stage=='upgraded' then
        local current=R.enterpriseLevel(p,c.id)
        if current and current>c.previous then
            local effects={}
            local lowest=R.lowest(p,c.id,includeCurrent)
            if lowest then effects[#effects+1]=lowest end
            if not includeCurrent and current==5 then effects[#effects+1]=R.special(p,c.id) end
            return effects
        end
    end
    return {}
end

return R
