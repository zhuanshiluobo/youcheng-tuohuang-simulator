local ABILITY_DEF = 'diy.entrepreneur.clementia.ability.C00'

local function findClementia()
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
  return { card = card, owner = owner, faces = faces }
end

return function(ctx)
  if ctx.eventType ~= 'CandidateSetBuilding' then return {} end
  local p = ctx.payload or {}
  local cctx = p.context or {}
  if cctx.causeKind ~= 'move_city' then return {} end
  local current = p.currentIds or {}
  if #current == 0 then return {} end
  local S = findClementia()
  if not S then return {} end
  local kind = p.candidateKind or ''

  -- C00: 克莱门莎的城市移动在默认移除/调遣阶段不移除沿途与目的地影响力，统一由 CityMoveCompleted 依次驱离。
  if (kind == 'influence.remove.target' or kind == 'influence.move.source')
    and ctx.playerId == S.owner
    and cctx.causeKind == 'move_city' then
    return { Candidate.Remove({ ids = current, reasonCode = 'clementia.c00.expulsion_override' }) }
  end

  -- C1B: 在出发点放置影响力改为在驱离前执行；抑制城市移动末尾的默认出发点放置。
  if kind == 'influence.place.slot'
    and ctx.playerId == S.owner
    and cctx.causeKind == 'move_city'
    and S.faces.C1B then
    return { Candidate.Remove({ ids = current, reasonCode = 'clementia.c1b.pre_expulsion_origin' }) }
  end

  return {}
end
