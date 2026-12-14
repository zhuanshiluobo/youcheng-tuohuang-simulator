#requires -Version 7
param([ValidateSet('正常支付','放弃','库存不足','银灰清场')][string]$场景='正常支付')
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

$temporary = Join-Path ([IO.Path]::GetTempPath()) ('nomad-saria-' + [Guid]::NewGuid().ToString('N'))
$copy = Join-Path $temporary 'Mods/diy.operator_cards/0.1.0'
$null = New-Item -ItemType Directory -Path $copy
Get-ChildItem -LiteralPath $package | Copy-Item -Destination $copy -Recurse
$packs = [YC.Infrastructure.Lua.DiyPackDiscovery]::Scan([YC.Infrastructure.Lua.DiyDataPaths]::new($temporary))
$profile = [YC.Infrastructure.Lua.DiyVersionProfile]::Empty()
$profile.BindUniqueDefaults($packs)
$core = [YC.Infrastructure.Lua.ExternalContentPack]::Load("$root/Assets/StreamingAssets/Content/core")
$repo = [YC.Infrastructure.Lua.DiyInstalledRepository]::new($core,$packs,$profile)
$conf=[YC.Domain.Rules.GameRuleConfiguration]::new()
$conf.RuleModeId='diy.operator_cards.rhodes_island'
$conf.MapId='map-three-players'
$conf.PlayerCount=3
$plan=$null
$reason=''
if(!$repo.GetOptions().TryPlanModeTransition($conf.RuleModeId,$conf.MapId,[string[]]@('core'),[ref]$plan,[ref]$reason)){ throw $reason }
$conf.EnabledExpansionIds=[Collections.Generic.List[string]]::new([string[]]$plan.ExpansionIds)
$conf.PlayerStageSchedulingMode='Sequential'
$conf.OfficialPreparationContract=[YC.Domain.Rules.GameRuleConfiguration]::OfficialPreparationVersion
$sel=$repo.ResolveLocal($conf)
$conf.LockedContentPacks=$sel.CreateRuleLocks()
$catalog=[YC.Infrastructure.Lua.ActiveContentCatalogBuilder]::Build($core,$conf,$sel)
$conf.ContentPackHash=$catalog.ContentPackHash
$reg=[YC.Domain.Effects.EffectRegistry]::new()
[YC.Domain.Effects.ResourceEffectExecutor]::Register($reg)
[YC.Domain.Effects.GenericLuaEffectExecutor]::Register($reg)
[YC.Domain.Cards.CharacterCoverEffectExecutor]::Register($reg)
$catalog.Register($reg)
$seats=[Collections.Generic.List[YC.Application.Sessions.PlayerSeat]]::new()
foreach($i in 1..3){$seat=[YC.Application.Sessions.PlayerSeat]::new(); $seat.PlayerId=$i; $seat.PlayerName="玩家$i"; $seat.Color=[YC.Domain.Rules.PlayerColor]($i-1); $seats.Add($seat)}
$state=[YC.Application.Sessions.GameLaunchStateFactory]::CreateInitialState([YC.Application.Sessions.LaunchMode]::Local,1,$seats,$conf,321,$catalog.SetupRecipe,$catalog.ContentDefinitions)
 $queue=[YC.Domain.Maps.StaticMapDefinitions]::CreateThreePlayerMap()
 $query=[YC.Domain.Maps.MapQueryService]::new($queue)
 $influence=[YC.Domain.Influence.InfluenceService]::new($query)
 [YC.Domain.Effects.InfluenceEffectExecutor]::Register($reg,$influence)
 
