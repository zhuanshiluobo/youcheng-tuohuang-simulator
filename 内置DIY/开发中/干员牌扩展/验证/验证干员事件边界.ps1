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

$temporary = Join-Path ([IO.Path]::GetTempPath()) ('nomad-card-triggers-' + [Guid]::NewGuid().ToString('N'))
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
[YC.Domain.Effects.FacilityEntryEffectExecutor]::Register($reg)
$catalog.Register($reg)
$seats=[Collections.Generic.List[YC.Application.Sessions.PlayerSeat]]::new()
foreach($i in 1..3){$seat=[YC.Application.Sessions.PlayerSeat]::new(); $seat.PlayerId=$i; $seat.PlayerName="玩家$i"; $seat.Color=[YC.Domain.Rules.PlayerColor]($i-1); $seats.Add($seat)}
$state=[YC.Application.Sessions.GameLaunchStateFactory]::CreateInitialState([YC.Application.Sessions.LaunchMode]::Local,1,$seats,$conf,321,$catalog.SetupRecipe,$catalog.ContentDefinitions)
$queue=[YC.Domain.Maps.StaticMapDefinitions]::CreateThreePlayerMap()
$query=[YC.Domain.Maps.MapQueryService]::new($queue)
$influence=[YC.Domain.Influence.InfluenceService]::new($query)
[YC.Domain.Effects.InfluenceEffectExecutor]::Register($reg,$influence)
 
[YC.Domain.Rules.PreparationFrameworkFlow]::Register($reg)
$pe=[YC.Domain.Effects.EffectTreeExecutor]::new($state,$reg)
$main=[YC.Domain.Rules.RoundExecutionService]::new($reg)
[YC.Domain.Effects.PlayerEntranceEffectExecutor]::Register($reg,$query)
$started=$main.StartEntrance($state)
if(!$started.IsValid){throw $started.Reason}
for($step=0;$step -lt 30;$step++){
    $result=$pe.RunUntilQuiescent()
    if($result.Faulted){throw $state.EffectRuntime.LastFaultMessage}
    [YC.Domain.Rules.RoundExecutionService]::RefreshConcurrentInteractionRevisions($state)
    $active=@($state.EffectRuntime.InteractionRequests|Where-Object Status -eq 'open')
    $prepNode=@($state.EffectRuntime.EffectNodes|Where-Object EffectTypeId -eq 'setup.preparation.framework')|Select-Object -First 1
    if($prepNode -and "$($prepNode.Status)" -eq 'Completed'){break}
    if(!$active.Count){$advance=$main.Advance($state); if(!$advance.IsValid){throw $advance.Reason}; continue}
    $q=$active[0]
    $ans=@($q.CandidateIds | Select-Object -First $q.MinSelections)
    if($ans.Count -eq 1){$value=[YC.Domain.State.NormalizedValue]::CreateString($ans[0])}else{$value=[YC.Domain.Effects.ItemTransferEffectExecutor]::Strings([string[]]$ans)}
    $why=''
    if(!$pe.TrySubmitInteraction($q.GetStableInteractionId(),$q.AnsweringPlayerId,$state.EffectRuntime.StateRevision,$value,[ref]$why)){throw "准备请求 $($q.InteractionTypeId) $why"}
}


if("$($prepNode.Status)" -ne 'Completed'){throw "准备未完成 $($prepNode.Status)"}

function Invoke-PendingEffects {
    if ($eng.RunUntilQuiescent().Faulted) { throw $st.EffectRuntime.LastFaultMessage }
}

function Invoke-Effect($spec) {
    $id = $eng.CreateRoot($spec)
    Invoke-PendingEffects
    $node = $eng.GetNode($id)
    if ($node.Status -eq 'Failed') { throw $node.FailureReason }
    return $node
}

function Get-Request {
    return @($st.EffectRuntime.InteractionRequests | Where-Object {
        $_.Status -eq 'open' -and $_.PromptKey -notlike '*entrance*'
    })[-1]
}

function Submit-Answer($value) {
    $request = Get-Request
    $reason = ''
    if (!$request -or !$eng.TrySubmitInteraction($request.GetStableInteractionId(), $request.AnsweringPlayerId,
        $st.EffectRuntime.StateRevision, $value, [ref]$reason)) { throw "$case 应答失败 $reason" }
    Invoke-PendingEffects
}

function Select-Option([string]$id) {
    Submit-Answer ([YC.Domain.State.NormalizedValue]::CreateString($id))
}

