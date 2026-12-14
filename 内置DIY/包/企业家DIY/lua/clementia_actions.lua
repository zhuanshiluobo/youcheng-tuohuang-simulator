local ABILITY_DEF = 'diy.entrepreneur.clementia.ability.C00'
local BEACON_DEF = 'diy.entrepreneur.clementia.beacon_token'

local function shallowCopy(v)
  local r = {}
  if type(v) == 'table' then for k, x in pairs(v) do r[k] = x end end
  return r
end

local function copyArr(a)
  local r = {}
  if type(a) == 'table' then for i = 1, #a do r[i] = a[i] end end
  return r
end

local function isOpponentPlayer(subj, owner)
  return type(subj) == 'string' and string.match(subj, '^p%d+$') ~= nil and subj ~= owner
end

local function findClementia()
  local active = {}
  local az = Global.Content.FindZones({ templateId = 'core.zone.entrepreneur_active' })
  for i = 1, #az do active[az[i].id] = az[i].owner end
  local card = nil
  local cards = Global.Content.FindInstances({ definitionId = ABILITY_DEF })
  for i = 1, #cards do
    if active[cards[i].zoneId] ~= nil then card = cards[i]; break end
  end
  if not card then return nil end
  return { card = card, owner = card.controller }
end

local function locOfTokenZone(zoneId)
  if not zoneId or zoneId == '' then return nil end
  local tz = Global.Content.FindZones({ id = zoneId })
  if #tz == 0 or (tz[1].parentId or '') == '' then return nil end
  local pz = Global.Content.FindZones({ id = tz[1].parentId, templateId = 'core.zone.map_location' })
  return #pz == 1 and pz[1].localZoneId or nil
end

local function tokenZoneOfLoc(lid)
  if not lid or lid == '' then return nil end
  local pz = Global.Content.FindZones({ templateId = 'core.zone.map_location', localZoneId = lid })
  if #pz == 0 then return nil end
  local tz = Global.Content.FindZones({ parentId = pz[1].id, templateId = 'core.zone.map_tokens' })
  return #tz == 1 and tz[1].id or nil
end

local function getLoc(W, lid)
  if not lid or lid == '' then return nil end
  local c = W.locCache[lid]
  if c ~= nil then return c or nil end
  local loc = Global.Map.GetLocation(lid)
  W.locCache[lid] = loc or false
  return loc
end

local function getRoute(W, rid)
  if not rid or rid == '' then return nil end
  local c = W.routeCache[rid]
  if c ~= nil then return c or nil end
  local r = Global.Map.GetRoute(rid)
  W.routeCache[rid] = r or false
  return r
end

local function isLocOpen(W, lid)
  local loc = getLoc(W, lid)
  return loc ~= nil and (loc.isRedZone ~= true or loc.isOpen == true)
end

