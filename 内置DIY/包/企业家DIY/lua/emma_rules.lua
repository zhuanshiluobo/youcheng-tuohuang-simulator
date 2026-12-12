local P = 'diy.entrepreneur:emma.'
local ABILITY_DEF = 'diy.entrepreneur.emma.ability.E00'
local TOKEN_DEF = 'diy.entrepreneur.emma.award.cooperation_token'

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

local function playerNumStr(who)
  if type(who) == 'string' then
    local m = string.match(who, '^p(%d+)$')
    if m then return m end
  end
  return tostring(who or '')
end

local function findEmma()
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
  local faces = {}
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

  local entDisplay = singleZone({ templateId = 'core.zone.enterprise_display' })
  local exclusiveId = nil
  local nonExclusiveEnterprises = {}
  if entDisplay then
    local rawBoards = {}
    for _, b in ipairs(Global.Content.FindInstances({ zoneId = entDisplay })) do
      if b.contentType == 'enterprise' then
        rawBoards[#rawBoards + 1] = b
      end
    end
    table.sort(rawBoards, function(a, b) return a.id < b.id end)
    for _, b in ipairs(rawBoards) do
      if b.ownerSubject == owner and not exclusiveId then
        exclusiveId = b.id
      end
    end
    for _, b in ipairs(rawBoards) do
      if b.id ~= exclusiveId then
        nonExclusiveEnterprises[#nonExclusiveEnterprises + 1] = b.id
      end
    end
  end

  return {
    card = card,
    owner = owner,
    faces = faces,
    exclusiveId = exclusiveId,
    nonExclusiveEnterprises = nonExclusiveEnterprises
  }
end

local function getCoopLevel(who, enterpriseItemId)
  if not who or not enterpriseItemId then return -1 end
  local trackZone = singleZone({
    parentId = enterpriseItemId,
    localZoneId = 'cooperation_' .. playerNumStr(who)
  })
  if not trackZone then return -1 end
  for _, m in ipairs(Global.Content.FindInstances({ zoneId = trackZone, typeId = 'core.player_marker' })) do
    if m.ownerSubject == who and type(m.slotId) == 'string' then
      local lv = tonumber(string.match(m.slotId, '^level_(%d+)$'))
      if lv ~= nil then return lv end
    end
  end
  return -1
end

local function playerHasCoopToken(who)
  local rewardZone = playerZone('core.zone.player_rewards', who)
  if not rewardZone then return false end
  local items = Global.Content.FindInstances({ zoneId = rewardZone, definitionId = TOKEN_DEF })
  return #items > 0
end

return function(ctx)
  local p = ctx.payload or {}
  if ctx.eventType == 'CandidateSetBuilding' and p.candidateKind ~= 'enterprise.special' then
    return {}
  end
  local S = findEmma()
  if not S then return {} end

  -- E7A Passive: Cross-license enterprise special candidates when triggering [Enterprise Special]
  if ctx.eventType == 'CandidateSetBuilding' then
    if p.candidateKind ~= 'enterprise.special' or not S.faces.E7A then return {} end
    local cctx = p.context or {}
    local execNum = p.executingPlayerId
    local unlockedNum = cctx.targetPlayerId
    if type(execNum) ~= 'number' or type(unlockedNum) ~= 'number' then return {} end
    -- Only expand standard [Enterprise Special] triggers where unlockedByPlayer == executingPlayer
    if execNum ~= unlockedNum then return {} end

    local actor = 'p' .. tostring(execNum)
    local currentSet = {}
    for _, cid in ipairs(p.currentIds or {}) do currentSet[cid] = true end
    local specials = cctx.specials or {}
    local toAdd = {}

    if actor == S.owner then
      -- Emma may also choose specials unlocked by any other player holding >= 1 cooperation token
      local tokenHolders = {}
      for _, pl in ipairs(GameData.GetPlayers() or {}) do
        if pl.playerId ~= S.owner and playerHasCoopToken(pl.playerId) then
          tokenHolders[#tokenHolders + 1] = pl.playerId
        end
      end
      if #tokenHolders == 0 then return {} end
      for _, sp in ipairs(specials) do
        local cid = sp.candidateId
        local entId = sp.enterpriseItemId
        local reqLv = sp.level or 1
        if cid and entId and not currentSet[cid] then
          for _, opp in ipairs(tokenHolders) do
            if getCoopLevel(opp, entId) >= reqLv then
              currentSet[cid] = true
              toAdd[#toAdd + 1] = cid
              break
            end
          end
        end
      end
    elseif S.exclusiveId and playerHasCoopToken(actor) then
      -- A cooperation-token holder may also choose specials of the exclusive enterprise unlocked by Emma
      local emmaLv = getCoopLevel(S.owner, S.exclusiveId)
      if emmaLv <= 0 then return {} end
      for _, sp in ipairs(specials) do
        local cid = sp.candidateId
        local reqLv = sp.level or 1
        if cid and sp.enterpriseItemId == S.exclusiveId and not currentSet[cid] and emmaLv >= reqLv then
          currentSet[cid] = true
          toAdd[#toAdd + 1] = cid
        end
      end
    end

    if #toAdd > 0 then
      table.sort(toAdd)
      return { Candidate.Add({ ids = toAdd, reasonCode = 'emma.e7a.cross_license' }) }
    end
    return {}
  end

  -- E3A / E3B Cleanup: Non-stacking once-per-cleanup offer for Emma and each cooperation-token holder
  if ctx.eventType == 'PlayerCleanupStarted' then
    if not S.faces.E3A and not S.faces.E3B then return {} end
    local who = (type(ctx.playerId) == 'string' and ctx.playerId ~= 'none' and ctx.playerId)
      or (type(p.playerId) == 'number' and p.playerId >= 1 and ('p' .. tostring(p.playerId)))
      or nil
    if not who then return {} end
    if who ~= S.owner and not playerHasCoopToken(who) then return {} end

    if S.faces.E3A then
      if #S.nonExclusiveEnterprises == 0 then return {} end
      local pr = tref('E3A.cleanup.condition')
      return {
        Effect.WithPresentation(
          Effect.Condition({
            decisionPlayer = who,
            allowDecline = true,
            leftEffects = {
              Effect.PayResource({ player = who, cost = { Originium = 3 } })
            },
            rightEffects = {
              Effect.UpgradeEnterprise({
                apiVersion = 1,
                player = who,
                levels = 1,
                enterpriseItemIds = S.nonExclusiveEnterprises
              })
            }
          }),
          { started = pr, interaction = { prompt = pr } }
        )
      }
    end

    if S.faces.E3B then
      local pr = tref('E3B.cleanup.condition')
      return {
        Effect.WithPresentation(
          Effect.Condition({
            decisionPlayer = who,
            allowDecline = true,
            leftEffects = {
              Effect.PayResource({ player = who, cost = { Iron = 4 } })
            },
            rightEffects = {
              Effect.GainResource({ recipient = who, resourceType = 'pure_originium', amount = 1 })
            }
          }),
          { started = pr, interaction = { prompt = pr } }
        )
      }
    end
  end

  return {}
end
