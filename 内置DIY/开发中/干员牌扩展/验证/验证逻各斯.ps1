#requires -Version 7
# 隔离测试。使用当前项目程序集和临时 DIY 目录，所有操作只发生在临时对局。
$ErrorActionPreference = 'Stop'
$package = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$root = (Resolve-Path (Join-Path $package '../../..')).Path
$compiled = Join-Path $root 'Library/ScriptAssemblies'
$managed = Join-Path $root 'Builds/RoomSharedScale-20261122-Verify/tuohuang_Data/Managed'
foreach ($name in 'Newtonsoft.Json','netstandard','UnityEngine.CoreModule','UnityEngine','MoonSharp.Interpreter','YC.Domain','YC.Application','YC.Infrastructure.Lua') {
    $dll = Join-Path $compiled "$name.dll"
    if (!(Test-Path -LiteralPath $dll)) { $dll = Join-Path $managed "$name.dll" }
    if (Test-Path -LiteralPath $dll) { $null = [Reflection.Assembly]::LoadFrom($dll) }
}

$temporary = Join-Path ([IO.Path]::GetTempPath()) ('nomad-logos-' + [Guid]::NewGuid().ToString('N'))
$copy = Join-Path $temporary 'Mods/diy.operator_cards/0.1.0'
$null = New-Item -ItemType Directory -Path $copy
Get-ChildItem -LiteralPath $package | Copy-Item -Destination $copy -Recurse
$packs = [YC.Infrastructure.Lua.DiyPackDiscovery]::Scan([YC.Infrastructure.Lua.DiyDataPaths]::new($temporary))
$profile = [YC.Infrastructure.Lua.DiyVersionProfile]::Empty()
$profile.BindUniqueDefaults($packs)
$core = [YC.Infrastructure.Lua.ExternalContentPack]::Load("$root/Assets/StreamingAssets/Content/core")
$repo = [YC.Infrastructure.Lua.DiyInstalledRepository]::new($core,$packs,$profile)
$rules = [YC.Domain.Rules.GameRuleConfiguration]::new()
$rules.RuleModeId = 'diy.operator_cards.rhodes_island'
$rules.MapId = 'map-three-players'
$rules.PlayerCount = 3
$plan = $null
$reason = ''
if (!$repo.GetOptions().TryPlanModeTransition($rules.RuleModeId,$rules.MapId,[string[]]@('core'),[ref]$plan,[ref]$reason)) { throw $reason }
$rules.EnabledExpansionIds = [Collections.Generic.List[string]]::new([string[]]$plan.ExpansionIds)
$rules.OfficialPreparationContract = [YC.Domain.Rules.GameRuleConfiguration]::OfficialPreparationVersion
$selected = $repo.ResolveLocal($rules)
$rules.LockedContentPacks = $selected.CreateRuleLocks()
$catalog = [YC.Infrastructure.Lua.ActiveContentCatalogBuilder]::Build($core,$rules,$selected)
$rules.ContentPackHash = $catalog.ContentPackHash
$registry = [YC.Domain.Effects.EffectRegistry]::new()
[YC.Domain.Effects.ResourceEffectExecutor]::Register($registry)
[YC.Domain.Effects.GenericLuaEffectExecutor]::Register($registry)
[YC.Domain.Cards.CharacterCoverEffectExecutor]::Register($registry)
[YC.Domain.Effects.FacilityEntryEffectExecutor]::Register($registry)
$map = [YC.Domain.Maps.MapQueryService]::new([YC.Domain.Maps.StaticMapDefinitions]::CreateThreePlayerMap())
[YC.Domain.Effects.InfluenceEffectExecutor]::Register($registry,[YC.Domain.Influence.InfluenceService]::new($map))
$catalog.Register($registry)
$seats = [Collections.Generic.List[YC.Application.Sessions.PlayerSeat]]::new()
foreach ($number in 1..3) {
    $seat = [YC.Application.Sessions.PlayerSeat]::new()
    $seat.PlayerId = $number
    $seat.PlayerName = "玩家$number"
    $seat.Color = [YC.Domain.Rules.PlayerColor]($number-1)
    $seats.Add($seat)
}
$initial = [YC.Application.Sessions.GameLaunchStateFactory]::CreateInitialState([YC.Application.Sessions.LaunchMode]::Local,1,$seats,$rules,321,$catalog.SetupRecipe,$catalog.ContentDefinitions)

