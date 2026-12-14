#requires -Version 7
param([switch]$验证来源投影)
# 默认原样装载正式包。可选的来源投影检查仅在隔离副本里记录宿主提供的可见行。
$ErrorActionPreference = 'Stop'
$package = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = (Resolve-Path (Join-Path $package '../../..')).Path
$compiled = Join-Path $project 'Library/ScriptAssemblies'
$managed = Join-Path $project 'Builds/RoomSharedScale-20261122-Verify/tuohuang_Data/Managed'
foreach ($name in 'Newtonsoft.Json','netstandard','UnityEngine.CoreModule','UnityEngine','MoonSharp.Interpreter','YC.Domain','YC.Application','YC.Infrastructure.Lua') {
    $dll = Join-Path $compiled "$name.dll"
    if (!(Test-Path -LiteralPath $dll)) { $dll = Join-Path $managed "$name.dll" }
    if (Test-Path -LiteralPath $dll) { $null = [Reflection.Assembly]::LoadFrom($dll) }
}

$temporary = Join-Path ([IO.Path]::GetTempPath()) ('nomad-warfarin-' + [Guid]::NewGuid().ToString('N'))
$copy = Join-Path $temporary 'Mods/diy.operator_cards/0.1.0'
$null = New-Item -ItemType Directory -Path $copy
Get-ChildItem -LiteralPath $package | Copy-Item -Destination $copy -Recurse
# 在夹具副本中记录华法琳实际收到的 Lua 通知，保留原处理器的效果。
$handlerPath = Join-Path $copy 'lua/characters/warfarin.tactic.lua'
$handler = [IO.File]::ReadAllText($handlerPath)
$probe = @'
return function(ctx)
    local effects = original(ctx)
    local payload = ctx.payload
    if ctx.eventType ~= 'EffectCompleted' or payload.effectTypeId ~= 'effect.item.move' or
        payload.normalizedResult.movedCount ~= 2 then return effects end
    local rows = {}
    for _, origin in ipairs(payload.movedItemOrigins or {}) do
        local zone = Global.Content.FindZones({id=origin.fromZoneId})[1]
        rows[#rows+1] = {itemId=origin.itemId, fromZoneId=origin.fromZoneId, parentId=zone.parentId}
    end
    return {effects=effects, memory={probeReceipt=payload.normalizedResult.receiptId, origins=rows}}
end
'@
if ($验证来源投影) {
    [IO.File]::WriteAllText($handlerPath, "local original=(function()`n" + $handler + "`nend)()`n" + $probe)
}
$packs = [YC.Infrastructure.Lua.DiyPackDiscovery]::Scan([YC.Infrastructure.Lua.DiyDataPaths]::new($temporary))
$profile = [YC.Infrastructure.Lua.DiyVersionProfile]::Empty()
$null = $profile.BindUniqueDefaults($packs)
$core = [YC.Infrastructure.Lua.ExternalContentPack]::Load("$project/Assets/StreamingAssets/Content/core")
$repository = [YC.Infrastructure.Lua.DiyInstalledRepository]::new($core,$packs,$profile)
$rules = [YC.Domain.Rules.GameRuleConfiguration]::new()
$rules.RuleModeId = 'diy.operator_cards.rhodes_island'
$rules.MapId = 'map-three-players'
$rules.PlayerCount = 3
$plan = $null
$reason = ''
if (!$repository.GetOptions().TryPlanModeTransition($rules.RuleModeId,$rules.MapId,[string[]]@('core'),[ref]$plan,[ref]$reason)) { throw $reason }
$rules.EnabledExpansionIds = [Collections.Generic.List[string]]::new([string[]]$plan.ExpansionIds)
$rules.OfficialPreparationContract = [YC.Domain.Rules.GameRuleConfiguration]::OfficialPreparationVersion
$selection = $repository.ResolveLocal($rules)
$rules.LockedContentPacks = $selection.CreateRuleLocks()
$catalog = [YC.Infrastructure.Lua.ActiveContentCatalogBuilder]::Build($core,$rules,$selection)
$rules.ContentPackHash = $catalog.ContentPackHash
$registry = [YC.Domain.Effects.EffectRegistry]::new()
[YC.Domain.Effects.ResourceEffectExecutor]::Register($registry)
[YC.Domain.Effects.GenericLuaEffectExecutor]::Register($registry)
[YC.Domain.Cards.CharacterCoverEffectExecutor]::Register($registry)
$catalog.Register($registry)
$seats = [Collections.Generic.List[YC.Application.Sessions.PlayerSeat]]::new()
foreach ($i in 1..3) {
    $seat = [YC.Application.Sessions.PlayerSeat]::new()
    $seat.PlayerId = $i
    $seat.PlayerName = "玩家$i"
    $seat.Color = [YC.Domain.Rules.PlayerColor]($i-1)
    $seats.Add($seat)
}
$state = [YC.Application.Sessions.GameLaunchStateFactory]::CreateInitialState(
    [YC.Application.Sessions.LaunchMode]::Local,1,$seats,$rules,321,$catalog.SetupRecipe,$catalog.ContentDefinitions)
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$move = [YC.Domain.Items.ItemMovementV4]
$values = [YC.Domain.State.NormalizedValue]
$argsBuilder = [YC.Domain.Effects.ItemTransferEffectExecutor]

function Check($condition,[string]$message) { if (!$condition) { throw $message } }
function Run-Effect($spec,[switch]$ExpectFailure,[switch]$ExpectReplacement) {
    $id = $engine.CreateRoot($spec)
    if ($engine.RunUntilQuiescent().Faulted) { throw $state.EffectRuntime.LastFaultMessage }
    $node = $engine.GetNode($id)
    if ($ExpectReplacement) {
        $null = Get-Replacement
    } else {
        $expected = if ($ExpectFailure) { 'Failed' } else { 'Completed' }
        Check ("$($node.Status)" -eq $expected) "期望 $expected，实际 $($node.Status) $($node.FailureReason)"
    }
    return $node
}
function Find-Card([string]$definition) {
    $found = @($state.ItemZones.Items | Where-Object DefinitionId -eq $definition)
    Check ($found.Count -eq 1) "夹具要求一张 $definition，实际 $($found.Count)"
    return $found[0].ItemId
}
function Find-Zone([string]$template) {
    $found = @($state.ItemZones.Zones | Where-Object { $_.TemplateId -eq $template -and $_.OwnerPlayerId -eq 1 })
    Check ($found.Count -eq 1) "缺少唯一的玩家区域 $template"
    return $found[0].ZoneId
}
function Marker-Zone([string]$card) {
    $found = @($state.ItemZones.Zones | Where-Object { $_.ParentId -eq $card -and $_.LocalZoneId -eq 'markers' })
    Check ($found.Count -eq 1) "缺少唯一的角色标记区 $card"
    return $found[0].ZoneId
}
function Position([string]$id) { return ($state.ItemZones.Items | Where-Object ItemId -eq $id).ZoneId }
function Markers([string]$zone) { $state.ItemZones.Items | Where-Object { $_.TypeId -eq 'core.player_marker' -and $_.ZoneId -eq $zone } | ForEach-Object ItemId }
function Check-ObservedOrigins($movement, [hashtable]$expected) {
    if (!$验证来源投影) { return }
    $receipt = $argsBuilder::Text($movement.NormalizedResult,'receiptId')
    $records = @($state.EffectRuntime.LuaMemories | Where-Object { $argsBuilder::Text($_.Value,'probeReceipt') -eq $receipt })
    Check ($records.Count -eq 1) '华法琳没有记录本次移动的完成通知'
    $rows = $argsBuilder::Value($records[0].Value,'origins').Items
    Check ($rows.Count -eq $expected.Count) '可见来源数量错误'
    foreach ($id in $expected.Keys) {
        $matchesForItem = @($rows | Where-Object { $argsBuilder::Text($_,'itemId') -eq $id })
        Check ($matchesForItem.Count -eq 1) "找不到唯一的来源记录 $id"
        $row = $matchesForItem[0]
        Check ($argsBuilder::Text($row,'fromZoneId') -eq (Marker-Zone $expected[$id])) '移动前的区域错误'
        Check ($argsBuilder::Text($row,'parentId') -eq $expected[$id]) 'Lua 查询到的原载体错误'
    }
}
function Move-Items([string[]]$ids,[string]$from,[string]$to,[string]$profileId,[switch]$ExpectReplacement) {
    return Run-Effect ($move::TransferSpec(1,$ids,$from,$to,'unordered',$ids.Count,$profileId)) -ExpectReplacement:$ExpectReplacement
}
function Get-Replacement {
    $open = @($state.EffectRuntime.InteractionRequests | Where-Object { $_.Status -eq 'open' -and $_.PromptKey -eq 'diy.operator_cards:warfarin_replace' })
    Check ($open.Count -eq 1) "正式的华法琳代付选择应有一个，实际 $($open.Count)"
    return $open[0]
}
function Answer-Replacement($answer) {
    $request = Get-Replacement
    Check (Submit-Branch $request 1 $answer) '代付选择被拒绝'
    if ($engine.RunUntilQuiescent().Faulted) { throw $state.EffectRuntime.LastFaultMessage }
}
function Get-AmountMenu([int]$maximum) {
    $menu = Get-Replacement
    Check ($menu.InteractionTypeId -eq 'effect.choice.execute' -and $menu.AllowDecline -and ($menu.CandidateIds -join ',') -eq ((1..$maximum) -join ',')) '第一屏应直接列出每个可代付枚数并允许结束行动'
    $labels = @($menu.Presentation.Options)
    Check ($labels.Count -eq $maximum -and @($labels | Where-Object { $_.Label.Key -ne 'diy.operator_cards:warfarin_amount' }).Count -eq 0) '数量选项只能显示代付文案'
    return $menu
}
function Has-PaymentSource([int]$player) {
    return @($registry.QuerySources($state,$player,'ruleQuery','','resource_payment_substitution.v1') |
        Where-Object { $_.ItemId -eq $passenger -and $_.AbilityId -eq 'operator.passenger.payment' }).Count -eq 1
}
function Leg([string[]]$ids,[string]$from,[string]$to) {
    $parameters = $move::TransferSpec(1,$ids,$from,$to,'unordered',$ids.Count,'core.item_transfer').NormalizedArguments
    $fields = @()
    foreach ($key in 'selector','destination','insertion','requiredCount','operationProfileId') {
        $fields += $key
        $fields += $argsBuilder::Value($parameters,$key)
    }
    return $argsBuilder::Object($fields)
}

$passenger = Find-Card 'operator.passenger'
$warfarin = Find-Card 'diy.operator_cards.warfarin'
$payerZone = Marker-Zone $passenger
$donorZone = Marker-Zone $warfarin
$supply = Find-Zone 'core.zone.player_supply'
$persistent = Find-Zone 'core.zone.character_persistent'
$discard = Find-Zone 'core.zone.character_discard'
$stock = @(Markers $supply)
Check ($stock.Count -ge 5) '夹具要求至少五枚本人供应标记'
# 先装好华法琳再移入持续区，避免触发她原有的空牌退盒。
$null = Move-Items $stock[0..2] $supply $donorZone 'core.item_transfer'
$null = Move-Items @($warfarin) (Position $warfarin) $persistent 'core.item_transfer'
$null = Move-Items @($passenger) (Position $passenger) $persistent 'core.character_card_transfer'
$null = Move-Items $stock[3..4] $supply $payerZone 'core.player_marker_storage'
Check ((Has-PaymentSource 1) -and !(Has-PaymentSource 2)) '异客支付资格未按持续区和控制者生效'
$payment = Move-Items $stock[3..4] $payerZone $supply 'core.player_marker_storage' -ExpectReplacement
Check-ObservedOrigins $payment @{$stock[3]=$passenger; $stock[4]=$passenger}
Check ((Position $passenger) -eq $discard -and !(Has-PaymentSource 1)) '支付最后两枚后异客没有离场或资格仍在'
Check ((Position $stock[3]) -eq $supply -and (Position $stock[4]) -eq $supply) '原支付没有一次交回指定的两枚'
Check ($payment.ItemMovementV4.Receipt.CarrierExits.Count -eq 1 -and $payment.ItemMovementV4.Receipt.CarrierExits[0].CardItemId -eq $passenger) '宿主没有记录这张牌的耗空离场'
$summary = $payment.NormalizedResult
Check ($argsBuilder::Value($summary,'movedCount').IntegerValue -eq 2 -and $argsBuilder::Value($summary,'movedItemIds').Items.Count -eq 2) '移动摘要未反映整笔支付'
Write-Host "支付后公开摘要字段 $($summary.Properties.Name -join ', ')"
Check (@(Markers $donorZone).Count -eq 3) '未选择补回时华法琳库存变化'

$archive = [YC.Application.Sessions.HostRecoveryService]::CreateArchive($state)
$restored = [YC.Application.Sessions.HostRecoveryService]::RecoverJson(
    [YC.Application.Sessions.HostRecoveryService]::SerializeArchive($archive),$registry)
Check $restored.Succeeded "支付后的冷恢复失败 $($restored.Diagnostic)"
$state = $restored.State
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$before = [YC.Domain.State.GameStateCloneService]::DeepClone($state)
function Submit-Branch($request,[int]$player,$answer) {
    $why = ''
    return $engine.TrySubmitInteraction($request.GetStableInteractionId(),$player,$state.EffectRuntime.StateRevision,$answer,[ref]$why)
}
$request = Get-AmountMenu 2
Check (!(Submit-Branch $request 2 ($values::CreateString('2')))) '其他玩家能替本人选择'
Check (Submit-Branch $request 1 ($values::CreateBoolean($false))) '结束行动被拒绝'
Check (!$engine.RunUntilQuiescent().Faulted) '放弃结算失败'
Check ((Position $passenger) -eq $discard -and @(Markers $donorZone).Count -eq 3) '结束行动仍移回了牌或标记'
$state = [YC.Domain.State.GameStateCloneService]::DeepClone($before)
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$request = Get-AmountMenu 2
Check (!(Submit-Branch $request 2 ($values::CreateString('2')))) '其他玩家能代选回场数量'
Check (!(Submit-Branch $request 1 ($values::CreateString('3')))) '回场数量页允许超额代付'
$batchStart = $state.EffectRuntime.EffectNodes.Count
$waiting = @($state.EffectRuntime.InteractionRequests).Count
Check (Submit-Branch $request 1 ($values::CreateString('2'))) '选两枚被拒绝'
for ($step=0; $step -lt 80 -and (Position $passenger) -eq $discard; $step++) {
    Check ($engine.Advance()) '选定两枚后未执行自动回场'
}
Check ((Position $passenger) -eq $persistent -and @(Markers $payerZone).Count -eq 0 -and @(Markers $donorZone).Count -eq 3) '应先移回异客，此时华法琳仍有三枚标记'
$beforeMarkers = [YC.Application.Sessions.HostRecoveryService]::CreateArchive($state)
$restored = [YC.Application.Sessions.HostRecoveryService]::RecoverJson([YC.Application.Sessions.HostRecoveryService]::SerializeArchive($beforeMarkers),$registry)
Check $restored.Succeeded "付款牌已回场、标记待移动时冷恢复失败 $($restored.Diagnostic)"
$state = $restored.State
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
Check (!$engine.RunUntilQuiescent().Faulted) '选择两枚后结算失败'
Check (!(Submit-Branch $request 1 ($values::CreateString('2')))) '重复作答又一次被接受'
Check ((Position $passenger) -eq $persistent -and (Has-PaymentSource 1) -and !(Has-PaymentSource 2)) '回场后的实际支付来源错误'
Check (@(Markers $payerZone).Count -eq 2 -and @(Markers $donorZone).Count -eq 1) '两枚替代标记未同批到达'
$refunded = @(Markers $payerZone)
Check ($refunded[0] -in $stock[0..2] -and $refunded[1] -in $stock[0..2]) '补回的标记不属于华法琳的原库存'
$moves = @($state.EffectRuntime.EffectNodes | Select-Object -Skip $batchStart | Where-Object EffectTypeId -eq 'effect.item.move')
Check ($moves.Count -eq 2 -and $moves[0].Status -eq 'Completed' -and $moves[1].Status -eq 'Completed') '选定一次数量后应依次完成自动回场和补标记'
Check (($argsBuilder::Value($moves[0].NormalizedResult,'movedItemIds').Items.StringValue -join ',') -eq $passenger) '第一步只应移动付款的异客实例'
$moved = $argsBuilder::Value($moves[1].NormalizedResult,'movedItemIds').Items.StringValue
Check ($moved.Count -eq 2 -and $moved -contains $refunded[0] -and $moved -contains $refunded[1]) '所选的两枚标记应一次提交'
Check (@($state.EffectRuntime.InteractionRequests).Count -eq $waiting) '选择数量后又出现回场确认或初次装标记请求'
$afterReturn = [YC.Domain.State.GameStateCloneService]::DeepClone($state)
$replacement = [YC.Domain.Effects.EffectSpec]::Create('effect.item.move',$moves[1].NormalizedArguments.Clone(),1)
$null = Run-Effect $replacement -ExpectFailure
Check (@(Markers $payerZone).Count -eq 2 -and @(Markers $donorZone).Count -eq 1) '重复执行导致二次转移'
foreach ($stale in '标记','付款牌') {
    $state = [YC.Domain.State.GameStateCloneService]::DeepClone($before)
    $engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
    $quantity = Get-AmountMenu 2
    if ($stale -eq '标记') {
        $null = Move-Items @($refunded[0]) $donorZone $supply 'core.player_marker_storage'
    } else {
        $null = Move-Items @($passenger) $discard (Find-Zone 'core.zone.character_hand') 'core.character_card_transfer'
    }
    $expectedZone = Position $passenger
    $remaining = @(Markers $donorZone).Count
    Check (!(Submit-Branch $quantity 1 ($values::CreateString('2')))) "已失效的回场数量请求仍能提交 $stale"
    if ($stale -eq '标记') { $null = Run-Effect $replacement -ExpectFailure }
    Check ((Position $passenger) -eq $expectedZone -and @(Markers $payerZone).Count -eq 0 -and @(Markers $donorZone).Count -eq $remaining) "目标过期产生了部分提交 $stale"
}
$state = [YC.Domain.State.GameStateCloneService]::DeepClone($afterReturn)
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
function Pump {
    if ($engine.RunUntilQuiescent().Faulted) { throw $state.EffectRuntime.LastFaultMessage }
}
function Answer-Payment([string]$candidate,[string]$candidateId) {
    $open = @($state.EffectRuntime.InteractionRequests | Where-Object Status -eq 'open')
    $request = @($open | Where-Object { $_.CandidateIds -contains $candidateId })
    Check ($request.Count -eq 1) "缺少付款选项 $candidate，实际 $($open.CandidateIds -join ', ')"
    $why = ''
    $accepted = $engine.TrySubmitInteraction($request[0].GetStableInteractionId(),1,$state.EffectRuntime.StateRevision,$values::CreateString($candidate),[ref]$why)
    Check $accepted "付款回答失败 $why"
    Pump
}
$payId = $engine.CreateRoot([YC.Domain.Effects.ResourceEffectSpecFactory]::Pay(1,[YC.Domain.Rules.ResourceType]::Iron,2))
Pump
$pay = $engine.GetNode($payId)
$entry = @($pay.SettlementWindow.Entries | Where-Object SourceDefinitionId -eq 'operator.passenger')
Check ($entry.Count -eq 1) '移回后实付资源时没有异客抵扣入口'
$already = $false
$why = ''
$accepted = $engine.TryInvokeCharacterSettlementOption(1,$entry[0].OptionId,'',$state.EffectRuntime.StateRevision,[ref]$already,[ref]$why)
Check ($accepted -and !$already) "异客抵扣入口执行失败 $why"
Pump
Answer-Payment 'Iron=2' 'Iron'
$confirm = [YC.Domain.Effects.ResourceEffectExecutor]::PaymentConfirmationCandidateId
Answer-Payment $confirm $confirm
Check ((Position $passenger) -eq $discard -and @(Markers $payerZone).Count -eq 0) '用最后两枚抵扣后异客没有正常耗空离场'
$beforeLast = [YC.Domain.State.GameStateCloneService]::DeepClone($state)
Answer-Replacement ($values::CreateBoolean($false))
Check ($engine.GetNode($payId).Payment.IsCommitted -and (Position $passenger) -eq $discard -and @(Markers $donorZone).Count -eq 1) '放弃代付后原费用或弃牌位置错误'
if ($验证来源投影) {
    $movement = $state.EffectRuntime.EffectNodes | Where-Object { $_.ParentEffectId -eq $payId -and $_.EffectTypeId -eq 'effect.item.move' }
    Check-ObservedOrigins $movement @{$refunded[0]=$passenger; $refunded[1]=$passenger}
}
$state = $beforeLast
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$quantity = Get-AmountMenu 1
Check (Submit-Branch $quantity 1 ($values::CreateString('1'))) '异客回场代付一枚被拒绝'
Pump
$pay = $engine.GetNode($payId)
$paid = @($pay.Payment.SourceReceipts | Where-Object { $_.ItemIds.Count -eq 2 })
Check ($pay.Status -eq 'Completed' -and $pay.Payment.IsCommitted -and $paid.Count -eq 1 -and $paid[0].ItemIds -contains $refunded[0] -and $paid[0].ItemIds -contains $refunded[1]) '异客抵扣没有整笔使用补回的两枚标记'
Check ((Position $passenger) -eq $persistent -and (Has-PaymentSource 1) -and @(Markers $payerZone).Count -eq 1) '异客没有带一枚标记回到持续区并恢复支付资格'
Check (@(Markers $donorZone).Count -eq 0 -and ($state.ItemZones.Zones | Where-Object ZoneId -eq (Position $warfarin)).LocalZoneId -eq 'retired') '代付最后一枚后华法琳必须退盒'
$itemCosts = @($state.EffectRuntime.EffectNodes | Where-Object {
    $_.ParentEffectId -eq $payId -and $_.EffectTypeId -eq 'effect.item.move' -and $_.Status -eq 'Completed'
})
Check ($itemCosts.Count -eq 1) '异客的一笔物品费用应对应一个付款直属移动节点'
$moved = [YC.Domain.Effects.ItemTransferEffectExecutor]::Value($itemCosts[0].NormalizedResult,'movedItemIds').Items.StringValue
Check ($moved.Count -eq 2 -and $moved -contains $refunded[0] -and $moved -contains $refunded[1]) '付款移动没有一次提交两枚原标记'
Write-Host '通过 异客耗空后的实际代付、自动回场、放弃留在弃牌区、恢复抵扣资格及华法琳付光退盒'

# 一笔同时从异客和远牙取标记。先补一枚并自动移回异客，再按余下一枚给远牙报价。
$state = [YC.Domain.State.GameStateCloneService]::DeepClone($afterReturn)
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$far = Find-Card 'diy.operator_cards.fartooth'
$farZone = Marker-Zone $far
$available = @(Markers $supply)
$null = Move-Items @($far) (Position $far) $persistent 'core.item_transfer'
$null = Move-Items @($available[0]) $supply $farZone 'core.item_transfer'
$null = Move-Items @($available[1]) $supply $donorZone 'core.item_transfer'
$legs = [Collections.Generic.List[YC.Domain.State.NormalizedValue]]::new()
$legs.Add((Leg $refunded $payerZone $supply))
$legs.Add((Leg @($available[0]) $farZone $supply))
$arguments = $argsBuilder::Object(@('apiVersion',$values::CreateInteger(4),'operation',$values::CreateString('transfer_batch'),
    'player',$values::CreateString('1'),'transfers',$values::CreateArray($legs),'expectedOrders',$values::CreateArray($null)))
$mixedExit = Run-Effect ([YC.Domain.Effects.EffectSpec]::Create('effect.item.move',$arguments,1)) -ExpectReplacement
Check ((Position $passenger) -eq $discard -and @(Markers $farZone).Count -eq 0) '混合支付没有依次移除两张牌的标记'
$quantity = Get-AmountMenu 2
Check (Submit-Branch $quantity 1 ($values::CreateString('1'))) '混合支付首张牌的部分代付被拒绝'
Pump
Check ((Position $passenger) -eq $persistent -and @(Markers $payerZone).Count -eq 1 -and @(Markers $donorZone).Count -eq 1) '首张牌没有带选定的一枚标记回场'
Check (((Get-Replacement).CandidateIds -join ',') -eq '1') '回场后第二张付款牌的代付数量错误'
Answer-Replacement ($values::CreateString('1'))
Check ($engine.GetNode($mixedExit.EffectId).Status -eq 'Completed' -and @(Markers $farZone).Count -eq 1 -and @(Markers $donorZone).Count -eq 0) '混合支付未完成或复用了同一枚代付标记'
Write-Host '通过 同笔移除异客和远牙时，先回场补一枚，再将余下一枚补给远牙'

# 正常付款链留下一个标记，华法琳通过真实付款子节点直接提供选择。
$state = [YC.Domain.State.GameStateCloneService]::DeepClone($afterReturn)
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$available = @(Markers $supply)
$null = Move-Items @($available[0]) $supply $payerZone 'core.player_marker_storage'
$null = Move-Items $available[1..2] $supply $donorZone 'core.player_marker_storage'
$payId = $engine.CreateRoot([YC.Domain.Effects.ResourceEffectSpecFactory]::Pay(1,[YC.Domain.Rules.ResourceType]::Iron,2))
Pump
$pay = $engine.GetNode($payId)
$entry = @($pay.SettlementWindow.Entries | Where-Object SourceDefinitionId -eq 'operator.passenger')
Check ($entry.Count -eq 1) '异客缺少正式抵扣入口'
$already = $false
$why = ''
Check ($engine.TryInvokeCharacterSettlementOption(1,$entry[0].OptionId,'',$state.EffectRuntime.StateRevision,[ref]$already,[ref]$why)) "抵扣失败 $why"
Pump
Answer-Payment 'Iron=2' 'Iron'
Answer-Payment $confirm $confirm
$request = Get-Replacement
Check (($request.CandidateIds -join ',') -eq '1,2' -and $request.AllowDecline) '三枚库存代付两枚的选项错误'
Check (@(Markers $payerZone).Count -eq 1 -and @(Markers $donorZone).Count -eq 3) '选择前原标记费用或华法琳库存错误'
$saved = [YC.Application.Sessions.HostRecoveryService]::CreateArchive($state)
$restored = [YC.Application.Sessions.HostRecoveryService]::RecoverJson([YC.Application.Sessions.HostRecoveryService]::SerializeArchive($saved),$registry)
Check $restored.Succeeded "代付选择中冷恢复失败 $($restored.Diagnostic)"
# 并行转移收款牌后，原请求即使带着新的宿主版本提交也必须拒绝。
$state = [YC.Domain.State.GameStateCloneService]::DeepClone($restored.State)
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$request = Get-Replacement
$null = Move-Items @($passenger) $persistent $discard 'core.item_transfer'
Check (!(Submit-Branch $request 1 ($values::CreateString('2')))) '付款牌在等待期间离场后仍能提交旧代付'
Check (@(Markers $donorZone).Count -eq 3 -and @(Markers $payerZone).Count -eq 1 -and (Position $passenger) -eq $discard) '付款牌失效后仍有代付转移'
$state = $restored.State
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
$request = Get-Replacement
Check (!(Submit-Branch $request 2 ($values::CreateString('2')))) '另一玩家取得代付选择权'
Answer-Replacement ($values::CreateString('2'))
Check (!(Submit-Branch $request 1 ($values::CreateString('2')))) '代付选择可重复提交'
Check ($engine.GetNode($payId).Status -eq 'Completed' -and @(Markers $payerZone).Count -eq 3 -and @(Markers $donorZone).Count -eq 1) '正式代付后付款或两牌库存错误'
$refunds = @($state.EffectRuntime.EffectNodes | Where-Object { $_.ParentEffectId -eq $request.OwnerEffectId -and
    $_.EffectTypeId -eq 'effect.item.move' -and $argsBuilder::Number($_.NormalizedResult,'movedCount') -eq 2 })
Check ($refunds.Count -eq 1) '代付两枚没有通过一个实际移动提交'
Write-Host '通过 正式异客抵扣、代付选择冷恢复、一笔补两枚、越权和重复作答均被拒绝'

# 两张牌各退一枚到同一供应区，同一次通知必须能还原各自的付款牌。
$cards = @((Find-Card 'diy.operator_cards.fartooth'), (Find-Card 'diy.operator_cards.ptilopsis'))
$available = @(Markers $supply)
$stock = $available
$null = Move-Items @($stock[2]) $supply $donorZone 'core.item_transfer'
$legs = [Collections.Generic.List[YC.Domain.State.NormalizedValue]]::new()
for ($i=0; $i -lt $cards.Count; $i++) {
    $card = $cards[$i]
    $zone = Marker-Zone $card
    $null = Move-Items @($card) (Position $card) $persistent 'core.item_transfer'
    $null = Move-Items @($stock[$i]) $supply $zone 'core.item_transfer'
    $legs.Add((Leg @($stock[$i]) $zone $supply))
}
$parameters = $argsBuilder::Object(@('apiVersion',$values::CreateInteger(4),'operation',$values::CreateString('transfer_batch'),
    'player',$values::CreateString('1'),'transfers',$values::CreateArray($legs),
    'expectedOrders',$values::CreateArray([Collections.Generic.List[YC.Domain.State.NormalizedValue]]::new())))
$mixed = Run-Effect ([YC.Domain.Effects.EffectSpec]::Create('effect.item.move',$parameters,1)) -ExpectReplacement
Check (((Get-Replacement).CandidateIds -join ',') -eq '1') '混合来源把两张牌的费用合并了'
$beforeAnswers = [YC.Domain.State.GameStateCloneService]::DeepClone($state)
Answer-Replacement ($values::CreateString('1'))
Check (@(Markers (Marker-Zone $cards[0])).Count -eq 1 -and @(Markers $donorZone).Count -eq 1) '第一张付款牌代付后库存错误'
Answer-Replacement ($values::CreateString('1'))
Check ($engine.GetNode($mixed.EffectId).Status -eq 'Completed' -and @(Markers (Marker-Zone $cards[1])).Count -eq 1 -and @(Markers $donorZone).Count -eq 0) '第二张付款牌没有使用余下的一枚标记'
$state = $beforeAnswers
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
Answer-Replacement ($values::CreateBoolean($false))
Check (((Get-Replacement).CandidateIds -join ',') -eq '1') '放弃首张后丢失第二张的代付机会'
Answer-Replacement ($values::CreateString('1'))
Check-ObservedOrigins ($engine.GetNode($mixed.EffectId)) @{$stock[0]=$cards[0]; $stock[1]=$cards[1]}
Check (@(Markers (Marker-Zone $cards[0])).Count -eq 0 -and @(Markers (Marker-Zone $cards[1])).Count -eq 1) '混合来源没有补回第二张实际付款牌'
foreach ($card in $cards) {
    $zone = Marker-Zone $card
    $null = Move-Items $stock[0..1] $supply $zone 'core.item_transfer'
    $returned = Move-Items $stock[0..1] $zone $supply 'core.player_marker_storage' -ExpectReplacement
    Check (((Get-Replacement).CandidateIds -join ',') -eq '1') '实付两枚但华法琳只剩一枚，应只允许代付一枚'
    Answer-Replacement ($values::CreateBoolean($false))
    Check-ObservedOrigins ($engine.GetNode($returned.EffectId)) @{$stock[0]=$card; $stock[1]=$card}
}
$farZone = Marker-Zone $cards[0]
$null = Move-Items @($stock[0]) $supply $farZone 'core.item_transfer'
$null = Run-Effect ($move::TransferSpec(1,[string[]]$stock[0..1],$farZone,$supply,'unordered',2,'core.item_transfer')) -ExpectFailure
Check ((Position $stock[0]) -eq $farZone -and @(Markers $donorZone).Count -eq 1) '不足两枚时发生部分付款或错误代付'
$null = Move-Items @($stock[0]) $farZone $supply 'core.item_transfer' -ExpectReplacement
Answer-Replacement ($values::CreateString('1'))
Check (@(Markers $donorZone).Count -eq 0 -and (Position $warfarin) -ne $persistent -and @(Markers $farZone).Count -eq 1) '华法琳付光后的退盒或空远牙补回失败'
$retired = $state.ItemZones.Zones | Where-Object ZoneId -eq (Position $warfarin)
Check ($retired.LocalZoneId -eq 'retired') '华法琳未回到游戏盒'
Write-Host '通过 混合来源分别选择、放弃、库存上限、付款不足、远牙付光留场及华法琳耗空退盒'

# 大额支付只使用正式供应中的本人标记；其他牌的效果可以让华法琳超过初始五枚。
$available = @(Markers $supply)
Check ($available.Count -ge 17) "分段数量检查需要另有17枚本人供应标记，本局有 $($available.Count)"
$null = Move-Items $available[0..8] $supply $donorZone 'core.item_transfer'
$null = Move-Items @($warfarin) (Position $warfarin) $persistent 'core.item_transfer'
$null = Move-Items $available[9..16] $supply $farZone 'core.item_transfer'
$nine = @(Markers $farZone)
$null = Move-Items $nine $farZone $supply 'core.item_transfer' -ExpectReplacement
$null = Get-AmountMenu 9
$beforeRange = [YC.Domain.State.GameStateCloneService]::DeepClone($state)
Answer-Replacement ($values::CreateBoolean($false))
Check (@(Markers $donorZone).Count -eq 9 -and @(Markers $farZone).Count -eq 0) '在数量页结束行动后仍有代付'
$state = $beforeRange
$engine = [YC.Domain.Effects.EffectTreeExecutor]::new($state,$registry)
Answer-Replacement ($values::CreateString('9'))
Check (@(Markers $farZone).Count -eq 9 -and (Position $warfarin) -eq $retired.ZoneId) '大额代付没有一次补足九枚并退盒'
Write-Host '通过 一至九枚直接选择、结束行动与足额代付'
Write-Host "活动内容哈希 $($catalog.ContentPackHash)"
