return function(ctx)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    if ctx.eventType=='CharacterEffectActivated' then
        if not m[p] or m[p].round~=GameData.GetRound() then m[p]={round=GameData.GetRound()} end
        return {effects={R.place(p)},memory=m}
    end
    local r=m[p]
    if (ctx.eventType~='InfluenceRemoved' and ctx.eventType~='InfluenceReplaced') or ctx.payload.eventProtocolVersion~=2 or not r or
        r.round~=GameData.GetRound() or r.last==ctx.payload.departureId then return {} end
    local other=ctx.payload.ownerPlayerId
    if not other or other<1 or other==ctx.payload.authorizedPlayerId then return {} end
    for _,player in ipairs(GameData.GetPlayers()) do
        if player.playerId=='p'..other then
            r.last=ctx.payload.departureId
            return {effects={R.cost(R.pay(p,'gold_voucher',12),{R.score(p,1),R.gain(player,'gold_voucher',3)},'condition.fartooth_strategy')},memory=m}
        end
    end
    return {}
end
