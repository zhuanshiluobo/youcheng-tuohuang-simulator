-- 规则阶段只存在权威Effect续接元数据中；不保留Lua VM或UI草稿。
local function copy(value)
    if type(value) ~= 'table' then return value end
    local result = {}; for key, item in pairs(value) do result[key] = copy(item) end; return result
end
local function state(ctx)
    if ctx.eventType == 'EffectCompleted' then
        if ctx.payload.continuationContext == nil or ctx.payload.outcome ~= 'completed' then return nil end
        return copy(ctx.payload.continuationContext)
    end
    local source = ctx.payload.cardInstanceRef or ctx.payload.sourceItemId or ctx.payload.enterpriseItemId
    if source == nil then error('content_source_missing') end
    return { source = source, stage = 'start' }
end
local function tag(effect, context, stage)
    local saved = copy(context); saved.stage = stage; return Effect.WithContext(effect, saved)
end
local function zone(localId, player)
    local filter = { localZoneId = localId }; if player ~= nil then filter.owner = player end
    local values = Global.Content.FindZones(filter)
    if #values ~= 1 then error('content_zone_missing:' .. localId) end
    return values[1].id
end
local function has(values, id)
    for _, value in ipairs(values or {}) do if value == id then return true end end; return false
end
local function choose(ctx, context, stage, ids, labels, prompt, minimum, kind)
    local options = {}; for _, id in ipairs(ids) do options[#options + 1] = { candidateId = id, label = labels[id] } end
    return tag(Effect.WithPresentation(Effect.Choice({ player = ctx.playerId, options = ids,
        minSelections = minimum or 1, maxSelections = 1, interactionType = kind or 'lua.choice', promptKey = prompt }),
        { interaction = { prompt = Text.Ref(prompt), options = options } }), context, stage)
end

local function cover(ctx, c)
    if GameData.GetPhase() ~= 'CharacterCover' then return {} end
    for _, slot in ipairs(PlayerData.Get(ctx.playerId).coveredCards) do
        if slot.reusable and slot.sourceEffectId == 'character-card:' .. c.source then return {} end
    end
    local ids, labels = {}, {}
    for _, id in ipairs(PlayerData.GetHand(ctx.playerId)) do
        local item = Global.Content.GetInstance(id)
        if item ~= nil and item.typeId == 'core.generated_character_card' then ids[#ids + 1] = id; labels[id] = Text.Ref('core:interaction.entity.item', { entity = Text.Item(id) }) end
    end
    return { choose(ctx, c, 'cover_selected', ids, labels, 'core:interaction.muelsyse.cover', 0, 'lua.choice') }
end
local function move(ctx, id, destination, reveal)
    local item = Global.Content.GetInstance(id)
    if item == nil then error('character_move_source_missing') end
    return Effect.MoveCharacterCard({ apiVersion = 2, player = ctx.playerId, itemRefs = {{ itemId = id }},
        expectedSource = { zoneId = item.zoneId, slotId = item.slotId }, destination = { zoneId = destination },
        insertion = { kind = 'unordered' }, operationProfileId = 'core.character_card_transfer', requiredCount = 1, reveal = reveal == true })
end
local function acquire(ctx, c)
    if c.index > #c.items then return cover(ctx, c) end
    local id = c.items[c.index]
    local branches, options = {}, {}
    for _, destination in ipairs({ 'hand', 'discard' }) do
        branches[#branches + 1] = { id = destination, effects = { tag(move(ctx, id, zone(destination, ctx.playerId)), c, 'acquired') } }
        options[#options + 1] = { candidateId = destination, label = Text.Ref('core:interaction.card.destination.' .. destination) }
    end
    return { Effect.WithPresentation(Effect.Choice({ player = ctx.playerId, branches = branches,
        minSelections = 1, maxSelections = 1, interactionType = 'character.card.destination',
        promptKey = 'core:interaction.card.destination.choose' }),
        { interaction = { prompt = Text.Ref('core:interaction.card.destination.choose', { card = Text.Item(id) }), options = options } }) }
end
local function moved(ctx, id)
    local result = ctx.payload.normalizedResult
    return ctx.payload.outcome == 'completed' and type(result) == 'table' and result.changed == true and result.movedCount == 1
        and type(result.movedItemIds) == 'table' and #result.movedItemIds == 1 and result.movedItemIds[1] == id
end
function PreviewValuation(ctx)
    local payload = ctx.payload or {}
    local saved = payload.continuationContext
    if type(saved) == 'table' then
        if saved.stage == 'done' then
            return { protocolVersion = 1, summary = { mechanismBonus = 0 } }
        elseif saved.stage == 'acquired' then
            local rem = type(saved.items) == 'table' and (#saved.items - (saved.index or 1)) or 0
            return { protocolVersion = 1, summary = { mechanismBonus = rem > 0 and (6.0 * rem) or 4.0 } }
        elseif saved.stage == 'cover_selected' or saved.stage == 'recycle_selected' then
            return { protocolVersion = 1, summary = { delta = { coverCharacter = 1 }, mechanismBonus = 6.0 } }
        end
    end
    return { protocolVersion = 1, summary = { mechanismBonus = 12.0 } }
end

return function(ctx)
    local c = state(ctx); if c == nil then return {} end
    if c.stage == 'start' then
        if ctx.eventType == 'CollectionStarted' then
            c.covered = {}
            for _, slot in ipairs(PlayerData.Get(ctx.playerId).coveredCards) do
                if slot.reusable and slot.sourceEffectId == 'character-card:' .. c.source then c.covered[#c.covered + 1] = slot.cardItemId end
            end
            if #c.covered == 0 then return {} end
            return { choose(ctx, c, 'recycle_selected', { 'recycle' }, {
                recycle = Text.Ref('core:interaction.muelsyse.recycle') }, 'core:interaction.muelsyse.recycle.choose', 0, 'effect.choice.execute') }
        elseif ctx.eventType == 'CharacterCardCovered' or ctx.eventType == 'CharacterUseFinished' then return cover(ctx, c) end
        c.items = {}; c.index = 1
        for _, item in ipairs(Global.Content.FindInstances({ zoneId = zone('flowing_shapes'), typeId = 'core.generated_character_card' })) do c.items[#c.items + 1] = item.id end
        table.sort(c.items)
        return acquire(ctx, c)
    elseif c.stage == 'acquired' then
        if not moved(ctx, c.items[c.index]) then return {} end
        c.index = c.index + 1; return acquire(ctx, c)
    elseif c.stage == 'cover_selected' then
        local id = ctx.payload.normalizedResult; if id == nil then return {} end
        return { tag(Effect.CoverCharacterCard({ apiVersion = 3, player = ctx.playerId, cardInstanceId = id, coverMode = 'additional',
            acceptedTypeId = 'core.generated_character_card', reusable = true, blockedActionRoundSequence = 0 }), c, 'done') }
    elseif c.stage == 'recycle_selected' then
        if ctx.payload.normalizedResult ~= 'recycle' then return {} end
        return { tag(Effect.RecycleCharacterCover({ apiVersion = 1, player = ctx.playerId, coveredItemIds = c.covered, sourceItemId = c.source }), c, 'done') }
    end
    return {}
end
