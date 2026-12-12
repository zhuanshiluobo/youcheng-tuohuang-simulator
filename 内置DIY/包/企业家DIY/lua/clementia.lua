local GC, GM = Global.Content, Global.Map
local ABILITY_DEF = 'diy.entrepreneur.clementia.ability.C00'
local BEACON_DEF = 'diy.entrepreneur.clementia.beacon_token'
local LOCK_DEF = 'infected.component.influence_lock_token'
local FLOW_CAUSE = 'other_intrinsic_flow'

local function shallowCopy(v)
  local r = {}
  if type(v) == 'table' then for k, x in pairs(v) do r[k] = x end end
  return r
end
local function normP(v)
  if type(v) == 'number' and v >= 1 then return 'p' .. tostring(v) end
  if type(v) == 'string' then
    if string.match(v, '^p%d+$') then return v end
    if string.match(v, '^%d+$') then return 'p' .. v end
  end
  return ''
end
local function isOpp(s, o) return type(s) == 'string' and string.match(s, '^p%d+$') ~= nil and s ~= o end
local function pipeHas(s, id) return s and id and id ~= '' and string.find(s, '|' .. id .. '|', 1, true) ~= nil or false end
local function pipeAdd(s, id)
  local b = (type(s) == 'string' and s ~= '') and s or '|'
  return pipeHas(b, id) and b or (b .. id .. '|')
