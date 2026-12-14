local P = 'diy.entrepreneur:magallan.'
local ABILITY_DEF = 'diy.entrepreneur.magallan.ability.V00'
local TENGLONG_DEF = 'diy.entrepreneur.magallan.tenglong_marker'

local function shallowCopy(v)
  local r = {}
  if type(v) == 'table' then
    for k, x in pairs(v) do r[k] = x end
  end
  return r
end

local function copyArray(arr)
  local r = {}
  if type(arr) == 'table' then
    for i = 1, #arr do r[i] = arr[i] end
  end
  return r
end

local function tref(suffix, args)
  return args and Text.Ref(P .. suffix, args) or Text.Ref(P .. suffix)
end

local function singleZone(filter)
  local z = Global.Content.FindZones(filter)
  return #z == 1 and z[1].id or nil
end

local function playerZone(templateId, who)
  return singleZone({ templateId = templateId, owner = who })
end

local function pickVal(res)
  if type(res) == 'string' and res ~= '' then return res end
  if type(res) == 'table' then
    if type(res.value) == 'string' and res.value ~= '' then return res.value end
    if type(res[1]) == 'string' and res[1] ~= '' then return res[1] end
  end
  return nil
end

local function directMove(actor, ids, fromZone, toZone, req)
  return Effect.MoveItem({
    apiVersion = 4,
    player = actor,
    operation = 'transfer',
    selector = { mode = 'explicit', itemIds = ids, expectedSource = { zoneId = fromZone } },
    destination = { zoneId = toZone },
    insertion = { kind = 'unordered' },
    operationProfileId = 'core.item_transfer',
    requiredCount = req or #ids
  })
end

local function moveFacilityToDeckTop(actor, cardId, fromZone, deckZone)
  return Effect.MoveItem({
    apiVersion = 4,
    player = actor,
    operation = 'transfer',
    selector = { mode = 'explicit', itemIds = { cardId }, expectedSource = { zoneId = fromZone } },
    destination = { zoneId = deckZone },
    insertion = { kind = 'top' },
    operationProfileId = 'core.facility_card_transfer',
    requiredCount = 1
  })
end

local function choiceExec(actor, suffix, promptArgs, branches, opts)
  return Effect.WithPresentation(
    Effect.Choice({
      player = actor,
      minSelections = 1,
      maxSelections = 1,
      interactionType = 'effect.choice.execute',
      promptKey = P .. suffix,
      branches = branches
    }),
    { interaction = { prompt = tref(suffix, promptArgs), options = opts } }
  )
end

local function findMagallan()
  local active = {}
  for _, z in ipairs(Global.Content.FindZones({ templateId = 'core.zone.entrepreneur_active' })) do
    active[z.id] = z.owner
  end
  local card = nil
  for _, inst in ipairs(Global.Content.FindInstances({ definitionId = ABILITY_DEF })) do
    if active[inst.zoneId] ~= nil then card = inst; break end
  end
  if not card then return nil end

  local owner, az = card.controller, card.zoneId
  local faces, roundCards = {}, {}
  for _, g in ipairs(card.roundChoices or {}) do
    if g.selectedCandidateId and g.selectedCandidateId ~= '' and g.activeFaceId and g.activeFaceId ~= '' then
      for _, c in ipairs(g.candidates or {}) do
        if c.candidateId == g.selectedCandidateId and c.faceId == g.activeFaceId then
          local ri = Global.Content.GetInstance(c.entityItemId)
          if ri and ri.zoneId == az then
            faces[g.activeFaceId] = true
            roundCards[g.activeFaceId] = ri.id
          end
        end
      end
    end
  end
  return { card = card, owner = owner, faces = faces, roundCards = roundCards }
end

