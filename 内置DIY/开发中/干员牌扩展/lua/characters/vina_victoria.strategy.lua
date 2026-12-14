return function(ctx)
    local R,p,m=Shared.Rules,ctx.playerId,ctx.memory
    local payload=ctx.payload
    if ctx.eventType=='CharacterEffectActivated' then
        local source,use=payload.cardInstanceRef,payload.useId
        m[p]={source=source,use=use}
        local last=Effect.WithContext(R.place(p),{stage='vina_victoria_second_place',source=source,use=use})
        return {memory=m,effects={R.place(p),last}}
    end
    local pending=m[p]
    if not pending then return {} end
    local c=payload.continuationContext
    if c and c.stage=='vina_victoria_second_place' and pending.source==c.source and pending.use==c.use then
        pending.lastPlace=payload.effectId
        if payload.sourceItemId~=pending.source then return {effects={},memory=m} end
    end
    if pending.source~=payload.sourceItemId or payload.authorizedPlayerId~=payload.triggeringPlayerId then return {} end
    local placed=ctx.eventType=='EffectCompleted' and payload.effectTypeId=='effect.influence.place'
        and pending.lastPlace==payload.effectId
    local finished=ctx.eventType=='CharacterUseFinished' and payload.useId==pending.use
    if not placed and not finished then return {} end
    -- 发奖权限属于这张牌的正式事件来源，在同一个条件式中失分、发奖。
    m[p]=nil
    local reward=Effect.GrantReward({apiVersion=1,player=p,recipientPlayer=p,definitionId='diy.operator_cards.kings_breath',
        typeId='core.award_card',count=1,destination='core.zone.player_rewards',operationId='diy.operator_cards.kings_breath'})
    local gate=Effect.WithPresentation(
        Effect.Condition({leftEffects={Effect.LoseScore({player=p,amount=1})},rightEffects={reward},
            ruleCondition=true,declinePromptKey='diy.operator_cards:vina_victoria_reward'}),
        {interaction={prompt=Text.Ref('diy.operator_cards:vina_victoria_reward')}})
    return {memory=m,effects={gate}}
end