function Advance {
    if ($engine.RunUntilQuiescent().Faulted) { throw $game.EffectRuntime.LastFaultMessage }
}
function Execute($spec) {
    $id = $engine.CreateRoot($spec)
    Advance
    if ($engine.GetNode($id).Status -eq 'Failed') { throw $engine.GetNode($id).FailureReason }
}
function Choose($candidate) {
    $request = @($game.EffectRuntime.InteractionRequests | Where-Object Status -eq 'open')[-1]
    if (!$request -or $request.AnsweringPlayerId -ne 1 -or $request.CandidateIds -notcontains $candidate) { throw '预期的本人候选没有出现' }
    $reason = ''
    if (!$engine.TrySubmitInteraction($request.GetStableInteractionId(),1,$game.EffectRuntime.StateRevision,[YC.Domain.State.NormalizedValue]::CreateString($candidate),[ref]$reason)) { throw $reason }
    Advance
}
function CardColor($id) {
    $card = $game.ItemZones.Items | Where-Object ItemId -eq $id
    return [YC.Domain.Facilities.FacilityCardDatabase]::Get($game,$card.DefinitionId).Color
}
foreach ($case in 'blue','red','yellow','rainbow','无同色','空堆') {
    $game = [YC.Domain.State.GameStateCloneService]::DeepClone($initial)
    $game.Round = 1
    $game.ActionRound = 1
    $game.Phase = 'ActionRound1'
    $game.CurrentPlayerId = 1
    $engine = [YC.Domain.Effects.EffectTreeExecutor]::new($game,$registry)
    $deck = ($game.ItemZones.Zones | Where-Object LocalZoneId -eq 'facility_deck').ZoneId
    $order = $game.ItemZones.Orders | Where-Object ZoneId -eq $deck
    $color = $case
    if ($case -in '无同色','空堆') {
        $color = 'blue'
        $remove = @($order.ItemIds | Where-Object { $case -eq '空堆' -or (CardColor $_) -eq $color })
        $retired = ($game.ItemZones.Zones | Where-Object TemplateId -eq 'core.zone.box_retired').ZoneId
        if ($remove.Count) { Execute ([YC.Domain.Effects.ItemTransferEffectExecutor]::MoveSpec(1,[string[]]$remove,$deck,$retired,'unordered',$remove.Count,'core.facility_card_transfer')) }
    }
    # 权威牌序只用于测试断言，传给角色 Lua 的输入只有颜色。
    $before = @(($game.ItemZones.Orders | Where-Object ZoneId -eq $deck).ItemIds)
    $expected = ''
    $count = 0
    foreach ($id in $before) {
        if ((CardColor $id) -eq $color) { $expected = $id; break }
        $count++
    }
    if ($case -in 'blue','red') {
        foreach ($resource in 'Originium','OriginiumShard','Iron','PureOriginium','GoldVoucher') {
            Execute ([YC.Domain.Effects.ResourceEffectSpecFactory]::Gain(1,[YC.Domain.Rules.ResourceType]$resource,50))
        }
    }
    $logos = $game.ItemZones.Items | Where-Object DefinitionId -eq 'diy.operator_cards.logos'
    $hand = $game.ItemZones.Zones | Where-Object { $_.LocalZoneId -eq 'hand' -and $_.OwnerPlayerId -eq 1 }
    Execute ([YC.Domain.Effects.ItemTransferEffectExecutor]::MoveSpec(1,[string[]]@($logos.ItemId),$logos.ZoneId,$hand.ZoneId,'unordered',1,'core.character_card_transfer'))
    Execute ([YC.Domain.Effects.EffectSpec]::Create('character.cover.task',$null,1))
    Choose $logos.ItemId
    Execute ([YC.Domain.Cards.CharacterLifecycleService]::CreateUseSpec(1,$logos.ItemId,'strategy'))
    if ($before.Count -gt 0) { Choose $color }
    $builds=@($game.EffectRuntime.EffectNodes|Where-Object EffectTypeId -eq 'effect.facility.build')
    $after = @(($game.ItemZones.Orders | Where-Object ZoneId -eq $deck).ItemIds)
    $holding = ($game.ItemZones.Zones | Where-Object {$_.ParentId -eq $logos.ItemId -and $_.LocalZoneId -eq 'inspected'}).ZoneId
    $seen = @($game.EffectRuntime.EffectNodes | Where-Object {
        $_.CommonItemMovementV4.Receipt -and ($_.PositionChanges | Where-Object {$_.From.ZoneId -eq $deck -and $_.To.ZoneId -eq $holding})
    })
    $expectedSeen = if ($expected) { $count + 1 } else { $count }
    if ($seen.Count -ne $expectedSeen -or ($before -join ',') -ne ($after -join ',') -or
        @($game.ItemZones.Items | Where-Object ZoneId -eq $holding).Count) { throw "$case 查看张数或牌堆归还错误" }
    if (!$expected) {
        if ($builds.Count) { throw '无匹配仍发起建设' }
        Write-Host "通过 $case 实际查看 $count 张，牌堆原序归还"
        continue
    }
    if($builds.Count -ne 1){throw "建设没有开始：$($game.EffectRuntime.EffectNodes.FailureReason -join ',')"}
    $build=$builds[0]
    $target = [YC.Domain.Effects.ItemTransferEffectExecutor]::Text($build.NormalizedArguments,'facilityId')
    if ($target -ne $expected) { throw '未指定第一张同色设施' }
    if ($case -in 'yellow','rainbow') {
        $option = [YC.Domain.Effects.ItemTransferEffectExecutor]::Value($build.NormalizedArguments,'paymentOptions').Items[0]
        if ([YC.Domain.Effects.ItemTransferEffectExecutor]::Number($option,'maxUnits') -ne $count -or
            $build.FailureReason -ne 'insufficient_resources') { throw '无资源用例的折扣额度或失败原因错误' }
        Write-Host "通过 $case 授予 $count 份折扣，余款不足时整堆保持原序"
        continue
    }
    $q=@($game.EffectRuntime.InteractionRequests|Where-Object Status -eq 'open')[-1]
    if ($q.CandidateIds.Count -ne 1 -or $q.CandidateIds[0] -ne $expected){throw '指定设施不唯一或与堆中第一张不符'}
    $after=@(($game.ItemZones.Orders | Where-Object ZoneId -eq $deck).ItemIds)
    if (($before -join ',') -ne ($after -join ',')){throw '建设付款前未原序归还'}
    $mode=if($case -eq 'blue'){'resources'}else{'gold'}
    $args2=[YC.Domain.Effects.ItemTransferEffectExecutor]::Object([object[]]@('paymentMode',[YC.Domain.State.NormalizedValue]::CreateString($mode),'expectedSourceZoneId',[YC.Domain.State.NormalizedValue]::CreateString($deck)))
    $why=''
    if(!$engine.TryPrepareEffectBuildPayment(1,$build.EffectId,$q.GetStableInteractionId(),$q.CandidateSetId,$q.CandidateSetVersion,$expected,$args2,$game.EffectRuntime.StateRevision,[guid]::NewGuid().ToString('N'),[ref]$why)){throw $why}
    Advance
    $pay=@($game.EffectRuntime.EffectNodes|Where-Object {$_.Payment.Preparation.SelectionOwnerEffectId -eq $build.EffectId})[-1]
    if(!$pay){throw '没有具体的本次建设付款节点'}
    $entry=@($pay.SettlementWindow.Entries|Where-Object {$_.PaymentInsertion.Rule.RuleId -like 'diy.operator_cards.logos.discount*'})|Select-Object -First 1
    $available=$game.FindPlayer(1).Resources.Clone()
    $cost=$pay.Payment.PaymentCost.Clone()
    $discount=0
    if($case -eq 'blue'){
        if(!$entry -or $entry.PaymentInsertion.Rule.MaxUnits -ne $count -or ($entry.PaymentInsertion.Rule.AllowedResourceTypes -join ',') -ne 'Originium,OriginiumShard,Iron'){throw '抵扣额度或类型错误'}
        $rid='';$why=''
        if(!$engine.TryInvokeCharacterSettlementOption(1,$entry.OptionId,'',$game.EffectRuntime.StateRevision,[ref]$rid,[ref]$why)){throw $why}
        Advance
        $type=@('Originium','OriginiumShard','Iron')|Where-Object {$cost.$_ -gt 0}|Select-Object -First 1
        if(!$type){throw '测试设施没有基础材料价格'}
        $q=@($game.EffectRuntime.InteractionRequests|Where-Object Status -eq 'open')[-1]
        $answer=[YC.Domain.State.NormalizedValue]::CreateString("$type=1")
        if(!$engine.TrySubmitInteraction($q.GetStableInteractionId(),1,$game.EffectRuntime.StateRevision,$answer,[ref]$why)){throw $why}
        Advance
        # 在已选择折扣、尚未确认付款时冷恢复，从恢复出的请求继续完成建设。
        $archive = [YC.Application.Sessions.HostRecoveryService]::CreateArchive($game)
        $json = [YC.Application.Sessions.HostRecoveryService]::SerializeArchive($archive)
        $recovery = [YC.Application.Sessions.HostRecoveryService]::RecoverJson($json,$registry)
        if (!$recovery.Succeeded) { throw $recovery.Diagnostic }
        $game = $recovery.State
        $engine = [YC.Domain.Effects.EffectTreeExecutor]::new($game,$registry)
        $discount=1
    } elseif ($entry){throw '命中堆顶时有额外折扣'}
    Choose 'pay'
    foreach($resource in 'Originium','OriginiumShard','Iron','PureOriginium','GoldVoucher'){
        $expectedLeft=$available.$resource-$cost.$resource
        if($discount -and $resource -eq $type){$expectedLeft++}
        if($game.FindPlayer(1).Resources.$resource -ne $expectedLeft){throw "付款实际扣除错误 $resource"}
    }
    $q=@($game.EffectRuntime.InteractionRequests|Where-Object Status -eq 'open')[-1]
    Choose $q.CandidateIds[0]
    if(![YC.Domain.Facilities.FacilityLayerQuery]::IsInCity($game,$expected,1)){throw '指定设施没有实际建入城市'}
    Write-Host "通过 $case 命中 $count 张之后的指定实例，本次实际抵扣 $discount 并建设"
}
