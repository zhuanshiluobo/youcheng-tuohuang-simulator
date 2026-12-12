local P = 'diy.entrepreneur:magallan.'
local TENGLONG_DEF = 'diy.entrepreneur.magallan.tenglong_marker'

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
  for i = 1, #infs do byId[infs[i].influenceId] = true end
  local drones = {}
  local items = Global.Content.FindInstances({ definitionId = TENGLONG_DEF })
  for i = 1, #items do
    local item = items[i]
    if byId[item.id] then
      drones[#drones + 1] = { id = item.id, zoneId = item.zoneId }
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

local function cooperatingEnterprises(who)
  local ents = {}
  for _, display in ipairs(Global.Content.FindZones({ templateId = 'core.zone.enterprise_display' })) do
    for _, ent in ipairs(Global.Content.FindInstances({ zoneId = display.id, contentType = 'enterprise' })) do
      local hasMarker = false
      for _, track in ipairs(Global.Content.FindZones({ parentId = ent.id, templateId = 'core.zone.board_marker_track' })) do
        for _, m in ipairs(Global.Content.FindInstances({ zoneId = track.id, typeId = 'core.player_marker' })) do
          if m.ownerSubject == who then hasMarker = true; break end
        end
        if hasMarker then break end
      end
      if hasMarker then ents[#ents + 1] = ent.id end
    end
  end
  table.sort(ents)
  return ents
end

local function v7bRepeatCondition(who, entId)
  local supplyZone = playerZone('core.zone.player_supply', who)
  local retiredZone = singleZone({ templateId = 'core.zone.box_retired' })
  local supplyTenglong = tenglongInZone(supplyZone, who)
  if not supplyZone or not retiredZone or #supplyTenglong < 3 then return {} end
  local pr = tref('V7B.repeat.condition', { enterprise = Text.Item(entId) })
  return {
    Effect.WithContext(
      Effect.WithPresentation(
        Effect.Condition({
          decisionPlayer = who,
          allowDecline = true,
          leftEffects = { directMove(who, { supplyTenglong[1], supplyTenglong[2], supplyTenglong[3] }, supplyZone, retiredZone, 3) },
          rightEffects = { Effect.UpgradeEnterprise({ apiVersion = 1, player = who, enterpriseItemId = entId, levels = 1 }) }
        }),
        { started = pr, interaction = { prompt = pr } }
      ),
      { stage = 'v7b_repeat_check', secondEnt = entId }
    )
  }
end

local function v7bStartSecondEnterprise(who, firstEnt)
  local supplyZone = playerZone('core.zone.player_supply', who)
  local supplyTenglong = tenglongInZone(supplyZone, who)
  if #supplyTenglong < 3 then return {} end
  local others = {}
  for _, entId in ipairs(cooperatingEnterprises(who)) do
    if entId ~= firstEnt then others[#others + 1] = entId end
  end
  if #others == 0 then return {} end
  if #others == 1 then return v7bRepeatCondition(who, others[1]) end
  local opts = {}
  for _, entId in ipairs(others) do
    opts[#opts + 1] = { candidateId = entId, label = tref('V7B.ent_option', { enterprise = Text.Item(entId) }) }
  end
  return {
    Effect.WithContext(
      Effect.WithPresentation(
        Effect.Choice({ player = who, options = others, minSelections = 1, maxSelections = 1, promptKey = P .. 'V7B.second_ent.prompt' }),
        { interaction = { prompt = tref('V7B.second_ent.prompt'), options = opts } }
      ),
      { stage = 'v7b_second_picked' }
    )
  }
end

local function v7bChooseFirstEnterprise(who, removedCount)
  local ents = cooperatingEnterprises(who)
  if #ents == 0 then return {} end
  local opts = {}
  for _, entId in ipairs(ents) do
    opts[#opts + 1] = { candidateId = entId, label = tref('V7B.ent_option', { enterprise = Text.Item(entId) }) }
  end
  return {
    Effect.WithContext(
      Effect.WithPresentation(
        Effect.Choice({ player = who, options = ents, minSelections = 1, maxSelections = 1, promptKey = P .. 'V7B.first_ent.prompt' }),
        { interaction = { prompt = tref('V7B.first_ent.prompt'), options = opts } }
      ),
      { stage = 'v7b_first_picked', removedCount = removedCount }
    )
  }
end

return function(ctx)
  local p = ctx.payload or {}
  local abilityId = p.abilityId or p.actionId or ''

  if ctx.eventType == 'EffectCompleted' and type(p.continuationContext) == 'table' and type(p.continuationContext.stage) == 'string' then
    local saved = p.continuationContext
    local st = saved.stage

    if st == 'v7b_remove_step' then
      local queue = saved.queue or {}
      local nextIdx = (saved.idx or 1) + 1
      local removedSoFar = saved.removedCount or 0
      local prevId = queue[saved.idx or 1]
      if prevId and #Global.Map.FindInfluences({ influenceId = prevId }) == 0 then
        removedSoFar = removedSoFar + 1
      end
      while nextIdx <= #queue do
        local candId = queue[nextIdx]
        if #Global.Map.FindInfluences({ influenceId = candId }) > 0 then
          return {
            Effect.RemoveInfluence({
              executingPlayer = ctx.playerId,
              targetInfluence = candId,
              reasonId = 'magallan.v7b.remove_all',
              causeKind = 'other_intrinsic_flow'
            }),
            Effect.WithContext(
              Effect.RollDice({ apiVersion = 1, player = ctx.playerId, count = 1, sides = 1 }),
              { stage = 'v7b_remove_step', queue = queue, idx = nextIdx, removedCount = removedSoFar }
            )
          }
        end
        nextIdx = nextIdx + 1
      end
      return v7bChooseFirstEnterprise(ctx.playerId, removedSoFar)
    end

    if st == 'v7b_first_picked' then
      local firstEnt = pickVal(p.normalizedResult)
      if not firstEnt then return {} end
      local count = saved.removedCount or 0
      if count <= 0 then return v7bStartSecondEnterprise(ctx.playerId, firstEnt) end
      local effects = {}
      for i = 1, count do
        local up = Effect.UpgradeEnterprise({ apiVersion = 1, player = ctx.playerId, enterpriseItemId = firstEnt, levels = 1 })
        if i == count then
          up = Effect.WithContext(up, { stage = 'v7b_after_first_upgrades', firstEnt = firstEnt })
        end
        effects[#effects + 1] = up
      end
      return effects
    end

    if st == 'v7b_after_first_upgrades' then
      return v7bStartSecondEnterprise(ctx.playerId, saved.firstEnt or '')
    end

    if st == 'v7b_second_picked' then
      local secondEnt = pickVal(p.normalizedResult)
      if not secondEnt then return {} end
      return v7bRepeatCondition(ctx.playerId, secondEnt)
    end

    if st == 'v7b_repeat_check' then
      if p.outcome ~= 'completed' then return {} end
      return v7bRepeatCondition(ctx.playerId, saved.secondEnt or '')
    end
    return {}
  end

  if abilityId == 'diy.entrepreneur.magallan.V7A.final' and ctx.eventType == 'FinalScoringStarted' then
    local dronePts = #onBoardDrones(ctx.playerId)
    local retiredZone = singleZone({ templateId = 'core.zone.box_retired' })
    local retiredCount = #tenglongInZone(retiredZone, ctx.playerId)
    local boxPts = (retiredCount - (retiredCount % 3)) / 3
    if boxPts > 2 then boxPts = 2 end
    local total = dronePts + boxPts
    if total <= 0 then return {} end
    return { Effect.GainScore({ recipient = ctx.playerId, amount = total }) }
  end

  if abilityId == 'diy.entrepreneur.magallan.V7A.quick' then
    return { placeDroneSpec(ctx.playerId), moveOwnInfluenceSpec(ctx.playerId) }
  end

  if abilityId == 'diy.entrepreneur.magallan.V7B.special' then
    local drones = onBoardDrones(ctx.playerId)
    if #drones == 0 then return v7bChooseFirstEnterprise(ctx.playerId, 0) end
    local queue = {}
    for _, d in ipairs(drones) do queue[#queue + 1] = d.id end
    return {
      Effect.RemoveInfluence({
        executingPlayer = ctx.playerId,
        targetInfluence = queue[1],
        reasonId = 'magallan.v7b.remove_all',
        causeKind = 'other_intrinsic_flow'
      }),
      Effect.WithContext(
        Effect.RollDice({ apiVersion = 1, player = ctx.playerId, count = 1, sides = 1 }),
        { stage = 'v7b_remove_step', queue = queue, idx = 1, removedCount = 0 }
      )
    }
  end

  return {}
end
