-- 直接从源持久牌储区转移至另一持久牌储区，避免经过供应区误触发代替支付。
local function put(ctx, ids, index)
    local R, p = Shared.Rules, ctx.playerId
    local persistent = R.persistent(p)
    local zoneToCard = {}
    for _, card in ipairs(persistent) do
        local zone = R.storage(card)
        if zone then zoneToCard[zone] = card end
    end
    local item
    while ids[index] do
        local candidate = Global.Content.GetInstance(ids[index])
        if candidate and candidate.ownerSubject == p and zoneToCard[candidate.zoneId] then
            item = candidate
            break
        end
        index = index + 1
    end
    if not item then return {} end
    local options = {}
    for i, card in ipairs(persistent) do
        local targetZone = R.storage(card)
        if targetZone and targetZone ~= item.zoneId then
            options[#options + 1] = {
                id = 'target' .. i,
                text = Text.Ref('diy.operator_cards:put', {card = Text.Item(card)}),
                maxExecutions = 1,
                effects = {R.transfer(p, {item.id}, item.zoneId, targetZone)}
            }
        end
    end
    if #options == 0 then return put(ctx, ids, index + 1) end
    return {Effect.WithContext(
        Effect.WithPresentation(
            Effect.AllocateEffects({apiVersion = 1, player = p, options = options, totalExecutions = 1, allowEndAction = true}),
            {interaction = {prompt = Text.Ref('diy.operator_cards:silverash_the_reignfrost_put_marker', {card = Text.Item(zoneToCard[item.zoneId])})}}
        ),
        {stage = 'placed', ids = ids, index = index}
    )}
end

return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    local c = R.context(ctx)
    if ctx.eventType == 'CharacterEffectActivated' then
        local effects = {R.gain(p, 'iron', 3), R.gain(p, 'pure_originium', 1)}
        local persistent = R.persistent(p)
        if #persistent < 2 then return effects end
        local markers = {}
        for _, card in ipairs(persistent) do
            local zone = R.storage(card)
            for _, id in ipairs(R.inventory(zone, p)) do
                markers[#markers + 1] = {id = id, card = card}
            end
        end
        if #markers == 0 then return effects end
        for start = 1, #markers, 16 do
            local pageIds, labels = {}, {}
            for i = start, start + 15 do
                local marker = markers[i]
                if marker then
                    pageIds[#pageIds + 1] = marker.id
                    labels[#labels + 1] = {
                        candidateId = marker.id,
                        label = Text.Ref('diy.operator_cards:take', {card = Text.Item(marker.card)})
                    }
                end
            end
            effects[#effects + 1] = Effect.WithContext(
                Effect.WithPresentation(
                    Effect.Choice({
                        player = p,
                        options = pageIds,
                        minSelections = 0,
                        maxSelections = #pageIds,
                        promptKey = 'diy.operator_cards:silverash_the_reignfrost_pick_markers'
                    }),
                    {
                        interaction = {
                            prompt = Text.Ref('diy.operator_cards:silverash_the_reignfrost_pick_markers'),
                            options = labels
                        }
                    }
                ),
                {stage = 'picked', last = start + 15 >= #markers, source = ctx.payload.cardInstanceRef}
            )
        end
        return effects
    elseif c and c.stage == 'picked' then
        local memory = ctx.memory
        local all = memory[c.source] or {}
        local answer = ctx.payload.normalizedResult
        if type(answer) == 'string' then
            if answer ~= '' then all[#all + 1] = answer end
        elseif type(answer) == 'table' then
            for _, id in ipairs(answer) do
                if type(id) == 'string' and id ~= '' then all[#all + 1] = id end
            end
        end
        if c.last then
            memory[c.source] = nil
            return {effects = put(ctx, all, 1), memory = memory}
        end
        memory[c.source] = all
        return {effects = {}, memory = memory}
    elseif c and c.stage == 'placed' then
        local result = ctx.payload.normalizedResult
        if type(result) == 'table' and result.outcome == 'completed' then
            return put(ctx, c.ids, c.index + 1)
        elseif type(result) == 'table' and result.outcome == 'stopped_on_failure' then
            return put(ctx, c.ids, c.index)
        end
    end
    return {}
end
