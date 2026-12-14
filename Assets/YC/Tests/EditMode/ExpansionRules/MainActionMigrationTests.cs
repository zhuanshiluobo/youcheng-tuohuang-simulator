using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.State;
using YC.Infrastructure.Lua;
using YC.Application.Sessions;
using Newtonsoft.Json.Linq;
using YC.Domain.Items;
using YC.Domain.Rules;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Tests.EditMode.ExpansionRules
{
    // API-18 / 4.7.2：正式正文和真实子效果的隔离消费者，不计正常游戏或页面验收。
    public sealed class MainActionMigrationTests : FacilityLayerTestFixture
    {
        protected override bool UseInMemoryContent => true;
        private List<EffectSpec> Formal(string path, GameState state)
        {
            string source = Pack.GetScript(path);
            var script = new LuaScriptDefinition(Pack.PackId, "api18.formal", "api18.formal", "1.0.0", source, LuaContentHasher.ComputeSha256(source));
            var facade = LuaFacadeSnapshot.FromInvocation("p1", 0, 200, 2, "1.0.0");
            facade.Round = state.Round; facade.ActionRound = state.ActionRound;
            var result = new MoonSharpLuaRuntimeHost().Invoke(script,
                new LuaInvocationContext("api18.formal", "isolated", "p1", 0, "1.0.0", 2, 0, 200, facade));
            Assert.That(result.IsSuccess, Is.True, result.Diagnostic);
            Assert.That(new LuaEffectSpecCompiler(presentationPack: Pack).TryCompile(result,
                new LuaEffectCompilationContext { PlayerId = 1, SourceId = path }, out var specs, out var fault), Is.True, fault?.Diagnostic);
            artifacts.WriteLabeledText("正式主行动正文身份", path + "\n" + script.ContentHash);
            return specs;
        }
        private string Body(GameState state, List<EffectSpec> specs)
        {
            // 末尾的加分仅为顺序探针，不写入正式 Lua 或内容定义。
            specs.Add(ResourceEffectSpecFactory.GainScore(1, 1, "api18.isolated.order_probe"));
            Registry.Register(new EffectRegistration("api18.isolated.sequence", c => {
                if (c.Node.FlowStage == "") return EffectStepResult.Continue("waiting").AddChildren(specs);
                if (c.ChildNodes.Any(n => n.Status == EffectNodeStatus.Failed || n.Status == EffectNodeStatus.Faulted)) return EffectStepResult.Failed("api18.child_failed");
                if (c.ChildNodes.Any(n => n.Status != EffectNodeStatus.Completed)) return EffectStepResult.NoProgress();
                return EffectStepResult.Completed();
            }, EffectExecutorKind.IntrinsicFlow));
            return new EffectTreeExecutor(state, Registry).CreateRoot(EffectSpec.Create("api18.isolated.sequence", playerId: 1));
        }

        private void DeclineOpen(GameState state)
        {
            var open = Open(state);
            Assert.That(open, Is.Not.Null, "缺少待放弃的开放交互。");
            var engine = new EffectTreeExecutor(state, Registry);
            Assert.That(engine.TrySubmitInteraction(open.GetStableInteractionId(), open.AnsweringPlayerId, open.StateRevision,
                NormalizedValue.CreateBoolean(false), out string reason), Is.True, reason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
        }

        [Test]
        public void ImmediateMainActionOpensEntrySelectionCancelsBackToEntryAndExecutesNestedDeploy()
        {
            var state = State();
            int before = state.FindPlayer(1).RemainingMainActionsThisTurn;
            int supplyBefore = state.FindPlayer(1).InfluenceSupply;
            var engine = new EffectTreeExecutor(state, Registry);
            string root = engine.CreateRoot(EffectSpec.Create(LuaDomainEffectTypeIds.ExecuteMainAction,
                Object("player", NormalizedValue.CreateString("1"), "executionMode", NormalizedValue.CreateString("immediate"),
                    "allowedActionTypes", Strings(new[] { "deploy", "build", "dispatch", "move_city" })), 1));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);

            var entry = Open(state);
            Assert.That(entry, Is.Not.Null);
            Assert.That(entry.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(entry.AllowDecline, Is.True);
            Assert.That(entry.CandidateIds, Is.EquivalentTo(new[] { "deploy", "build", "dispatch", "move_city" }));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(before));

            // 1) 点进部署后取消 -> 自动退回主页入口选择
            Answer(state, "deploy");
            var placeReq = Open(state);
            Assert.That(placeReq.InteractionTypeId, Is.EqualTo("effect.influence.place.target"));
            Assert.That(placeReq.AllowDecline, Is.True);
            DeclineOpen(state);

            var returnedAfterDeploy = Open(state);
            Assert.That(returnedAfterDeploy, Is.Not.Null);
            Assert.That(returnedAfterDeploy.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(state.FindPlayer(1).InfluenceSupply, Is.EqualTo(supplyBefore));

            // 2) 供应区为空时点进建设 -> 无合法目标自动退回主页入口选择
            Answer(state, "build");
            var returnedAfterEmptyBuild = Open(state);
            Assert.That(returnedAfterEmptyBuild, Is.Not.Null);
            Assert.That(returnedAfterEmptyBuild.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));

            // 3) 地图上无自己影响力时点进调度 -> 自动退回主页入口选择
            Answer(state, "dispatch");
            var returnedAfterEmptyDispatch = Open(state);
            Assert.That(returnedAfterEmptyDispatch, Is.Not.Null);
            Assert.That(returnedAfterEmptyDispatch.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));

            // 4) 跨存读档恢复后再选择部署并完成
            state = Recover(state, "即时主要行动取消后退回入口");
            Answer(state, "deploy");
            var target = Open(state).CandidateIds.First();
            Answer(state, target);

            var node = state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root);
            Assert.That(node.Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(Text(node.NormalizedResult, "outcome"), Is.EqualTo("completed"));
            Assert.That(Value(node.NormalizedResult, "executed").BooleanValue, Is.True);
            Assert.That(Text(node.NormalizedResult, "actionType"), Is.EqualTo("deploy"));
            Assert.That(state.FindPlayer(1).InfluenceSupply, Is.EqualTo(supplyBefore - 1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(before));
            Assert.That(state.EffectRuntime.InteractionRequests.Any(i => i.Status == "open"), Is.False);
        }

        [Test]
        public void ImmediateMainActionBuildAndDispatchCancelReturnToEntryWithoutConsumingBudget()
        {
            var state = State();
            // 预先放 1 张设施卡到公共设施供应格，并在地图放 1 枚玩家 1 的影响力，确保 build 与 dispatch 均打开交互
            var deckFacility = state.ItemZones.Items.First(i => i.TypeId == "core.facility_card");
            Transfer(state, Leg(state, deckFacility.ItemId, FindZone(state, "facility_supply_0").ZoneId, insertion: "top"));
            OwnInfluence(state);

            int before = state.FindPlayer(1).RemainingMainActionsThisTurn;
            var engine = new EffectTreeExecutor(state, Registry);
            string root = engine.CreateRoot(EffectSpec.Create(LuaDomainEffectTypeIds.ExecuteMainAction,
                Object("player", NormalizedValue.CreateString("1"), "executionMode", NormalizedValue.CreateString("immediate"),
                    "allowedActionTypes", Strings(new[] { "build", "dispatch", "deploy" })), 1));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);

            // 1) 点进建设 -> 打开 facility.build.normal -> 取消 -> 自动退回主页入口
            Answer(state, "build");
            var buildReq = Open(state);
            Assert.That(buildReq.InteractionTypeId, Is.EqualTo(FacilitySelectionEffectExecutor.NormalBuildInteractionType));
            Assert.That(buildReq.AllowDecline, Is.True);
            DeclineOpen(state);
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));

            // 2) 点进调度 -> 打开 effect.influence.move.source -> 首次移动直接取消 -> 一步自动退回主页入口
            Answer(state, "dispatch");
            var dispatchReq = Open(state);
            Assert.That(dispatchReq.InteractionTypeId, Is.EqualTo(InfluenceDispatchActionEffectExecutor.SourceInteractionTypeId));
            Assert.That(dispatchReq.AllowDecline, Is.True);
            DeclineOpen(state);
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));

            // 3) 放弃本次即时主要行动 -> 正常收口，不扣回合预算
            DeclineOpen(state);
            var node = state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root);
            Assert.That(node.Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(Text(node.NormalizedResult, "outcome"), Is.EqualTo("declined"));
            Assert.That(Value(node.NormalizedResult, "executed").BooleanValue, Is.False);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(before));
        }

        [Test]
        public void ImmediateMainActionCanBeDeclinedAtEntryWithoutConsumingBudget()
        {
            var state = State();
            int before = state.FindPlayer(1).RemainingMainActionsThisTurn;
            var engine = new EffectTreeExecutor(state, Registry);
            string root = engine.CreateRoot(EffectSpec.Create(LuaDomainEffectTypeIds.ExecuteMainAction,
                Object("player", NormalizedValue.CreateString("1"), "executionMode", NormalizedValue.CreateString("immediate"),
                    "allowedActionTypes", Strings(new[] { "deploy", "build" })), 1));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));

            DeclineOpen(state);
            var node = state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root);
            Assert.That(node.Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(Text(node.NormalizedResult, "outcome"), Is.EqualTo("declined"));
            Assert.That(Value(node.NormalizedResult, "executed").BooleanValue, Is.False);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(before));
        }

        [TestCase("1.0.0")][TestCase("2.0.0")]
        public void EarlierImmediateExecutorCannotResumeUnderTheNewResultContract(string legacyVersion)
        {
            var state = State(); var engine = new EffectTreeExecutor(state, Registry);
            string root = engine.CreateRoot(EffectSpec.Create(LuaDomainEffectTypeIds.ExecuteMainAction,
                Object("player", NormalizedValue.CreateString("1"), "executionMode", NormalizedValue.CreateString("immediate"), "allowedActionTypes", Strings(new[] { "build" })), 1));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            var raw = JObject.Parse(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state)));
            var node = raw["Snapshot"]["State"]["EffectRuntime"]["EffectNodes"].Single(n => (string)n["EffectId"] == root);
            node["DefinitionVersion"] = legacyVersion; string before = raw.ToString();
            var result = HostRecoveryService.RecoverJson(before, Registry);
            Assert.That(result.Succeeded, Is.False); Assert.That(result.Diagnostic, Does.Contain("immediate_main_action_version_unsupported")); Assert.That(raw.ToString(), Is.EqualTo(before));
            artifacts.WriteLabeledText("旧即时执行版本明确拒绝_" + legacyVersion, result.Diagnostic);
        }

        [Test]
        public void SourceStoneIndustrialHubStillGrantsMainActionBudgetAndRecovers()
        {
            var state = State(); state.FindPlayer(1).RemainingMainActionsThisTurn = 1;
            CityStyleSpecialActionEffectExecutor.RegisterPrimitives(Registry);
            string root = Body(state, Formal("lua/city_styles/source_stone_industrial_hub.lua", state));
            var engine = new EffectTreeExecutor(state, Registry);
            for (int i = 0; i < 80 && !state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions && n.Status == EffectNodeStatus.Completed); i++)
                Assert.That(engine.Advance(), Is.True, engine.LastDiagnostic);
            var grant = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions);
            Assert.That(grant.Status, Is.EqualTo(EffectNodeStatus.Completed)); Assert.That(grant.NormalizedResult.IntegerValue, Is.EqualTo(2));
            Assert.That(state.FindPlayer(1).Score, Is.Zero); Assert.That(state.EffectRuntime.InteractionRequests, Is.Empty);
            state = Recover(state, "源石工业枢纽额度已发后续未执行");
            Assert.That(new EffectTreeExecutor(state, Registry).RunUntilQuiescent().Completed, Is.True);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(3));
            Assert.That(state.FindPlayer(1).RestrictedMainActionsThisTurn, Is.Zero);
            Assert.That(state.FindPlayer(1).CharacterCardLockedThisTurn, Is.False); Assert.That(state.FindPlayer(1).Score, Is.EqualTo(1));
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root).Status, Is.EqualTo(EffectNodeStatus.Completed));
        }

        [Test]
        public void FormalPioneerCommandHubGrantsDoubleUseThenExecutesImmediateNonSpecialActionBeforeLaterEffects()
        {
            var state = State(); state.FindPlayer(1).RemainingMainActionsThisTurn = 1;
            CityStyleSpecialActionEffectExecutor.RegisterPrimitives(Registry);
            string root = Body(state, Formal("lua/city_styles/city_style_pioneer_command_hub.special.lua", state));
            Assert.That(new EffectTreeExecutor(state, Registry).RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);

            // 应已先赋予双效规则，并停在即时非特殊主要行动入口选择，尚未执行后续探针加分
            Assert.That(state.CharacterActionRoundPermissions.Count, Is.EqualTo(1));
            Assert.That(state.CharacterActionRoundPermissions.Single().ExpiresActionRoundSequence, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).Score, Is.Zero);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions), Is.False);

            var entry = Open(state);
            Assert.That(entry, Is.Not.Null);
            Assert.That(entry.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(entry.CandidateIds, Is.EquivalentTo(new[] { "deploy", "dispatch", "explore", "move_city", "build" }));

            state = Recover(state, "拓荒指挥中枢待选即时主要行动");
            Answer(state, "deploy");
            Answer(state, Open(state).CandidateIds.First());

            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(state.FindPlayer(1).Score, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).CharacterCardLockedThisTurn, Is.False);
            var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(Text(action.NormalizedResult, "outcome"), Is.EqualTo("completed"));
            Assert.That(Value(action.NormalizedResult, "executed").BooleanValue, Is.True);
        }

        [Test]
        public void GrantBatchesPreserveAllowedTypesAcrossRecoveryAndSpendMostRestrictedMatch()
        {
            var state = State(); var player = state.FindPlayer(1); var budget = new MainActionBudgetService();
            budget.EndActionTurn(state, 1);
            budget.GrantAdditionalMainActions(state, 1, 1, new[] { "deploy" });
            budget.GrantAdditionalMainActions(state, 1, 2, new[] { "deploy", "dispatch" });
            budget.GrantAdditionalMainActions(state, 1, 1, Array.Empty<string>());
            Assert.That(budget.ValidateCanSpend(state, 1, "deploy").IsValid, Is.True);
            Assert.That(budget.ValidateCanSpend(state, 1, "dispatch").IsValid, Is.True);
            Assert.That(budget.ValidateCanSpend(state, 1, "build").IsValid, Is.True);
            budget.SpendCompletedMainAction(state, 1, "deploy");
            Assert.That(player.MainActionBudgetBatches.Any(batch => batch.AllowedActionTypes.SequenceEqual(new[] { "deploy" })), Is.False);
            var raw = JObject.Parse(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state)));
            ((JObject)raw["Snapshot"]["State"]["Players"][0]["MainActionBudgetBatches"][0]).Remove("AllowedActionTypes");
            var corrupt = HostRecoveryService.RecoverJson(raw.ToString(), Registry);
            Assert.That(corrupt.Succeeded, Is.False);
            Assert.That(corrupt.Diagnostic, Does.Contain("main_action_budget:raw_fields_missing"));
            state = Recover(state, "行动额度按类型扣减后"); player = state.FindPlayer(1);
            Assert.That(player.RemainingMainActionsThisTurn, Is.EqualTo(3));
            budget.SpendCompletedMainAction(state, 1, "special");
            Assert.That(budget.ValidateCanSpend(state, 1, "build").IsValid, Is.False);
            Assert.That(budget.ValidateCanSpend(state, 1, "special").IsValid, Is.False);
            Assert.That(budget.ValidateCanSpend(state, 1, "dispatch").IsValid, Is.True);
            budget.SpendCompletedMainAction(state, 1, "dispatch");
            budget.SpendCompletedMainAction(state, 1, "deploy");
            Assert.That(player.RemainingMainActionsThisTurn, Is.Zero);
            Assert.That(player.CompletedMainActionsThisTurn, Is.EqualTo(4));
        }

        [Test]
        public void GrantEffectAcceptsSupportedCombinationsAndRejectsInvalidTypes()
        {
            var state = State(); var budget = new MainActionBudgetService(); budget.EndActionTurn(state, 1);
            CityStyleSpecialActionEffectExecutor.RegisterPrimitives(Registry);
            var args = Object("player", NormalizedValue.CreateString("1"), "amount", NormalizedValue.CreateInteger(1),
                "lockCharacterCard", NormalizedValue.CreateBoolean(false), "allowedActionTypes", Strings(new[] { "deploy", "dispatch" }));
            var engine = new EffectTreeExecutor(state, Registry);
            string root = engine.CreateRoot(EffectSpec.Create(CityStyleSpecialActionEffectTypeIds.GrantMainActions, args, 1));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
            Assert.That(engine.GetNode(root).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(budget.ValidateCanSpend(state, 1, "deploy").IsValid, Is.True);
            Assert.That(budget.ValidateCanSpend(state, 1, "dispatch").IsValid, Is.True);
            Assert.That(budget.ValidateCanSpend(state, 1, "build").IsValid, Is.False);
            Assert.That(CityStyleSpecialActionEffectExecutor.ValidateGrantArguments(Object("amount", NormalizedValue.CreateInteger(1),
                "allowedActionTypes", Strings(new[] { "deploy", "bogus" }))), Is.EqualTo("main_action_restriction_invalid"));
        }

        [Test]
        public void FormalCommercialRewardThenExecutesImmediateRestrictedActionBeforeLaterEffects()
        {
            var state = State(); state.FindPlayer(1).RemainingMainActionsThisTurn = 1;
            int gold = state.FindPlayer(1).Resources.GoldVoucher;
            string root = Body(state, Formal("lua/city_styles/city_style_core_commercial_area.special.lua", state));
            Assert.That(new EffectTreeExecutor(state, Registry).RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
            Assert.That(Open(state).CandidateIds, Is.EquivalentTo(new[] { "GoldVoucher", "Originium", "Iron", "OriginiumShard" })); Answer(state, "GoldVoucher");
            Assert.That(state.FindPlayer(1).Resources.GoldVoucher, Is.EqualTo(gold + 4));

            // 应进入即时主要行动选择，后续探针加分尚未执行，也不增加额外回合预算
            Assert.That(state.FindPlayer(1).Score, Is.Zero);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            var entry = Open(state);
            Assert.That(entry, Is.Not.Null);
            Assert.That(entry.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(entry.CandidateIds, Is.EquivalentTo(new[] { "deploy", "dispatch", "explore", "move_city", "build" }));

            state = Recover(state, "商业区奖励已获待执行即时主要行动");
            Answer(state, "deploy");
            Answer(state, Open(state).CandidateIds.First());

            Assert.That(state.EffectRuntime.InteractionRequests.Any(q => q.Status == "open"), Is.False);
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(state.FindPlayer(1).Score, Is.EqualTo(1));
            var probe = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == ResourceEffectTypeIds.GainScore);
            Assert.That(probe.Status, Is.EqualTo(EffectNodeStatus.Completed)); Assert.That(Number(probe.NormalizedResult, "amount"), Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).CompletedMainActionsThisTurn, Is.Zero);
            var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(Text(action.NormalizedResult, "outcome"), Is.EqualTo("completed")); Assert.That(Value(action.NormalizedResult, "executed").BooleanValue, Is.True);
        }
    }
}
