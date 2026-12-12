local P = 'diy.entrepreneur:emma.'
local ABILITY_DEF = 'diy.entrepreneur.emma.ability.E00'
local TOKEN_DEF = 'diy.entrepreneur.emma.award.cooperation_token'

local function copy(v)
  if type(v) ~= 'table' then return v end
  local r = {}
  for k, x in pairs(v) do r[k] = copy(x) end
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

local function playerNumStr(who)
  if type(who) == 'string' then
    local m = string.match(who, '^p(%d+)$')
    if m then return m end
  end
  return tostring(who or '')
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

local function chooseBasicResources(actor, targetWho, amount, promptSuffix)
  local spec = {
    player = actor,
    amount = amount
  }
  if targetWho and targetWho ~= actor then
    spec.targetPlayer = targetWho
  end
  return Effect.WithPresentation(
    Effect.ChooseResources(spec),
    {
      interaction = {
        prompt = tref(promptSuffix, { total = amount }),
        quantityRows = {
          { rowId = 'Originium', label = Text.Ref('core:interaction.resource.originium') },
          { rowId = 'OriginiumShard', label = Text.Ref('core:interaction.resource.originium_shard') },
          { rowId = 'Iron', label = Text.Ref('core:interaction.resource.iron') }
        }
      }
    }
  )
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
          if ri and ri.zoneId == az then
            faces[g.activeFaceId] = true
          end
        end
      end
    end
  end

  local entDisplay = singleZone({ templateId = 'core.zone.enterprise_display' })
  local exclusiveId = nil
  local activeEnterprises, nonExclusiveEnterprises = {}, {}
  if entDisplay then
    local rawBoards = {}
    for _, b in ipairs(Global.Content.FindInstances({ zoneId = entDisplay })) do
      if b.contentType == 'enterprise' then
        rawBoards[#rawBoards + 1] = b
      end
    end
    table.sort(rawBoards, function(a, b) return a.id < b.id end)
    for _, b in ipairs(rawBoards) do
      activeEnterprises[#activeEnterprises + 1] = b.id
      if b.ownerSubject == owner and not exclusiveId then
        exclusiveId = b.id
      end
    end
    for _, id in ipairs(activeEnterprises) do
      if id ~= exclusiveId then
        nonExclusiveEnterprises[#nonExclusiveEnterprises + 1] = id
      end
    end
  end

  return {
    card = card,
    owner = owner,
    faces = faces,
    exclusiveId = exclusiveId,
    activeEnterprises = activeEnterprises,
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

local function playerMarkersInSupply(who)
  local supplyZone = playerZone('core.zone.player_supply', who)
  if not supplyZone then return nil, {} end
  local ids = {}
  for _, m in ipairs(Global.Content.FindInstances({ zoneId = supplyZone, typeId = 'core.player_marker' })) do
    if m.ownerSubject == who then
      ids[#ids + 1] = m.id
    end
  end
  table.sort(ids)
  return supplyZone, ids
end

local function playerHasCoopToken(who)
  local rewardZone = playerZone('core.zone.player_rewards', who)
  if not rewardZone then return false end
  local items = Global.Content.FindInstances({ zoneId = rewardZone, definitionId = TOKEN_DEF })
  return #items > 0
end

local function placeZeroLevelMarkerSpec(actor, targetWho, enterpriseItemId)
  if getCoopLevel(targetWho, enterpriseItemId) >= 0 then return nil end
  local trackZone = singleZone({
    parentId = enterpriseItemId,
    localZoneId = 'cooperation_' .. playerNumStr(targetWho)
  })
  local supplyZone, markers = playerMarkersInSupply(targetWho)
  if not trackZone or not supplyZone or #markers == 0 then return nil end
  return Effect.OperatePlayerMarker({
    apiVersion = 1,
    player = actor,
    operation = 'transfer',
    selector = {
      mode = 'explicit',
      itemIds = { markers[1] },
      expectedSource = { zoneId = supplyZone }
    },
    destination = { zoneId = trackZone },
    insertion = { kind = 'slot', slotId = 'level_0' },
    requiredCount = 0
  })
end

local function grantTokenChoiceSpec(actor, includeSelf, promptSuffix, opPrefix)
  local players = GameData.GetPlayers() or {}
  local branches, opts = {}, {}
  for _, pl in ipairs(players) do
    local pid = pl.playerId
    if includeSelf or pid ~= actor then
      branches[#branches + 1] = {
        id = pid,
        effects = {
          Effect.GrantReward({
            apiVersion = 1,
            player = actor,
            definitionId = TOKEN_DEF,
            typeId = 'core.award_card',
            count = 1,
            recipientPlayer = pid,
            destination = 'core.zone.player_rewards',
            operationId = opPrefix .. '_' .. pid
          })
        }
      }
      opts[#opts + 1] = {
        candidateId = pid,
        label = tref('grant.option_player', { target = Text.Player(pid) })
      }
    end
  end
  if #branches == 0 then return nil end
  if #branches == 1 then return branches[1].effects[1] end
  return choiceExec(actor, promptSuffix, nil, branches, opts)
end

local function isCoreCommandTower(inst)
  if not inst then return false end
  local defId = inst.definitionId or ''
  if defId == 'reserve_001' or defId == 'core.facility.reserve_001' or defId == 'entrepreneur.facility.additional_core_tower' then
    return true
  end
  if inst.uniqueGroupId == '核心指挥塔' then return true end
  local def = Global.Content.GetDefinition(defId)
  return def ~= nil and (def.name == '核心指挥塔' or def.uniqueGroupId == '核心指挥塔')
end

local function countCityBoardFacilities(who)
  local seen = {}
  local uniqueCount = 0
  local nonCoreRainbowUniqueCount = 0
  local layers = Global.Facilities.GetCityLayers(who) or {}
  for _, cell in ipairs(layers) do
    for _, itemId in ipairs(cell.allItemIds or {}) do
      if type(itemId) == 'string' and itemId ~= '' and not seen[itemId] then
        seen[itemId] = true
        local inst = Global.Content.GetInstance(itemId)
        if inst and inst.unique == true then
          uniqueCount = uniqueCount + 1
          if inst.color == 'rainbow' and not isCoreCommandTower(inst) then
            nonCoreRainbowUniqueCount = nonCoreRainbowUniqueCount + 1
          end
        end
      end
    end
  end
  return uniqueCount, nonCoreRainbowUniqueCount
end

return function(ctx)
  local p = ctx.payload or {}
  local abilityId = p.abilityId or p.actionId or ''
  local mem = copy(ctx.memory or {})

  -- Continuation branches
  if ctx.eventType == 'EffectCompleted' and type(p.continuationContext) == 'table' and type(p.continuationContext.stage) == 'string' then
    local saved = p.continuationContext
    local st = saved.stage

    if st == 'e00_released' then
      local reserveZone = singleZone({ templateId = 'core.zone.box_reserve' })
      if not reserveZone then return {} end
      local cands = {}
      for _, item in ipairs(Global.Content.FindInstances({ zoneId = reserveZone })) do
        if item.contentType == 'enterprise' then
          cands[#cands + 1] = item.id
        end
      end
      table.sort(cands)
      if #cands == 0 then return {} end
      local branches, opts = {}, {}
      for _, boardId in ipairs(cands) do
        branches[#branches + 1] = {
          id = boardId,
          effects = {
            Effect.WithContext(
              Effect.ActivateEnterpriseBoard({
                apiVersion = 1,
                player = ctx.playerId,
                enterpriseItemId = boardId
              }),
              { stage = 'e00_board_activated', boardId = boardId }
            )
          }
        }
        opts[#opts + 1] = {
          candidateId = boardId,
          label = tref('E00.choose_exclusive.option', { enterprise = Text.Item(boardId) })
        }
      end
      return { choiceExec(ctx.playerId, 'E00.choose_exclusive.prompt', nil, branches, opts) }
    end

    if st == 'e00_board_activated' then
      local boardId = saved.boardId
      if type(boardId) ~= 'string' or boardId == '' then return {} end
      local placeZero = placeZeroLevelMarkerSpec(ctx.playerId, ctx.playerId, boardId)
      return placeZero and { placeZero } or {}
    end

    if st == 'e5a_after_special_paid' then
      if p.outcome == 'completed' then
        mem['e5a_used_round_' .. ctx.playerId] = GameData.GetRound()
        return { effects = {}, memory = mem }
      end
      return {}
    end

    return {}
  end

  -- E00: After initial enterprises are confirmed, release rejected boards to reserve and choose 1 exclusive enterprise
  if abilityId == 'diy.entrepreneur.emma.E00.exclusive' and ctx.eventType == 'InitialEnterprisesConfirmed' then
    local S = findEmma()
    if S and S.exclusiveId then return {} end
    return {
      Effect.WithContext(
        Effect.ReleaseUnselectedEnterprises({
          apiVersion = 1,
          player = ctx.playerId
        }),
        { stage = 'e00_released' }
      )
    }
  end

  -- E1A Immediate: Exclusive enterprise [Upgrade][Enterprise Special]
  if abilityId == 'diy.entrepreneur.emma.E1A.immediate.1' then
    local S = findEmma()
    if not S or not S.exclusiveId then return {} end
    return {
      Effect.UpgradeEnterprise({
        apiVersion = 1,
        player = ctx.playerId,
        enterpriseItemId = S.exclusiveId,
        levels = 1
      }),
      Effect.ActivateEnterpriseSpecial({
        apiVersion = 1,
        player = ctx.playerId,
        unlockedByPlayer = ctx.playerId,
        enterpriseItemIds = { S.exclusiveId }
      })
    }
  end

  -- E1A Persistent: Enterprise level up rewards
  if abilityId == 'diy.entrepreneur.emma.E1A.level_up' and ctx.eventType == 'enterprise.level.changed' then
    if type(p.newLevel) ~= 'number' or type(p.oldLevel) ~= 'number' or p.newLevel <= p.oldLevel then
      return {}
    end
    local S = findEmma()
    if not S or not S.exclusiveId then return {} end
    local upgraderNum = p.triggeringPlayerId or p.playerId
    local upgrader = type(upgraderNum) == 'number' and ('p' .. tostring(upgraderNum)) or ''
    if upgrader == '' then return {} end

    if p.enterpriseItemId == S.exclusiveId and upgrader == ctx.playerId then
      return {
        Effect.GainResource({ recipient = ctx.playerId, resourceType = 'originium', amount = 1 }),
        Effect.GainResource({ recipient = ctx.playerId, resourceType = 'originium_shard', amount = 1 }),
        Effect.GainResource({ recipient = ctx.playerId, resourceType = 'iron', amount = 1 })
      }
    end

    if p.enterpriseItemId ~= S.exclusiveId and upgrader ~= ctx.playerId then
      return {
        chooseBasicResources(ctx.playerId, upgrader, 1, 'E1A.other.resources.prompt')
      }
    end

    return {}
  end

  -- E1B Immediate: Exclusive enterprise [Upgrade][Upgrade], other players place 0-level marker on exclusive enterprise
  if abilityId == 'diy.entrepreneur.emma.E1B.immediate.1' then
    local S = findEmma()
    if not S or not S.exclusiveId then return {} end
    local effects = {
      Effect.UpgradeEnterprise({
        apiVersion = 1,
        player = ctx.playerId,
        enterpriseItemId = S.exclusiveId,
        levels = 2
      })
    }
    for _, pl in ipairs(GameData.GetPlayers() or {}) do
      if pl.playerId ~= ctx.playerId then
        local placeZero = placeZeroLevelMarkerSpec(ctx.playerId, pl.playerId, S.exclusiveId)
        if placeZero then
          effects[#effects + 1] = placeZero
        end
      end
    end
    return effects
  end

  -- E3A Immediate: Gain 6 Originium, choose 1 player (including self) to gain 1 cooperation token
  if abilityId == 'diy.entrepreneur.emma.E3A.immediate.1' then
    local effects = {
      Effect.GainResource({ recipient = ctx.playerId, resourceType = 'originium', amount = 6 })
    }
    local grantSpec = grantTokenChoiceSpec(ctx.playerId, true, 'E3A.grant.prompt', 'e3a_token')
    if grantSpec then effects[#effects + 1] = grantSpec end
    return effects
  end

  -- E3B Immediate: Gain 8 Iron, choose 1 player (including self) to gain 1 cooperation token
  if abilityId == 'diy.entrepreneur.emma.E3B.immediate.1' then
    local effects = {
      Effect.GainResource({ recipient = ctx.playerId, resourceType = 'iron', amount = 8 })
    }
    local grantSpec = grantTokenChoiceSpec(ctx.playerId, true, 'E3B.grant.prompt', 'e3b_token')
    if grantSpec then effects[#effects + 1] = grantSpec end
    return effects
  end

  -- E5A Persistent: Once per round after Emma completes any special action: pay 1 PureOriginium -> 1 Main Action
  if abilityId == 'diy.entrepreneur.emma.E5A.after_special' and ctx.eventType == 'SpecialActionCompleted' then
    local actorNum = p.triggeringPlayerId or p.playerId
    if type(actorNum) ~= 'number' or ('p' .. tostring(actorNum)) ~= ctx.playerId then return {} end
    local round = GameData.GetRound()
    if mem['e5a_used_round_' .. ctx.playerId] == round then return {} end
    local pr = tref('E5A.after_special.condition')
    return {
      Effect.WithContext(
        Effect.WithPresentation(
          Effect.Condition({
            decisionPlayer = ctx.playerId,
            allowDecline = true,
            leftEffects = {
              Effect.PayResource({ player = ctx.playerId, cost = { PureOriginium = 1 } })
            },
            rightEffects = {
              Effect.GrantMainActions({ player = ctx.playerId, amount = 1, lockCharacterCard = false })
            }
          }),
          { started = pr, interaction = { prompt = pr } }
        ),
        { stage = 'e5a_after_special_paid' }
      )
    }
  end

  -- E5A Special Action Body: (4 OriginiumShard paid in entryCostRef) -> 1 Main Action + Choose 1 enterprise [Upgrade]
  if abilityId == 'diy.entrepreneur.emma.E5A.special' then
    local S = findEmma()
    local effects = {
      Effect.GrantMainActions({ player = ctx.playerId, amount = 1, lockCharacterCard = false })
    }
    if S and #S.activeEnterprises > 0 then
      effects[#effects + 1] = Effect.UpgradeEnterprise({
        apiVersion = 1,
        player = ctx.playerId,
        levels = 1,
        enterpriseItemIds = S.activeEnterprises
      })
    end
    return effects
  end

  -- E5B Persistent: Twice per round after exclusive enterprise's special effect is triggered -> Choose 3 basic resources
  if abilityId == 'diy.entrepreneur.emma.E5B.after_ent_special' and ctx.eventType == 'EnterpriseSpecialEffectCompleted' then
    local S = findEmma()
    if not S or not S.exclusiveId or p.enterpriseItemId ~= S.exclusiveId then return {} end
    local round = GameData.GetRound()
    local rKey = 'e5b_round_' .. ctx.playerId
    local cKey = 'e5b_count_' .. ctx.playerId
    local used = (mem[rKey] == round) and (mem[cKey] or 0) or 0
    if used >= 2 then return {} end
    mem[rKey] = round
    mem[cKey] = used + 1
    return {
      effects = {
        chooseBasicResources(ctx.playerId, ctx.playerId, 3, 'E5B.resources.prompt')
      },
      memory = mem
    }
  end

  -- E5B Special Action: Exclusive enterprise [Enterprise Special]
  if abilityId == 'diy.entrepreneur.emma.E5B.special' then
    local S = findEmma()
    if not S or not S.exclusiveId then return {} end
    return {
      Effect.ActivateEnterpriseSpecial({
        apiVersion = 1,
        player = ctx.playerId,
        unlockedByPlayer = ctx.playerId,
        enterpriseItemIds = { S.exclusiveId }
      })
    }
  end

  -- E7A Immediate: Choose 1 enterprise [Upgrade]; choose 1 opponent -> gain 1 cooperation token
  if abilityId == 'diy.entrepreneur.emma.E7A.immediate.1' then
    local S = findEmma()
    local effects = {}
    if S and #S.activeEnterprises > 0 then
      effects[#effects + 1] = Effect.UpgradeEnterprise({
        apiVersion = 1,
        player = ctx.playerId,
        levels = 1,
        enterpriseItemIds = S.activeEnterprises
      })
    end
    local grantSpec = grantTokenChoiceSpec(ctx.playerId, false, 'E7A.grant.prompt', 'e7a_token')
    if grantSpec then effects[#effects + 1] = grantSpec end
    return effects
  end

  -- E7A Final Scoring: 2 VP per non-exclusive enterprise at cooperation level 5
  if abilityId == 'diy.entrepreneur.emma.E7A.final' and ctx.eventType == 'FinalScoringStarted' then
    local S = findEmma()
    if not S then return {} end
    local lv5Count = 0
    for _, entId in ipairs(S.nonExclusiveEnterprises) do
      if getCoopLevel(ctx.playerId, entId) == 5 then
        lv5Count = lv5Count + 1
      end
    end
    if lv5Count <= 0 then return {} end
    return {
      Effect.GainScore({ recipient = ctx.playerId, amount = lv5Count * 2, reasonId = 'emma.e7a.final_scoring' })
    }
  end

  -- E7A Quick Action: Choose 1 opponent holding cooperation token -> Emma triggers 1 special unlocked by opp, opp triggers 1 exclusive special unlocked by Emma
  if abilityId == 'diy.entrepreneur.emma.E7A.quick' then
    local S = findEmma()
    if not S then return {} end
    local branches, opts = {}, {}
    for _, pl in ipairs(GameData.GetPlayers() or {}) do
      local opp = pl.playerId
      if opp ~= ctx.playerId and playerHasCoopToken(opp) then
        local seq = {
          Effect.ActivateEnterpriseSpecial({
            apiVersion = 1,
            player = ctx.playerId,
            unlockedByPlayer = opp
          })
        }
        if S.exclusiveId then
          seq[#seq + 1] = Effect.ActivateEnterpriseSpecial({
            apiVersion = 2,
            player = ctx.playerId,
            targetPlayer = opp,
            unlockedByPlayer = ctx.playerId,
            enterpriseItemIds = { S.exclusiveId }
          })
        end
        branches[#branches + 1] = { id = opp, effects = seq }
        opts[#opts + 1] = {
          candidateId = opp,
          label = tref('E7A.quick.option', { target = Text.Player(opp) })
        }
      end
    end
    if #branches == 0 then return {} end
    if #branches == 1 then return branches[1].effects end
    return { choiceExec(ctx.playerId, 'E7A.quick.prompt', nil, branches, opts) }
  end

  -- E7B Final Scoring: 1 VP per unique facility on Emma's city board
  if abilityId == 'diy.entrepreneur.emma.E7B.final' and ctx.eventType == 'FinalScoringStarted' then
    local uniqueCount, _ = countCityBoardFacilities(ctx.playerId)
    if uniqueCount <= 0 then return {} end
    return {
      Effect.GainScore({ recipient = ctx.playerId, amount = uniqueCount, reasonId = 'emma.e7b.final_scoring' })
    }
  end

  -- E7B Special Action: Lower exclusive enterprise level by 1 (no arrival reward) -> per non-core-tower rainbow unique facility, gain 1 Originium + 1 Shard + 1 Iron
  if abilityId == 'diy.entrepreneur.emma.E7B.special' then
    local S = findEmma()
    if not S or not S.exclusiveId then return {} end
    local curLv = getCoopLevel(ctx.playerId, S.exclusiveId)
    local _, rainbowUniqueCount = countCityBoardFacilities(ctx.playerId)
    local rewards = {}
    if rainbowUniqueCount > 0 then
      rewards[#rewards + 1] = Effect.GainResource({ recipient = ctx.playerId, resourceType = 'originium', amount = rainbowUniqueCount })
      rewards[#rewards + 1] = Effect.GainResource({ recipient = ctx.playerId, resourceType = 'originium_shard', amount = rainbowUniqueCount })
      rewards[#rewards + 1] = Effect.GainResource({ recipient = ctx.playerId, resourceType = 'iron', amount = rainbowUniqueCount })
    end
    local pr = tref('E7B.action.condition')
    return {
      Effect.WithPresentation(
        Effect.Condition({
          ruleCondition = (curLv >= 1),
          decisionPlayer = ctx.playerId,
          allowDecline = true,
          leftEffects = {
            Effect.ChangeEnterpriseLevel({
              apiVersion = 1,
              player = ctx.playerId,
              enterpriseItemId = S.exclusiveId,
              levelDelta = -1,
              resolveArrivalReward = false
            })
          },
          rightEffects = rewards
        }),
        { started = pr, interaction = { prompt = pr } }
      )
    }
  end

  return {}
end
