local function tokenZone(locationId)
    local location = Global.Content.FindZones({templateId='core.zone.map_location', localZoneId=locationId})[1]
    return location and Global.Content.FindZones({parentId=location.id, templateId='core.zone.map_tokens'})[1]
end

return function(ctx)
    local move = ctx.payload
    if move.playerId ~= move.authorizedPlayerId then return {} end

    local marker = Global.Content.FindInstances({id=move.sourceItemId})[1]
    local origin = tokenZone(move.sourceLocationId)
    if not marker or not marker.influenceLockActive or not origin or marker.zoneId ~= origin.id then return {} end

    local target = tokenZone(move.targetLocationId)
    return {Effect.MoveItem({
        apiVersion=4, player=ctx.playerId, operation='transfer',
        selector={mode='explicit', itemIds={marker.id}, expectedSource={zoneId=origin.id}},
        destination={zoneId=target.id}, insertion={kind='unordered'}, requiredCount=1
    })}
end