local function tenglongInZone(zoneId, owner)
  if not zoneId then return {} end
  local ids = {}
  for _, item in ipairs(Global.Content.FindInstances({ zoneId = zoneId, definitionId = TENGLONG_DEF })) do
    if item.ownerSubject == owner then ids[#ids + 1] = item.id end
  end
  table.sort(ids)
  return ids
end

local function onBoardDrones(owner)
  local byId = {}
  local infs = Global.Map.FindInfluences({ owner = owner })
  for i = 1, #infs do
    local inf = infs[i]
    byId[inf.influenceId] = inf
  end
  local drones = {}
  local items = Global.Content.FindInstances({ definitionId = TENGLONG_DEF })
  for i = 1, #items do
    local item = items[i]
    local inf = byId[item.id]
    if inf then
      drones[#drones + 1] = {
        id = item.id,
        zoneId = item.zoneId,
        slotId = inf.slotId or '',
        locationId = inf.locationId or '',
        routeId = inf.routeId or ''
      }
    end
  end
  table.sort(drones, function(a, b) return a.id < b.id end)
  return drones
end

local function placeDroneSpec(who)
  return Effect.PlaceInfluence({
    executingPlayer = who,
    ownerSubject = who,
    influenceSource = 'player_supply',
    itemTypeId = 'entrepreneur.gang_marker',
    causeKind = 'other_intrinsic_flow'
  })
end

local function placeNormalSpec(who)
  return Effect.PlaceInfluence({
    executingPlayer = who,
    ownerSubject = who,
    influenceSource = 'player_supply',
    itemTypeId = 'core.player_marker',
    causeKind = 'other_intrinsic_flow'
  })
end

local function moveOwnInfluenceSpec(who)
  return Effect.MoveInfluence({
    apiVersion = 3,
    targetMode = 'select',
    executingPlayer = who,
    subjectFilter = 'self',
    count = 1,
    requiredCount = 0
  })
end

local function v1aOptionalRetireToDeploy(who)
  local supplyZone = playerZone('core.zone.player_supply', who)
  local retiredZone = singleZone({ templateId = 'core.zone.box_retired' })
  local supplyTenglong = tenglongInZone(supplyZone, who)
  if not supplyZone or not retiredZone or #supplyTenglong == 0 then return nil end
  local pr = tref('V1A.quick.condition')
  return Effect.WithPresentation(
    Effect.Condition({
      decisionPlayer = who,
      allowDecline = true,
      leftEffects = { directMove(who, { supplyTenglong[1] }, supplyZone, retiredZone, 1) },
      rightEffects = { placeNormalSpec(who) }
    }),
    { started = pr, interaction = { prompt = pr } }
  )
end

local function continueMoveAllDrones(who, movedList)
  local movedSet = {}
  for _, id in ipairs(movedList or {}) do movedSet[id] = true end
  local remaining = {}
  for _, d in ipairs(onBoardDrones(who)) do
    if not movedSet[d.id] then remaining[#remaining + 1] = d end
  end
  if #remaining == 0 then return {} end
  if #remaining == 1 then
    local nextMoved = copyArray(movedList)
    nextMoved[#nextMoved + 1] = remaining[1].id
    return {
      Effect.WithContext(
        Effect.MoveInfluence({ executingPlayer = who, targetInfluence = remaining[1].id }),
        { stage = 'v5a_move_loop', moved = nextMoved }
      )
    }
  end
  local branches, opts = {}, {}
  for _, d in ipairs(remaining) do
    local nextMoved = copyArray(movedList)
    nextMoved[#nextMoved + 1] = d.id
    branches[#branches + 1] = {
      id = d.id,
      effects = {
        Effect.WithContext(
          Effect.MoveInfluence({ executingPlayer = who, targetInfluence = d.id }),
          { stage = 'v5a_move_loop', moved = nextMoved }
        )
      }
    }
    local lbl = (d.locationId ~= '')
      and tref('V5A.move_all.option_loc', { drone = Text.Item(d.id), loc = Text.Location(d.locationId) })
      or tref('V5A.move_all.option_route', { drone = Text.Item(d.id) })
    opts[#opts + 1] = { candidateId = d.id, label = lbl }
  end
  return { choiceExec(who, 'V5A.move_all.prompt', nil, branches, opts) }
end

local function shortestDistanceSumFromDrones(owner, targetLoc)
  if not targetLoc or targetLoc == '' then return 0 end
  local drones = onBoardDrones(owner)
  if #drones == 0 then return 0 end
  local res = Global.Map.GetShortestDistances({ targets = { 'loc:' .. targetLoc }, graphMode = 'node', roadShortcut = false })
  local dist = res and res.distances
  if not dist then return 0 end
  local total = 0
  for i = 1, #drones do
    local drone = drones[i]
    local key = (drone.locationId ~= '' and ('loc:' .. drone.locationId))
      or (drone.routeId ~= '' and ('route:' .. drone.routeId))
      or nil
    if key and dist[key] ~= nil then
      total = total + dist[key]
    end
  end
  return total
end

return function(ctx)
  local p = ctx.payload or {}
  local abilityId = p.abilityId or p.actionId or ''
  local mem = shallowCopy(ctx.memory)

  if p.queryKind == 'facility.build.sources.v1' then
    local z = singleZone({ parentId = p.sourceItemId, localZoneId = 'revealed_facilities' })
    local ids = {}
    if z then
      for _, item in ipairs(Global.Content.FindInstances({ zoneId = z, contentType = 'facility' })) do
        ids[#ids + 1] = item.id
      end
      table.sort(ids)
    end
    return {
      queryId = p.queryId,
      basisDigest = p.basisDigest,
      items = ids
    }
  end

  -- Continuation branches
  if ctx.eventType == 'EffectCompleted' and type(p.continuationContext) == 'table' and type(p.continuationContext.stage) == 'string' then
    local saved = p.continuationContext
    local st = saved.stage

    if st == 'v1a_build_flipped' then
      local rawMoved = (type(p.normalizedResult) == 'table' and type(p.normalizedResult.movedItemIds) == 'table')
        and p.normalizedResult.movedItemIds or {}
      local movedIds = {}
      for i = 1, #rawMoved do
        if type(rawMoved[i]) == 'string' and rawMoved[i] ~= '' then
          movedIds[#movedIds + 1] = rawMoved[i]
        end
      end
      mem['v1a_flipped_' .. ctx.playerId] = movedIds
      return { effects = {}, memory = mem }
    end

    if st == 'v1a_peek_loaded' then
      local deckZone = singleZone({ localZoneId = 'facility_deck' })
      local peekZone = saved.peekZone
      local rawMoved = (type(p.normalizedResult) == 'table' and type(p.normalizedResult.movedItemIds) == 'table')
        and p.normalizedResult.movedItemIds or {}
      local movedIds = {}
      for i = 1, #rawMoved do movedIds[i] = rawMoved[i] end
      local effects = {}
      if #movedIds > 0 then
        local opts = {}
        for idx = 1, #movedIds do
          local cid = movedIds[idx]
          opts[idx] = { candidateId = cid, label = tref('V1A.peek.option', { index = idx, card = Text.Item(cid) }) }
        end
        effects[#effects + 1] = Effect.WithPresentation(
          Effect.Choice({
            player = ctx.playerId,
            options = movedIds,
            minSelections = 1,
            maxSelections = 1,
            promptKey = P .. 'V1A.peek.prompt'
          }),
          { interaction = { prompt = tref('V1A.peek.prompt'), options = opts } }
        )
      end
      if deckZone and peekZone then
        for i = #movedIds, 1, -1 do
          effects[#effects + 1] = moveFacilityToDeckTop(ctx.playerId, movedIds[i], peekZone, deckZone)
        end
      end
      return effects
    end

    if st == 'v5a_after_initial_place' then
      return continueMoveAllDrones(ctx.playerId, {})
    end

    if st == 'v5a_move_loop' then
      return continueMoveAllDrones(ctx.playerId, saved.moved or {})
    end

    if st == 'v5a_cover_paid' then
      local res = type(p.normalizedResult) == 'table' and p.normalizedResult or nil
      if p.outcome == 'completed' and res and (res.outcome == 'condition_met' or res.conditionMet == true) then
        local reserveZone = singleZone({ templateId = 'core.zone.box_reserve' })
        local supplyZone = playerZone('core.zone.player_supply', ctx.playerId)
        local reserveIds = tenglongInZone(reserveZone, ctx.playerId)
        if reserveZone and supplyZone and #reserveIds > 0 then
          local take = {}
          local n = #reserveIds >= 3 and 3 or #reserveIds
          for i = 1, n do take[#take + 1] = reserveIds[i] end
          return { directMove(ctx.playerId, take, reserveZone, supplyZone, #take) }
        end
      end
      return {}
    end

    return {}
  end

  -- V00 Setup: keep 5 Tenglong in player_supply, move remaining 20 to box_reserve
  if abilityId == 'diy.entrepreneur.magallan.V00.setup' then
    local supplyZone = playerZone('core.zone.player_supply', ctx.playerId)
    local reserveZone = singleZone({ templateId = 'core.zone.box_reserve' })
    if not supplyZone or not reserveZone then return {} end
    local allIds = tenglongInZone(supplyZone, ctx.playerId)
    if #allIds <= 5 then return {} end
    local toReserve = {}
    for i = 6, #allIds do toReserve[#toReserve + 1] = allIds[i] end
    return { directMove(ctx.playerId, toReserve, supplyZone, reserveZone, #toReserve) }
  end

  -- V00 Cover Phase: once per cover phase, pay 4 gold -> gain 1 Tenglong from box_reserve to player_supply
  if abilityId == 'diy.entrepreneur.magallan.V00.cover' and ctx.eventType == 'CharacterCardCovered' then
    if type(p.playerId) == 'number' and ('p' .. tostring(p.playerId)) ~= ctx.playerId then return {} end
    local round = GameData.GetRound()
    local memKey = 'v00_cover_' .. ctx.playerId
    if mem[memKey] == round then return {} end
    local reserveZone = singleZone({ templateId = 'core.zone.box_reserve' })
    local supplyZone = playerZone('core.zone.player_supply', ctx.playerId)
    local reserveIds = tenglongInZone(reserveZone, ctx.playerId)
    if not reserveZone or not supplyZone or #reserveIds == 0 then return {} end
    mem[memKey] = round
    local pr = tref('V00.cover.condition')
    return {
      effects = {
        Effect.WithPresentation(
          Effect.Condition({
            decisionPlayer = ctx.playerId,
            allowDecline = true,
            leftEffects = { Effect.PayResource({ player = ctx.playerId, cost = { GoldVoucher = 4 } }) },
            rightEffects = { directMove(ctx.playerId, { reserveIds[1] }, reserveZone, supplyZone, 1) }
          }),
          { started = pr, interaction = { prompt = pr } }
        )
      },
      memory = mem
    }
  end

  -- V00 Departure: force removed/replaced drone to box_retired
  if abilityId == 'diy.entrepreneur.magallan.V00.departure' and ctx.eventType == 'InfluenceRemoved' then
    if p.eventProtocolVersion ~= 2 then return {} end
    local myNum = tonumber(string.match(ctx.playerId or '', '^p(%d+)$'))
    if not myNum or p.ownerPlayerId ~= myNum or p.itemTypeId ~= 'entrepreneur.gang_marker' then return {} end
    local infId = p.influenceId or p.influenceItemId or ''
    if infId == '' then return {} end
    local inst = Global.Content.GetInstance(infId)
    if inst and inst.definitionId ~= TENGLONG_DEF then return {} end
    local S = findMagallan()
    if not S or S.owner ~= ctx.playerId then return {} end
    local targetZone = singleZone({ templateId = 'core.zone.box_retired' })
    if not targetZone then return {} end
    return {
      Effect.StoreRemovedInfluence({
        apiVersion = 3,
        player = ctx.playerId,
        influenceItemId = infId,
        destinationZoneId = targetZone
      })
    }
  end

  -- V1A Build Flow: flip top 2 facilities on build start; restore original order on cancel; choose order only after actual build if 2 remain
  if abilityId == 'diy.entrepreneur.magallan.V1A.build_flow' then
    local revZone = singleZone({ parentId = p.sourceItemId, localZoneId = 'revealed_facilities' })
    local deckZones = Global.Content.FindZones({ localZoneId = 'facility_deck' })
    if not revZone or #deckZones ~= 1 then return {} end
    local deck = deckZones[1]

    if ctx.eventType == 'FacilityBuildStarting' then
      if type(p.playerId) ~= 'number' or ('p' .. tostring(p.playerId)) ~= ctx.playerId then return {} end
      if p.sourceKind ~= 'supply' then return {} end
      local existing = Global.Content.FindInstances({ zoneId = revZone, contentType = 'facility' })
      if #existing > 0 or deck.itemCount <= 0 then return {} end
      local drawCount = deck.itemCount >= 2 and 2 or 1
      return {
        Effect.WithContext(
          Effect.MoveItem({
            apiVersion = 4,
            player = ctx.playerId,
            operation = 'transfer',
            selector = { mode = 'top', zoneId = deck.id, count = drawCount, itemTypeId = 'core.facility_card' },
            destination = { zoneId = revZone },
            insertion = { kind = 'unordered' },
            operationProfileId = 'core.facility_card_transfer',
            requiredCount = 0
          }),
          { stage = 'v1a_build_flipped', revZone = revZone }
        )
      }
    end

    if ctx.eventType == 'FacilityBuildEnded' then
      local actorNum = p.builderId or p.playerId
      if type(actorNum) == 'number' and ('p' .. tostring(actorNum)) ~= ctx.playerId then return {} end
      local currentSet = {}
      local fallback = {}
      for _, item in ipairs(Global.Content.FindInstances({ zoneId = revZone, contentType = 'facility' })) do
        currentSet[item.id] = true
        fallback[#fallback + 1] = item.id
      end
      local flipKey = 'v1a_flipped_' .. ctx.playerId
      local savedOrder = mem[flipKey]
      mem[flipKey] = nil
      if #fallback == 0 then return { effects = {}, memory = mem } end
      table.sort(fallback)
      local ordered = {}
      local used = {}
      if type(savedOrder) == 'table' then
        for i = 1, #savedOrder do
          local cid = savedOrder[i]
          if currentSet[cid] and not used[cid] then
            used[cid] = true
            ordered[#ordered + 1] = cid
          end
        end
      end
      for i = 1, #fallback do
        local cid = fallback[i]
        if not used[cid] then
          used[cid] = true
          ordered[#ordered + 1] = cid
        end
      end
      local effects = {}
      for i = #ordered, 1, -1 do
        effects[#effects + 1] = moveFacilityToDeckTop(ctx.playerId, ordered[i], revZone, deck.id)
      end
      return { effects = effects, memory = mem }
    end

    if ctx.eventType == 'FacilityPlaced' then
      local actorNum = p.builderId or p.playerId
      if type(actorNum) == 'number' and ('p' .. tostring(actorNum)) ~= ctx.playerId then return {} end
      local flipKey = 'v1a_flipped_' .. ctx.playerId
      mem[flipKey] = nil
      local cards = {}
      for _, item in ipairs(Global.Content.FindInstances({ zoneId = revZone, contentType = 'facility' })) do
        cards[#cards + 1] = item.id
      end
      table.sort(cards)
      if #cards == 0 then return { effects = {}, memory = mem } end
      if #cards == 1 then
        return { effects = { moveFacilityToDeckTop(ctx.playerId, cards[1], revZone, deck.id) }, memory = mem }
      end
      local c1, c2 = cards[1], cards[2]
      local branches = {
        {
          id = 'order_1_top',
          effects = {
            moveFacilityToDeckTop(ctx.playerId, c2, revZone, deck.id),
            moveFacilityToDeckTop(ctx.playerId, c1, revZone, deck.id)
          }
        },
        {
          id = 'order_2_top',
          effects = {
            moveFacilityToDeckTop(ctx.playerId, c1, revZone, deck.id),
            moveFacilityToDeckTop(ctx.playerId, c2, revZone, deck.id)
          }
        }
      }
      local opts = {
        { candidateId = 'order_1_top', label = tref('V1A.return_order.option', { topCard = Text.Item(c1), secondCard = Text.Item(c2) }) },
        { candidateId = 'order_2_top', label = tref('V1A.return_order.option', { topCard = Text.Item(c2), secondCard = Text.Item(c1) }) }
      }
      return { effects = { choiceExec(ctx.playerId, 'V1A.return_order.prompt', nil, branches, opts) }, memory = mem }
    end
  end

  -- V1A Quick: peek top 3 of facility_deck, then optional retire 1 supply Tenglong -> PlaceInfluence
  if abilityId == 'diy.entrepreneur.magallan.V1A.quick' then
    local effects = {}
    local peekZone = singleZone({ parentId = p.sourceItemId, localZoneId = 'peek_facilities' })
    local deckZones = Global.Content.FindZones({ localZoneId = 'facility_deck' })
    if peekZone and #deckZones == 1 and deckZones[1].itemCount > 0 then
      local cnt = deckZones[1].itemCount >= 3 and 3 or deckZones[1].itemCount
      effects[#effects + 1] = Effect.WithContext(
        Effect.MoveItem({
          apiVersion = 4,
          player = ctx.playerId,
          operation = 'transfer',
          selector = { mode = 'top', zoneId = deckZones[1].id, count = cnt, itemTypeId = 'core.facility_card' },
          destination = { zoneId = peekZone },
          insertion = { kind = 'unordered' },
          operationProfileId = 'core.facility_card_transfer',
          requiredCount = 0
        }),
        { stage = 'v1a_peek_loaded', peekZone = peekZone }
      )
    end
    local optDeploy = v1aOptionalRetireToDeploy(ctx.playerId)
    if optDeploy then effects[#effects + 1] = optDeploy end
    return effects
  end

  -- V1B Immediate & EventCardRevealed
  if abilityId == 'diy.entrepreneur.magallan.V1B.immediate.1' then
    return { placeDroneSpec(ctx.playerId) }
  end

  if abilityId == 'diy.entrepreneur.magallan.V1B.event_reveal' and ctx.eventType == 'EventCardRevealed' then
    if type(p.playerId) == 'number' and ('p' .. tostring(p.playerId)) ~= ctx.playerId then return {} end
    local effects = {}
    local gold = shortestDistanceSumFromDrones(ctx.playerId, p.targetLocationId or '')
    if gold > 0 then
      effects[#effects + 1] = Effect.GainResource({ recipient = ctx.playerId, resourceType = 'gold_voucher', amount = gold })
    end
    effects[#effects + 1] = moveOwnInfluenceSpec(ctx.playerId)
    return effects
  end

  -- V3A Quick
  if abilityId == 'diy.entrepreneur.magallan.V3A.quick' then
    return { placeDroneSpec(ctx.playerId) }
  end

  -- V3B Collection & Quick
  if abilityId == 'diy.entrepreneur.magallan.V3B.collection' and ctx.eventType == 'CollectionStarted' then
    local effects = {}
    for _, d in ipairs(onBoardDrones(ctx.playerId)) do
      if d.locationId ~= '' then
        local rp = Global.Map.GetResourcePoint(d.locationId)
        if rp and rp.amount and rp.amount > 0 then
          effects[#effects + 1] = Effect.GainResource({
            recipient = ctx.playerId,
            resourceType = rp.resourceType,
            amount = rp.amount
          })
        end
      end
    end
    return effects
  end

  if abilityId == 'diy.entrepreneur.magallan.V3B.quick' then
    local pr = tref('V3B.quick.condition')
    return {
      Effect.WithPresentation(
        Effect.Condition({
          decisionPlayer = ctx.playerId,
          allowDecline = true,
          leftEffects = { Effect.PayResource({ player = ctx.playerId, cost = { GoldVoucher = 6 } }) },
          rightEffects = { placeDroneSpec(ctx.playerId) }
        }),
        { started = pr, interaction = { prompt = pr } }
      )
    }
  end

  -- V3C Quick
  if abilityId == 'diy.entrepreneur.magallan.V3C.quick' then
    return { placeDroneSpec(ctx.playerId) }
  end

  -- V5A Immediate & Runtime
  if abilityId == 'diy.entrepreneur.magallan.V5A.immediate.1' then
    return {
      Effect.WithContext(placeDroneSpec(ctx.playerId), { stage = 'v5a_after_initial_place' })
    }
  end

  if abilityId == 'diy.entrepreneur.magallan.V5A.runtime' then
    local round = GameData.GetRound()
    if ctx.eventType == 'CharacterCardCovered' then
      if type(p.playerId) == 'number' and ('p' .. tostring(p.playerId)) ~= ctx.playerId then return {} end
      local coverKey = 'v5a_cover_' .. ctx.playerId
      if mem[coverKey] == round then return {} end
      local reserveZone = singleZone({ templateId = 'core.zone.box_reserve' })
      local supplyZone = playerZone('core.zone.player_supply', ctx.playerId)
      local reserveIds = tenglongInZone(reserveZone, ctx.playerId)
      if not reserveZone or not supplyZone or #reserveIds == 0 then return {} end
      mem[coverKey] = round
      local pr = tref('V5A.cover.condition')
      return {
        effects = {
          Effect.WithContext(
            Effect.WithPresentation(
              Effect.Condition({
                decisionPlayer = ctx.playerId,
                allowDecline = true,
                leftEffects = { Effect.PayResource({ player = ctx.playerId, cost = { PureOriginium = 1 } }) },
                rightEffects = {}
              }),
              { started = pr, interaction = { prompt = pr } }
            ),
            { stage = 'v5a_cover_paid' }
          )
        },
        memory = mem
      }
    end

    if ctx.eventType == 'EffectCompleted' then
      local res = p.normalizedResult
      local hasOwnDroneRemoved = false
      if type(res) == 'table' and type(res.removedItemIds) == 'table' then
        for _, id in ipairs(res.removedItemIds) do
          local inst = type(id) == 'string' and Global.Content.GetInstance(id) or nil
          if inst and inst.definitionId == TENGLONG_DEF and inst.ownerSubject == ctx.playerId then
            hasOwnDroneRemoved = true
            break
          end
        end
      end
      if not hasOwnDroneRemoved then return {} end
      local ar = GameData.GetActionRound()
      if ar == 1 or ar == 2 then
        local arKey = tostring(round) .. ':' .. tostring(ar)
        if mem['used_ar_' .. ctx.playerId] ~= arKey then
          mem['pending_ar_' .. ctx.playerId] = arKey
        end
      end
      return { effects = {}, memory = mem }
    end

    if ctx.eventType == 'PlayerActionWindowCompleted' then
      local order = p.playerOrder
      local ar = p.actionRound or 0
      local rNum = p.roundNumber or round
      if type(order) ~= 'table' or #order == 0 or (ar ~= 1 and ar ~= 2) then return {} end
      local lastPlayer = order[#order]
      local whoCompleted = type(p.playerId) == 'number' and ('p' .. tostring(p.playerId)) or ''
      if whoCompleted ~= lastPlayer then return {} end
      local arKey = tostring(rNum) .. ':' .. tostring(ar)
      if mem['pending_ar_' .. ctx.playerId] == arKey and mem['used_ar_' .. ctx.playerId] ~= arKey then
        mem['used_ar_' .. ctx.playerId] = arKey
        mem['pending_ar_' .. ctx.playerId] = ''
        return { effects = { placeDroneSpec(ctx.playerId) }, memory = mem }
      end
      return {}
    end
  end

  -- V5B Immediates & Quick
  if abilityId == 'diy.entrepreneur.magallan.V5B.immediate.1' then
    local supplyZone = playerZone('core.zone.player_supply', ctx.playerId)
    local drones = onBoardDrones(ctx.playerId)
    local effects = {}
    if supplyZone and #drones > 0 then
      for _, d in ipairs(drones) do
        effects[#effects + 1] = directMove(ctx.playerId, { d.id }, d.zoneId, supplyZone, 1)
      end
    end
    effects[#effects + 1] = placeDroneSpec(ctx.playerId)
    return effects
  end

  if abilityId == 'diy.entrepreneur.magallan.V5B.immediate.2' then
    local reserveZone = singleZone({ templateId = 'core.zone.box_reserve' })
    local supplyZone = playerZone('core.zone.player_supply', ctx.playerId)
    local reserveIds = tenglongInZone(reserveZone, ctx.playerId)
    if not reserveZone or not supplyZone or #reserveIds == 0 then return {} end
    local take = {}
    local n = #reserveIds >= 4 and 4 or #reserveIds
    for i = 1, n do take[#take + 1] = reserveIds[i] end
    return { directMove(ctx.playerId, take, reserveZone, supplyZone, #take) }
  end

  if abilityId == 'diy.entrepreneur.magallan.V5B.quick' then
    return { placeDroneSpec(ctx.playerId) }
  end

  return {}
end