$st=$state
$eng=[YC.Domain.Effects.EffectTreeExecutor]::new($st,$reg)
function Run {if($eng.RunUntilQuiescent().Faulted){throw $st.EffectRuntime.LastFaultMessage}}
function Execute($spec){$rid=$eng.CreateRoot($spec); Run; $node=$eng.GetNode($rid);if("$($node.Status)" -eq 'Failed'){throw $node.FailureReason}}
function InZone($owner,$local){return @($st.ItemZones.Zones|Where-Object {$_.LocalZoneId -eq $local -and $_.OwnerPlayerId -eq $owner})[0]}
function Shift($item,$owner,$zone){Execute ([YC.Domain.Effects.ItemTransferEffectExecutor]::MoveSpec($owner,[string[]]@($item.ItemId),$item.ZoneId,$zone.ZoneId,'unordered',1,'core.character_card_transfer'))}
function Pending {return @($st.EffectRuntime.InteractionRequests|Where-Object Status -eq 'open')[-1]}
function Reply($q,$value){$err='';if(!$eng.TrySubmitInteraction($q.GetStableInteractionId(),$q.AnsweringPlayerId,$st.EffectRuntime.StateRevision,$value,[ref]$err)){throw "回答失败 $err $($q.PromptKey)"};Run}
function One($key){Reply (Pending) ([YC.Domain.State.NormalizedValue]::CreateString($key))}
function FindCard($key){return $st.ItemZones.Items|Where-Object DefinitionId -eq $key|Select-Object -First 1}
function Stage($round,$primary){
 $st.Round=$round
 $st.Phase='CharacterCover'
 $st.ActionRound=0
 $st.CurrentPlayerId=1
 $st.FindPlayer(1).CharacterCardLockedThisTurn=$false
 $service=[YC.Domain.Rules.RoundExecutionService]::new($reg)
 $ord=$st.LaunchPlayerOrder
 $chain=[YC.Domain.Rules.RoundMainChainBuilder]::new().Build($st.GameId,'',$round,$ord,1,$false,[YC.Domain.Rules.PlayerStageSchedulingMode]::Sequential)
 $main=$chain.Nodes|Where-Object NodeTypeId -eq 'character_cover'
 $runtime=$st.EffectRuntime
 $runtime.MainNodes.AddRange($chain.Nodes)
 foreach($n in $chain.Nodes){if($n.MainlineIndex -lt $main.MainlineIndex){$n.Status='Completed'}}
 $runtime.ActiveMainNodeId=$main.NodeId
 $runtime.FirstMainNodeId=$chain.FirstNodeId
 $runtime.CurrentRoundExecutionId=$chain.RoundExecutionId
 $runtime.CurrentRoundNumber=$round
 $runtime.CurrentRoundStartPlayerId=1
 $runtime.PlayerOrderSnapshot=$ord
 $main.Status='Ready'
 $count=@($runtime.RuleEvents|Where-Object EventType -eq 'CharacterCoverCompleted').Count
 $step=$service.Advance($st);if(!$step.IsValid){throw $step.Reason}
 for($i=0;$i -lt 32;$i++){
    Run
    if(@($runtime.RuleEvents|Where-Object EventType -eq 'CharacterCoverCompleted').Count -gt $count){return}
    $q=Pending
    if(!$q){$step=$service.Advance($st);if(!$step.IsValid){throw $step.Reason};continue}
    if($q.AnswerSchema -eq 'boolean_accept'){Reply $q ([YC.Domain.State.NormalizedValue]::CreateBoolean($true))}
    elseif($q.CandidateIds -contains $primary.ItemId -and $q.AnsweringPlayerId -eq 1){One $primary.ItemId}
    elseif($q.MinSelections -eq 0 -and $q.CandidateIds.Count -eq 0){Reply $q ([YC.Domain.State.NormalizedValue]::CreateNull())}
    else{One $q.CandidateIds[0]}
 }
 throw '盖牌阶段未完成'
}
$st.Round=1
$st.ActionRound=1
$st.Phase='ActionRound1'
$st.CurrentPlayerId=1
if ($场景 -eq '银灰清场') {
    $silver = FindCard 'diy.operator_cards.silverash_the_reignfrost'
    $st.CurrentPlayerId = 2
    Shift $silver 2 (InZone 2 'hand')
    Execute ([YC.Domain.Effects.EffectSpec]::Create('character.cover.task',$null,2))
    One $silver.ItemId
    Execute ([YC.Domain.Cards.CharacterLifecycleService]::CreateUseSpec(2,$silver.ItemId,'tactic'))
    $st.CurrentPlayerId = 1
}
$saria=FindCard 'diy.operator_cards.saria'
$primary=FindCard 'diy.operator_cards.aak'
Shift $saria 1 (InZone 1 'hand')
Execute ([YC.Domain.Effects.EffectSpec]::Create('character.cover.task',$null,1))
One $saria.ItemId
Execute ([YC.Domain.Cards.CharacterLifecycleService]::CreateUseSpec(1,$saria.ItemId,'tactic'))
Shift $primary 1 (InZone 1 'hand')
$st.FindPlayer(1).Resources.PureOriginium=if ($场景 -eq '库存不足') {0} else {2}
Stage 2 $primary
$q=Pending
if ($场景 -in '放弃','库存不足') {
    if ($场景 -eq '库存不足' -and $q.CandidateIds -contains 'continue') {
        $why=''
        $accepted=$eng.TrySubmitInteraction($q.GetStableInteractionId(),1,$st.EffectRuntime.StateRevision,[YC.Domain.State.NormalizedValue]::CreateString('continue'),[ref]$why)
        if ($accepted -or $why -ne 'insufficient_resource') { throw '不足额付款未被拒绝' }
    }
    $before=$st.FindPlayer(1).Resources.PureOriginium
    if ($q.CandidateIds -contains 'decline') { One 'decline' }
    $paid=@($st.EffectRuntime.LuaMemories|Where-Object {$_.Value.ToDeterministicString() -match 'K4:paid'})
    if ($paid.Count -or $st.FindPlayer(1).Resources.PureOriginium -ne $before) { throw '未付款却取得保护或扣除了资源' }
    Write-Host "通过 $场景"
    return
}
$q=Pending
if($q.CandidateIds -notcontains 'continue'){throw "未出现保护条件 $($q.PromptKey) $($st.EffectRuntime.LastFaultMessage)"}
One 'continue'
if((Pending).CandidateIds -contains 'pay'){One 'pay'}
if($st.FindPlayer(1).Resources.PureOriginium -ne 1){throw '未支付'}
$archive=[YC.Application.Sessions.HostRecoveryService]::CreateArchive($st)
$restored=[YC.Application.Sessions.HostRecoveryService]::RecoverJson([YC.Application.Sessions.HostRecoveryService]::SerializeArchive($archive),$reg)
if(!$restored.Succeeded){throw $restored.Diagnostic}
$st=$restored.State
$eng=[YC.Domain.Effects.EffectTreeExecutor]::new($st,$reg)
Write-Host '通过 付款后的保护记录冷恢复'
# 使用公开查询的仓内测试所用的资源点夹具，只用于隔离对局。
$loc=$queue.Locations|Where-Object {$_.InfluenceSlotCount -gt 0 -and $st.Players.CityLocationId -notcontains $_.LocationId}|Select-Object -First 1
if($st.Map.OpenLocationIds -notcontains $loc.LocationId){$st.Map.OpenLocationIds.Add($loc.LocationId)}
$parent=$st.ItemZones.Zones|Where-Object LocalZoneId -eq $loc.LocationId
$z=$st.ItemZones.Zones|Where-Object {$_.ParentId -eq $parent.ZoneId -and $_.TemplateId -eq 'core.zone.resource_point_markers'}
$marker='';$why=''
$rid=$eng.CreateRoot([YC.Domain.Effects.InfluenceEffectSpecFactory]::PlaceInfluence(1,''))
$factory=[YC.Domain.Items.ItemZoneStateFactory]::new()
if(!$factory.TryCreateGrantedItem($st,$rid,'core.resource_point_token','core.resource_point','core.resource_point_token',$z.ZoneId,[YC.Domain.Items.ItemSubjectRef]::new(),[ref]$marker,[ref]$why)){throw $why}
$item=$st.ItemZones.Items|Where-Object ItemId -eq $marker
$item.LocalState=[YC.Domain.Effects.ItemTransferEffectExecutor]::Object([object[]]@('amount',[YC.Domain.State.NormalizedValue]::CreateInteger(2),'resourceType',[YC.Domain.State.NormalizedValue]::CreateInteger(1)))
Run
$q=Pending
$slot=[YC.Domain.Influence.InfluenceService]::GetLocationSlotId($loc.LocationId,0)
if($q.CandidateIds -contains $slot){One $slot}
else {
 One $q.CandidateIds[0]
 $rid=$eng.CreateRoot([YC.Domain.Effects.InfluenceEffectSpecFactory]::PlaceInfluence(1,$slot));Run
 if($eng.GetNode($rid).Status -ne 'Completed'){throw "资源点放置失败 $slot $($eng.GetNode($rid).FailureReason)"}
}
$id=[YC.Domain.Effects.ItemTransferEffectExecutor]::Value($eng.GetNode($rid).NormalizedResult,'affectedItemIds').Items[0].StringValue
$fac=[YC.Domain.Effects.InfluenceEffectSpecFactory]
if ($场景 -eq '银灰清场') {
    $place = $eng.CreateRoot($fac::PlaceInfluence(2,''))
    Run
    One ((Pending).CandidateIds | Where-Object { $_ -like 'route:*' } | Select-Object -First 1)
    $legal = [YC.Domain.Effects.ItemTransferEffectExecutor]::Value($eng.GetNode($place).NormalizedResult,'affectedItemIds').Items[0].StringValue
    $stock = ($st.ItemZones.Zones | Where-Object { $_.OwnerPlayerId -eq 2 -and $_.TemplateId -eq 'core.zone.player_supply' }).ZoneId
    $store = ($st.ItemZones.Zones | Where-Object { $_.ParentId -eq $silver.ItemId -and $_.LocalZoneId -eq 'markers' }).ZoneId
    $markers = [string[]]@($st.ItemZones.Items | Where-Object { $_.ZoneId -eq $stock -and $_.TypeId -eq 'core.player_marker' } |
        Select-Object -First 10 -ExpandProperty ItemId)
    Execute ([YC.Domain.Effects.ItemTransferEffectExecutor]::MoveSpec(2,$markers,$stock,$store,'unordered',10,'core.player_marker_storage'))
    foreach ($wave in 1..2) {
        $request = Pending
        if ($request.CandidateIds -notcontains $legal -or $request.CandidateIds -contains $id) { throw "第 $wave 次清场的颜色候选错误" }
        One $legal
        $placement = Pending
        One $placement.CandidateIds[0]
        $legal = [YC.Domain.Effects.ItemTransferEffectExecutor]::Value($eng.GetNode($placement.OwnerEffectId).NormalizedResult,'affectedItemIds').Items[0].StringValue
        if ((Pending).CandidateIds -notcontains 'discard') { throw '清场后未提供弃牌机会' }
        Reply (Pending) ([YC.Domain.State.NormalizedValue]::CreateBoolean($false))
    }
    $payments = @($st.EffectRuntime.EffectNodes | Where-Object { $_.EffectTypeId -eq 'effect.item.move' -and
        $_.ItemMovementV4.Receipt.Items.Count -eq 5 -and $_.ItemMovementV4.Receipt.Items[0].From.ZoneId -eq $store })
    if ($payments.Count -ne 2 -or (Pending)) { throw '应恰好支付两笔五枚并结束' }
    Write-Host '通过 凛御银灰一批收到十枚标记，保护颜色留场，两次清场各移除一种合法颜色'
    return
}
$rid=$eng.CreateRoot($fac::PlaceInfluence(1,''));Run
$unprotected=(Pending).CandidateIds|Where-Object {$_ -like 'route:*'}|Select-Object -First 1
One $unprotected
$routeId=[YC.Domain.Effects.ItemTransferEffectExecutor]::Value($eng.GetNode($rid).NormalizedResult,'affectedItemIds').Items[0].StringValue
$good=[YC.Domain.State.GameStateCloneService]::DeepClone($st)
foreach($who in 1,2){
 $v=[YC.Domain.State.NormalizedValue]
 $parameters=[YC.Domain.Effects.ItemTransferEffectExecutor]::Object([object[]]@('apiVersion',$v::CreateInteger(3),'targetMode',$v::CreateString('select'),'executingPlayer',$v::CreateStableReference('player',"$who"),'subjectFilter',$v::CreateString('any'),'count',$v::CreateInteger(1),'requiredCount',$v::CreateInteger(1)))
 $rid=$eng.CreateRoot([YC.Domain.Effects.EffectSpec]::Create('effect.influence.remove',$parameters,$who));Run
 $q=Pending
 if($q.CandidateIds -contains $id -or $q.CandidateIds -notcontains $routeId){throw "候选错误: $($q.CandidateIds -join ',') $($eng.GetNode($rid).FailureReason)"}
 $st=[YC.Domain.State.GameStateCloneService]::DeepClone($good);$eng=[YC.Domain.Effects.EffectTreeExecutor]::new($st,$reg)
}
Write-Host '通过 本人及他人选移除目标页均排除资源点、保留路线'
foreach($who in 1,2){$rid=$eng.CreateRoot([YC.Domain.Effects.InfluenceEffectSpecFactory]::RemoveInfluence($who,$id));Run;if($eng.GetNode($rid).Status -ne 'Failed'){throw "未阻止玩家$who 定向移除 $($eng.GetNode($rid).NormalizedResult.ToDeterministicString())"}}
$fac=[YC.Domain.Effects.InfluenceEffectSpecFactory]
$dest=$influence.GetLegalPlacementSlotIds($st,2)|Select-Object -First 1
foreach($spec in @($fac::MoveInfluence(2,$id,$dest),$fac::ReplaceInfluence(2,$id))){
 $rid=$eng.CreateRoot($spec);Run
 if($eng.GetNode($rid).Status -ne 'Failed'){throw "明确目标没有被拦住 $($spec.EffectTypeId) $($eng.GetNode($rid).Status)"}
}
Write-Host '通过 对手不能指定该枚移动或替换'
$original=[YC.Domain.State.GameStateCloneService]::DeepClone($st)
Execute ($fac::RemoveInfluence(2,$id,'city_move_fixture','move_city'))
Write-Host '通过 带移城原因的移除（隔离检查）'
$st=$original
$eng=[YC.Domain.Effects.EffectTreeExecutor]::new($st,$reg)
Write-Host '通过 实际付一枚，拒绝本人和对手定向移除同一资源点影响力'
$st.Round=3
Execute ([YC.Domain.Effects.InfluenceEffectSpecFactory]::RemoveInfluence(2,$id))
Write-Host '通过 次回合保护到期'
