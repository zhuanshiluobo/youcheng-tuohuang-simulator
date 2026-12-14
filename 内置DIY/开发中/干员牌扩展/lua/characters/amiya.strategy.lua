local function currentSlots(player)
    local cards={}
    for _,slot in ipairs(PlayerData.Get(player).coveredCards or {}) do
        cards[#cards+1]=slot.cardItemId
    end
    table.sort(cards)
    return cards
end

local function finish(record, round, cards)
    if record.round~=round then
        record.previous=record.round==round-1 and record.cards or {}
        record.round=round
    end
    record.cards=cards
    record.pending=nil
    record.pendingRound=nil
end

return function(ctx)
    local player,round,memory=ctx.playerId,GameData.GetRound(),ctx.memory
    -- 旧开发版在同一入口记录的是弃牌区。缺少盖牌历史时从本回合重新采集。
    if memory.coverHistoryVersion~=2 then memory={coverHistoryVersion=2} end
    if ctx.eventType=='EffectCompleted' then
        -- 正常盖牌及附加盖放的真实节点以执行玩家身份分派。保留取得阿米娅之前的历史。
        if GameData.GetPhase()~='CharacterCover' or player=='none' then return {} end
        local record=memory[player] or {}
        if record.round==round then return {} end
        record.pending=currentSlots(player)
        record.pendingRound=round
        memory[player]=record
        return {effects={},memory=memory}
    elseif ctx.eventType=='CharacterCoverCompleted' then
        for _,owner in ipairs(ctx.payload.coveredPlayerIds or {}) do
            local record=memory[owner] or {}
            if owner==player then
                -- 由阿米娅实例授权的完成事件可以直接核对控制者本人此刻的全部盖牌槽。
                finish(record,round,currentSlots(owner))
                memory[owner]=record
            elseif player=='none' and record.round~=round then
                finish(record,round,record.pendingRound==round and record.pending or {})
                memory[owner]=record
            end
        end
        return {effects={},memory=memory}
    end

    if ctx.eventType~='CharacterEffectActivated' then return {} end
    local record=memory[player]
    if not record then return {} end
    local previous=record.round==round and record.previous or record.round==round-1 and record.cards or {}
    local available={}
    for _,pool in ipairs({PlayerData.GetHand(player),PlayerData.GetDiscard(player)}) do
        for _,id in ipairs(pool) do available[id]=true end
    end
    local effects={}
    for _,id in ipairs(previous) do
        if available[id] then
            local cover=Effect.CoverCharacterCard({apiVersion=3,player=player,cardInstanceId=id,
                coverMode='additional',blockedActionRoundSequence=PlayerData.Get(player).actionRoundSequence,
                acceptedTypeId='core.character_card',reusable=false})
            effects[#effects+1]=cover
        end
    end
    return effects
end