function Use-Strategy($name) {
    $card = $st.ItemZones.Items | Where-Object DefinitionId -eq "diy.operator_cards.$name"
    $hand = $st.ItemZones.Zones | Where-Object { $_.LocalZoneId -eq 'hand' -and $_.OwnerPlayerId -eq 1 }
    $null = Invoke-Effect ([YC.Domain.Effects.ItemTransferEffectExecutor]::MoveSpec(1, [string[]]@($card.ItemId),
        $card.ZoneId, $hand.ZoneId, 'unordered', 1, 'core.character_card_transfer'))
    $null = Invoke-Effect ([YC.Domain.Effects.EffectSpec]::Create('character.cover.task', $null, 1))
    Select-Option $card.ItemId
    $null = Invoke-Effect ([YC.Domain.Cards.CharacterLifecycleService]::CreateUseSpec(1, $card.ItemId, 'strategy'))
}

function Place-Influence {
    $node = Invoke-Effect ([YC.Domain.Effects.InfluenceEffectSpecFactory]::PlaceInfluence(1, ''))
    Select-Option (Get-Request).CandidateIds[0]
    return [YC.Domain.Effects.ItemTransferEffectExecutor]::Value($eng.GetNode($node.EffectId).NormalizedResult, 'affectedItemIds').Items[0].StringValue
}

function Remove-Influence($id) {
    $null = Invoke-Effect ([YC.Domain.Effects.InfluenceEffectSpecFactory]::RemoveInfluence(2, $id))
}

foreach ($case in '娜斯提升级后选设施','焰尾同回合重用','焰尾连锁离场') {
    $st = [YC.Domain.State.GameStateCloneService]::DeepClone($state)
    $st.Round = 1
    $st.ActionRound = 1
    $st.Phase = 'ActionRound1'
    $st.CurrentPlayerId = 1
    $eng = [YC.Domain.Effects.EffectTreeExecutor]::new($st, $reg)
    if ($case -eq '娜斯提升级后选设施') {
        Use-Strategy 'nasti'
        if ((Get-Request).InteractionTypeId -ne 'enterprise.upgrade') { throw '应先选企业' }
        for ($i=0; $i -lt 35; $i++) {
            $q = Get-Request
            if (!$q -or $q.PromptKey -eq 'diy.operator_cards:nasti_site') { break }
            if ($q.AnswerSchema -eq 'boolean_accept') { Submit-Answer ([YC.Domain.State.NormalizedValue]::CreateBoolean($true)) }
            elseif ($q.CandidateIds -contains 'decline') { Select-Option 'decline' }
            else { Select-Option $q.CandidateIds[0] }
        }
        if ((Get-Request).PromptKey -ne 'diy.operator_cards:nasti_site') { throw '升级后没有选设施' }
        $hostRecovery = [YC.Application.Sessions.HostRecoveryService]
        $saved = $hostRecovery::SerializeArchive($hostRecovery::CreateArchive($st))
        $result = $hostRecovery::RecoverJson($saved, $reg)
        if (!$result.Succeeded) { throw $result.Diagnostic }
        $st = $result.State
        $eng = [YC.Domain.Effects.EffectTreeExecutor]::new($st, $reg)
        Select-Option (Get-Request).CandidateIds[0]
        $card = $st.ItemZones.Items | Where-Object DefinitionId -eq 'diy.operator_cards.nasti'
        $site = $st.ItemZones.Zones | Where-Object { $_.ParentId -eq $card.ItemId -and $_.LocalZoneId -eq 'construction' }
        if (@($st.ItemZones.Items | Where-Object ZoneId -eq $site.ZoneId).Count -ne 1) { throw '读档后施工标记未落下' }
    } else {
        Use-Strategy 'flametail'
        $initial = $st.FindPlayer(1).Resources.GoldVoucher
        Remove-Influence (Place-Influence)
        Submit-Answer ([YC.Domain.State.NormalizedValue]::CreateBoolean($false))
        if ($case -eq '焰尾同回合重用') {
            foreach ($i in 1..3) {
                Remove-Influence (Place-Influence)
                Select-Option 'ten'
            }
            Use-Strategy 'flametail'
            $expectedGold = $initial + 30
        } else {
            $first = Place-Influence
            $second = Place-Influence
            Remove-Influence $first
            Select-Option 'remove'
            $q = Get-Request
            if ($q.CandidateIds -notcontains $second) { throw '缺少第二枚可移除的本人影响力' }
            if ($q.AnswerSchema -eq 'candidate_id_array') {
                Submit-Answer ([YC.Domain.Effects.ItemTransferEffectExecutor]::Strings([string[]]@($second)))
            } else { Select-Option $second }
            Select-Option 'ten'
            Remove-Influence (Place-Influence)
            Select-Option 'ten'
            $expectedGold = $initial + 20
        }
        Remove-Influence (Place-Influence)
        if ((Get-Request) -or $st.FindPlayer(1).Resources.GoldVoucher -ne $expectedGold) { throw "$case 次数或收益错误" }
    }
    Write-Host "通过 $case"
}

