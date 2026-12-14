local BEACON_DEF = 'diy.entrepreneur.clementia.beacon_token'

local function computeDelta(player, regionId)
  if not regionId or regionId == '' then return 0 end
  local delta = 0

  -- 1. 你的移动城市视为的影响力数量 +1
  local cityLoc = PlayerData.GetCityLocation(player)
  if cityLoc and cityLoc ~= '' then
    local cl = Global.Map.GetLocation(cityLoc)
    if cl and cl.regionId == regionId then
      delta = delta + 1
    end
  end

  -- 2. 你在有信标的区块视为有 1 额外影响力
  local beacons = Global.Content.FindInstances({ definitionId = BEACON_DEF })
  for i = 1, #beacons do
    local inst = beacons[i]
    local tz = (inst.zoneId or '') ~= '' and Global.Content.FindZones({ id = inst.zoneId }) or {}
    local pz = (#tz == 1 and (tz[1].parentId or '') ~= '') and Global.Content.FindZones({ id = tz[1].parentId, templateId = 'core.zone.map_location' }) or {}
    local lid = #pz == 1 and pz[1].localZoneId or nil
    if lid then
      local bl = Global.Map.GetLocation(lid)
      if bl and bl.regionId == regionId then
        delta = delta + 1
        break
      end
    end
  end

  return delta
end

return function(ctx)
  local items = {}
  local p = ctx.payload or {}
  if p.purpose == 'influence_delta' and p.facts then
    local regionId = p.facts.regionId
    local delta = computeDelta(ctx.playerId, regionId)
    if delta > 0 then
      items[1] = {
        kind = 'influence_delta',
        regionId = regionId,
        playerId = p.authorizedPlayerId,
        delta = delta
      }
    end
  end
  return { queryId = p.queryId, basisDigest = p.basisDigest, items = items }
end
