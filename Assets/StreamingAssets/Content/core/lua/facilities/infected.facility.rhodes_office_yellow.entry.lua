return function(ctx)
    local count = 0
    local player = string.match(ctx.playerId, '^p(%d+)$')
    for _, display in ipairs(Global.Content.FindZones({ templateId = 'core.zone.enterprise_display' })) do
        for _, item in ipairs(Global.Content.FindInstances({ zoneId = display.id, contentType = 'enterprise' })) do
            if player ~= nil then
                local tracks = Global.Content.FindZones({ parentId = item.id, localZoneId = 'cooperation_' .. player })
                if #tracks == 1 then
                    local markers = Global.Content.FindInstances({ zoneId = tracks[1].id })
                    if #markers == 1 and markers[1].slotId ~= 'level_5' then
                        count = count + 1
                    end
                end
            end
        end
    end
    local branches = { { id = 'dispatch', effects = { Flow.DispatchOperator({ apiVersion = 2, player = ctx.playerId, deckZoneId = Global.Content.FindZones({localZoneId='operator_deck'})[1].id }) } } }
    local options = { { candidateId = 'dispatch', label = Text.Ref('core:interaction.facility.rhodes_office.entry.dispatch') } }
    if count >= 1 then
        local upgradeCount = count >= 2 and 2 or 1
        table.insert(branches, { id = 'upgrade_two', effects = {
            Flow.UpgradeDistinctEnterprises({ apiVersion = 1, player = ctx.playerId, count = upgradeCount, levels = 1 })
        } })
        table.insert(options, { candidateId = 'upgrade_two', label = Text.Ref('core:interaction.facility.rhodes_office.entry.upgrade_two') })
    end
    return { Effect.WithPresentation(Effect.Choice({ player = ctx.playerId,
        interactionType = 'effect.choice.execute', promptKey = 'facility.rhodes_office.entry', branches = branches }), {
        interaction = { prompt = Text.Ref('core:interaction.facility.rhodes_office.entry.prompt'), options = options }
    }) }
end
