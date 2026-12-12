function PreviewValuation(ctx)
    local p,pid=ctx.payload or {},ctx.playerId
    local target=(p.targetId~=nil and p.targetId~='' and p.targetId) or (p.abilityId or '')
    if target=='' then return nil end
    local function pl() return Effect.PlaceInfluence({executingPlayer=pid,influenceSource='player_supply',ownerSubject=pid}) end
    local function rm() return Effect.RemoveInfluence({apiVersion=3,targetMode='select',executingPlayer=pid,subjectFilter='any',count=1,requiredCount=0,allowDecline=false}) end
    local function mv() return Effect.MoveInfluence({apiVersion=3,targetMode='select',executingPlayer=pid,subjectFilter='self',count=1,requiredCount=0,allowDecline=false}) end
    local function gn(r,a) return Effect.GainResource({recipient=pid,resourceType=r,amount=a}) end
    local card=Global.Content.FindInstances({definitionId='entrepreneur.ability.A01',controller=pid})[1]
    local cmd=nil
    if card~=nil then
        local z=Global.Content.FindZones({parentId=card.id,localZoneId='commands'})[1]
        if z~=nil then
            local c=0
            for _,it in ipairs(Global.Content.FindInstances({zoneId=z.id,typeId='core.player_marker'})) do
                if it.ownerSubject==pid then c=c+1 end
            end
            cmd=c
        end
    end
    local function tn(f)
        if f=='A09' then return {id='A09',effects={pl(),gn('gold_voucher',5)}}
        elseif f=='A08' then return {id='A08',mode='sequence',branches={{id='places',effects={pl(),pl()}},{id='cleanup_due',summary={delta={delayedRemoveOwnInfluence=1}}}}}
        elseif f=='A06' then return {id='A06',mode='sequence',branches={{id='map_choice',mode='best_of',branches={{id='place',effects={pl()}},{id='remove',effects={rm()}}}},{id='res_choice',mode='best_of',branches={{id='originium',effects={gn('originium',1)}},{id='originium_shard',effects={gn('originium_shard',1)}},{id='iron',effects={gn('iron',1)}}}}}}
        elseif f=='A07' then return {id='A07',optional=true,mode='sequence',branches={{id='cost',effects={Effect.PayResource({player=pid,cost={OriginiumShard=2}})}},{id='reward',effects={rm(),pl()}}}}
        elseif f=='A05' then return {id='A05',mode='sequence',branches={{id='map_choice',mode='best_of',branches={{id='move',effects={mv()}},{id='remove',effects={rm()}}}},{id='cmd_gain',summary={mechanismBonus=5.5}}}}
        end
        return nil
    end
    local face=string.match(target,'^entrepreneur%.(A0[56789])%.tactic') or string.match(target,'^entrepreneur%.face%.(A0[56789])$')
    if face~=nil then
        local t=tn(face)
        if t==nil then return nil end
        if string.match(target,'%.special$')~=nil then return {protocolVersion=1,mode='sequence',branches={t,{id='special_after',effects={gn('gold_voucher',10)}}}} end
        if cmd~=nil and cmd<2 then return {protocolVersion=1,summary={mechanismBonus=-30.0}} end
        return {protocolVersion=1,mode='sequence',branches={{id='cmd_cost',summary={isExchange=true,mechanismBonus=-4.5}},t}}
    end
    if target=='entrepreneur.A05.cleanup' then
        if cmd~=nil and cmd<1 then return {protocolVersion=1,summary={mechanismBonus=-30.0}} end
        local tb={}
        if card~=nil then
            for _,g in ipairs(card.roundChoices or {}) do
                if g.selectedCandidateId~=nil and g.selectedCandidateId~='' then
                    local bn=tn(g.activeFaceId)
                    if bn~=nil then tb[#tb+1]=bn end
                end
            end
        end
        if #tb==0 then tb={tn('A09'),tn('A06')} end
        return {protocolVersion=1,optional=true,mode='sequence',branches={{id='cmd_cost',summary={isExchange=true,mechanismBonus=-2.2}},{id='tactics',mode='best_of',branches=tb}}}
    elseif target=='entrepreneur.A01.cover' then
        return {protocolVersion=1,optional=true,summary={mechanismBonus=5.0}}
    end
    return nil
end

return function(ctx) return Shared.agnes.invoke(ctx,{["entrepreneur.candidate.A09"]={"entrepreneur.face.A09","entrepreneur.rule.A.cover_command"},["entrepreneur.candidate.A08"]={"entrepreneur.face.A08","entrepreneur.rule.A.cover_command"},["entrepreneur.candidate.A06"]={"entrepreneur.face.A06","entrepreneur.rule.A.command_price"},["entrepreneur.candidate.A07"]={"entrepreneur.face.A07","entrepreneur.rule.A.command_price"},["entrepreneur.candidate.A04"]={"entrepreneur.face.A04","entrepreneur.rule.A.physical_final"},["entrepreneur.candidate.A05"]={"entrepreneur.face.A05","entrepreneur.rule.A.physical_final"},["entrepreneur.candidate.A02"]={"entrepreneur.face.A02"},["entrepreneur.candidate.A03"]={"entrepreneur.face.A03"}}) end
