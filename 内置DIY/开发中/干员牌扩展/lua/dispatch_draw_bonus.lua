return function(ctx)
    local deck = Global.Content.FindZones({id = ctx.payload.deckZoneId})[1]
    assert(deck, "dispatch_deck_zone_unavailable")
    local excess = deck.itemCount - 8
    if excess <= 0 then
        return {drawCountDelta = 0}
    end

    -- 补齐到下一个八张分组，用整组数计算本次加成。
    local rounded = excess + (8 - excess % 8) % 8
    return {drawCountDelta = rounded / 8}
end
