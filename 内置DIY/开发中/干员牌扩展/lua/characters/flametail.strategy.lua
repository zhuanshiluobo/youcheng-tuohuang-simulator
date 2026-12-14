return function(ctx)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    local id=ctx.payload.sourceItemId or ctx.payload.cardInstanceRef
    local round=GameData.GetRound()
    local player=m[p]
    if ctx.eventType=='CharacterEffectActivated' then
        if not player or player.round~=round then player={round=round,cards={}} end
        player.cards[id]=player.cards[id] or {departures={}}
        m[p]=player
        return {effects={},memory=m}
    end
    if not player or player.round~=round then return {} end
    local c=ctx.payload.continuationContext
    local record=player.cards[c and c.source or id]
    if not record then return {} end
    if ctx.eventType=='EffectCompleted' then
        if not c or c.stage~='response' or not record.departures[c.departure] then return {} end
        local choice=ctx.payload.normalizedResult
        if ctx.payload.outcome=='completed' and (choice=='place' or choice=='remove' or choice=='ten') then return {} end
        record.departures[c.departure]=nil
        return {effects={},memory=m}
    end
    local departure=ctx.payload.departureId
    if (ctx.eventType~='InfluenceRemoved' and ctx.eventType~='InfluenceReplaced') or ctx.payload.eventProtocolVersion~=2 or
        ctx.payload.ownerPlayerId~=ctx.payload.authorizedPlayerId or not departure or
        record.last==departure or record.departures[departure] then return {} end
    local count=0
    for _ in pairs(record.departures) do count=count+1 end
    if count>=3 then return {} end
    -- 选择页占一个名额，放弃就释放。分支再移除自己的影响力时仍可用余下的名额。
    record.last=departure
    record.departures[departure]=true
    return {memory=m,effects={Effect.WithContext(R.menu(p,'diy.operator_cards:flametail_menu',{
        {id='place',effects={R.place(p)}},{id='remove',effects={R.remove(p,'any',1)}},
        {id='ten',effects={R.gain(p,'gold_voucher',10)}}},true),{stage='response',source=id,departure=departure})}}
end
