local P = 'diy.entrepreneur:pope.'
local ABILITY_DEF = 'diy.entrepreneur.pope.ability.E00'
local REV_DEF = 'diy.entrepreneur.pope.revelation_marker'
local SLOT_DEF = 'diy.entrepreneur.pope.revelation_slot'
local PROVERB_DEF = 'diy.entrepreneur.pope.proverb'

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

local function gainGold(who, n)
  return Effect.GainResource({ recipient = { playerId = who }, resourceType = 'gold_voucher', amount = n })
end

local function gainVp(who, n)
  return Effect.GainScore({ recipient = { playerId = who }, amount = n })
end

local function moveChar(actor, cid, fromZone, toZone)
  return Effect.MoveCharacterCard({
    apiVersion = 2, player = actor, itemRefs = { { itemId = cid } },
    expectedSource = { zoneId = fromZone }, destination = { zoneId = toZone },
    insertion = { kind = 'unordered' }, operationProfileId = 'core.character_card_transfer', requiredCount = 1
  })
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

local function curRound()
  local r = GameData.GetRound()
  return (type(r) == 'number' and r >= 1) and r or 1
end

local function canUseProverbNow(mem, op)
  local last = mem.proverbLastRound[op]
  return type(last) ~= 'number' or (curRound() - last) >= 2
end

local function currentActionTurnKey()
  local g = GameData.Get()
  if g and type(g.actionRound) == 'number' and g.actionRound >= 1 and type(g.currentPlayerId) == 'string' and g.currentPlayerId ~= '' then
    return tostring(g.round) .. ':' .. tostring(g.actionRound) .. ':' .. g.currentPlayerId
  end
  return nil
end

local function ensureMemory(ctx)
  local m = copy(ctx.memory or {})
  if type(m.proverbLastRound) ~= 'table' then m.proverbLastRound = {} end
  if type(m.proverbGranted) ~= 'table' then m.proverbGranted = {} end
  if type(m.slotGranted) ~= 'table' then m.slotGranted = {} end
  if type(m.singleMode) ~= 'table' then m.singleMode = {} end
  if type(m.persistUse) ~= 'table' then m.persistUse = {} end
  if type(m.useCard) ~= 'table' then m.useCard = {} end
  if type(m.revLoc) ~= 'table' then m.revLoc = {} end
  if type(m.r7bArmed) ~= 'number' or m.r7bArmed < 0 then m.r7bArmed = 0 end
  return m
end

local function singleZone(filter)
  local z = Global.Content.FindZones(filter)
  return #z == 1 and z[1].id or nil
end

local function playerZone(templateId, who)
  return singleZone({ templateId = templateId, owner = who })
end

local function pruneMemory(mem)
  local covered = {}
  for _, z in ipairs(Global.Content.FindZones({ templateId = 'core.zone.character_covered' })) do covered[z.id] = true end
  for _, tbl in ipairs({ mem.singleMode, mem.persistUse }) do
    for cid, _ in pairs(tbl) do
      local inst = Global.Content.GetInstance(cid)
      if not inst or not covered[inst.zoneId] then tbl[cid] = nil end
    end
  end
  mem.useCard = {}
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

local function findPope()
  local active = {}
  for _, z in ipairs(Global.Content.FindZones({ templateId = 'core.zone.entrepreneur_active' })) do active[z.id] = z.owner end
  local card = nil
  for _, inst in ipairs(Global.Content.FindInstances({ definitionId = ABILITY_DEF })) do
    if active[inst.zoneId] ~= nil then card = inst; break end
  end
  if card == nil then return nil end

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
    card = card, pope = pope, players = players, opponents = opponents, faces = faces, slotByOwner = slotByOwner,
    supplyZone = supplyZone, supplyRevs = supplyRevs, revZones = revZones, revZoneOwner = revZoneOwner, playerRevs = playerRevs
  }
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

local function batchDirectMove(actor, legs)
  if #legs == 0 then return nil end
  if #legs == 1 then return directMove(actor, legs[1].itemIds, legs[1].fromZone, legs[1].toZone, #legs[1].itemIds) end
  local transfers = {}
  for _, leg in ipairs(legs) do
    transfers[#transfers + 1] = {
      selector = { mode = 'explicit', itemIds = leg.itemIds, expectedSource = { zoneId = leg.fromZone } },
      destination = { zoneId = leg.toZone }, insertion = { kind = 'unordered' },
      operationProfileId = 'core.item_transfer', requiredCount = #leg.itemIds
    }
  end
  return Effect.MoveItem({ apiVersion = 4, player = actor, operation = 'transfer_batch', expectedOrders = {}, transfers = transfers })
