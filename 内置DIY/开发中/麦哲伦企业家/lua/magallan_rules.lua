local GC, GM = Global.Content, Global.Map
local ABILITY_DEF = 'diy.entrepreneur.magallan.ability.V00'
local TENGLONG_DEF = 'diy.entrepreneur.magallan.tenglong_marker'

local function findMagallan()
  local active, azList = {}, GC.FindZones({ templateId = 'core.zone.entrepreneur_active' })
  for i = 1, #azList do local z = azList[i]; active[z.id] = z.owner end
  local card, cards = nil, GC.FindInstances({ definitionId = ABILITY_DEF })
  for i = 1, #cards do if active[cards[i].zoneId] ~= nil then card = cards[i]; break end end
  if not card then return nil end

  local owner, az, faces, groups = card.controller, card.zoneId, {}, card.roundChoices
  if groups then
    for i = 1, #groups do
      local g = groups[i]
      local sel, af, cands = g.selectedCandidateId or '', g.activeFaceId or '', g.candidates
      if sel ~= '' and af ~= '' and cands then
        for j = 1, #cands do
          local c = cands[j]
          if c.candidateId == sel and c.faceId == af then
            local ri = GC.GetInstance(c.entityItemId)
            if ri and ri.zoneId == az then faces[af] = true end
          end
        end
      end
    end
  end
  return { card = card, owner = owner, faces = faces }
end

local function droneIdSet(owner)
  local set, items = {}, GC.FindInstances({ definitionId = TENGLONG_DEF })
  for i = 1, #items do
    local item = items[i]
    if item.ownerSubject == owner then set[item.id] = true end
  end
  return set
end

local function onBoardDrones(owner)
  local dset = droneIdSet(owner)
  local drones, infs = {}, GM.FindInfluences({ owner = owner })
  for i = 1, #infs do
    local inf = infs[i]
    if dset[inf.influenceId] then
      drones[#drones + 1] = {
        id = inf.influenceId,
        slotId = inf.slotId or '',
        locationId = inf.locationId or '',
        routeId = inf.routeId or ''
      }
    end
  end
  return drones
end

local function isLocOpen(lid)
  if not lid or lid == '' then return false end
  local loc = GM.GetLocation(lid)
  return loc ~= nil and (loc.isRedZone ~= true or loc.isOpen == true)
end

local function regionOfDrone(d)
  if d.locationId ~= '' then
    local loc = GM.GetLocation(d.locationId)
    return (loc and loc.regionId) or ''
  end
  if d.routeId ~= '' then
    local r = GM.GetRoute(d.routeId)
    return (r and r.regionId) or ''
  end
  return ''
end