end
local function pipeItems(s)
  local out = {}
  if type(s) ~= 'string' then return out end
  for tok in string.gmatch(s, '([^|]+)') do if tok ~= '' then out[#out + 1] = tok end end
  return out
end
local function split3(s)
  local a, b, c = string.match(s or '', '^([^|]*)|([^|]*)|(.*)$')
  return a or '', b or '', c or ''
end
local function clampRoll(d, n)
  local r = tonumber(d) or 1
  return r < 1 and 1 or (r > n and n or r)
end

local function findClementia()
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

local function locOfTokZone(zid)
  if not zid or zid == '' then return nil end
  local tz = GC.FindZones({ id = zid })
  if #tz == 0 or (tz[1].parentId or '') == '' then return nil end
  local pz = GC.FindZones({ id = tz[1].parentId, templateId = 'core.zone.map_location' })
  return #pz == 1 and pz[1].localZoneId or nil
end
local function tokZoneOfLoc(lid)
  if not lid or lid == '' then return nil end
  local pz = GC.FindZones({ templateId = 'core.zone.map_location', localZoneId = lid })
  if #pz == 0 then return nil end
  local tz = GC.FindZones({ parentId = pz[1].id, templateId = 'core.zone.map_tokens' })
  return #tz == 1 and tz[1].id or nil
end
local function infZoneOf(nk)
  local lid = string.match(nk or '', '^loc:(.+)$')
  local pz = lid and GC.FindZones({ templateId = 'core.zone.map_location', localZoneId = lid })
    or GC.FindZones({ templateId = 'core.zone.map_route', localZoneId = string.match(nk or '', '^route:(.+)$') or '' })
  if #pz == 0 then return nil end
  local iz = GC.FindZones({ parentId = pz[1].id, templateId = 'core.zone.influence_slots' })
  return #iz == 1 and iz[1].id or nil
end

local function newWorld()
  local bAt, bLoc, onMap, bLocs, all = {}, {}, {}, {}, {}
  local raw = GC.FindInstances({ definitionId = BEACON_DEF })
  for i = 1, #raw do all[#all + 1] = raw[i] end
  table.sort(all, function(a, b) return a.id < b.id end)
  for i = 1, #all do
    local b = all[i]
    local lid = locOfTokZone(b.zoneId)
    if lid and lid ~= '' then
      bAt[lid] = b.id; bLoc[b.id] = lid
      onMap[#onMap + 1] = b.id; bLocs[#bLocs + 1] = lid
    end
  end
  return {
    bAt = bAt, bLoc = bLoc, onMap = onMap, bLocs = bLocs,
    locC = {}, routeC = {}, cityC = {}, adjC = {}, incC = {}, nodeC = {}, infC = {}
  }
end

local function getLoc(W, lid)
  if not lid or lid == '' then return nil end
  local c = W.locC[lid]
  if c ~= nil then return c or nil end
  local v = GM.GetLocation(lid); W.locC[lid] = v or false; return v
end
local function isLocOpen(W, lid) local l = getLoc(W, lid); return l ~= nil and (l.isRedZone ~= true or l.isOpen == true) end
local function locReg(W, lid) local l = getLoc(W, lid); return (l and l.regionId) or '' end
local function getRoute(W, rid)
  if not rid or rid == '' then return nil end
  local c = W.routeC[rid]
  if c ~= nil then return c or nil end
  local v = GM.GetRoute(rid); W.routeC[rid] = v or false; return v
end
local function hasCity(W, lid)
  if not lid or lid == '' then return false end
  local c = W.cityC[lid]
  if c ~= nil then return c end
  local v = #(GM.GetCitiesAt(lid) or {}) > 0; W.cityC[lid] = v; return v
end
local function isLocked(W, reg)
  if not reg or reg == '' then return false end
  if not W.locked then
    local lk, lks = {}, GC.FindInstances({ definitionId = LOCK_DEF })
    for i = 1, #lks do local lr = locReg(W, locOfTokZone(lks[i].zoneId)); if lr ~= '' then lk[lr] = true end end
    W.locked = lk
  end
  return W.locked[reg] == true
end

local function adjOpenLocs(W, lid)
  if not lid or lid == '' then return {} end
  local c = W.adjC[lid]; if c then return c end
  local out = {}
  if isLocOpen(W, lid) then
    local nbs = GM.GetConnectedLocations(lid)
    if nbs then for i = 1, #nbs do local o = nbs[i].locationId; if isLocOpen(W, o) then out[#out + 1] = o end end end
  end
  W.adjC[lid] = out; return out
end

local function incRoutes(W, lid)
  if not lid or lid == '' then return {} end
  local c = W.incC[lid]; if c then return c end
  local out, seen, nbs = {}, {}, adjOpenLocs(W, lid)
  for i = 1, #nbs do
    local rts = GM.GetRoutesBetween(lid, nbs[i])
    if rts then for j = 1, #rts do local rid = rts[j].routeId; if rid and not seen[rid] then seen[rid] = true; out[#out + 1] = rid end end end
  end
  W.incC[lid] = out; return out
end

local function nodeState(W, nk)
  local c = W.nodeC[nk]; if c then return c end
  local lid = string.match(nk or '', '^loc:(.+)$')
  local rid = not lid and string.match(nk or '', '^route:(.+)$') or nil
  local rawS, rawI
  if lid then local l = getLoc(W, lid); rawS = l and l.influenceSlotIds; rawI = GM.FindInfluences({ locationId = lid })
  elseif rid then local r = getRoute(W, rid); rawS = r and r.influenceSlotIds; rawI = GM.FindInfluences({ routeId = rid }) end
  local slots, occ, taken = {}, {}, {}
  if rawS then for i = 1, #rawS do slots[i] = rawS[i] end end
  if rawI then
    for i = 1, #rawI do
      local inf = rawI[i]; local id, sid = inf.influenceId, inf.slotId
      occ[#occ + 1] = id; taken[sid] = id
      W.infC[id] = { id = id, slotId = sid, nodeKey = nk, owner = inf.owner or '' }
    end
  end
  c = { slots = slots, occ = occ, taken = taken }; W.nodeC[nk] = c; return c
end
local function occAt(W, nk) return nodeState(W, nk).occ end

local function infInfo(W, infId)
  if not infId or infId == '' then return nil end
  local c = W.infC[infId]; if c ~= nil then return c or nil end
  local found = GM.FindInfluences({ influenceId = infId })
  if not found or #found == 0 then W.infC[infId] = false; return nil end
  local inf = found[1]
  local nk = (inf.locationId ~= '' and ('loc:' .. inf.locationId)) or (inf.routeId ~= '' and ('route:' .. inf.routeId)) or ''
  if nk == '' then W.infC[infId] = false; return nil end
  local info = { id = inf.influenceId, slotId = inf.slotId, nodeKey = nk, owner = inf.owner or '' }
  W.infC[infId] = info; return info
end

local function legalBeaconAdj(W, fromLoc)
  local out, nbs = {}, adjOpenLocs(W, fromLoc)
  for i = 1, #nbs do local lid = nbs[i]; if not W.bAt[lid] and not hasCity(W, lid) then out[#out + 1] = lid end end
  table.sort(out); return out
end

local function routeLocs(r)
  local cov = r.coveredLocationIds
  return (cov and #cov > 0) and cov or { r.fromLocationId, r.toLocationId }
end

local function beaconSteps(W, fromNode)
  if #W.bLocs == 0 then return {} end
  local res = GM.GetShortestDistances({ targets = W.bLocs, graphMode = 'node', roadShortcut = true, fromNode = fromNode })
  local nxt, out = res and res.nextNodes, {}
  if nxt then for i = 1, #nxt do out[i] = nxt[i] end end
  return out
end

local function canEnter(W, nk)
  local lid = string.match(nk, '^loc:(.+)$')
  if lid then return isLocOpen(W, lid) and not isLocked(W, locReg(W, lid)) and not hasCity(W, lid) end
  local rid = string.match(nk, '^route:(.+)$')
  local r = rid and getRoute(W, rid) or nil
  if not r or r.hasRoad or isLocked(W, r.regionId or '') then return false end
  local cov = routeLocs(r)
  for i = 1, #cov do if isLocOpen(W, cov[i]) then return true end end
  return false
end

local function freeSlotsOf(W, nk)
  if not canEnter(W, nk) then return {} end
  local st = nodeState(W, nk); local out, slots, taken = {}, st.slots, st.taken
  for i = 1, #slots do if not taken[slots[i]] then out[#out + 1] = slots[i] end end
  return out
end

local function rollSpec(who, sides) return Effect.WithContext(Effect.RollDice({ apiVersion = 1, player = who, count = 1, sides = sides }), { kind = 'clementia_cont' }) end
local function moveTok(who, itemId, fz, tz)
  return Effect.MoveItem({ apiVersion = 4, player = who, operation = 'transfer',
    selector = { mode = 'explicit', itemIds = { itemId }, expectedSource = { zoneId = fz } },
    destination = { zoneId = tz }, insertion = { kind = 'unordered' }, operationProfileId = 'core.item_transfer', requiredCount = 1 })
end
local function moveInf(who, itemId, fz, fs, tz, ts)
  return Effect.MoveItem({ apiVersion = 4, player = who, operation = 'transfer',
    selector = { mode = 'explicit', itemIds = { itemId }, expectedSource = { zoneId = fz, slotId = fs } },
    destination = { zoneId = tz }, insertion = { kind = 'slot', slotId = ts }, operationProfileId = 'core.item_transfer', requiredCount = 1 })
end
local function upEnt(who)
  local pNum, cands = string.gsub(who, '^p', ''), {}
  local ds = GC.FindZones({ templateId = 'core.zone.enterprise_display' })
  for i = 1, #ds do local ents = GC.FindInstances({ zoneId = ds[i].id, contentType = 'enterprise' }); for j = 1, #ents do cands[#cands + 1] = ents[j].id end end
  return #cands > 0 and Effect.UpgradeEnterprise({ apiVersion = 1, player = pNum, enterpriseItemIds = cands, levels = 1 }) or nil
end
local function outMem(effects, mem) return { effects = effects, memory = mem } end

local jumpBeacon, afterJump, afterEntry, advanceWave, expelAt, resolveTargets, doRemove, unwindChain

jumpBeacon = function(S, W, mem, bid, trigC3B, resumeKind, pfx)
  local effects = pfx or {}
  local inst, fromLoc = bid and GC.GetInstance(bid) or nil, bid and W.bLoc[bid] or nil
  mem.pjr = resumeKind
  if not inst or not fromLoc or fromLoc == '' then return afterJump(S, W, mem, effects) end
  local cands = legalBeaconAdj(W, fromLoc)
  if #cands == 0 then return afterJump(S, W, mem, effects) end
  mem.jc3 = (trigC3B == true)
  if #cands == 1 then
    effects[#effects + 1] = moveTok(S.owner, bid, inst.zoneId, tokZoneOfLoc(cands[1]))
    if trigC3B and S.faces.C3B then local up = upEnt(S.owner); if up then effects[#effects + 1] = up end end
    mem.step = 'sbj'; effects[#effects + 1] = rollSpec(S.owner, 1); return outMem(effects, mem)
  end
  mem.bt = bid; mem.cd = cands; mem.step = 'sbr'; effects[#effects + 1] = rollSpec(S.owner, #cands); return outMem(effects, mem)
end

afterJump = function(S, W, mem, pfx)
  local resume = mem.pjr or ''
  mem.pjr = nil; mem.jc3 = nil; mem.bt = nil
  if resume == 'ocd' then mem.step = ''; mem.wave = 'done'; return outMem(pfx or {}, mem) end
  if resume == 'ace' then return afterEntry(S, W, mem, pfx) end
  if resume == 'uwc' then return unwindChain(S, W, mem, pfx) end
  mem.step = ''; return outMem(pfx or {}, mem)
end

afterEntry = function(S, W, mem, pfx)
  local effects = pfx or {}
  if S.faces.C1B and mem.sl and mem.sl ~= '' then
    mem.wave = 'c1b'; mem.step = 'ac1b'
    effects[#effects + 1] = Effect.PlaceInfluence({ executingPlayer = S.owner, ownerSubject = S.owner, influenceSource = 'diy.entrepreneur.clementia.c1b.origin', targetLocationId = mem.sl, causeKind = FLOW_CAUSE })
    effects[#effects + 1] = rollSpec(S.owner, 1); return outMem(effects, mem)
  end
  mem.wave = 'route'; local q = {}
  if mem.tr and mem.tr ~= '' then local occ = occAt(W, 'route:' .. mem.tr); for i = 1, #occ do q[#q + 1] = occ[i] end end
  mem.queue = q; return advanceWave(S, W, mem, effects)
end

local function finishExpel(mem, pfx)
  local oppIds, survived = pipeItems(mem.eo), false
  mem.lmc = #oppIds
  for i = 1, #oppIds do local id = oppIds[i]; if pipeHas(mem.mo, id) and not pipeHas(mem.ro, id) then survived = true; break end end
  mem.lms = survived; mem.wave = 'done'; mem.step = ''
  mem.queue = nil; mem.chain = nil; mem.cd = nil; mem.ai = nil; mem.af = nil; mem.at = nil; mem.ao = nil; mem.bt = nil
  return outMem(pfx or {}, mem)
end

local function waveRem(W, mem)
  local out, adjSet, q = {}, {}, mem.queue or {}
  if mem.wave == 'c3b' then local rids = incRoutes(W, mem.dl); for i = 1, #rids do adjSet['route:' .. rids[i]] = true end end
  for i = 1, #q do
    local id = q[i]; local info = infInfo(W, id)
    if info then
      if mem.wave == 'route' and info.nodeKey == ('route:' .. (mem.tr or '')) then out[#out + 1] = id
      elseif mem.wave == 'dest' and info.nodeKey == ('loc:' .. (mem.dl or '')) then out[#out + 1] = id
      elseif mem.wave == 'c3b' and adjSet[info.nodeKey] then out[#out + 1] = id end
    end
  end
  return out
end

advanceWave = function(S, W, mem, pfx)
  local effects = pfx or {}; mem.chain = {}
  while true do
    local rem = waveRem(W, mem); mem.queue = rem
    if #rem > 0 then
      if #rem == 1 then local picked = rem[1]; mem.queue = {}; return expelAt(S, W, mem, picked, infInfo(W, picked).nodeKey, effects) end
      mem.step = 'wpr'; effects[#effects + 1] = rollSpec(S.owner, #rem); return outMem(effects, mem)
    end
    if mem.wave == 'route' then
      mem.wave = 'dest'; local q = {}
      if mem.dl and mem.dl ~= '' then local occ = occAt(W, 'loc:' .. mem.dl); for i = 1, #occ do q[#q + 1] = occ[i] end end
      mem.queue = q
    elseif mem.wave == 'dest' and S.faces.C3B and mem.dl and mem.dl ~= '' then
      mem.wave = 'c3b'; local q, rids = {}, incRoutes(W, mem.dl)
      for i = 1, #rids do local occ = occAt(W, 'route:' .. rids[i]); for j = 1, #occ do q[#q + 1] = occ[j] end end
      mem.queue = q
    else return finishExpel(mem, effects) end
  end
end

local function eligibleTargets(S, W, mem, fromNode, isChain)
  if not isChain then
    if mem.wave == 'route' then
      if S.faces.C1B then return (mem.sl and isLocOpen(W, mem.sl)) and { 'loc:' .. mem.sl } or {} end
      return beaconSteps(W, fromNode)
    elseif mem.wave == 'dest' then
      if S.faces.C1B then
        local r = getRoute(W, mem.tr or ''); if not r then return {} end
        return r.hasRoad and (isLocOpen(W, mem.sl) and { 'loc:' .. mem.sl } or {}) or { 'route:' .. r.routeId }
      elseif S.faces.C1A then
        local out, seen, rids = {}, {}, incRoutes(W, mem.dl)
        for i = 1, #rids do
          local rid = rids[i]
          if rid ~= mem.tr then
            local r = getRoute(W, rid)
            if r then
              if r.hasRoad then
                local cov = routeLocs(r)
                for j = 1, #cov do local o = cov[j]; local t = (o ~= mem.dl and isLocOpen(W, o)) and ('loc:' .. o) or nil; if t and not seen[t] then seen[t] = true; out[#out + 1] = t end end
              else local t = 'route:' .. rid; if not seen[t] then seen[t] = true; out[#out + 1] = t end end
            end
          end
        end
        table.sort(out); return out
      end
      return beaconSteps(W, fromNode)
    elseif mem.wave == 'c3b' then
      local rid = string.match(fromNode, '^route:(.+)$'); local r = rid and getRoute(W, rid) or nil
      if not r then return {} end
      local out, cov = {}, routeLocs(r)
      for i = 1, #cov do local o = cov[i]; if o ~= mem.dl and isLocOpen(W, o) then out[#out + 1] = 'loc:' .. o end end
      table.sort(out); return out
    end
  end
  if S.faces.C1B and fromNode == ('route:' .. (mem.tr or '')) and mem.sl and isLocOpen(W, mem.sl) then return { 'loc:' .. mem.sl } end
  return beaconSteps(W, fromNode)
end

local function inChain(mem, nk)
  local ch = mem.chain or {}
  for i = 1, #ch do local _, fn, _ = split3(ch[i]); if fn == nk then return true end end
  return false
end

expelAt = function(S, W, mem, infId, fromNode, pfx)
  local effects, info = pfx or {}, infInfo(W, infId)
  if not info or info.nodeKey ~= fromNode then return unwindChain(S, W, mem, effects) end
  if isOpp(info.owner, S.owner) then mem.eo = pipeAdd(mem.eo, infId) end
  local atLoc = string.match(fromNode, '^loc:(.+)$')
  if atLoc and W.bAt[atLoc] then return doRemove(S, W, mem, infId, fromNode, effects) end
  return resolveTargets(S, W, mem, infId, fromNode, eligibleTargets(S, W, mem, fromNode, #(mem.chain or {}) > 0), effects)
end

resolveTargets = function(S, W, mem, infId, fromNode, targets, pfx)
  local effects = pfx or {}
  if not targets or #targets == 0 then return doRemove(S, W, mem, infId, fromNode, effects) end
  local emptyT = {}
  for i = 1, #targets do if #freeSlotsOf(W, targets[i]) > 0 then emptyT[#emptyT + 1] = targets[i] end end
  if #emptyT > 0 then
    if #emptyT == 1 then
      local tn, info, inst = emptyT[1], infInfo(W, infId), GC.GetInstance(infId)
      local ts = freeSlotsOf(W, tn)
      effects[#effects + 1] = moveInf(S.owner, infId, inst.zoneId, info.slotId, infZoneOf(tn), ts[1])
      if isOpp(info.owner, S.owner) then mem.mo = pipeAdd(mem.mo, infId) end
      mem.step = 'aem'; effects[#effects + 1] = rollSpec(S.owner, 1); return outMem(effects, mem)
    end
    mem.ai = infId; mem.af = fromNode; mem.cd = emptyT; mem.step = 'etr'; effects[#effects + 1] = rollSpec(S.owner, #emptyT); return outMem(effects, mem)
  end
  local fullT = {}
  for i = 1, #targets do local nk = targets[i]; if canEnter(W, nk) and #occAt(W, nk) > 0 and nk ~= fromNode and not inChain(mem, nk) then fullT[#fullT + 1] = nk end end
  if #fullT == 0 then return doRemove(S, W, mem, infId, fromNode, effects) end
  if #fullT == 1 then
    local tn = fullT[1]; local occ = occAt(W, tn)
    if #occ == 1 then mem.chain = mem.chain or {}; mem.chain[#mem.chain + 1] = infId .. '|' .. fromNode .. '|' .. tn; return expelAt(S, W, mem, occ[1], tn, effects) end
    mem.ai = infId; mem.af = fromNode; mem.at = tn; mem.cd = occ; mem.step = 'for'; effects[#effects + 1] = rollSpec(S.owner, #occ); return outMem(effects, mem)
  end
  mem.ai = infId; mem.af = fromNode; mem.cd = fullT; mem.step = 'ftr'; effects[#effects + 1] = rollSpec(S.owner, #fullT); return outMem(effects, mem)
end

doRemove = function(S, W, mem, infId, atNode, pfx)
  local effects, info = pfx or {}, infInfo(W, infId)
  mem.ai = infId; mem.at = atNode; mem.ao = (info ~= nil and isOpp(info.owner, S.owner)); mem.step = 'aer'
  effects[#effects + 1] = Effect.RemoveInfluence({ apiVersion = 1, executingPlayer = S.owner, targetInfluence = infId, causeKind = FLOW_CAUSE, reasonId = 'diy.entrepreneur.clementia.expulsion' })
  effects[#effects + 1] = rollSpec(S.owner, 1); return outMem(effects, mem)
end

unwindChain = function(S, W, mem, pfx)
  local effects, chain = pfx or {}, mem.chain or {}
  if #chain == 0 then return advanceWave(S, W, mem, effects) end
  local top, nextChain = chain[#chain], {}
  for i = 1, #chain - 1 do nextChain[#nextChain + 1] = chain[i] end
  mem.chain = nextChain
  local pInf, pFrom, tn = split3(top); local info = infInfo(W, pInf)
  if not info or info.nodeKey ~= pFrom then return unwindChain(S, W, mem, effects) end
  local fs = freeSlotsOf(W, tn)
  if #fs == 0 then return doRemove(S, W, mem, pInf, pFrom, effects) end
  local pInst = GC.GetInstance(pInf)
  effects[#effects + 1] = moveInf(S.owner, pInf, pInst.zoneId, info.slotId, infZoneOf(tn), fs[1])
  if isOpp(info.owner, S.owner) then mem.mo = pipeAdd(mem.mo, pInf) end
  mem.step = 'aem'; effects[#effects + 1] = rollSpec(S.owner, 1); return outMem(effects, mem)
end

return function(ctx)
  local p = ctx.payload or {}
  local saved = p.continuationContext
  local isCont = (ctx.eventType == 'EffectCompleted' and type(saved) == 'table' and saved.kind == 'clementia_cont')
  local isAfterCity = (ctx.eventType == 'EffectCompleted' and p.effectTypeId == 'effect.city.move' and p.outcome == 'completed')
  if ctx.eventType ~= 'CityMoveCompleted' and not isCont and not isAfterCity then return {} end

  local S = findClementia()
  if not S then return {} end
  local mem = shallowCopy(ctx.memory)

  if isCont then
    local W = newWorld()
    local dice = p.normalizedResult and p.normalizedResult.diceResult or 1
    local step = mem.step or ''

    if step == 'sbr' then
      local cands, bid = mem.cd or {}, mem.bt
      local inst, effects = bid and GC.GetInstance(bid) or nil, {}
      if inst and #cands > 0 then
        local tz = tokZoneOfLoc(cands[clampRoll(dice, #cands)])
        if tz then
          effects[#effects + 1] = moveTok(S.owner, bid, inst.zoneId, tz)
          if mem.jc3 and S.faces.C3B then local up = upEnt(S.owner); if up then effects[#effects + 1] = up end end
        end
      end
      mem.step = 'sbj'; effects[#effects + 1] = rollSpec(S.owner, 1); return outMem(effects, mem)
    end
    if step == 'sbj' then return afterJump(S, W, mem, {}) end
    if step == 'ac1b' then
      mem.wave = 'route'; local q = {}
      if mem.tr and mem.tr ~= '' then local occ = occAt(W, 'route:' .. mem.tr); for i = 1, #occ do q[#q + 1] = occ[i] end end
      mem.queue = q; return advanceWave(S, W, mem, {})
    end
    if step == 'wpr' then
      local rem = waveRem(W, mem)
      if #rem == 0 then mem.queue = {}; return advanceWave(S, W, mem, {}) end
      local pickIdx = clampRoll(dice, #rem); local picked, nextRem = rem[pickIdx], {}
      for i = 1, #rem do if i ~= pickIdx then nextRem[#nextRem + 1] = rem[i] end end
      mem.queue = nextRem; return expelAt(S, W, mem, picked, infInfo(W, picked).nodeKey, {})
    end
    if step == 'etr' then
      local cands, infId, fromNode = mem.cd or {}, mem.ai, mem.af
      local info = infInfo(W, infId)
      if not info or #cands == 0 then return unwindChain(S, W, mem, {}) end
      local tn = cands[clampRoll(dice, #cands)]; local ts = freeSlotsOf(W, tn)
      if #ts == 0 then return resolveTargets(S, W, mem, infId, fromNode, { tn }, {}) end
      local inst = GC.GetInstance(infId)
      local effects = { moveInf(S.owner, infId, inst.zoneId, info.slotId, infZoneOf(tn), ts[1]) }
      if isOpp(info.owner, S.owner) then mem.mo = pipeAdd(mem.mo, infId) end
      mem.step = 'aem'; effects[#effects + 1] = rollSpec(S.owner, 1); return outMem(effects, mem)
    end
    if step == 'ftr' then
      local cands, infId, fromNode = mem.cd or {}, mem.ai, mem.af
      if #cands == 0 then return doRemove(S, W, mem, infId, fromNode, {}) end
      local tn = cands[clampRoll(dice, #cands)]; local occ = occAt(W, tn)
      if #occ == 0 then return resolveTargets(S, W, mem, infId, fromNode, { tn }, {}) end
      if #occ == 1 then mem.chain = mem.chain or {}; mem.chain[#mem.chain + 1] = infId .. '|' .. fromNode .. '|' .. tn; return expelAt(S, W, mem, occ[1], tn, {}) end
      mem.at = tn; mem.cd = occ; mem.step = 'for'; return outMem({ rollSpec(S.owner, #occ) }, mem)
    end
    if step == 'for' then
      local cands, infId, fromNode, tn = mem.cd or {}, mem.ai, mem.af, mem.at
      if #cands == 0 then return resolveTargets(S, W, mem, infId, fromNode, { tn }, {}) end
      local occId = cands[clampRoll(dice, #cands)]
      mem.chain = mem.chain or {}; mem.chain[#mem.chain + 1] = infId .. '|' .. fromNode .. '|' .. tn
      return expelAt(S, W, mem, occId, tn, {})
    end
    if step == 'aem' then return unwindChain(S, W, mem, {}) end
    if step == 'aer' then
      local infId, atNode = mem.ai, mem.at or ''
      if infInfo(W, infId) == nil then
        local effects = {}
        if mem.ao then
          mem.ro = pipeAdd(mem.ro, infId)
          if S.faces.C7A then effects[#effects + 1] = Effect.GainScore({ recipient = { playerId = S.owner }, amount = 1 }) end
        end
        local atLoc = string.match(atNode, '^loc:(.+)$'); local bid = atLoc and W.bAt[atLoc] or nil
        if bid then return jumpBeacon(S, W, mem, bid, true, 'uwc', effects) end
        return unwindChain(S, W, mem, effects)
      else
        local chain = mem.chain or {}
        if #chain > 0 then
          local top, nextChain = chain[#chain], {}
          for i = 1, #chain - 1 do nextChain[#nextChain + 1] = chain[i] end
          mem.chain = nextChain
          local pInf, pFrom, _ = split3(top)
          if infInfo(W, pInf) then return doRemove(S, W, mem, pInf, pFrom, {}) end
        end
        return advanceWave(S, W, mem, {})
      end
    end
    return {}
  end

  local abilityId = p.abilityId or ''

  if abilityId == 'diy.entrepreneur.clementia.C00.city_move' and ctx.eventType == 'CityMoveCompleted' then
    local W, mover = newWorld(), normP(p.playerId)
    local destLoc, sourceLoc, routeId = p.targetLocationId or '', p.sourceLocationId or '', p.routeId or ''
    if mover ~= S.owner then
      mem.cm = false; mem.hms = mem.cms or 0
      local bid = (destLoc ~= '') and W.bAt[destLoc] or nil
      return bid and jumpBeacon(S, W, mem, bid, false, 'ocd', {}) or outMem({}, mem)
    end
    mem.cm = true; mem.cms = (mem.cms or 0) + 1
    mem.sl = sourceLoc; mem.dl = destLoc; mem.tr = routeId
    mem.eo = '|'; mem.mo = '|'; mem.ro = '|'; mem.lmc = 0; mem.lms = false; mem.queue = {}; mem.chain = {}
    local bid = (destLoc ~= '') and W.bAt[destLoc] or nil
    return bid and jumpBeacon(S, W, mem, bid, true, 'ace', {}) or afterEntry(S, W, mem, {})
  end

  if isAfterCity then
    local ok = false
    if mem.cm then
      local seq = mem.cms or 0
      if (mem.hms or 0) < seq then mem.hms = seq; mem.hme = p.effectId or ''; ok = true
      elseif (p.effectId or '') ~= '' and p.effectId == mem.hme then ok = true end
    end
    if not ok then return {} end
    if abilityId == 'diy.entrepreneur.clementia.C3A.after_move' then
      local W, cityLoc = newWorld(), PlayerData.GetCityLocation(S.owner)
      if not cityLoc or cityLoc == '' or #W.onMap == 0 then return outMem({}, mem) end
      local bFree, bCnt = {}, 0
      for i = 1, #W.onMap do
        local lid = W.bLoc[W.onMap[i]]
        if lid and not bFree[lid] then local fs = freeSlotsOf(W, 'loc:' .. lid); if #fs > 0 then bFree[lid] = fs; bCnt = bCnt + 1 end end
      end
      if bCnt == 0 then return outMem({}, mem) end
      local res = GM.GetShortestDistances({ targets = { cityLoc }, graphMode = 'location' })
      local dist = res and res.distances
      if not dist then return outMem({}, mem) end
      local bestDist, bestLocs = nil, {}
      for lid, _ in pairs(bFree) do
        local d = dist[lid]
        if d ~= nil then
          if bestDist == nil or d < bestDist then bestDist = d; bestLocs = { lid }
          elseif d == bestDist then bestLocs[#bestLocs + 1] = lid end
        end
      end
      if #bestLocs == 0 then return outMem({}, mem) end
      table.sort(bestLocs)
      local spec = { executingPlayer = S.owner, ownerSubject = S.owner, influenceSource = 'clementia.c3a', causeKind = FLOW_CAUSE }
      if #bestLocs == 1 then spec.targetLocationId = bestLocs[1]
      else
        local scope = {}
        for i = 1, #bestLocs do local slots = bFree[bestLocs[i]]; for j = 1, #slots do scope[#scope + 1] = slots[j] end end
        spec.candidateScope = scope
      end
      return outMem({ Effect.PlaceInfluence(spec) }, mem)
    end
    if abilityId == 'diy.entrepreneur.clementia.C5A.after_move' then
      local n = mem.lmc or 0
      return n <= 0 and outMem({}, mem) or outMem({ Effect.GainResource({ recipient = { playerId = S.owner }, resourceType = 'gold_voucher', amount = (n > 3 and 3 or n) * 3 }) }, mem)
    end
    if abilityId == 'diy.entrepreneur.clementia.C7B.after_move' then
      if not mem.lms then return outMem({}, mem) end
      local targetLoc = (p.normalizedResult and p.normalizedResult.targetLocationId) or mem.dl or ''
      local pt = (targetLoc ~= '') and GM.GetResourcePoint(targetLoc) or nil
      if not pt or not pt.resourceType or pt.resourceType == '' or (pt.amount or 0) <= 0 then return outMem({}, mem) end
      return outMem({ Effect.GainResource({ recipient = { playerId = S.owner }, resourceType = pt.resourceType, amount = pt.amount }) }, mem)
    end
  end
  return {}
end
