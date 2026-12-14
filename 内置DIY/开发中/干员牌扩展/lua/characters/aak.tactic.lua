return function(ctx)
    local R,p=Shared.Rules,ctx.playerId
    if ctx.eventType=='CharacterEffectActivated' then
        local cards={}
        for _,pool in ipairs({PlayerData.GetHand(p),PlayerData.GetDiscard(p)}) do
            for _,id in ipairs(pool) do cards[#cards+1]=id end
        end
        local hand=R.zone({localZoneId='hand',owner=p})
        local discard=R.zone({localZoneId='discard',owner=p})
        local box=R.box()
        if #cards==0 or not hand or not discard or not box then return {} end
        local pick=R.pick(p,cards,'diy.operator_cards:retire',1,1,{stage='retire',hand=hand,discard=discard,box=box})
        return {R.cost(pick,{R.place(p),R.place(p)},'condition.aak_tactic')}
    end
    local c=R.context(ctx)
    if c and c.stage=='retire' then
        local id=ctx.payload.normalizedResult
        local card=Global.Content.GetInstance(id)
        local from=card and card.zoneId==c.hand and c.hand or c.discard
        return {R.transfer(p,{id},from,c.box,'core.character_card_transfer')}
    end
    return {}
end
