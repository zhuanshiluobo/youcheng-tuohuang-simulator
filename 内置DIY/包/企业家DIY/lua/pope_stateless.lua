local P = 'diy.entrepreneur:pope.'
local ABILITY_DEF = 'diy.entrepreneur.pope.ability.E00'
local REV_DEF = 'diy.entrepreneur.pope.revelation_marker'
local SLOT_DEF = 'diy.entrepreneur.pope.revelation_slot'
local WITNESS_DEF = 'diy.entrepreneur.pope.light_witness'

local function copy(v)
  if type(v) ~= 'table' then return v end
  local r = {}; for k, x in pairs(v) do r[k] = copy(x) end; return r
end

local function tag(spec, base, stage)
  local c = copy(base or {}); c.stage = stage
  return Effect.WithContext(spec, c)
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

local function sortedIds(filter)
  local ids = {}
  for _, item in ipairs(Global.Content.FindInstances(filter)) do ids[#ids + 1] = item.id end
  table.sort(ids)
  return ids
end

local function moveItems(actor, ids, fromZone, toZone, profile, req)
  return Effect.MoveItem({
    apiVersion = 4, player = actor, operation = 'transfer',
    selector = { mode = 'explicit', itemIds = ids, expectedSource = { zoneId = fromZone } },
    destination = toZone and { zoneId = toZone } or { kind = 'original_supply' },
    insertion = { kind = 'unordered' }, operationProfileId = profile, requiredCount = req or #ids
  })
end

local function directMove(actor, ids, fromZone, toZone, req)
  return moveItems(actor, ids, fromZone, toZone, 'core.item_transfer', req)
end

local function markerMove(actor, ids, fromZone, toZone, req)
  return moveItems(actor, ids, fromZone, toZone, 'core.player_marker_storage', req)
end

local function choiceExec(actor, minSel, suffix, promptArgs, branches, opts)
  return Effect.WithPresentation(
    Effect.Choice({
      player = actor, minSelections = minSel, maxSelections = 1,
      interactionType = 'effect.choice.execute', promptKey = P .. suffix, branches = branches
    }),
    { interaction = { prompt = tref(suffix, promptArgs), options = opts } }
  )
end

local function pickCard(actor, cids, suffix, promptArgs, allowDecline, context, itemSuffix)
  local lsuf, opts = itemSuffix or 'card.option', {}
  for _, cid in ipairs(cids) do opts[#opts + 1] = { candidateId = cid, label = tref(lsuf, { card = Text.Item(cid) }) } end
  local spec = Effect.WithPresentation(
    Effect.Choice({ player = actor, options = cids, minSelections = allowDecline and 0 or 1, maxSelections = 1, promptKey = P .. suffix }),
    { interaction = { prompt = tref(suffix, promptArgs), options = opts } }
  )
  return context and Effect.WithContext(spec, context) or spec
end

local function findPope()
  local active = {}
  for _, z in ipairs(Global.Content.FindZones({ templateId = 'core.zone.entrepreneur_active' })) do active[z.id] = z.owner end
  local card = nil
  for _, inst in ipairs(Global.Content.FindInstances({ definitionId = ABILITY_DEF })) do
    if active[inst.zoneId] ~= nil then card = inst; break end
  end
  if not card then return nil end

  local pope, az = card.controller, card.zoneId
  local players, opponents, faces = {}, {}, {}
  for _, pl in ipairs(GameData.GetPlayers()) do
    players[#players + 1] = pl.playerId
    if pl.playerId ~= pope then opponents[#opponents + 1] = pl.playerId end
  end
  table.sort(players); table.sort(opponents)

  for _, g in ipairs(card.roundChoices or {}) do
    if g.selectedCandidateId and g.selectedCandidateId ~= '' and g.activeFaceId and g.activeFaceId ~= '' then
      for _, c in ipairs(g.candidates or {}) do
        if c.candidateId == g.selectedCandidateId and c.faceId == g.activeFaceId then
          local ri = Global.Content.GetInstance(c.entityItemId)
          if ri and ri.zoneId == az then faces[g.activeFaceId] = true end
        end
      end
    end
  end

  local supplyZone = singleZone({ parentId = card.id, localZoneId = 'revelation_supply' })
  if not supplyZone then return nil end
  local supplyRevs = sortedIds({ zoneId = supplyZone, definitionId = REV_DEF })
  local slotByOwner = {}
  for _, inst in ipairs(Global.Content.FindInstances({ definitionId = SLOT_DEF })) do
    if type(inst.ownerSubject) == 'string' and inst.ownerSubject ~= '' then slotByOwner[inst.ownerSubject] = inst end
  end
  local revZones, playerRevs, revZoneOwner = {}, {}, {}
  for _, pid in ipairs(players) do
    local zid = (pid == pope)
      and singleZone({ parentId = card.id, localZoneId = 'revelations_self' })
      or (slotByOwner[pid] and singleZone({ parentId = slotByOwner[pid].id, localZoneId = 'revelations' }) or nil)
    if zid then
      revZones[pid] = zid; revZoneOwner[zid] = pid
      playerRevs[pid] = sortedIds({ zoneId = zid, definitionId = REV_DEF })
    else
      playerRevs[pid] = {}
    end
  end
  return {
    card = card, pope = pope, players = players, opponents = opponents, faces = faces,
    supplyZone = supplyZone, supplyRevs = supplyRevs, revZones = revZones, revZoneOwner = revZoneOwner, playerRevs = playerRevs
  }
end

local function ownSupplyMarkers(who)
  local supply = playerZone('core.zone.player_supply', who)
  if not supply then return nil, {} end
  local ids = {}
  for _, item in ipairs(Global.Content.FindInstances({ zoneId = supply, typeId = 'core.player_marker' })) do
    if item.ownerSubject == who then ids[#ids + 1] = item.id end
  end
  table.sort(ids)
  return supply, ids
end

local function isRevZoneLocal(lid)
  return lid == 'revelations' or lid == 'revelations_self' or lid == 'revelation_supply'
end

local function collectR3BTargets(S, isRem)
  local cz, ez, entCardByPlayer = {}, {}, {}
  for _, z in ipairs(Global.Content.FindZones({ templateId = 'core.zone.character_persistent' })) do cz[z.id] = true end
  for _, z in ipairs(Global.Content.FindZones({ templateId = 'core.zone.entrepreneur_active' })) do
    if type(z.owner) == 'string' and z.owner ~= '' then
      ez[z.id] = z.owner
      local cards = Global.Content.FindInstances({ zoneId = z.id, typeId = 'entrepreneur.ability_card' })
      if #cards > 0 then entCardByPlayer[z.owner] = cards[1].id end
    end
  end

  local entMarkerZone, entRemInfo, charPlaceZone, charRemInfo = {}, {}, {}, {}
  for _, sub in ipairs(Global.Content.FindZones({ templateId = 'core.zone.card_cube_storage' })) do
    if sub.parentKind == 'Item' and not isRevZoneLocal(sub.localZoneId) then
      local card = Global.Content.GetInstance(sub.parentId)
      if card and card.definitionId ~= ABILITY_DEF then
        if isRem then
          if ez[card.zoneId] or cz[card.zoneId] then
            local valid = {}
            for _, c in ipairs(Global.Content.FindInstances({ zoneId = sub.id })) do
              if c.typeId == 'core.player_marker' or (c.originalSupplyZoneId and c.originalSupplyZoneId ~= '') then valid[#valid + 1] = c end
            end
            table.sort(valid, function(a, b) return a.id < b.id end)
            if #valid > 0 then
              local info = { cube = valid[1], zoneId = sub.id }
              if ez[card.zoneId] and not entRemInfo[card.id] then entRemInfo[card.id] = info
              elseif cz[card.zoneId] and not charRemInfo[card.id] then charRemInfo[card.id] = info end
            end
          end
        else
          if sub.capacity < 0 or sub.itemCount < sub.capacity then
            if ez[card.zoneId] and not entMarkerZone[card.id] then entMarkerZone[card.id] = sub.id
            elseif cz[card.zoneId] and card.definitionId ~= 'operator.dorothy' and not charPlaceZone[card.id] then charPlaceZone[card.id] = sub.id end
          end
        end
      end
    end
  end

  local cids, infoMap, seen = {}, {}, {}
  local function addCard(cid, info)
    if cid and not seen[cid] then seen[cid] = true; cids[#cids + 1] = cid; infoMap[cid] = info end
  end

  if isRem then
    for _, pid in ipairs(S.players) do
      local cid = entCardByPlayer[pid]
      if cid then
        local revs = S.playerRevs[pid] or {}
        local canRev = (#revs > 0 and S.revZones[pid] ~= nil)
        local mInfo = entRemInfo[cid]
        if canRev or mInfo ~= nil then
          addCard(cid, { isEnt = true, owner = pid, canRev = canRev, revs = revs, markerInfo = mInfo })
        end
      end
    end
    for cid, mInfo in pairs(charRemInfo) do addCard(cid, { isEnt = false, markerInfo = mInfo }) end
  else
    local supply, ownM = ownSupplyMarkers(S.pope)
    local canOwnM = (supply ~= nil and #ownM > 0)
    local canSupRev = (#S.supplyRevs > 0)
    for _, pid in ipairs(S.players) do
      local cid = entCardByPlayer[pid]
      if cid then
        local canRev = canSupRev and (S.revZones[pid] ~= nil)
        local mZone = canOwnM and entMarkerZone[cid] or nil
        if canRev or mZone ~= nil then
          addCard(cid, { isEnt = true, owner = pid, canRev = canRev, markerZone = mZone, supply = supply, ownM = ownM })
        end
      end
    end
    if canOwnM then
      for cid, mZone in pairs(charPlaceZone) do
        addCard(cid, { isEnt = false, markerZone = mZone, supply = supply, ownM = ownM })
      end
    end
  end
  table.sort(cids)
  return cids, infoMap
end

local function buildR3BStep(S, step, isRem)
  if step > 2 then return isRem and {} or buildR3BStep(S, 1, true) end
  local cids = collectR3BTargets(S, isRem)
  if #cids == 0 then return isRem and {} or buildR3BStep(S, 1, true) end
  local pf = isRem and 'r3b.remove.' or 'r3b.place.'
  local st = isRem and 'r3b_remove_pick' or 'r3b_place_pick'
  return { pickCard(S.pope, cids, pf .. 'prompt', { step = step }, true, { stage = st, step = step }, pf .. 'card_option') }
end

local function handleStatelessContinuation(ctx, S, c)
  local outcome, res = ctx.payload.outcome, ctx.payload.normalizedResult
  if c.stage == 'r3b_place_pick' then
    local cid = (outcome == 'completed') and pickVal(res) or nil
    if not cid then return buildR3BStep(S, 1, true) end
    local _, infoMap = collectR3BTargets(S, false)
    local info = infoMap[cid]
    if not info then return buildR3BStep(S, c.step + 1, false) end
    local revEff = info.canRev and tag(directMove(S.pope, { S.supplyRevs[1] }, S.supplyZone, S.revZones[info.owner], 1), { step = c.step }, 'r3b_placed') or nil
    local markEff = info.markerZone and tag(markerMove(S.pope, { info.ownM[1] }, info.supply, info.markerZone, 1), { step = c.step }, 'r3b_placed') or nil
    if revEff and markEff then
      return { choiceExec(S.pope, 1, 'r3b.place.choose_kind', { card = Text.Item(cid) },
        { { id = 'rev', effects = { revEff } }, { id = 'marker', effects = { markEff } } },
        { { candidateId = 'rev', label = tref('r3b.place.kind_rev') }, { candidateId = 'marker', label = tref('r3b.place.kind_marker') } }
      ) }
    end
    return (revEff or markEff) and { revEff or markEff } or buildR3BStep(S, c.step + 1, false)
  elseif c.stage == 'r3b_placed' then
    return buildR3BStep(S, c.step + 1, false)
  elseif c.stage == 'r3b_remove_pick' then
    local cid = (outcome == 'completed') and pickVal(res) or nil
    if not cid then return {} end
    local _, infoMap = collectR3BTargets(S, true)
    local info = infoMap[cid]
    if not info then return buildR3BStep(S, c.step + 1, true) end
    local revEff = info.canRev and tag(directMove(S.pope, { info.revs[1] }, S.revZones[info.owner], S.supplyZone, 1), { step = c.step }, 'r3b_removed') or nil
    local markEff = nil
    if info.markerInfo then
      local mi = info.markerInfo
      local mv = (mi.cube.typeId == 'core.player_marker')
        and markerMove(S.pope, { mi.cube.id }, mi.zoneId, nil, 1)
        or directMove(S.pope, { mi.cube.id }, mi.zoneId, nil, 1)
      markEff = tag(mv, { step = c.step }, 'r3b_removed')
    end
    if revEff and markEff then
      return { choiceExec(S.pope, 1, 'r3b.remove.choose_kind', { card = Text.Item(cid) },
        { { id = 'rev', effects = { revEff } }, { id = 'marker', effects = { markEff } } },
        { { candidateId = 'rev', label = tref('r3b.remove.kind_rev') }, { candidateId = 'marker', label = tref('r3b.remove.kind_marker') } }
      ) }
    end
    return (revEff or markEff) and { revEff or markEff } or buildR3BStep(S, c.step + 1, true)
  elseif c.stage == 'r3b_removed' then
    return buildR3BStep(S, c.step + 1, true)
  end

  if outcome ~= 'completed' then return {} end

  if c.stage == 'r7a_cover_picked' then
    local cid = pickVal(res); if not cid then return {} end
    local card, cz = Global.Content.GetInstance(cid), playerZone('core.zone.character_covered', ctx.playerId)
    if not card or not cz then return {} end
    return { directMove(ctx.playerId, { cid }, card.zoneId, cz, 1) }
  elseif c.stage == 'r7b_hand_picked' then
    local cid = pickVal(res); if not cid then return {} end
    local card, pz = Global.Content.GetInstance(cid), playerZone('core.zone.character_persistent', ctx.playerId)
    if not card or not pz then return {} end
    local pEff = { Effect.MoveCharacterCard({
      apiVersion = 2, player = ctx.playerId, itemRefs = { { itemId = cid } },
      expectedSource = { zoneId = card.zoneId }, destination = { zoneId = pz },
      insertion = { kind = 'unordered' }, operationProfileId = 'core.character_card_transfer',
      requiredCount = 1, reveal = true
    }) }
    local sEff = { Effect.GainScore({ recipient = { playerId = S.pope }, amount = 1 }) }
    if c.witnessId and c.witnessId ~= '' then
      local w, retired = Global.Content.GetInstance(c.witnessId), singleZone({ templateId = 'core.zone.box_retired' })
      if w and retired and w.zoneId ~= retired then
        pEff[#pEff + 1] = directMove(ctx.playerId, { w.id }, w.zoneId, retired, 1)
        sEff[#sEff + 1] = directMove(ctx.playerId, { w.id }, w.zoneId, retired, 1)
      end
    end
    return { choiceExec(ctx.playerId, 1, 'r7b.choose_fate', { card = Text.Item(cid) },
      { { id = 'persist', effects = pEff }, { id = 'score', effects = sEff } },
      { { candidateId = 'persist', label = tref('r7b.persist', { card = Text.Item(cid) }) },
        { candidateId = 'score', label = tref('r7b.give_vp', { pope = Text.Player(S.pope) }) } }
    ) }
  end
  return {}
end

return function(ctx)
  local S = findPope()
  if not S then return {} end
  local p = ctx.payload or {}
  local abilityId = p.abilityId or ''

  if ctx.eventType == 'EffectCompleted' and p.continuationContext ~= nil then
    return handleStatelessContinuation(ctx, S, copy(p.continuationContext))
  end

  if ctx.eventType == 'EffectCompleted' and abilityId == 'diy.entrepreneur.pope.E00.r3b_observe' then
    if p.outcome ~= 'completed' then return {} end
    local mem = copy(ctx.memory or {})
    if type(mem.revLoc) ~= 'table' then mem.revLoc = {} end
    local curLoc, changed, triggered = {}, false, false
    for _, id in ipairs(S.supplyRevs) do curLoc[id] = 'supply' end
    for _, pid in ipairs(S.players) do
      for _, id in ipairs(S.playerRevs[pid] or {}) do curLoc[id] = pid end
    end
    for id, loc in pairs(curLoc) do
      local prev = mem.revLoc[id] or 'supply'
      if prev ~= loc then
        mem.revLoc[id] = loc; changed = true
        if loc == S.pope and prev ~= 'supply' and prev ~= S.pope then triggered = true end
      end
    end
    local effects = (triggered and S.faces.E3B) and buildR3BStep(S, 1, false) or {}
    return changed and { effects = effects, memory = mem } or effects
  end

  if ctx.eventType == 'PlayerCleanupStarted' then
    if not S.faces.E3B then return {} end
    local who = (type(ctx.playerId) == 'string' and S.playerRevs[ctx.playerId] ~= nil and ctx.playerId)
      or (type(p.triggeringPlayerId) == 'number' and p.triggeringPlayerId >= 1 and ('p' .. tostring(p.triggeringPlayerId)))
      or (type(p.playerId) == 'number' and p.playerId >= 1 and ('p' .. tostring(p.playerId)))
      or nil
    if not who or S.playerRevs[who] == nil then return {} end
    local gain = #(S.playerRevs[who] or {}) * 2
    if gain > 6 then gain = 6 end
    return gain > 0 and { Effect.GainResource({ recipient = { playerId = who }, resourceType = 'gold_voucher', amount = gain }) } or {}
  end

  if abilityId == 'diy.entrepreneur.pope.E3A.immediate.1' or abilityId == 'diy.entrepreneur.pope.E3B.immediate.1' then
    local decks = Global.Content.FindZones({ localZoneId = 'operator_deck' })
    if #decks == 0 then return { Effect.LoseScore({ player = ctx.playerId, amount = 1 }) } end
    return {
      Effect.LoseScore({ player = ctx.playerId, amount = 1 }),
      Flow.DispatchOperator({ apiVersion = 2, player = ctx.playerId, deckZoneId = decks[1].id, excludedReturnItemIds = {} })
    }
  end

  if abilityId == 'diy.entrepreneur.pope.E5A.immediate.1' then
    return { Effect.LoseScore({ player = ctx.playerId, amount = 2 }) }
  end

  if abilityId == 'diy.entrepreneur.pope.E7A.final' and ctx.eventType == 'FinalScoringStarted' then
    local effects, pts = {}, 0
    for _, op in ipairs(S.opponents) do
      if #(S.playerRevs[op] or {}) >= 3 then
        effects[#effects + 1] = Effect.GainScore({ recipient = { playerId = op }, amount = 1 })
        pts = pts + 2
      end
    end
    if #(S.playerRevs[S.pope] or {}) == 0 then pts = pts + 2 end
    if pts > 0 then effects[#effects + 1] = Effect.GainScore({ recipient = { playerId = S.pope }, amount = pts }) end
    return effects
  end

  if abilityId == 'diy.entrepreneur.pope.E7A.quick' then
    local revs = S.playerRevs[S.pope] or {}
    if #revs < 4 then return {} end
    local seen, cards = {}, {}
    for _, cid in ipairs(PlayerData.GetHand(S.pope)) do if not seen[cid] then seen[cid] = true; cards[#cards + 1] = cid end end
    for _, cid in ipairs(PlayerData.GetDiscard(S.pope)) do if not seen[cid] then seen[cid] = true; cards[#cards + 1] = cid end end
    table.sort(cards)
    local right = (#cards > 0) and { pickCard(S.pope, cards, 'r7a.quick.cover', nil, false, { stage = 'r7a_cover_picked' }) } or {}
    local pr = tref('r7a.quick.condition')
    return { Effect.WithPresentation(
      Effect.Condition({
        decisionPlayer = S.pope, ruleCondition = true,
        leftEffects = { directMove(S.pope, { revs[1], revs[2], revs[3], revs[4] }, S.revZones[S.pope], S.supplyZone, 4) },
        rightEffects = right
      }),
      { started = pr, interaction = { prompt = pr } }
    ) }
  end

  if abilityId == 'diy.entrepreneur.pope.E7B.final' and ctx.eventType == 'FinalScoringStarted' then
    local popeCount = #(S.playerRevs[S.pope] or {})
    local pts, otherTotal = (popeCount - (popeCount % 2)) / 2, 0
    for _, op in ipairs(S.opponents) do otherTotal = otherTotal + #(S.playerRevs[op] or {}) end
    if otherTotal == 0 then pts = pts + 1 end
    return pts > 0 and { Effect.GainScore({ recipient = { playerId = S.pope }, amount = pts }) } or {}
  end

  if abilityId == 'diy.entrepreneur.pope.E7B.immediate.1' then
    local effects, hand = {}, {}
    for _, cid in ipairs(PlayerData.GetHand(S.pope)) do hand[#hand + 1] = cid end
    table.sort(hand)
    if #hand > 0 then effects[#effects + 1] = pickCard(S.pope, hand, 'r7b.pick_hand', nil, false, { stage = 'r7b_hand_picked', witnessId = '' }) end
    local authRef = p.authorizationRef or tostring(ctx.stateRevision)
    for _, op in ipairs(S.opponents) do
      effects[#effects + 1] = Effect.GrantReward({
        apiVersion = 1, player = S.pope, definitionId = WITNESS_DEF, typeId = 'core.award_card',
        count = 1, recipientPlayer = op, destination = 'core.zone.player_rewards',
        operationId = 'pope-witness:' .. authRef .. ':' .. op
      })
    end
    return effects
  end

  if abilityId == 'diy.entrepreneur.pope.light_witness.resolve' and ctx.eventType == 'EffectCompleted' then
    if p.outcome ~= 'completed' or p.effectTypeId ~= 'effect.reward.receive_granted' then return {} end
    local res = p.normalizedResult
    if type(res) ~= 'table' or res.rewardItemId ~= p.sourceItemId then return {} end
    local sorted = {}; for _, cid in ipairs(PlayerData.GetHand(ctx.playerId)) do sorted[#sorted + 1] = cid end
    table.sort(sorted)
    if #sorted == 0 then
      local inst, retired = Global.Content.GetInstance(p.sourceItemId), singleZone({ templateId = 'core.zone.box_retired' })
      if inst and retired and inst.zoneId ~= retired then return { directMove(ctx.playerId, { inst.id }, inst.zoneId, retired, 1) } end
      return {}
    end
    return { pickCard(ctx.playerId, sorted, 'r7b.pick_hand', nil, false, { stage = 'r7b_hand_picked', witnessId = p.sourceItemId }) }
  end

  return {}
end
