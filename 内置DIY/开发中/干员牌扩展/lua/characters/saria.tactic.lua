return function(ctx)
    local p,m,round=ctx.playerId,ctx.memory,GameData.GetRound()
    if ctx.eventType=='CandidateSetBuilding' then
        if ctx.payload.context.causeKind=='move_city' then return {} end
        local active=false
        for _,record in pairs(m) do if record.paid==round then active=true break end end
        if not active then return {} end
        local pool={}
        for _,id in ipairs(ctx.payload.currentIds) do pool[id]=true end
        local excluded={}
        for _,item in ipairs(Global.Map.FindInfluences({})) do
            local record=m[item.owner]
            if record and record.paid==round and pool[item.influenceId] and item.locationId~=''
                and Global.Map.GetResourcePoint(item.locationId) then
                excluded[#excluded+1]=item.influenceId
            end
        end
        if #excluded==0 then return {} end
        return {Candidate.Remove({ids=excluded,reasonCode='diy.operator_cards.saria.protected'})}
    end
    if ctx.eventType=='CharacterCoverCompleted' then
        local record=m[p] or {}
        if record.offered==round then return {} end
        record.offered=round
        m[p]=record
        local cost=Effect.WithContext(Shared.Rules.pay(p,'pure_originium',1),{stage='protect',round=round})
        return {memory=m,effects={Shared.Rules.cost(cost,{},'condition.saria_tactic')}}
    elseif ctx.eventType=='EffectCompleted' then
        local c=Shared.Rules.context(ctx)
        local r=ctx.payload.normalizedResult
        if c and c.stage=='protect' and c.round==round and type(r)=='table' and r.amount==1 then
            m[p].paid=round
            return {memory=m,effects={}}
        end
    end
    return {}
end