end

local function pickPlayer(actor, pids, suffix, promptArgs, allowDecline, context)
  local opts = {}
  for _, pid in ipairs(pids) do opts[#opts + 1] = { candidateId = pid, label = tref('player.option', { player = Text.Player(pid) }) } end
  local spec = Effect.WithPresentation(
    Effect.Choice({ player = actor, options = pids, minSelections = allowDecline and 0 or 1, maxSelections = 1, promptKey = P .. suffix }),
    { interaction = { prompt = tref(suffix, promptArgs), options = opts } }
  )
  return context and Effect.WithContext(spec, context) or spec
end

local function pickCard(actor, cids, suffix, promptArgs, allowDecline, context)
  local opts = {}
  for _, cid in ipairs(cids) do opts[#opts + 1] = { candidateId = cid, label = tref('card.option', { card = Text.Item(cid) }) } end
  local spec = Effect.WithPresentation(
    Effect.Choice({ player = actor, options = cids, minSelections = allowDecline and 0 or 1, maxSelections = 1, promptKey = P .. suffix }),
    { interaction = { prompt = tref(suffix, promptArgs), options = opts } }
  )
  return context and Effect.WithContext(spec, context) or spec
end

local function syncProverbs(S, mem)
  local effects, changed = {}, false
  local retired = singleZone({ templateId = 'core.zone.box_retired' })
  local byOwner = {}
  for _, inst in ipairs(Global.Content.FindInstances({ definitionId = PROVERB_DEF })) do
    if type(inst.ownerSubject) == 'string' and inst.ownerSubject ~= '' then byOwner[inst.ownerSubject] = inst end
  end
  for _, op in ipairs(S.opponents) do
    local rz = playerZone('core.zone.player_rewards', op)
    if rz and S.slotByOwner[op] == nil and not mem.slotGranted[op] then
      mem.slotGranted[op] = true; changed = true
      effects[#effects + 1] = Effect.GrantReward({
        apiVersion = 1, player = S.pope, definitionId = SLOT_DEF, typeId = 'core.award_card',
        count = 1, recipientPlayer = op, destination = 'core.zone.player_rewards',
        operationId = 'pope-slot:' .. S.card.id .. ':' .. op
      })
    end
    local eligible = (#S.playerRevs[op] >= 2) and canUseProverbNow(mem, op)
    local inst = byOwner[op]
    if eligible and rz then
      if inst == nil then
        if not mem.proverbGranted[op] then
          mem.proverbGranted[op] = true; changed = true
          effects[#effects + 1] = Effect.GrantReward({
            apiVersion = 1, player = S.pope, definitionId = PROVERB_DEF, typeId = 'core.award_card',
            count = 1, recipientPlayer = op, destination = 'core.zone.player_rewards',
            operationId = 'pope-proverb:' .. S.card.id .. ':' .. op
          })
        end
      elseif inst.zoneId ~= rz then
        effects[#effects + 1] = directMove(S.pope, { inst.id }, inst.zoneId, rz, 1)
      end
    elseif not eligible and inst ~= nil and rz and retired and inst.zoneId == rz then
      effects[#effects + 1] = directMove(S.pope, { inst.id }, inst.zoneId, retired, 1)
    end
  end
  return effects, changed
end

local function collectCoverCandidates(actor, S, tier)
  local seen, ids = {}, {}
  local function add(cid)
    if not seen[cid] then
      local inst = Global.Content.GetInstance(cid)
      if inst and inst.contentType == 'character' and (tier == 3 or inst.typeId == 'core.basic_character_card' or inst.typeId == 'core.character_card') then
        seen[cid] = true; ids[#ids + 1] = cid
      end
    end
  end
  for _, cid in ipairs(PlayerData.GetHand(actor)) do add(cid) end
  if S.faces.E5A then for _, cid in ipairs(PlayerData.GetDiscard(actor)) do add(cid) end end
  if S.faces.E5B then
    local pz = playerZone('core.zone.character_persistent', actor)
    if pz then
      for _, inst in ipairs(Global.Content.FindInstances({ zoneId = pz })) do
        if inst.controller == actor and inst.contentType == 'character' then add(inst.id) end
      end
    end
  end
  table.sort(ids)
  return ids
end

local function coverCardEffects(actor, cid, mem, single, persistAfter)
  local card, cz = Global.Content.GetInstance(cid), playerZone('core.zone.character_covered', actor)
  if not card or not cz then return {}, false end
  local effects = { directMove(actor, { cid }, card.zoneId, cz, 1) }
  local pz = playerZone('core.zone.character_persistent', actor)
  if pz and card.zoneId == pz then
    for _, sub in ipairs(Global.Content.FindZones({ parentId = cid, templateId = 'core.zone.card_cube_storage' })) do
      local ownM, otherC = {}, {}
      for _, cube in ipairs(Global.Content.FindInstances({ zoneId = sub.id })) do
        if cube.typeId == 'core.player_marker' then ownM[#ownM + 1] = cube.id
        elseif cube.originalSupplyZoneId and cube.originalSupplyZoneId ~= '' then otherC[#otherC + 1] = cube.id end
      end
      table.sort(ownM); table.sort(otherC)
      if #ownM > 0 then effects[#effects + 1] = markerMove(actor, ownM, sub.id, nil, #ownM) end
      if #otherC > 0 then effects[#effects + 1] = directMove(actor, otherC, sub.id, nil, #otherC) end
    end
  end
  mem.singleMode[cid] = single and true or nil
  mem.persistUse[cid] = persistAfter and actor or nil
  return effects, true
end

local function tierPromptRef(S, mode, tier)
  local suf = tier == 2 and 'tier2' or 'tier3'
  return mode == 'other' and tref('proverb.other.' .. suf, { pope = Text.Player(S.pope) }) or tref('proverb.' .. mode .. '.' .. suf)
end

local function proverbAvail(S, actor, mode)
  if mode == 'other' then return #(S.playerRevs[actor] or {}) end
  local n, list = 0, (mode == 'r5b') and S.opponents or S.players
  for _, p in ipairs(list) do n = n + #S.playerRevs[p] end
  return n
end

local function proverbSrcs(S, mode, picked)
  local res, list = {}, (mode == 'r5b') and S.opponents or S.players
  for _, p in ipairs(list) do
    if #(S.playerRevs[p] or {}) > ((picked and picked[p]) or 0) then res[#res + 1] = p end
  end
  return res
end

local function proverbDsts(S, src)
  local res = {}
  for _, p in ipairs(S.players) do if p ~= src then res[#res + 1] = p end end
  return res
end

local function finishPayPairs(actor, S, c)
  local grouped, order, used = {}, {}, {}
  for _, row in ipairs(c.pairs) do
    local src = row.src
    local dstZ = (c.mode == 'r5a') and S.supplyZone or (c.mode == 'r5b' and S.revZones[S.pope] or S.revZones[row.dst])
    local idx = (used[src] or 0) + 1; used[src] = idx
    local id = (S.playerRevs[src] or {})[idx]
    if not id or not dstZ then return {} end
    local key = S.revZones[src] .. '>' .. dstZ
    if not grouped[key] then grouped[key] = { fromZone = S.revZones[src], toZone = dstZ, itemIds = {} }; order[#order + 1] = key end
    grouped[key].itemIds[#grouped[key].itemIds + 1] = id
  end
  local legs = {}; for _, k in ipairs(order) do legs[#legs + 1] = grouped[k] end
  local move = batchDirectMove(actor, legs)
  if not move then return {} end
  if c.chainRight then
    return { tag(move, { actor = actor, mode = c.mode, tier = c.tier, proverbId = c.proverbId or '' }, 'proverb_branch_paid') }
  end
  return { move }
end

local function advancePayStep(actor, S, c)
  while #c.pairs < c.tier do
    local stepIdx = #c.pairs + 1
    local srcs = proverbSrcs(S, c.mode, c.pickedCounts)
    if #srcs == 0 then return {} end
    if #srcs > 1 then
      local need, avail = c.tier - #c.pairs, 0
      for _, p in ipairs(srcs) do avail = avail + (#S.playerRevs[p] - (c.pickedCounts[p] or 0)) end
      if c.mode ~= 'r7a' and avail == need then
        for _, p in ipairs(srcs) do
          local take = #S.playerRevs[p] - (c.pickedCounts[p] or 0)
          for _ = 1, take do
            c.pickedCounts[p] = (c.pickedCounts[p] or 0) + 1
            c.pairs[#c.pairs + 1] = { src = p, dst = '' }
          end
        end
        break
      end
      return { pickPlayer(actor, srcs, 'proverb.pay.pick_source', { index = stepIdx, total = c.tier }, false, {
        stage = 'proverb_pay_src', actor = actor, mode = c.mode, tier = c.tier, proverbId = c.proverbId or '',
        chainRight = c.chainRight == true, pickedCounts = c.pickedCounts, pairs = c.pairs
      }) }
    end
    local src = srcs[1]
    c.pickedCounts[src] = (c.pickedCounts[src] or 0) + 1
    if c.mode == 'r7a' then
      local dsts = proverbDsts(S, src)
      if #dsts == 0 then return {} end
      if #dsts > 1 then
        return { pickPlayer(actor, dsts, 'proverb.pay.pick_dest', { index = stepIdx, total = c.tier }, false, {
          stage = 'proverb_pay_dst', actor = actor, mode = c.mode, tier = c.tier, proverbId = c.proverbId or '',
          chainRight = c.chainRight == true, pickedCounts = c.pickedCounts, pairs = c.pairs, pendingSrc = src
        }) }
      end
      c.pairs[#c.pairs + 1] = { src = src, dst = dsts[1] }
    else
      c.pairs[#c.pairs + 1] = { src = src, dst = '' }
    end
  end
  return finishPayPairs(actor, S, c)
end

local function singlePayLeg(S, actor, mode, tier)
  if mode == 'other' then
    local revs = S.playerRevs[actor] or {}
    if #revs < tier then return nil end
    local ids = {}; for i = 1, tier do ids[#ids + 1] = revs[i] end
    return { fromZone = S.revZones[actor], toZone = S.revZones[S.pope], itemIds = ids }
  end
  local srcs = proverbSrcs(S, mode, nil)
  if #srcs ~= 1 then return nil end
  local src = srcs[1]
  local revs = S.playerRevs[src] or {}
  if #revs < tier then return nil end
  local dstZ = (mode == 'r5a') and S.supplyZone or (mode == 'r5b' and S.revZones[S.pope] or nil)
  if mode == 'r7a' then
    local dsts = proverbDsts(S, src)
    if #dsts == 1 then dstZ = S.revZones[dsts[1]] end
  end
  if not dstZ then return nil end
  local ids = {}; for i = 1, tier do ids[#ids + 1] = revs[i] end
  return { fromZone = S.revZones[src], toZone = dstZ, itemIds = ids }
end

local function startProverb(ctx, S, mem, mode, proverbId)
  local actor = ctx.playerId
  if mode == 'other' and not canUseProverbNow(mem, actor) then return {} end
  local avail = proverbAvail(S, actor, mode)
  if avail < 2 then return {} end
  if avail == 2 then
    local leg = singlePayLeg(S, actor, mode, 2)
    local left = leg and { directMove(actor, leg.itemIds, leg.fromZone, leg.toZone, 2) } or advancePayStep(actor, S, {
      actor = actor, mode = mode, tier = 2, proverbId = proverbId or '', chainRight = false, pickedCounts = {}, pairs = {}
    })
    if #left == 0 then return {} end
    local right = { tag(gainVp(S.pope, 1), { actor = actor, mode = mode, tier = 2, proverbId = proverbId or '' }, 'proverb_after_paid') }
    if S.faces.E3A then
      right[#right + 1] = gainGold(actor, 3)
      right[#right + 1] = gainGold(S.pope, 4)
    end
    local pr = tierPromptRef(S, mode, 2)
    return { Effect.WithPresentation(
      Effect.Condition({ decisionPlayer = actor, ruleCondition = true, leftEffects = left, rightEffects = right }),
      { started = pr, interaction = { prompt = pr } }
    ) }
  end
  local function branchFor(tier)
    local leg = singlePayLeg(S, actor, mode, tier)
    if leg then
      return { tag(directMove(actor, leg.itemIds, leg.fromZone, leg.toZone, tier),
        { actor = actor, mode = mode, tier = tier, proverbId = proverbId or '' }, 'proverb_branch_paid') }
    end
    local srcs = proverbSrcs(S, mode, nil)
    if #srcs == 0 then return {} end
    return { pickPlayer(actor, srcs, 'proverb.pay.pick_source', { index = 1, total = tier }, false, {
      stage = 'proverb_pay_src', actor = actor, mode = mode, tier = tier, proverbId = proverbId or '',
      chainRight = true, pickedCounts = {}, pairs = {}
    }) }
  end
  local b2, b3 = branchFor(2), branchFor(3)
  if #b2 == 0 or #b3 == 0 then return {} end
  return { choiceExec(actor, 0, 'proverb.choose_tier', nil,
    { { id = 'tier2', effects = b2 }, { id = 'tier3', effects = b3 } },
    { { candidateId = 'tier2', label = tierPromptRef(S, mode, 2) }, { candidateId = 'tier3', label = tierPromptRef(S, mode, 3) } }
  ) }
end

local function finishProverbAfterPay(actor, S, mem, c, withRewards)
  local effects, changed = {}, false
  if c.mode == 'other' then
    mem.proverbLastRound[actor] = curRound(); changed = true
    if c.proverbId and c.proverbId ~= '' then
      local inst = Global.Content.GetInstance(c.proverbId)
      local rz, retired = playerZone('core.zone.player_rewards', actor), singleZone({ templateId = 'core.zone.box_retired' })
      if inst and rz and retired and inst.zoneId == rz then
        effects[#effects + 1] = directMove(actor, { inst.id }, inst.zoneId, retired, 1)
      end
    end
  end
  if withRewards then
    effects[#effects + 1] = gainVp(S.pope, 1)
    if c.tier == 3 then effects[#effects + 1] = gainGold(S.pope, 4) end
    if S.faces.E3A then
      effects[#effects + 1] = gainGold(actor, 3)
      effects[#effects + 1] = gainGold(S.pope, 4)
    end
  end
  local cards = collectCoverCandidates(actor, S, c.tier)
  if #cards > 0 then
    effects[#effects + 1] = pickCard(actor, cards, (c.tier == 2) and 'proverb.cover_basic' or 'proverb.cover_any',
      nil, false, { stage = 'proverb_cover_picked', actor = actor })
  end
  return effects, changed
end

local function handleContinuation(ctx, S, mem, c)
  if ctx.payload.outcome ~= 'completed' then return {} end
  local res = ctx.payload.normalizedResult

  if c.stage == 'r3a_chosen' then
    local target = pickVal(res)
    if not target or #S.supplyRevs == 0 or not S.revZones[target] then return {} end
    mem.r3aTurnKey = c.turnKey
    return { effects = { directMove(S.pope, { S.supplyRevs[1] }, S.supplyZone, S.revZones[target], 1) }, memory = mem }
  elseif c.stage == 'r1_cover_picked' then
    local cid = pickVal(res); if not cid then return {} end
    local effects, changed = coverCardEffects(ctx.playerId, cid, mem, true, c.persist == true)
    return changed and { effects = effects, memory = mem } or effects
  elseif c.stage == 'r1_place_rev_picked' then
    local target = pickVal(res)
    if not target or #S.supplyRevs == 0 or not S.revZones[target] then return {} end
    return { directMove(S.pope, { S.supplyRevs[1] }, S.supplyZone, S.revZones[target], 1) }
  elseif c.stage == 'proverb_pay_src' then
    local src = pickVal(res); if not src then return {} end
    c.pickedCounts = c.pickedCounts or {}; c.pairs = c.pairs or {}
    c.pickedCounts[src] = (c.pickedCounts[src] or 0) + 1
    if c.mode == 'r7a' then
      local dsts = proverbDsts(S, src)
      if #dsts == 0 then return {} end
      if #dsts > 1 then
        return { pickPlayer(ctx.playerId, dsts, 'proverb.pay.pick_dest', { index = #c.pairs + 1, total = c.tier }, false, {
          stage = 'proverb_pay_dst', actor = ctx.playerId, mode = c.mode, tier = c.tier, proverbId = c.proverbId or '',
          chainRight = c.chainRight == true, pickedCounts = c.pickedCounts, pairs = c.pairs, pendingSrc = src
        }) }
      end
      c.pairs[#c.pairs + 1] = { src = src, dst = dsts[1] }
    else
      c.pairs[#c.pairs + 1] = { src = src, dst = '' }
    end
    return advancePayStep(ctx.playerId, S, c)
  elseif c.stage == 'proverb_pay_dst' then
    local dst = pickVal(res); if not dst or not c.pendingSrc then return {} end
    c.pairs = c.pairs or {}; c.pairs[#c.pairs + 1] = { src = c.pendingSrc, dst = dst }; c.pendingSrc = nil
    return advancePayStep(ctx.playerId, S, c)
  elseif c.stage == 'proverb_branch_paid' then
    if type(res) ~= 'table' or res.changed ~= true then return {} end
    local effects, changed = finishProverbAfterPay(ctx.playerId, S, mem, c, true)
    return changed and { effects = effects, memory = mem } or effects
  elseif c.stage == 'proverb_after_paid' then
    local effects, changed = finishProverbAfterPay(ctx.playerId, S, mem, c, false)
    return changed and { effects = effects, memory = mem } or effects
  elseif c.stage == 'proverb_cover_picked' then
    local cid = pickVal(res); if not cid then return {} end
    local effects, changed = coverCardEffects(ctx.playerId, cid, mem, true, false)
    return changed and { effects = effects, memory = mem } or effects
  elseif c.stage == 'r7b_quick_done' then
    if type(res) == 'table' and (res.outcome == 'condition_met' or res.conditionMet == true) then
      mem.r7bArmed = (mem.r7bArmed or 0) + 1
      return { effects = {}, memory = mem }
    end
    return {}
  end
  return {}
end

return function(ctx)
  local S = findPope()
  if S == nil then return {} end
  local mem = ensureMemory(ctx)
  local p = ctx.payload or {}

  if ctx.eventType == 'EffectCompleted' and p.continuationContext ~= nil then
    return handleContinuation(ctx, S, mem, copy(p.continuationContext))
  end

  local abilityId = p.abilityId or ''

  if ctx.eventType == 'RoundStarted' and abilityId == 'diy.entrepreneur.pope.E00.round_sync' then
    pruneMemory(mem)
    local effects = syncProverbs(S, mem)
    return { effects = effects, memory = mem }
  end

  if ctx.eventType == 'EffectCompleted' and abilityId == 'diy.entrepreneur.pope.E00.move_observe' then
    if p.outcome ~= 'completed' then return {} end
    local effects, changed = syncProverbs(S, mem)
    local curLoc, placedAny = {}, false
    for _, id in ipairs(S.supplyRevs) do curLoc[id] = 'supply' end
    for _, pid in ipairs(S.players) do
      for _, id in ipairs(S.playerRevs[pid] or {}) do curLoc[id] = pid end
    end
    for id, loc in pairs(curLoc) do
      local prev = mem.revLoc[id] or 'supply'
      if prev ~= loc then
        mem.revLoc[id] = loc; changed = true
        if loc ~= 'supply' then placedAny = true end
      end
    end
    if placedAny and S.faces.E3A and #S.supplyRevs > 0 and #S.opponents > 0 then
      local turnKey = currentActionTurnKey()
      if turnKey ~= nil and mem.r3aTurnKey ~= turnKey then
        effects[#effects + 1] = pickPlayer(S.pope, S.opponents, 'r3a.prompt', nil, true, { stage = 'r3a_chosen', turnKey = turnKey })
      end
    end
    return changed and { effects = effects, memory = mem } or effects
  end

  if ctx.eventType == 'CharacterUseStarting' then
    local effects, changed = {}, false
    local useId, cid = p.useId, p.cardInstanceId
    if type(useId) == 'string' and useId ~= '' and type(cid) == 'string' and cid ~= '' then
      if mem.singleMode[cid] == true then
        mem.useCard[useId] = cid; changed = true
        effects[#effects + 1] = Effect.SetCharacterDoubleUseRule({ apiVersion = 1, player = ctx.playerId, scope = 'current_use', enabled = false })
      elseif mem.persistUse[cid] ~= nil then
        mem.useCard[useId] = cid; changed = true
      end
    end
    if ctx.playerId == S.pope and (S.faces.E1A or S.faces.E1B) and #S.supplyRevs > 0 and #S.opponents > 0 then
      if #S.opponents == 1 then
        effects[#effects + 1] = directMove(S.pope, { S.supplyRevs[1] }, S.supplyZone, S.revZones[S.opponents[1]], 1)
      else
        effects[#effects + 1] = pickPlayer(S.pope, S.opponents, 'r1.place_revelation', nil, false, { stage = 'r1_place_rev_picked' })
      end
    end
    return changed and { effects = effects, memory = mem } or effects
  end

  if ctx.eventType == 'CharacterUseFinished' then
    local useId = p.useId
    if type(useId) ~= 'string' or useId == '' then return {} end
    local cid = mem.useCard[useId]; if not cid then return {} end
    mem.useCard[useId] = nil
    local card, cz = Global.Content.GetInstance(cid), playerZone('core.zone.character_covered', ctx.playerId)
    local effects = {}
    if not card or card.zoneId ~= cz then
      mem.singleMode[cid] = nil
      local wantPersist = (mem.persistUse[cid] == ctx.playerId)
      mem.persistUse[cid] = nil
      if wantPersist and card then
        local dz, pz = playerZone('core.zone.character_discard', ctx.playerId), playerZone('core.zone.character_persistent', ctx.playerId)
        if dz and pz and card.zoneId == dz then effects[#effects + 1] = moveChar(ctx.playerId, cid, card.zoneId, pz) end
      end
    end
    return { effects = effects, memory = mem }
  end

  if ctx.eventType == 'EffectCompleted' and abilityId == '' then
    if p.outcome ~= 'completed' or ctx.playerId ~= S.pope or (mem.r7bArmed or 0) <= 0 then return {} end
    local origin = GameData.GetMainlineOrigin()
    local isSpec = (p.effectTypeId == 'effect.city_style.special_action.activate') or
      ((p.effectTypeId == 'effect.ability.action.invoke' or p.effectTypeId == 'effect.ability.action.authorized')
        and origin ~= nil and origin.category == 'main_action' and origin.actionType == 'special')
    if not isSpec then return {} end
    local okey = (origin and origin.effectId) or p.effectId or ''
    if okey ~= '' and mem.r7bLastOrigin == okey then return {} end
    mem.r7bArmed = mem.r7bArmed - 1; mem.r7bLastOrigin = okey
    return { effects = { Effect.GrantMainActions({ player = S.pope, amount = 1, lockCharacterCard = false }) }, memory = mem }
  end

  if abilityId == 'diy.entrepreneur.pope.proverb.quick' or ctx.eventType == 'AwardActivated' then
    return startProverb(ctx, S, mem, 'other', p.sourceItemId or p.rewardItemId or '')
  end

  if abilityId == 'diy.entrepreneur.pope.E1A.immediate.1' or abilityId == 'diy.entrepreneur.pope.E1B.immediate.1' then
    local hand = {}; for _, cid in ipairs(PlayerData.GetHand(ctx.playerId)) do hand[#hand + 1] = cid end
    table.sort(hand)
    if #hand == 0 then return {} end
    return { pickCard(ctx.playerId, hand, 'r1.cover_hand', nil, false,
      { stage = 'r1_cover_picked', persist = (abilityId == 'diy.entrepreneur.pope.E1B.immediate.1') }) }
  end

  if abilityId == 'diy.entrepreneur.pope.E5A.special' then return startProverb(ctx, S, mem, 'r5a', '') end
  if abilityId == 'diy.entrepreneur.pope.E5B.special' then return startProverb(ctx, S, mem, 'r5b', '') end
  if abilityId == 'diy.entrepreneur.pope.E7A.immediate.1' then return startProverb(ctx, S, mem, 'r7a', '') end

  if abilityId == 'diy.entrepreneur.pope.E7B.quick' then
    local revs = S.playerRevs[S.pope] or {}
    if #revs < 4 then return {} end
    local pr = tref('r7b.quick.condition')
    return { tag(Effect.WithPresentation(
      Effect.Condition({
        decisionPlayer = S.pope, ruleCondition = true,
        leftEffects = { directMove(S.pope, { revs[1], revs[2], revs[3], revs[4] }, S.revZones[S.pope], S.supplyZone, 4) },
        rightEffects = {}
      }),
      { started = pr, interaction = { prompt = pr } }
    ), {}, 'r7b_quick_done') }
  end

  return {}
end
