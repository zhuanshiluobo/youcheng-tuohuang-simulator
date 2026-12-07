-- QY-013 / 1.4.0。通过独立文案键引用固定动作名，避免在 Lua 中硬编码中文。
local tactics={
    ['entrepreneur.A09.tactic.quick']='core:entrepreneur.A.quick.condition.A09',
    ['entrepreneur.A08.tactic.quick']='core:entrepreneur.A.quick.condition.A08',
    ['entrepreneur.A06.tactic.quick']='core:entrepreneur.A.quick.condition.A06',
    ['entrepreneur.A07.tactic.quick']='core:entrepreneur.A.quick.condition.A07',
    ['entrepreneur.A05.tactic.quick']='core:entrepreneur.A.quick.condition.A05'
}
return function(ctx) return Shared.agnes.quickEntryCondition(ctx,tactics[ctx.payload.actionId]) end
