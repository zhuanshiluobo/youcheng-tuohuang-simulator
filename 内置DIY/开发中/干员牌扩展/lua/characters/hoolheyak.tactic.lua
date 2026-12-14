return function(ctx)
    local R, p = Shared.Rules, ctx.playerId
    if ctx.eventType~='CharacterEffectActivated' then return {} end
    return {R.menu(p,'diy.operator_cards:hoolheyak_menu',{
        {id='remove_move',effects={R.remove(p,'any',1),R.move(p,'opponent',2)}},
        {id='pure_upgrade',effects={R.cost(R.remove(p,'self',1),{R.gain(p,'pure_originium',1),R.upgrade(p)},'condition.hoolheyak_tactic')}}
    },false)}
end
