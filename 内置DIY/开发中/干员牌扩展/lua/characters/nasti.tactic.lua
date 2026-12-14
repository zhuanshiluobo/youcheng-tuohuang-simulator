-- 科室板仅用于选择。按当前企业扩三张印刷板的奖励构造公开效果，不切换激活关系。
local departments={
    ['enterprise.department.engineering']='engineering',
    ['enterprise.department.structural']='structural',
    ['enterprise.department.defense']='defense'
}

local function inactive()
    local R=Shared.Rules
    local display=R.zone({templateId='core.zone.department_display'})
    local companies=R.zone({templateId='core.zone.enterprise_display'})
    local ids,kinds={},{}
    if not display or not companies then return ids,kinds end
    local board,active
    for _,item in ipairs(Global.Content.FindInstances({zoneId=companies,definitionId='enterprise.rhine_lab'})) do
        board=item.id
        local slot=R.zone({parentId=board,localZoneId='active_department'})
        if slot then
            local installed=Global.Content.FindInstances({zoneId=slot,typeId='core.board_card'})
            if installed[1] then active=installed[1].id end
        else
            for _,rel in ipairs(item.relations or {}) do
                if rel.relationTypeId=='enterprise.active_department' then active=rel.targetItemId end
            end
        end
    end
    for _,item in ipairs(Global.Content.FindInstances({zoneId=display,typeId='core.board_card'})) do
        if departments[item.definitionId] and item.id~=active then
            ids[#ids+1]=item.id
            kinds[item.id]=departments[item.definitionId]
        end
    end
    table.sort(ids)
    return ids,kinds,board
end

local function choose(p,ids,first)
    local key=first and 'diy.operator_cards:department_second' or 'diy.operator_cards:department_first'
    return Effect.WithContext(Effect.WithPresentation(Effect.Choice({player=p,options=ids,
        minSelections=1,maxSelections=1,interactionType='enterprise.department',promptKey=key}),
        {interaction={prompt=Text.Ref(key)}}),{stage='department',first=first})
end

local function bringOut(p,start)
    local R=Shared.Rules
    local display=R.zone({templateId='core.zone.department_display'})
    if not display then return {} end
    local boxZones={'reserve','retired','secret_retired'}
    for i=start,#boxZones do
        local zone=R.zone({localZoneId=boxZones[i]})
        local boards={}
        if zone then
            for _,item in ipairs(Global.Content.FindInstances({zoneId=zone,contentType='department'})) do
                if departments[item.definitionId] then boards[#boards+1]=item.id end
            end
        end
        if #boards>0 then
            return {Effect.WithContext(R.transfer(p,boards,zone,display,'core.board_card_transfer'),
                {stage='display',count=#boards,nextZone=i+1})}
        end
    end
    local ids=inactive()
    if #ids>=2 then return {choose(p,ids)} end
    return {}
end

local function reward(p,kind,level,board)
    local R=Shared.Rules
    if level<2 then return nil end
    if kind=='engineering' then
        if level==2 then return R.gain(p,'originium',3) end
        if level==3 then return R.gain(p,'iron',2) end
        local build={apiVersion=3,player=p,targetMode='select',sourceKind='supply',consumeMainAction=false}
        if level==4 then
            build.paymentMode='auto'
            build.allowDecline=true
            return R.cost(R.pay(p,'originium',3),{Effect.Build(build)},'core:condition.enterprise.department.engineering.level_4.reward')
        end
        build.paymentMode='free'
        build.includeStoredFacilities=false
        build.allowDecline=false
        build.maxGoldVoucherCost=23
        return R.cost(R.pay(p,'pure_originium',1),{Effect.Build(build)},'core:condition.enterprise.department.engineering.level_5.reward')
    elseif kind=='structural' then
        if level==2 then return R.gain(p,'originium_shard',3) end
        if level==3 then return R.score(p,1) end
        if level==4 then return R.cost(R.pay(p,'originium_shard',3),{R.gain(p,'pure_originium',1)},'core:condition.enterprise.department.structural.level_4.reward') end
        if board then return Effect.ChangeEnterpriseLevel({apiVersion=1,player=p,enterpriseItemId=board,
            levelDelta=-1,resolveArrivalReward=true}) end
    elseif kind=='defense' then
        if level==2 then return R.gain(p,'gold_voucher',7) end
        if level==5 then return R.cost(R.pay(p,'gold_voucher',25),{R.gain(p,'pure_originium',3)},'core:condition.enterprise.department.defense.level_5.reward') end
        if level==3 then
            return R.cost(R.pay(p,'gold_voucher',3),{R.menu(p,'core:enterprise.department.defense.level_3.choice.prompt',{
                {id='place',label=Text.Ref('core:enterprise.department.defense.level_3.choice.place'),effects={R.place(p)}},
                {id='move',label=Text.Ref('core:enterprise.department.defense.level_3.choice.move'),effects={
                    Effect.MoveInfluence({apiVersion=3,targetMode='select',executingPlayer=p,subjectFilter='self',
                        count=2,requiredCount=0,distinctPolicy='instance'})}}})},'core:condition.enterprise.department.defense.level_3.reward')
        end
        local actions={}
        for _,a in ipairs({'place','remove'}) do
            for _,b in ipairs({'place','remove'}) do
                local sequence=a..'_'..b
                local effects={}
                for _,step in ipairs({a,b}) do
                    effects[#effects+1]=step=='place' and R.place(p) or Effect.RemoveInfluence({
                        apiVersion=3,targetMode='select',executingPlayer=p,subjectFilter='any',count=1,requiredCount=0})
                end
                actions[#actions+1]={id=sequence,label=Text.Ref('core:interaction.influence.sequence.'..sequence),effects=effects}
            end
        end
        return R.cost(R.pay(p,'gold_voucher',12),{R.menu(p,'core:interaction.influence.sequence.two.prompt',actions)},'core:condition.enterprise.department.defense.level_4.reward')
    end
end

return function(ctx)
    local p,R=ctx.playerId,Shared.Rules
    local c=R.context(ctx)
    if ctx.eventType=='CharacterEffectActivated' then
        return bringOut(p,1)
    elseif c and c.stage=='display' then
        local result=ctx.payload.normalizedResult
        if not result.changed or result.movedCount~=c.count then return {} end
        return bringOut(p,c.nextZone)
    end
    if not c or c.stage~='department' then return {} end
    local ids,kinds,board=inactive()
    local selected=ctx.payload.normalizedResult
    if not kinds[selected] then return {} end
    if not c.first then
        local remaining={}
        for _,id in ipairs(ids) do if id~=selected then remaining[#remaining+1]=id end end
        if #remaining>0 then return {choose(p,remaining,selected)} end
        return {}
    end
    if not kinds[c.first] or c.first==selected then return {} end
    local lowest
    for _,id in ipairs(R.enterprises(p)) do
        local level=R.enterpriseLevel(p,id)
        if not lowest or level<lowest then lowest=level end
    end
    if not lowest then return {} end
    local effects={}
    for _,id in ipairs({c.first,selected}) do
        local effect=reward(p,kinds[id],lowest,board)
        if effect then effects[#effects+1]=effect end
    end
    return effects
end