local function patchDroneSlotCandidates(drones, excludeId, forbidRoute, forbidOccupiedRegion, current, reasonCode)
  local occRegs, hasOcc = {}, false
  if forbidOccupiedRegion then
    for i = 1, #drones do
      local d = drones[i]
      if d.id ~= excludeId then
        local reg = regionOfDrone(d)
        if reg ~= '' and not occRegs[reg] then occRegs[reg] = true; hasOcc = true end
      end
    end
  end

  if not forbidRoute then
    if not hasOcc then return {} end
    local forbid = {}
    for reg, _ in pairs(occRegs) do
      local rInfo = GM.GetRegion(reg)
      if rInfo then
        local lids = rInfo.locationIds
        if lids then
          for i = 1, #lids do
            local loc = GM.GetLocation(lids[i])
            local sids = loc and loc.influenceSlotIds
            if sids then for j = 1, #sids do forbid[sids[j]] = true end end
          end
        end
        local rids = rInfo.routeIds
        if rids then
          for i = 1, #rids do
            local r = GM.GetRoute(rids[i])
            local sids = r and r.influenceSlotIds
            if sids then for j = 1, #sids do forbid[sids[j]] = true end end
          end
        end
      end
    end
    local removed = {}
    for i = 1, #current do
      local sid = current[i]
      if forbid[sid] then removed[#removed + 1] = sid end
    end
    if #removed > 0 then
      return { Candidate.Remove({ ids = removed, reasonCode = reasonCode }) }
    end
    return {}
  end

  local map = GM.GetMap()
  if not map then return {} end
  local allow = {}
  local locs = map.locations
  if locs then
    for i = 1, #locs do
      local loc = locs[i]
      if not (hasOcc and occRegs[loc.regionId or '']) then
        local sids = loc.influenceSlotIds
        if sids then for j = 1, #sids do allow[sids[j]] = true end end
      end
    end
  end
  local kept = {}
  for i = 1, #current do
    local sid = current[i]
    if allow[sid] then kept[#kept + 1] = sid end
  end
  if #kept < #current then
    return { Candidate.Intersect({ ids = kept, reasonCode = reasonCode }) }
  end
  return {}
end

local function nextV3CStrike(S, remaining)
  if remaining <= 0 then return {} end
  local drones = onBoardDrones(S.owner)
  if #drones == 0 then return {} end
  local targetLocs, targetList = {}, {}
  for i = 1, #drones do
    local d = drones[i]
    if d.locationId ~= '' then
      local nbs = GM.GetConnectedLocations(d.locationId)
      if nbs then
        for j = 1, #nbs do
          local nb = nbs[j].locationId
          if not targetLocs[nb] and isLocOpen(nb) then targetLocs[nb] = true; targetList[#targetList + 1] = nb end
        end
      end
    elseif d.routeId ~= '' then
      local r = GM.GetRoute(d.routeId)
      if r then
        local cov = r.coveredLocationIds or { r.fromLocationId, r.toLocationId }
        for j = 1, #cov do
          local lid = cov[j]
          if lid and not targetLocs[lid] and isLocOpen(lid) then
            targetLocs[lid] = true; targetList[#targetList + 1] = lid
          end
        end
      end
    end
  end
  local cands = {}
  for i = 1, #targetList do
    local infs = GM.FindInfluences({ locationId = targetList[i] })
    for j = 1, #infs do cands[#cands + 1] = infs[j].influenceId end
  end
  if #cands == 0 then return {} end
  table.sort(cands)
  local eff = Effect.RemoveInfluence({
    executingPlayer = S.owner,
    candidateScope = cands,
    subjectFilter = 'any',
    reasonId = 'magallan.v3c.strike',
    causeKind = 'other_intrinsic_flow'
  })
  if remaining > 1 then
    eff = Effect.WithContext(eff, { stage = 'v3c_strike_next', remaining = remaining - 1 })
  end
  return { eff }
end

return function(ctx)
  local p = ctx.payload or {}
  if ctx.eventType == 'CandidateSetBuilding' then
    local kind = p.candidateKind
    if kind ~= 'influence.place.slot'
      and kind ~= 'influence.move.destination'
      and kind ~= 'influence.remove.target'
      and kind ~= 'influence.move.source'
      and kind ~= 'influence.replace.target' then
      return {}
    end
    local current = p.currentIds or {}
    if #current == 0 then return {} end
    local cctx = p.context or {}
    if kind == 'influence.place.slot' and cctx.itemTypeId ~= 'entrepreneur.gang_marker' then return {} end
    if (kind == 'influence.remove.target' or kind == 'influence.move.source' or kind == 'influence.replace.target')
      and cctx.causeKind == 'move_city' then
      return {}
    end

    local S = findMagallan()
    if not S then return {} end

    if kind == 'influence.place.slot' then
      if ctx.playerId ~= S.owner then return {} end
      local drones = onBoardDrones(S.owner)
      local cap = S.faces.V5B and 4 or 3
      if #drones >= cap then
        return { Candidate.Intersect({ ids = {}, reasonCode = 'magallan.drone_cap_reached' }) }
      end
      if not S.faces.V3B and not S.faces.V3C then return {} end
      return patchDroneSlotCandidates(drones, '', S.faces.V3B == true, S.faces.V3C == true, current, 'magallan.drone_place_restricted')
    end

    if kind == 'influence.move.destination' then
      if not S.faces.V3B and not S.faces.V3C then return {} end
      local srcId = cctx.sourceItemId or ''
      if srcId == '' then return {} end
      local srcItem = GC.GetInstance(srcId)
      if not srcItem or srcItem.definitionId ~= TENGLONG_DEF or srcItem.ownerSubject ~= S.owner then return {} end
      local drones = onBoardDrones(S.owner)
      return patchDroneSlotCandidates(drones, srcId, S.faces.V3B == true, S.faces.V3C == true, current, 'magallan.drone_move_restricted')
    end

    if kind == 'influence.remove.target' or kind == 'influence.move.source' or kind == 'influence.replace.target' then
      if not S.faces.V7A or ctx.playerId == S.owner then return {} end
      local dset = droneIdSet(S.owner)
      local droneCount, protectedSet = 0, {}
      local infs = GM.FindInfluences({ owner = S.owner })
      for i = 1, #infs do
        local inf = infs[i]
        if dset[inf.influenceId] then
          droneCount = droneCount + 1
        elseif (inf.locationId or '') ~= '' then
          protectedSet[inf.influenceId] = true
        end
      end
      if droneCount < 3 then return {} end
      local protected = {}
      for i = 1, #current do
        local infId = current[i]
        if protectedSet[infId] then protected[#protected + 1] = infId end
      end
      if #protected > 0 then
        return { Candidate.Remove({ ids = protected, reasonCode = 'magallan.v7a.protected' }) }
      end
      return {}
    end

    return {}
  end

  local S = findMagallan()

  if ctx.eventType == 'OperatorDispatchStarting' then
    if S and S.faces.V1A and type(p.playerId) == 'number' and ('p' .. tostring(p.playerId)) == S.owner then
      return { drawCountDelta = 2 }
    end
    return { drawCountDelta = 0 }
  end

  if not S then return {} end

  if ctx.eventType == 'EffectCompleted' then
    local saved = p.continuationContext
    if type(saved) == 'table' and saved.stage == 'v3c_strike_next' then
      return nextV3CStrike(S, saved.remaining or 0)
    end
    return {}
  end

  if ctx.eventType == 'PlayerCleanupStarted' then
    local who = (type(ctx.playerId) == 'string' and ctx.playerId ~= 'none' and ctx.playerId)
      or (type(p.playerId) == 'number' and p.playerId >= 1 and ('p' .. tostring(p.playerId)))
      or nil
    if who ~= S.owner then return {} end

    if S.faces.V3A then
      local drones = onBoardDrones(S.owner)
      if #drones == 0 then return {} end
      local adjSet, adjCount = {}, 0
      for i = 1, #drones do
        local d = drones[i]
        if d.locationId ~= '' and isLocOpen(d.locationId) then
          local nbs = GM.GetConnectedLocations(d.locationId)
          if nbs then
            for j = 1, #nbs do
              local nb = nbs[j].locationId
              if isLocOpen(nb) then
                local rts = GM.GetRoutesBetween(d.locationId, nb)
                if rts then
                  for k = 1, #rts do
                    local key = 'route:' .. rts[k].routeId
                    if not adjSet[key] then adjSet[key] = true; adjCount = adjCount + 1 end
                  end
                end
              end
            end
          end
        elseif d.routeId ~= '' then
          local r = GM.GetRoute(d.routeId)
          if r then
            local cov = r.coveredLocationIds or { r.fromLocationId, r.toLocationId }
            for j = 1, #cov do
              local lid = cov[j]
              if lid and isLocOpen(lid) then
                local kl = 'loc:' .. lid
                if not adjSet[kl] then adjSet[kl] = true; adjCount = adjCount + 1 end
              end
            end
          end
        end
      end
      local pairsCount = (adjCount - (adjCount % 2)) / 2
      if pairsCount > 0 then
        return { Effect.GainResource({ recipient = { playerId = S.owner }, resourceType = 'gold_voucher', amount = pairsCount * 3 }) }
      end
      return {}
    end

    if S.faces.V3C then
      local drones = onBoardDrones(S.owner)
      local strikes = (#drones - (#drones % 2)) / 2
      return nextV3CStrike(S, strikes)
    end
  end

  return {}
end
