local function emptyCells(p)
    local count=0
    for _,cell in ipairs(Global.Facilities.GetCityLayers(p)) do
        if cell.topItemId=='' then count=count+1 end
    end
    return count
end

local function chooseEnterprise(p,card,times,offerMore)
    local upgrade=Shared.Rules.upgrade(p)
    if times>1 or offerMore then
        -- 企业选择流程的子节点只属于它选中的企业；下一笔接在确认升级完成的条件式上。
        local completed=Effect.Condition({ruleCondition=false,leftEffects={upgrade},rightEffects={}})
        return Effect.WithContext(completed,{stage='upgraded',source=card,remaining=times-1,offerMore=offerMore})
    end
    return upgrade
end

local function upgradeRoom(p)
    local R=Shared.Rules
    local levels=0
    for _,enterprise in ipairs(R.enterprises(p)) do
        levels=levels+5-R.enterpriseLevel(p,enterprise)
    end
    return levels
end

local function pay(p,card,remaining,offerMore)
    local R=Shared.Rules
    local carrier=Global.Content.GetInstance(card)
    if not carrier or carrier.controller~=p or carrier.zoneId~=R.zone({templateId='core.zone.character_persistent',owner=p}) then return {} end
    local zone=R.storage(card)
    local stock=R.inventory(zone,p)
    if #stock<2 or upgradeRoom(p)==0 then return {} end

    local payment=R.transfer(p,{stock[1],stock[2]},zone,nil)
    if remaining then return {R.cost(payment,{chooseEnterprise(p,card,remaining,offerMore)},'condition.fartooth_tactic')} end
    -- 次数页是首笔实付的后续；放弃或未付足时不会进入。
    return {Effect.WithContext(R.cost(payment,{},'condition.fartooth_tactic'),{stage='paid',source=card})}
end

local function choosePlan(p,card)
    local R=Shared.Rules
    local count=#R.inventory(R.storage(card),p)
    local maximum=1+(count-count%2)/2
    local levels=upgradeRoom(p)
    if maximum>levels then maximum=levels end
    if maximum>16 then maximum=16 end
    if maximum<=1 then return {chooseEnterprise(p,card,1,true)} end
    local options={}
    for times=1,maximum do
        options[times]={id=tostring(times),text=Text.Ref('diy.operator_cards:fartooth_spend',{times=times}),
            maxExecutions=1,effects={chooseEnterprise(p,card,times,times==maximum)}}
    end
    return {Effect.WithPresentation(
        Effect.AllocateEffects({apiVersion=1,player=p,totalExecutions=1,allowEndAction=false,options=options}),
        {interaction={prompt=Text.Ref('diy.operator_cards:fartooth_choose_times')}}
    )}
end

return function(ctx)
    local R,p=Shared.Rules,ctx.playerId
    local id=ctx.payload.sourceItemId or ctx.payload.cardInstanceRef
    local c=R.context(ctx)
    if ctx.eventType=='CharacterEffectActivated' then return R.initial(p,id,2) end
    if ctx.eventType=='PlayerCleanupStarted' then return pay(p,id) end
    if c and c.stage=='paid' then
        local result=ctx.payload.normalizedResult
        if type(result)=='table' and result.outcome=='condition_met' then return choosePlan(p,c.source) end
        return {}
    end
    if c and c.stage=='upgraded' then
        local result=ctx.payload.normalizedResult
        if type(result)~='table' or result.outcome~='condition_met' then return {} end
        if c.remaining>0 then return pay(p,c.source,c.remaining,c.offerMore) end
        if c.offerMore then return pay(p,c.source) end
        return {}
    end
    if ctx.eventType~='CityMoveCompleted' and ctx.eventType~='EffectCompleted' then return {} end
    if not ctx.payload.triggeringPlayerId or ctx.payload.triggeringPlayerId<1 then return {} end
    if ctx.eventType=='EffectCompleted' then
        local r=ctx.payload.normalizedResult
        -- 只认原子影响力操作的实际物品事实，选择根的 completedCount 不会重复触发。
        if type(r)~='table' or not r.changed or not r.affectedItemIds or #r.affectedItemIds==0 then return {} end
    end
    local executor='p'..ctx.payload.triggeringPlayerId
    local maximum=emptyCells(executor)
    for _,player in ipairs(GameData.GetPlayers()) do
        if emptyCells(player.playerId)>maximum then return {} end
    end
    return R.initial(p,id,1)
end
