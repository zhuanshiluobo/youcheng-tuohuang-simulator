using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using YC.Domain.Effects;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode
{
    public sealed class MobilePerfAotAndLuaParityTests
    {
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        [Test]
        public void NativePlanCoversEffectRuntimeStateAndMatchesCloneCopyEquivalence()
        {
            var getNativePlan = typeof(GameStateCloneService).GetMethod("GetNativeStatePlan", AnyStatic);
            Assert.That(getNativePlan, Is.Not.Null);
            foreach (var dtoType in new[]
            {
                typeof(GameState),
                typeof(EffectRuntimeState),
                typeof(EffectNodeRuntimeState),
                typeof(RuleEvent),
                typeof(InteractionRequest),
                typeof(GameStateView),
                typeof(PlayerStateView),
                typeof(ItemInstanceState),
                typeof(ZoneInstanceState),
                typeof(ItemZoneStateView),
                typeof(ZoneStateView)
            })
            {
                Assert.That(getNativePlan.Invoke(null, new object[] { dtoType }), Is.Not.Null,
                    dtoType.FullName + " 应已纳入编译期 NativeStatePlan。");
            }

            var state = new GameState
            {
                GameId = "aot-runtime-parity",
                PreparationRuntime = new PreparationRuntimeState(),
                RuleConfiguration = new GameRuleConfiguration()
            };
            state.EffectRuntime.Compaction = new RuntimeCompactionWatermark
            {
                ProtocolVersion = 1,
                CompactedThroughRound = 2,
                CompactedJournalSequence = 10,
                CompactedJournalRevision = 5,
                CompactedJournalCommitId = "commit-5"
            };
            var append = typeof(EffectRuntimeState).GetMethod("AppendOwnedRuleJournal", AnyInstance);
            Assert.That(append, Is.Not.Null);
            append.Invoke(state.EffectRuntime, new object[]
            {
                new[]
                {
                    new RuleJournalEntry
                    {
                        CommitSequence = 11,
                        StateRevision = 6,
                        Kind = RuleJournalEntryKind.Commit,
                        CommandId = "cmd-1",
                        CommitId = "commit-6",
                        EntityId = "node-1",
                        Detail = "ok",
                        Payload = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "k", Value = NormalizedValue.CreateInteger(42) }
                        })
                    }
                }
            });
            state.EffectRuntime.StateRevision = 6;
            state.EffectRuntime.NextCommitSequence = 12;

            var cloned = GameStateCloneService.DeepClone(state);
            Assert.That(GameStateCloneService.AreEquivalent(state, cloned), Is.True);

            cloned.EffectRuntime.Journal.Add(new RuleJournalEntry
            {
                CommitSequence = 12,
                StateRevision = 7,
                Kind = RuleJournalEntryKind.Command,
                CommandId = "cmd-2",
                CommitId = "commit-7"
            });
            cloned.EffectRuntime.StateRevision = 7;
            cloned.EffectRuntime.NextCommitSequence = 13;
            Assert.That(GameStateCloneService.AreEquivalent(state, cloned), Is.False);

            GameStateCloneService.CopyTo(state, cloned);
            Assert.That(GameStateCloneService.AreEquivalent(state, cloned), Is.True);
        }

        [Test]
        public void NativeHistoryDigestWritersMatchLegacyPathsByteForByte()
        {
            var states = new List<GameState>();

            var emptyState = new GameState { GameId = "digest-empty-compaction" };
            emptyState.Logs.Add(new GameLogEntry { Message = "应被根 Logs 排除的日志文本" });
            emptyState.EffectRuntime.PlayerOrderSnapshot.AddRange(new[] { 1, 2, 3 });
            emptyState.Decks.CharacterDeck.Values.Add("char-a");
            states.Add(emptyState);

            var richState = new GameState
            {
                GameId = "digest-rich-compaction",
                PreparationRuntime = new PreparationRuntimeState(),
                RuleConfiguration = new GameRuleConfiguration
                {
                    OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                    PlayerStageSchedulingMode = PlayerStageSchedulingMode.Concurrent
                },
                SetupRecipe = new GameSetupRecipe
                {
                    Preparation = new PreparationFlowPlan()
                }
            };
            richState.Players.Add(new PlayerState { PlayerId = 1, Score = 15, CityLocationId = "loc-1" });
            richState.Logs.Add(new GameLogEntry { Message = "另一条日志" });
            richState.EffectRuntime.Compaction = new RuntimeCompactionWatermark
            {
                ProtocolVersion = 1,
                CompactedThroughRound = 1,
                CompactedJournalSequence = 4,
                CompactedJournalRevision = 2,
                CompactedJournalCommitId = "c2"
            };
            var resetCompacted = typeof(EffectRuntimeState).GetMethod("ResetCompactedJournal", AnyInstance);
            var append = typeof(EffectRuntimeState).GetMethod("AppendOwnedRuleJournal", AnyInstance);
            resetCompacted.Invoke(richState.EffectRuntime, new object[] { richState.EffectRuntime.Compaction });
            append.Invoke(richState.EffectRuntime, new object[]
            {
                new[]
                {
                    new RuleJournalEntry
                    {
                        CommitSequence = 5,
                        StateRevision = 3,
                        Kind = RuleJournalEntryKind.EffectNode,
                        CommandId = "c-5",
                        CommitId = "c3",
                        Payload = NormalizedValue.CreateString("混合文本😀")
                    }
                }
            });
            richState.EffectRuntime.StateRevision = 3;
            richState.EffectRuntime.NextCommitSequence = 6;
            states.Add(richState);

            var legacyMethod = typeof(RuleStateDigestService).GetMethod("UseLegacyDigestPathsForDiagnostics", AnyStatic);
            Assert.That(legacyMethod, Is.Not.Null);

            foreach (var state in states)
            {
                string actual = RuleStateDigestService.Compute(state);
                string expected;
                using ((IDisposable)legacyMethod.Invoke(null, null))
                    expected = RuleStateDigestService.Compute(state);
                Assert.That(actual, Is.EqualTo(expected), "GameId=" + state.GameId);
            }
        }

        [Test]
        public void DeferredGlobalContentMatchesEagerSnapshotAndSkipsUnusedProjection()
        {
            var registry = new EffectRegistry();
            var dispatcher = new LuaEffectEventDispatcher(registry);
            var state = new GameState { GameId = "deferred-content-parity" };
            state.Players.Add(new PlayerState { PlayerId = 1, Score = 5 });
            state.ItemZones = new ItemZoneRuntimeState();
            state.ItemZones.Zones.Add(new ZoneInstanceState
            {
                ZoneId = "zone-1",
                TemplateId = "core.zone.character_hand",
                LocalZoneId = "hand",
                OwnerPlayerId = 1,
                ParentKind = ZoneParentKind.Root,
                ParentId = "1"
            });
            state.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = "item-1",
                DefinitionId = "char.amiya",
                TypeId = "core.character_card",
                ZoneId = "zone-1",
                OwnerSubject = ItemSubjectRef.Player(1),
                ControllerSubject = ItemSubjectRef.Player(1)
            });

            string source = "return function(ctx) return { Effect.GainScore({ recipient = ctx.playerId, amount = 2 }) } end";
            var script = new LuaScriptDefinition("content.test", "ability.test", "handler.test", "1.0.0",
                source, LuaContentHasher.ComputeSha256(source));
            var def = new LuaHandlerDefinition("sub-1", "TestEvent", "", script);
            var handlerContext = new EffectEventHandlerContext(
                state,
                new RuleEvent { EventId = "ev-1", EventType = "TestEvent", PlayerId = 1, Payload = NormalizedValue.CreateNull() },
                new EffectNodeRuntimeState { EffectId = "node-1", PlayerId = 1 },
                null);

            var invokeMethod = typeof(LuaEffectEventDispatcher).GetMethod("Invoke", AnyInstance, null,
                new[] { typeof(LuaHandlerDefinition), typeof(EffectEventHandlerContext), typeof(bool) }, null);
            Assert.That(invokeMethod, Is.Not.Null);

            int unusedContent = 0;
            using (LuaEffectEventDispatcher.VerifyDeferredQuerySnapshotsForDiagnostics())
            using (GameStateCloneService.BeginTimingScope((phase, ticks) =>
            {
                if (phase == "lua.snapshot.deferred.unused_content") unusedContent++;
            }))
            {
                var specs = (IList<EffectSpec>)invokeMethod.Invoke(dispatcher, new object[] { def, handlerContext, false });
                Assert.That(specs.Count, Is.EqualTo(1));
                Assert.That(specs[0].EffectTypeId, Is.EqualTo("effect.score.gain"));
            }
            Assert.That(unusedContent, Is.EqualTo(1));

            // 哈希缓存也必须准确感知内容变更。
            string altered = source + " ";
            Assert.That(LuaContentHasher.ComputeSha256(altered), Is.Not.EqualTo(script.ContentHash));
        }
    }
}