local function buildBeaconMap()
  local rz = Global.Content.FindZones({ templateId = 'core.zone.box_reserve' })
  local reserveZoneId = (#rz > 0) and rz[1].id or ''

  local beaconAtLoc, beaconLocById, reserveBeacons, onMapBeacons, allBeacons = {}, {}, {}, {}, {}
  local raw = Global.Content.FindInstances({ definitionId = BEACON_DEF })
  for i = 1, #raw do allBeacons[#allBeacons + 1] = raw[i] end
  table.sort(allBeacons, function(a, b) return a.id < b.id end)
  for i = 1, #allBeacons do
    local b = allBeacons[i]
    if b.zoneId == reserveZoneId then
      reserveBeacons[#reserveBeacons + 1] = b.id
    else
      local lid = locOfTokenZone(b.zoneId)
      if lid and lid ~= '' then
        beaconAtLoc[lid] = b.id
        beaconLocById[b.id] = lid
        onMapBeacons[#onMapBeacons + 1] = b.id
      end
    end
  end

  return {
    reserveZoneId = reserveZoneId,
    beaconAtLoc = beaconAtLoc,
    beaconLocById = beaconLocById,
    reserveBeacons = reserveBeacons,
    onMapBeacons = onMapBeacons,
    locCache = {},
    routeCache = {}
  }
end

local function legalInitialLocs(W)
  local map = Global.Map.GetMap()
  if not map then return {} end
  local cityAt = {}
  local players = GameData.GetPlayers() or {}
  for i = 1, #players do
    local cl = PlayerData.GetCityLocation(players[i].playerId)
    if cl and cl ~= '' then cityAt[cl] = true end
  end
  local out = {}
  local locs = map.locations or {}
  for i = 1, #locs do
    local loc = locs[i]
    local lid = loc.locationId
    if (loc.isRedZone ~= true or loc.isOpen == true) and not W.beaconAtLoc[lid] and not cityAt[lid] then
      out[#out + 1] = lid
    end
  end
  table.sort(out)
  return out
end

local function legalAdjLocs(W, fromLoc)
  local out = {}
  if not isLocOpen(W, fromLoc) then return out end
  local nbs = Global.Map.GetConnectedLocations(fromLoc) or {}
  for i = 1, #nbs do
    local lid = nbs[i].locationId
    if isLocOpen(W, lid) and not W.beaconAtLoc[lid] and #(Global.Map.GetCitiesAt(lid) or {}) == 0 then
      out[#out + 1] = lid
    end
  end
  table.sort(out)
  return out
end

local function moveToken(who, itemId, fromZone, toZone)
  return Effect.MoveItem({
    apiVersion = 4,
    player = who,
    operation = 'transfer',
    selector = { mode = 'explicit', itemIds = { itemId }, expectedSource = { zoneId = fromZone } },
    destination = { zoneId = toZone },
    insertion = { kind = 'unordered' },
    operationProfileId = 'core.item_transfer',
    requiredCount = 1
  })
end

local function rollCont(who, sides)
  return Effect.WithContext(Effect.RollDice({ apiVersion = 1, player = who, count = 1, sides = sides }), { kind = 'beacon_batch' })
end

local function clampRoll(d, n)
  local r = tonumber(d) or 1
  if r < 1 then r = 1 end
  if r > n then r = n end
  return r
end

local function stepBatchBeacons(owner, W, mem)
  local effects = {}
  local q = mem.queue or {}
  while #q > 0 do
    local bid = q[1]
    local nextQ = {}
    for i = 2, #q do nextQ[#nextQ + 1] = q[i] end
    q = nextQ
    mem.queue = q
    local inst = Global.Content.GetInstance(bid)
    if inst then
      local cands
      if mem.mode == 'init' then
        if inst.zoneId == W.reserveZoneId then cands = legalInitialLocs(W) end
      else
        local fl = W.beaconLocById[bid]
        if fl and fl ~= '' then cands = legalAdjLocs(W, fl) end
      end
      if cands and #cands > 0 then
        if #cands == 1 then
          effects[#effects + 1] = moveToken(owner, bid, inst.zoneId, tokenZoneOfLoc(cands[1]))
          if #q > 0 then
            mem.step = 'next'
            effects[#effects + 1] = rollCont(owner, 1)
            return { effects = effects, memory = mem }
          end
          mem.step = ''; mem.queue = nil; mem.candidates = nil; mem.beaconToken = nil
          return { effects = effects, memory = mem }
        else
          mem.beaconToken = bid
          mem.candidates = cands
          mem.step = 'rolled'
          effects[#effects + 1] = rollCont(owner, #cands)
          return { effects = effects, memory = mem }
        end
      end
    end
  end
  mem.step = ''; mem.queue = nil; mem.candidates = nil; mem.beaconToken = nil
  return { effects = effects, memory = mem }
end

return function(ctx)
  local p = ctx.payload or {}
  local saved = p.continuationContext
  if ctx.eventType == 'EffectCompleted' and type(saved) ~= 'table' then return {} end
  local S = findClementia()
  if not S then return {} end
  local mem = shallowCopy(ctx.memory)

  if ctx.eventType == 'EffectCompleted' and saved then
    if saved.kind == 'beacon_batch' then
      local W = buildBeaconMap()
      if mem.step == 'next' then
        return stepBatchBeacons(S.owner, W, mem)
      end
      if mem.step == 'rolled' then
        local cands = mem.candidates or {}
        local bid = mem.beaconToken
        local inst = bid and Global.Content.GetInstance(bid) or nil
        local effects = {}
        if inst and #cands > 0 then
          local dice = p.normalizedResult and p.normalizedResult.diceResult or 1
          local chosen = cands[clampRoll(dice, #cands)]
          local tz = tokenZoneOfLoc(chosen)
          if tz then effects[#effects + 1] = moveToken(S.owner, bid, inst.zoneId, tz) end
        end
        if #(mem.queue or {}) > 0 then
          mem.step = 'next'
          effects[#effects + 1] = rollCont(S.owner, 1)
          return { effects = effects, memory = mem }
        end
        mem.step = ''; mem.queue = nil; mem.candidates = nil; mem.beaconToken = nil
        return { effects = effects, memory = mem }
      end
      return {}
    end

    if saved.kind == 'c5a_pick_beacon' then
      if p.outcome ~= 'completed' then return {} end
      local fromLoc = type(p.normalizedResult) == 'string' and p.normalizedResult or ''
      local W = buildBeaconMap()
      if fromLoc == '' or not W.beaconAtLoc[fromLoc] then return {} end
      local dests = legalAdjLocs(W, fromLoc)
      if #dests == 0 then return {} end
      local pr = Text.Ref('diy.entrepreneur:clementia.C5A.pick_dest.prompt')
      return {
        Effect.WithContext(
          Effect.WithPresentation(
            Effect.Choice({
              player = S.owner,
              options = dests,
              minSelections = 1,
              maxSelections = 1,
              interactionType = 'effect.map.location.target',
              promptKey = 'core:interaction.token.adjacent.choose'
            }),
            { interaction = { prompt = pr } }
          ),
          { kind = 'c5a_pick_dest', beaconId = W.beaconAtLoc[fromLoc] }
        )
      }
    end

    if saved.kind == 'c5a_pick_dest' then
      if p.outcome ~= 'completed' then return {} end
      local toLoc = type(p.normalizedResult) == 'string' and p.normalizedResult or ''
      if toLoc == '' then return {} end
      local inst = saved.beaconId and Global.Content.GetInstance(saved.beaconId) or nil
      local tz = tokenZoneOfLoc(toLoc)
      if not inst or not tz then return {} end
      return {
        moveToken(S.owner, inst.id, inst.zoneId, tz),
        Effect.GainResource({ recipient = { playerId = S.owner }, resourceType = 'gold_voucher', amount = 5 })
      }
    end
  end

  local abilityId = p.abilityId or ''

  if abilityId == 'diy.entrepreneur.clementia.C00.beacons' then
    local W = buildBeaconMap()
    if ctx.eventType == 'InitialEnterprisesConfirmed' or ctx.eventType == 'RoundStarted' then
      if #W.reserveBeacons == 0 then return {} end
      mem.mode = 'init'
      mem.queue = copyArr(W.reserveBeacons)
      return stepBatchBeacons(S.owner, W, mem)
    end
    if ctx.eventType == 'PlayerEntered' then
      local destLoc = type(p.resourcePoint) == 'string' and p.resourcePoint or ''
      local bid = (destLoc ~= '') and W.beaconAtLoc[destLoc] or nil
      if not bid then return {} end
      mem.mode = 'enter'
      mem.queue = { bid }
      return stepBatchBeacons(S.owner, W, mem)
    end
    if ctx.eventType == 'CharacterCoverStarted' then
      if #W.onMapBeacons == 0 then return {} end
      mem.mode = 'cover'
      mem.queue = copyArr(W.onMapBeacons)
      return stepBatchBeacons(S.owner, W, mem)
    end
    return {}
  end

  if abilityId == 'diy.entrepreneur.clementia.C1A.special' then
    return {
      Effect.MoveCity({ player = S.owner, movementMode = 'free', waiveBaseCost = true, consumeMainAction = false }),
      Effect.GainResource({ recipient = { playerId = S.owner }, resourceType = 'gold_voucher', amount = 10 })
    }
  end

  if abilityId == 'diy.entrepreneur.clementia.C1B.special' then
    return {
      Effect.MoveCity({ player = S.owner, movementMode = 'free', waiveBaseCost = true, consumeMainAction = false }),
      Effect.PlaceInfluence({
        executingPlayer = S.owner,
        ownerSubject = S.owner,
        influenceSource = 'diy.entrepreneur.clementia.c1b.special',
        causeKind = 'other_intrinsic_flow'
      })
    }
  end

  if abilityId == 'diy.entrepreneur.clementia.C3A.collection' and ctx.eventType == 'CollectionStarted' then
    local W = buildBeaconMap()
    local effects = {}
    for i = 1, #W.onMapBeacons do
      local lid = W.beaconLocById[W.onMapBeacons[i]]
      if lid then
        local pt = Global.Map.GetResourcePoint(lid)
        if pt and pt.resourceType and pt.resourceType ~= '' and (pt.amount or 0) > 0 then
          effects[#effects + 1] = Effect.GainResource({
            recipient = { playerId = S.owner },
            resourceType = pt.resourceType,
            amount = pt.amount
          })
        end
      end
    end
    return effects
  end

  if abilityId == 'diy.entrepreneur.clementia.C5A.quick' then
    local W = buildBeaconMap()
    local movableLocs = {}
    for i = 1, #W.onMapBeacons do
      local lid = W.beaconLocById[W.onMapBeacons[i]]
      if lid and #legalAdjLocs(W, lid) > 0 then
        movableLocs[#movableLocs + 1] = lid
      end
    end
    table.sort(movableLocs)
    if #movableLocs == 0 then
      return { Effect.GainResource({ recipient = { playerId = S.owner }, resourceType = 'gold_voucher', amount = 5 }) }
    end
    if #movableLocs == 1 then
      local fromLoc = movableLocs[1]
      local dests = legalAdjLocs(W, fromLoc)
      local pr = Text.Ref('diy.entrepreneur:clementia.C5A.pick_dest.prompt')
      return {
        Effect.WithContext(
          Effect.WithPresentation(
            Effect.Choice({
              player = S.owner,
              options = dests,
              minSelections = 1,
              maxSelections = 1,
              interactionType = 'effect.map.location.target',
              promptKey = 'core:interaction.token.adjacent.choose'
            }),
            { interaction = { prompt = pr } }
          ),
          { kind = 'c5a_pick_dest', beaconId = W.beaconAtLoc[fromLoc] }
        )
      }
    end
    local pr = Text.Ref('diy.entrepreneur:clementia.C5A.pick_beacon.prompt')
    return {
      Effect.WithContext(
        Effect.WithPresentation(
          Effect.Choice({
            player = S.owner,
            options = movableLocs,
            minSelections = 1,
            maxSelections = 1,
            interactionType = 'effect.map.location.target',
            promptKey = 'core:interaction.token.initial.choose'
          }),
          { interaction = { prompt = pr } }
        ),
        { kind = 'c5a_pick_beacon' }
      )
    }
  end

  if abilityId == 'diy.entrepreneur.clementia.C5B.quick' then
    local pr = Text.Ref('diy.entrepreneur:clementia.C5B.quick.condition')
    return {
      Effect.WithPresentation(
        Effect.Condition({
          decisionPlayer = S.owner,
          allowDecline = true,
          leftEffects = { Effect.PayResource({ player = S.owner, cost = { GoldVoucher = 2 } }) },
          rightEffects = { Effect.MoveCity({ player = S.owner, movementMode = 'free', waiveBaseCost = true, consumeMainAction = false }) }
        }),
        { started = pr, interaction = { prompt = pr } }
      )
    }
  end

  if abilityId == 'diy.entrepreneur.clementia.C7B.final' and ctx.eventType == 'FinalScoringStarted' then
    local W = buildBeaconMap()
    local beaconRegions, selfRegions, oppRegions = {}, {}, {}
    for i = 1, #W.onMapBeacons do
      local lid = W.beaconLocById[W.onMapBeacons[i]]
      local loc = lid and getLoc(W, lid) or nil
      local reg = loc and (loc.regionId or '') or ''
      if reg ~= '' then beaconRegions[reg] = true end
    end
    local infs = Global.Map.FindInfluences()
    for i = 1, #infs do
      local inf = infs[i]
      local reg = ''
      if inf.locationId ~= '' then
        local loc = getLoc(W, inf.locationId)
        reg = loc and (loc.regionId or '') or ''
      elseif inf.routeId ~= '' then
        local r = getRoute(W, inf.routeId)
        reg = r and (r.regionId or '') or ''
      end
      if reg ~= '' then
        if inf.owner == S.owner then
          selfRegions[reg] = true
        elseif isOpponentPlayer(inf.owner, S.owner) then
          oppRegions[reg] = true
        end
      end
    end
    local matched = 0
    for reg, _ in pairs(beaconRegions) do
      if selfRegions[reg] and oppRegions[reg] then matched = matched + 1 end
    end
    if matched <= 0 then return {} end
    return { Effect.GainScore({ recipient = { playerId = S.owner }, amount = matched * 2 }) }
  end

  return {}
end
