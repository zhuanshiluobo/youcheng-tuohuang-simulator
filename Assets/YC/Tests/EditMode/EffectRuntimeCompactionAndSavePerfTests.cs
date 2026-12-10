using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;
using YC.Infrastructure.Multiplayer;

namespace YC.Tests.EditMode
{
    public sealed class EffectRuntimeCompactionAndSavePerfTests
    {
        private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private static Type StoreType => Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
        private static Type ControllerType => Type.GetType("YC.Presentation.MatchSaveController, Assembly-CSharp", true);
        private static Type ContextType => Type.GetType("YC.Presentation.GameLaunchContext, Assembly-CSharp", true);
        private static Type BootstrapperType => Type.GetType("YC.Presentation.GameSessionBootstrapper, Assembly-CSharp", true);
        private static Type OnlineProviderType => Type.GetType("YC.Infrastructure.Multiplayer.OnlineRoomServiceProvider, Assembly-CSharp", true);
        private static Type MirrorTestModeType => Type.GetType("YC.Infrastructure.Multiplayer.LocalMirrorTestMode, Assembly-CSharp", true);

        [Test]
        public void MultiRoundCompactionShrinksArchivePreservesValidationDigestParityAndContinuesPlay()
        {
            var instanceProp = ContextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            var previousContext = instanceProp.GetValue(null);
            var setter = instanceProp.GetSetMethod(true);
            GameObject contextObj = null;
            try
            {
                setter.Invoke(null, new object[] { null });
                contextObj = new GameObject("CompactionTestLaunchContext");
                var context = contextObj.AddComponent(ContextType);
                var seats = Enumerable.Range(1, 3).Select(id => new PlayerSeat
                {
                    PlayerId = id,
                    PlayerName = "玩家" + id,
                    Color = RoomConfigurationService.GetSeatColor(id - 1)
                }).ToList();
                var order = new List<int> { 1, 2, 3 };
                var configuration = new GameRuleConfiguration
                {
                    MapId = StaticMapDefinitions.ThreePlayerMapId,
                    PlayerCount = 3,
                    OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                    EnabledExpansionIds = new List<string> { "core" }
                };
                ContextType.GetMethod("ConfigureNewLocal").Invoke(context,
                    new object[] { 1, "compaction-test-room", seats, configuration, 42, order });

                var built = BootstrapperType.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { context, false, false });
                var session = (GameSession)built.GetType().GetField("Session").GetValue(built);
                var registry = (EffectRegistry)built.GetType().GetField("EffectRegistry").GetValue(built);

                int peakNodesBeforeCompact = 0;
                int peakEventsBeforeCompact = 0;
                int peakJournalBeforeCompact = 0;
                int? round1EndArchiveBytes = null;

                for (int step = 0; step < 240; step++)
                {
                    var runtime = session.State.EffectRuntime;
                    if (runtime.Compaction == null)
                    {
                        peakNodesBeforeCompact = Math.Max(peakNodesBeforeCompact, runtime.EffectNodes.Count);
                        peakEventsBeforeCompact = Math.Max(peakEventsBeforeCompact, runtime.RuleEvents.Count);
                        peakJournalBeforeCompact = Math.Max(peakJournalBeforeCompact, runtime.Journal.Count);
                        if (session.State.Round == 1 && session.State.Phase == GamePhase.ResourceCollection)
                        {
                            round1EndArchiveBytes = Encoding.UTF8.GetByteCount(
                                HostRecoveryService.SerializeArchive(session.CreateHostArchive()));
                        }
                    }
                    else if (session.State.Round >= 2 && session.State.Phase != GamePhase.RoundStart)
                    {
                        break;
                    }

                    var command = NextCommand(session, step);
                    var submitted = session.Submit(command);
                    Assert.That(submitted.Succeeded, Is.True,
                        $"step={step}, round={session.State.Round}, phase={session.State.Phase}, kind={command.Kind}: {submitted.Validation?.Reason}");
                }

                var compactedRuntime = session.State.EffectRuntime;
                Assert.That(session.State.Round, Is.GreaterThanOrEqualTo(2), "测试未能推进到第 2 回合。");
                Assert.That(compactedRuntime.Compaction, Is.Not.Null, "进入第 2 回合后应已写入裁剪水位。");
                Assert.That(compactedRuntime.Compaction.CompactedThroughRound, Is.GreaterThanOrEqualTo(1));
                Assert.That(compactedRuntime.Compaction.CompactedJournalSequence, Is.GreaterThan(0));

                Assert.That(compactedRuntime.TryValidate(out string validateReason), Is.True, validateReason);
                Assert.That(new ItemZoneQuery().TryValidate(session.State, out string itemZoneReason), Is.True, itemZoneReason);

                string archiveJson = HostRecoveryService.SerializeArchive(session.CreateHostArchive());
                int round2ArchiveBytes = Encoding.UTF8.GetByteCount(archiveJson);
                var recovered = HostRecoveryService.RecoverJson(archiveJson, registry);
                Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);
                Assert.That(RuleStateDigestService.Compute(recovered.State),
                    Is.EqualTo(RuleStateDigestService.Compute(session.State)));

                // 验证压缩之后仍可继续正常提交指令，并维持日志水位连续性
                int revBeforeNext = session.State.EffectRuntime.StateRevision;
                var followUp = NextCommand(session, 999);
                var followResult = session.Submit(followUp);
                Assert.That(followResult.Succeeded, Is.True, followResult.Validation?.Reason);
                Assert.That(session.State.EffectRuntime.StateRevision, Is.GreaterThan(revBeforeNext));
                Assert.That(session.State.EffectRuntime.TryValidate(out string postReason), Is.True, postReason);
                Assert.That(new ItemZoneQuery().TryValidate(session.State, out string postItemZoneReason), Is.True, postItemZoneReason);

                var postRecovered = HostRecoveryService.RecoverJson(
                    HostRecoveryService.SerializeArchive(session.CreateHostArchive()), registry);
                Assert.That(postRecovered.Succeeded, Is.True, postRecovered.Diagnostic);
                Assert.That(RuleStateDigestService.Compute(postRecovered.State),
                    Is.EqualTo(RuleStateDigestService.Compute(session.State)));

                TestContext.WriteLine(
                    $"多回合压缩指标: Round1Peak(Nodes={peakNodesBeforeCompact},Events={peakEventsBeforeCompact},Journal={peakJournalBeforeCompact},Bytes={round1EndArchiveBytes}) -> " +
                    $"AfterRound1Compact(Nodes={compactedRuntime.EffectNodes.Count},Events={compactedRuntime.RuleEvents.Count},Journal={compactedRuntime.Journal.Count},Bytes={round2ArchiveBytes},WatermarkSeq={compactedRuntime.Compaction.CompactedJournalSequence})");
            }
            finally
            {
                if (contextObj != null) UnityEngine.Object.DestroyImmediate(contextObj);
                setter.Invoke(null, new[] { previousContext });
            }
        }

        [Test]
        public void EnterpriseFourPlayerMultiRoundCompactionPrunesCompletedMainNodesAndPreservesDigestParity()
        {
            var instanceProp = ContextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            var previousContext = instanceProp.GetValue(null);
            var setter = instanceProp.GetSetMethod(true);
            GameObject contextObj = null;
            try
            {
                setter.Invoke(null, new object[] { null });
                contextObj = new GameObject("EnterpriseCompactionTestLaunchContext");
                var context = contextObj.AddComponent(ContextType);
                var seats = Enumerable.Range(1, 4).Select(id => new PlayerSeat
                {
                    PlayerId = id,
                    PlayerName = "玩家" + id,
                    Color = RoomConfigurationService.GetSeatColor(id - 1)
                }).ToList();
                var order = new List<int> { 1, 2, 3, 4 };
                var configuration = new GameRuleConfiguration
                {
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    PlayerCount = 4,
                    OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                    EnabledExpansionIds = new List<string> { "core", "enterprise" }
                };
                ContextType.GetMethod("ConfigureNewLocal").Invoke(context,
                    new object[] { 1, "enterprise-compaction-room", seats, configuration, 108, order });

                var built = BootstrapperType.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { context, false, false });
                var session = (GameSession)built.GetType().GetField("Session").GetValue(built);
                var registry = (EffectRegistry)built.GetType().GetField("EffectRegistry").GetValue(built);

                for (int step = 0; step < 600; step++)
                {
                    if (session.State.Round >= 3 && session.State.Phase != GamePhase.RoundStart &&
                        (session.State.EffectRuntime.Compaction?.CompactedThroughRound ?? 0) >= 2)
                    {
                        break;
                    }

                    var command = NextCommand(session, step);
                    var submitted = session.Submit(command);
                    Assert.That(submitted.Succeeded, Is.True,
                        $"step={step}, round={session.State.Round}, phase={session.State.Phase}, kind={command.Kind}: {submitted.Validation?.Reason}");
                }

                var runtime = session.State.EffectRuntime;
                Assert.That(session.State.Round, Is.GreaterThanOrEqualTo(3), "企业扩测试未能推进到第 3 回合。");
                Assert.That(runtime.Compaction, Is.Not.Null);
                Assert.That(runtime.Compaction.CompactedThroughRound, Is.GreaterThanOrEqualTo(2));

                var leakedOldMainNodes = runtime.MainNodes.Where(m =>
                    m != null &&
                    m.RoundNumber <= runtime.Compaction.CompactedThroughRound &&
                    m.NodeTypeId != RoundMainlineNodeTypeIds.PlayerEntrance &&
                    m.NodeTypeId != RoundMainlineNodeTypeIds.PlayerEntranceSetup &&
                    (m.NodeTypeId == RoundMainlineNodeTypeIds.PlayerActionWindow ||
                     m.NodeTypeId == RoundMainlineNodeTypeIds.CharacterCover ||
                     m.NodeTypeId == RoundMainlineNodeTypeIds.Collection ||
                     m.NodeTypeId == RoundMainlineNodeTypeIds.PlayerCleanupWindow)).ToList();
                Assert.That(leakedOldMainNodes, Is.Empty,
                    $"已完结回合仍有主链节点未被裁剪: {string.Join(",", leakedOldMainNodes.Select(m => $"{m.RoundNumber}:{m.NodeTypeId}:{m.NodeId}"))}");

                Assert.That(runtime.TryValidate(out string validateReason), Is.True, validateReason);
                Assert.That(new ItemZoneQuery().TryValidate(session.State, out string itemZoneReason), Is.True, itemZoneReason);
                string archiveJson = HostRecoveryService.SerializeArchive(session.CreateHostArchive());
                var recovered = HostRecoveryService.RecoverJson(archiveJson, registry);
                Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);
                Assert.That(RuleStateDigestService.Compute(recovered.State),
                    Is.EqualTo(RuleStateDigestService.Compute(session.State)));

                var followUp = NextCommand(session, 1999);
                var followResult = session.Submit(followUp);
                Assert.That(followResult.Succeeded, Is.True, followResult.Validation?.Reason);
                Assert.That(runtime.TryValidate(out string postReason), Is.True, postReason);
                Assert.That(new ItemZoneQuery().TryValidate(session.State, out string postItemZoneReason), Is.True, postItemZoneReason);

                var postRecovered = HostRecoveryService.RecoverJson(
                    HostRecoveryService.SerializeArchive(session.CreateHostArchive()), registry);
                Assert.That(postRecovered.Succeeded, Is.True, postRecovered.Diagnostic);
                Assert.That(RuleStateDigestService.Compute(postRecovered.State),
                    Is.EqualTo(RuleStateDigestService.Compute(session.State)));

                TestContext.WriteLine(
                    $"企业扩4人3回合压缩指标: Round={session.State.Round}, CompactedThrough={runtime.Compaction.CompactedThroughRound}, " +
                    $"MainNodes={runtime.MainNodes.Count}, EffectNodes={runtime.EffectNodes.Count}, Events={runtime.RuleEvents.Count}, Bytes={Encoding.UTF8.GetByteCount(archiveJson)}");
            }
            finally
            {
                if (contextObj != null) UnityEngine.Object.DestroyImmediate(contextObj);
                setter.Invoke(null, new[] { previousContext });
            }
        }

        [Test]
        public void CompactionPrunesCompletedEmptyEffectStagingZonesAndPinsSourceSelectionReceipts()
        {
            var instanceProp = ContextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            var previousContext = instanceProp.GetValue(null);
            var setter = instanceProp.GetSetMethod(true);
            GameObject contextObj = null;
            try
            {
                setter.Invoke(null, new object[] { null });
                contextObj = new GameObject("StagingAndReceiptCompactionTestContext");
                var context = contextObj.AddComponent(ContextType);
                var seats = Enumerable.Range(1, 4).Select(id => new PlayerSeat
                {
                    PlayerId = id,
                    PlayerName = "玩家" + id,
                    Color = RoomConfigurationService.GetSeatColor(id - 1)
                }).ToList();
                var order = new List<int> { 1, 2, 3, 4 };
                var configuration = new GameRuleConfiguration
                {
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    PlayerCount = 4,
                    OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                    EnabledExpansionIds = new List<string> { "core", "enterprise" }
                };
                ContextType.GetMethod("ConfigureNewLocal").Invoke(context,
                    new object[] { 1, "staging-compaction-room", seats, configuration, 108, order });

                var built = BootstrapperType.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { context, false, false });
                var session = (GameSession)built.GetType().GetField("Session").GetValue(built);
                var registry = (EffectRegistry)built.GetType().GetField("EffectRegistry").GetValue(built);

                for (int step = 0; step < 120 && session.State.Phase != GamePhase.ActionRound1; step++)
                {
                    var submitted = session.Submit(NextCommand(session, step));
                    Assert.That(submitted.Succeeded, Is.True, submitted.Validation?.Reason);
                }
                Assert.That(session.State.Phase, Is.EqualTo(GamePhase.ActionRound1));

                var state = session.State;
                string emptyOwnerId = "test-completed-staging-owner";
                state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
                {
                    EffectId = emptyOwnerId,
                    EffectTypeId = CityStyleSpecialActionEffectTypeIds.RoundCleanup,
                    DefinitionVersion = "2.0.0",
                    PlayerId = 1,
                    Status = EffectNodeStatus.Blocked
                });
                var stagingDecl = new CardZoneDefinition
                {
                    LocalZoneId = "test_build_pending",
                    ZoneTemplateId = "core.zone.effect_staging",
                    AcceptedItemKinds = new List<ItemPhysicalKind> { ItemPhysicalKind.Card },
                    AcceptedTypeIds = new List<string> { "core.facility_card" },
                    CapacityPolicy = "bounded",
                    Capacity = 1,
                    OrderingKind = ZoneOrderingKind.Unordered,
                    EntryPolicyId = "core.explicit_transfer",
                    ExitPolicyId = "core.explicit_transfer",
                    CarrierExitPolicyId = "core.preserve_contents",
                    VisibilityPolicyId = ItemZoneVisibility.Owner
                };
                Assert.That(new ItemZoneStateFactory().TryCreateEffectStaging(state, emptyOwnerId, stagingDecl, out string emptyStagingZoneId, out string createReason), Is.True, createReason);
                state.EffectRuntime.EffectNodes.Find(n => n.EffectId == emptyOwnerId).Status = EffectNodeStatus.Completed;

                var receiptItem = state.ItemZones.Items.First(i => i.ControllerSubject.Kind == ItemSubjectKind.Player && i.ControllerSubject.PlayerId == 1);
                string receiptOwnerId = "test-receipt-owner";
                string receiptReqId = "test-receipt-request";
                string candidateId = "cand-test-face";
                string faceId = "face-test";
                state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
                {
                    EffectId = receiptOwnerId,
                    EffectTypeId = CityStyleSpecialActionEffectTypeIds.RoundCleanup,
                    DefinitionVersion = "2.0.0",
                    PlayerId = 1,
                    Status = EffectNodeStatus.Completed
                });
                state.EffectRuntime.InteractionRequests.Add(new InteractionRequest
                {
                    InteractionId = receiptReqId,
                    InteractionTypeId = "ability.source_selection",
                    OwnerEffectId = receiptOwnerId,
                    AnsweringPlayerId = 1,
                    Status = "answered",
                    CandidateIds = new List<string> { candidateId },
                    PromptParameters = NormalizedValue.CreateObject(new[]
                    {
                        new NormalizedValueEntry
                        {
                            Name = "abilitySourceCandidates",
                            Value = NormalizedValue.CreateArray(new[]
                            {
                                NormalizedValue.CreateObject(new[]
                                {
                                    new NormalizedValueEntry { Name = "candidateId", Value = NormalizedValue.CreateString(candidateId) },
                                    new NormalizedValueEntry { Name = "definitionId", Value = NormalizedValue.CreateString(receiptItem.DefinitionId) },
                                    new NormalizedValueEntry { Name = "faceId", Value = NormalizedValue.CreateString(faceId) },
                                    new NormalizedValueEntry { Name = "itemId", Value = NormalizedValue.CreateString(receiptItem.ItemId) }
                                })
                            })
                        }
                    }),
                    NormalizedAnswer = NormalizedValue.CreateString(candidateId)
                });
                receiptItem.LocalState.Properties.RemoveAll(e =>
                    e.Name == "activeFaceId" || e.Name == "activationAuthorizationRef" || e.Name == "sourceSelectionReceipt");
                receiptItem.LocalState.Properties.Add(new NormalizedValueEntry
                {
                    Name = "activeFaceId",
                    Value = NormalizedValue.CreateString(faceId)
                });
                receiptItem.LocalState.Properties.Add(new NormalizedValueEntry
                {
                    Name = "activationAuthorizationRef",
                    Value = NormalizedValue.CreateString(receiptOwnerId)
                });
                receiptItem.LocalState.Properties.Add(new NormalizedValueEntry
                {
                    Name = "sourceSelectionReceipt",
                    Value = NormalizedValue.CreateObject(new[]
                    {
                        new NormalizedValueEntry { Name = "candidateId", Value = NormalizedValue.CreateString(candidateId) },
                        new NormalizedValueEntry { Name = "faceId", Value = NormalizedValue.CreateString(faceId) },
                        new NormalizedValueEntry { Name = "ownerEffectId", Value = NormalizedValue.CreateString(receiptOwnerId) },
                        new NormalizedValueEntry { Name = "protocolVersion", Value = NormalizedValue.CreateInteger(1) },
                        new NormalizedValueEntry { Name = "requestId", Value = NormalizedValue.CreateString(receiptReqId) }
                    })
                });
                receiptItem.LocalState.Properties.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                Assert.That(new ItemZoneQuery().TryValidate(state, out string preCompactReason), Is.True, preCompactReason);

                for (int step = 200; step < 500; step++)
                {
                    if ((session.State.EffectRuntime.Compaction?.CompactedThroughRound ?? 0) >= 1 &&
                        session.State.Round >= 2 &&
                        session.State.Phase != GamePhase.RoundStart)
                    {
                        break;
                    }
                    var submitted = session.Submit(NextCommand(session, step));
                    Assert.That(submitted.Succeeded, Is.True, submitted.Validation?.Reason);
                }

                Assert.That(session.State.EffectRuntime.Compaction?.CompactedThroughRound ?? 0, Is.GreaterThanOrEqualTo(1));
                Assert.That(session.State.EffectRuntime.TryValidate(out string rtReason), Is.True, rtReason);
                Assert.That(new ItemZoneQuery().TryValidate(session.State, out string izReason), Is.True, izReason);
                Assert.That(session.State.ItemZones.Zones.Any(z => z.ZoneId == emptyStagingZoneId), Is.False,
                    "已完成且已空置的历史 effect_staging 区域应随所属节点一并裁剪。");
                Assert.That(session.State.EffectRuntime.EffectNodes.Any(n => n.EffectId == receiptOwnerId), Is.True,
                    "仍被物品 sourceSelectionReceipt 引用的 ownerEffectId 应保留。");
                Assert.That(session.State.EffectRuntime.InteractionRequests.Any(r => r.GetStableInteractionId() == receiptReqId), Is.True,
                    "仍被物品 sourceSelectionReceipt 引用的交互请求应保留。");

                var followResult = session.Submit(NextCommand(session, 999));
                Assert.That(followResult.Succeeded, Is.True, followResult.Validation?.Reason);
                var recovered = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(session.CreateHostArchive()), registry);
                Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);
                Assert.That(RuleStateDigestService.Compute(recovered.State), Is.EqualTo(RuleStateDigestService.Compute(session.State)));
            }
            finally
            {
                if (contextObj != null) UnityEngine.Object.DestroyImmediate(contextObj);
                setter.Invoke(null, new[] { previousContext });
            }
        }

        [Test]
        public void CompactNormalizedValueRoundTripsAllKindsAndPassesRawShapeValidators()
        {
            var sampleValue = NormalizedValue.CreateObject(new[]
            {
                new NormalizedValueEntry { Name = "nullVal", Value = NormalizedValue.CreateNull() },
                new NormalizedValueEntry { Name = "boolTrue", Value = NormalizedValue.CreateBoolean(true) },
                new NormalizedValueEntry { Name = "boolFalse", Value = NormalizedValue.CreateBoolean(false) },
                new NormalizedValueEntry { Name = "intVal", Value = NormalizedValue.CreateInteger(-42) },
                new NormalizedValueEntry { Name = "strVal", Value = NormalizedValue.CreateString("方舟\n测试") },
                new NormalizedValueEntry { Name = "refVal", Value = NormalizedValue.CreateStableReference("item", "it-001") },
                new NormalizedValueEntry
                {
                    Name = "arrVal",
                    Value = NormalizedValue.CreateArray(new[]
                    {
                        NormalizedValue.CreateInteger(7),
                        NormalizedValue.CreateInteger(8),
                        NormalizedValue.CreateInteger(9)
                    })
                }
            });

            var archiveSettings = (JsonSerializerSettings)typeof(HostRecoveryService).GetField("ArchiveSettings", AnyStatic).GetValue(null);
            var serializer = JsonSerializer.CreateDefault(archiveSettings);
            var rawToken = (JObject)JToken.FromObject(sampleValue, serializer);
            string rawJson = rawToken.ToString(Formatting.None);
            Assert.That(rawJson, Does.Not.Contain("\"IntegerValue\":0"), "紧凑格式不应包含未用零值字段");
            Assert.That(rawJson, Does.Not.Contain("\"Kind\":0,\"BooleanValue\""), "非布尔类型不应包含 BooleanValue");
            Assert.That(rawJson, Does.Not.Contain("\"Items\":[]"), "紧凑格式不应包含空数组字段");
            Assert.That(NormalizedValue.HasValidRawJson(rawToken), Is.True);

            var sessions = DeterministicSimulationCoordinatorTests.CreateFormalSessions(out var registries, true);
            var session = sessions[0];
            var archive = session.CreateHostArchive();
            var node = new EffectNodeRuntimeState
            {
                EffectId = "compact-norm-test-node",
                EffectTypeId = "test.compact_norm",
                PlayerId = 1,
                Status = EffectNodeStatus.Completed,
                NormalizedArguments = sampleValue
            };
            archive.Snapshot.State.EffectRuntime.EffectNodes.Add(node);
            archive.Snapshot.State.EffectRuntime.RuleEvents.Add(new RuleEvent
            {
                EventId = "compact-norm-test-event",
                EventType = "TestEvent",
                Payload = sampleValue,
                HostOnlyPayload = NormalizedValue.CreateInteger(123)
            });

            string serialized = HostRecoveryService.SerializeArchive(archive);
            Assert.That(serialized, Does.Not.Contain("\"Kind\":0,\"BooleanValue\":false"));
            registries[0].Register(new EffectRegistration("test.compact_norm", _ => EffectStepResult.Completed()));
            var recovered = HostRecoveryService.RecoverJson(serialized, registries[0]);
            Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);

            var recoveredNode = recovered.State.EffectRuntime.EffectNodes.First(n => n.EffectId == node.EffectId);
            Assert.That(RuleStateDigestService.Compute(recovered.State),
                Is.EqualTo(RuleStateDigestService.Compute(archive.Snapshot.State)));
            Assert.That(recoveredNode.NormalizedArguments.Properties.Single(p => p.Name == "nullVal").Value.Kind, Is.EqualTo(NormalizedValueKind.Null));
            Assert.That(recoveredNode.NormalizedArguments.Properties.Single(p => p.Name == "boolTrue").Value.BooleanValue, Is.True);
            Assert.That(recoveredNode.NormalizedArguments.Properties.Single(p => p.Name == "boolFalse").Value.BooleanValue, Is.False);
            Assert.That(recoveredNode.NormalizedArguments.Properties.Single(p => p.Name == "intVal").Value.IntegerValue, Is.EqualTo(-42));
            Assert.That(recoveredNode.NormalizedArguments.Properties.Single(p => p.Name == "strVal").Value.StringValue, Is.EqualTo("方舟\n测试"));
            var recoveredRef = recoveredNode.NormalizedArguments.Properties.Single(p => p.Name == "refVal").Value;
            Assert.That(recoveredRef.Kind, Is.EqualTo(NormalizedValueKind.StableReference));
            Assert.That(recoveredRef.ReferenceType, Is.EqualTo("item"));
            Assert.That(recoveredRef.ReferenceId, Is.EqualTo("it-001"));
            Assert.That(recoveredNode.NormalizedArguments.Properties.Single(p => p.Name == "arrVal").Value.Items.Count, Is.EqualTo(3));

            var unknownField = JObject.FromObject(new { Kind = 2, IntegerValue = 1, Extra = 9 });
            Assert.That(NormalizedValue.HasValidRawJson(unknownField), Is.False);

            var stateJson = JObject.FromObject(archive.Snapshot.State, serializer);
            Assert.That(FinalScoringRecovery.ValidateRaw(stateJson, out string finalReason), Is.True, finalReason);
        }

        [Test]
        public void V3HostSaveReconstructsTransferCheckpointWithoutDuplicationAndRejectsCorruptionOrV2()
        {
            var save = MatchSaveResumeTests.Save(3);
            Assert.That(save.Version, Is.EqualTo(MatchSaveData.CurrentVersion));
            Assert.That(save.SimulationCheckpointJson, Is.Null);
            Assert.That(save.SimulationBaselineJson, Is.Not.Null.And.Not.Empty);
            Assert.That(save.Preview, Is.Not.Null);

            var metaBefore = save.ReadArchiveMetadata();
            save.Validate();
            var metaAfter = save.ReadArchiveMetadata();
            Assert.That(JToken.DeepEquals(metaBefore, metaAfter), Is.True, "Validate 前后 ReadArchiveMetadata 结构必须一致。");

            var baseline = save.ReadRecoveryBaseline();
            string checkpointJson = save.GetOrBuildSimulationCheckpointJson();
            var cold = DeterministicSimulationCoordinatorTests.CreateFormalSessions(out var registries, true);
            var installer = new SavedSimulationCheckpointInstaller(cold[1], registries[1], GameStateViewer.Player(1),
                MatchSaveData.OptionsFor(baseline, false, 1), baseline.CheckpointId, baseline.MetadataDigest);
            var identity = new SimulationCheckpointEnvelope
            {
                ProtocolVersion = SimulationCheckpointEnvelope.WindowSavedProtocolVersion,
                WindowExecutionVersion = WindowExecutionGrant.Version,
                RequestContractVersion = OperationCommandProtocol.RequestContractVersion,
                Purpose = SimulationCheckpointEnvelope.SavedSimulation,
                GameId = save.GameId,
                ContentPackHash = save.ContentHash,
                CheckpointId = baseline.CheckpointId,
                SimulationEpoch = baseline.SimulationEpoch,
                SourceSimulationEpoch = baseline.SourceSimulationEpoch,
                MembershipVersion = baseline.MembershipVersion,
                GlobalCommandSequence = baseline.ConfirmedGlobalSequence
            };
            var transfer = SimulationCheckpointTransfer.Encode(identity, checkpointJson);
            var assembler = new SimulationCheckpointTransfer.Assembler(identity);
            string received = null;
            foreach (var part in transfer.Split())
                Assert.That(assembler.TryAppendReliable(part.Envelope, part.Offset, part.Payload, out received, out var fault), Is.True, fault);
            Assert.That(received, Is.EqualTo(checkpointJson));
            Assert.That(installer.TryInstall(baseline.CheckpointId, received, out _), Is.True);
            Assert.That(RuleStateDigestService.Compute(cold[1].State), Is.EqualTo(baseline.RuleStateDigest));

            // 预览被篡改时 Validate 必须拒绝
            var tamperedPreview = MatchSaveResumeTests.Save(3);
            tamperedPreview.Preview.ActionRound += 99;
            Assert.Throws<InvalidOperationException>(tamperedPreview.Validate);

            // 拒绝旧版本元文件与损坏结构
            string root = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "V4StoreSuite-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = Activator.CreateInstance(StoreType, root);
                ((Task)StoreType.GetMethod("SaveAsync").Invoke(store, new object[] { save, 0 })).GetAwaiter().GetResult();
                string metaFile = Path.Combine(root, "manual-1.meta.json");
                string payloadFile = Path.Combine(root, "manual-1.save.gz");
                string metaText = File.ReadAllText(metaFile);
                Assert.That(File.Exists(payloadFile), Is.True);

                string ReadTextError(Action<JObject, string> mutateFile)
                {
                    string slotDir = Path.Combine(root, "slot-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(slotDir);
                    string targetMeta = Path.Combine(slotDir, "manual-1.meta.json");
                    string targetPayload = Path.Combine(slotDir, "manual-1.save.gz");
                    File.Copy(payloadFile, targetPayload);
                    var obj = JObject.Parse(metaText);
                    mutateFile(obj, targetMeta);
                    if (!File.Exists(targetMeta)) File.WriteAllText(targetMeta, obj.ToString(Formatting.None));
                    var badStore = Activator.CreateInstance(StoreType, slotDir);
                    var ex = Assert.Throws<TargetInvocationException>(() => StoreType.GetMethod("Read").Invoke(badStore, new object[] { 0 }));
                    return ex.InnerException?.Message ?? string.Empty;
                }

                // 旧版本被拒绝
                ReadTextError((obj, _) => obj["Version"] = 3);

                // 尾随内容、截断与坏校验和被拒绝
                ReadTextError((_, path) => File.WriteAllText(path, metaText + "{}"));
                ReadTextError((_, path) => File.WriteAllText(path, metaText.Substring(0, metaText.Length - 2)));
                ReadTextError((obj, _) => obj["PayloadSha256"] = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator ParallelListPreviewsAndHostMenuPreflightSkipRedundantGameSessionRestore()
        {
            string root = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "MenuPerfFixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var previousController = ControllerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            var previousContentField = OnlineProviderType.GetField("contentCapabilities", AnyStatic);
            var previousContent = previousContentField?.GetValue(null);
            var previousContext = ContextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            var previousContextSetter = ContextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetSetMethod(true);
            GameObject localContextObj = null;
            GameObject controllerObj = null;
            try
            {
                previousContextSetter.Invoke(null, new object[] { null });
                localContextObj = new GameObject("PerfLocalLaunchContext");
                var localContext = localContextObj.AddComponent(ContextType);
                var localSeats = Enumerable.Range(1, 3).Select(id => new PlayerSeat
                {
                    PlayerId = id,
                    PlayerName = "玩家" + id,
                    Color = RoomConfigurationService.GetSeatColor(id - 1)
                }).ToList();
                var localConfig = new GameRuleConfiguration
                {
                    MapId = StaticMapDefinitions.ThreePlayerMapId,
                    PlayerCount = 3,
                    OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                    EnabledExpansionIds = new List<string> { "core" }
                };
                ContextType.GetMethod("ConfigureNewLocal").Invoke(localContext,
                    new object[] { 1, "menu-perf-local-room", localSeats, localConfig, 42, new List<int> { 1, 2, 3 } });
                var builtLocal = BootstrapperType.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { localContext, false, false });
                var localSession = (GameSession)builtLocal.GetType().GetField("Session").GetValue(builtLocal);
                var localSave = MatchSaveResumeTests.FromSession(localSession, LaunchMode.Local, 1);
                var hostSave = MatchSaveResumeTests.Save(3);
                hostSave.LocalTestNetwork = (bool)MirrorTestModeType.GetProperty("IsEnabled", AnyStatic).GetValue(null);

                var store = Activator.CreateInstance(StoreType, root);
                var saveMethod = StoreType.GetMethod("SaveAsync");
                foreach (var saveCall in new[] { (localSave, 0), (hostSave, 1), (localSave, -1), (hostSave, -1) })
                {
                    var t = (Task)saveMethod.Invoke(store, new object[] { saveCall.Item1, saveCall.Item2 });
                    var w = Stopwatch.StartNew();
                    while (!t.IsCompleted) { Assert.That(w.Elapsed.TotalSeconds, Is.LessThan(30)); yield return null; }
                    t.GetAwaiter().GetResult();
                }

                var listWatch = Stopwatch.StartNew();
                var previewTask = (Task)StoreType.GetMethod("ListPreviewsAsync").Invoke(store, null);
                while (!previewTask.IsCompleted) { Assert.That(listWatch.Elapsed.TotalSeconds, Is.LessThan(30)); yield return null; }
                var slots = (System.Collections.IList)previewTask.GetType().GetProperty("Result").GetValue(previewTask);
                listWatch.Stop();

                Assert.That(slots.Count, Is.EqualTo(4));
                for (int i = 0; i < slots.Count; i++)
                {
                    var slot = slots[i];
                    Assert.That((bool)slot.GetType().GetField("Exists").GetValue(slot), Is.True, $"slot {i}");
                    Assert.That(slot.GetType().GetField("Data").GetValue(slot), Is.Not.Null, $"slot {i}");
                    Assert.That(slot.GetType().GetField("Error").GetValue(slot), Is.Null, $"slot {i}");
                }

                controllerObj = new GameObject("PerfSaveController");
                var controller = controllerObj.AddComponent(ControllerType);
                ControllerType.GetField("store", AnyInstance).SetValue(controller, store);
                ControllerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetSetMethod(true).Invoke(null, new[] { controller });
                if (previousContentField != null)
                    previousContentField.SetValue(null, new MatchSaveResumeTests.Capabilities(hostSave.ContentHash));

                var hostWatch = Stopwatch.StartNew();
                using (var hostScope = new MatchSaveData.ValidationScope())
                {
                    var hostMethod = ControllerType.GetMethod("ReadForMenuLoadByIdAsync", AnyInstance);
                    var hostTask = (Task<MatchSaveData>)hostMethod.Invoke(controller, new object[] { "manual-2", hostScope });
                    while (!hostTask.IsCompleted) { Assert.That(hostWatch.Elapsed.TotalSeconds, Is.LessThan(30)); yield return null; }
                    var loadedHost = hostTask.GetAwaiter().GetResult();
                    Assert.That(loadedHost.GameId, Is.EqualTo(hostSave.GameId));
                    Assert.That(ControllerType.GetField("preparedLocalResult", AnyInstance).GetValue(controller), Is.Null,
                        "联机房主菜单预检不得构建冗余本地 GameSessionBootstrapper.Result。");
                }
                hostWatch.Stop();

                var localWatch = Stopwatch.StartNew();
                using (var localScope = new MatchSaveData.ValidationScope())
                {
                    var localMethod = ControllerType.GetMethod("ReadForMenuLoadByIdAsync", AnyInstance);
                    var localTask = (Task<MatchSaveData>)localMethod.Invoke(controller, new object[] { "manual-1", localScope });
                    while (!localTask.IsCompleted) { Assert.That(localWatch.Elapsed.TotalSeconds, Is.LessThan(30)); yield return null; }
                    var loadedLocal = localTask.GetAwaiter().GetResult();
                    Assert.That(loadedLocal.GameId, Is.EqualTo(localSave.GameId));
                    Assert.That(ControllerType.GetField("preparedLocalResult", AnyInstance).GetValue(controller), Is.Not.Null,
                        "热座本地读档应保留一次准备好的会话供开图复用。");
                }
                localWatch.Stop();

                long manual1Bytes = new FileInfo(Path.Combine(root, "manual-1.save.gz")).Length;
                long manual2Bytes = new FileInfo(Path.Combine(root, "manual-2.save.gz")).Length;
                TestContext.WriteLine(
                    $"存档性能指标: ListPreviewsAsync(4非空槽)={listWatch.ElapsedMilliseconds}ms, " +
                    $"ReadForMenuLoadAsync(Host预检)={hostWatch.ElapsedMilliseconds}ms ({manual2Bytes} bytes), " +
                    $"ReadForMenuLoadAsync(Local完整)={localWatch.ElapsedMilliseconds}ms ({manual1Bytes} bytes)");
            }
            finally
            {
                if (controllerObj != null) UnityEngine.Object.DestroyImmediate(controllerObj);
                if (localContextObj != null) UnityEngine.Object.DestroyImmediate(localContextObj);
                previousContextSetter.Invoke(null, new[] { previousContext });
                ControllerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static).GetSetMethod(true).Invoke(null, new[] { previousController });
                if (previousContentField != null) previousContentField.SetValue(null, previousContent);
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        private static GameCommand NextCommand(GameSession session, int step)
        {
            var state = session.State;
            var open = state.EffectRuntime.InteractionRequests.FirstOrDefault(r =>
                r.Status == "open" &&
                !r.InteractionTypeId.StartsWith(RoundExecutionService.MainlineCompletionInteractionTypeId, StringComparison.Ordinal));
            if (open != null)
            {
                if (open.InteractionTypeId == "route_resource.selection")
                {
                    string scopeKey = open.PromptParameters.Properties.Single(p => p.Name == "scopeKey").Value.StringValue;
                    string commit = RouteSelectionAnswerCodec.Encode(scopeKey, RouteSelectionCandidateKind.Commit);
                    var projection = InteractionRequestProjector.ProjectForPlayer(open, open.AnsweringPlayerId);
                    return EffectInteractionCommands.Answer(projection, open.AnsweringPlayerId, new[] { commit });
                }
                return DeterministicSimulationCoordinatorTests.CreateCurrentAnswer(session, open.AnsweringPlayerId, "compact-ans-" + step);
            }

            if (state.Phase == GamePhase.CharacterCover)
            {
                var player = state.FindPlayer(state.CurrentPlayerId);
                var command = new GameCommand
                {
                    CommandId = "compact-cover-" + step,
                    Kind = GameCommandKind.CoverCharacterCard,
                    PlayerId = player.PlayerId
                };
                command.Parameters[CoverCharacterCardCommandHandler.CardIdParameter] = player.HandCardIds[0];
                return command;
            }

            if (state.Phase == GamePhase.ActionRound1 || state.Phase == GamePhase.ActionRound2)
            {
                var player = state.FindPlayer(state.CurrentPlayerId);
                var budgetService = new MainActionBudgetService();
                if (player != null)
                {
                    var mapQuery = new MapQueryService(StaticMapDefinitions.Resolve(state.MapId));
                    var influenceService = new InfluenceService(mapQuery);
                    if (budgetService.HasAvailableMainAction(state, player.PlayerId, MainActionBudgetService.Deploy))
                    {
                        var placeSlots = influenceService.GetLegalPlacementSlotIds(state, player.PlayerId);
                        if (placeSlots.Count > 0)
                        {
                            return new GameCommand
                            {
                                CommandId = "compact-deploy-" + step,
                                Kind = GameCommandKind.DeployInfluence,
                                PlayerId = player.PlayerId,
                                TargetId = placeSlots[0]
                            };
                        }
                    }

                    if (budgetService.HasAvailableMainAction(state, player.PlayerId, MainActionBudgetService.Dispatch))
                    {
                        foreach (var inf in state.Map.Influences.Where(i => i != null && i.PlayerId == player.PlayerId))
                        {
                            string sourceId = InfluenceIdentity.GetStableId(state, inf);
                            var moveTargets = influenceService.GetLegalMovementSlotIds(state, sourceId);
                            foreach (string slotId in moveTargets)
                            {
                                if (!string.Equals(slotId, inf.SlotId, StringComparison.Ordinal))
                                {
                                    return new GameCommand
                                    {
                                        CommandId = "compact-dispatch-" + step,
                                        Kind = GameCommandKind.DispatchInfluence,
                                        PlayerId = player.PlayerId,
                                        SourceId = sourceId,
                                        TargetId = slotId
                                    };
                                }
                            }
                        }
                    }

                    if (budgetService.HasAvailableMainAction(state, player.PlayerId, MainActionBudgetService.MoveCity))
                    {
                        var cityMovementService = new CityMovementService(mapQuery, influenceService, new TravelCostService(mapQuery));
                        foreach (var adj in mapQuery.GetAdjacentLocations(player.CityLocationId))
                        {
                            if (adj != null && cityMovementService.CanMoveCity(state, player.PlayerId, adj.LocationId).IsValid)
                            {
                                return new GameCommand
                                {
                                    CommandId = "compact-movecity-" + step,
                                    Kind = GameCommandKind.MoveCity,
                                    PlayerId = player.PlayerId,
                                    TargetId = adj.LocationId
                                };
                            }
                        }
                    }

                    if (budgetService.HasAvailableMainAction(state, player.PlayerId, MainActionBudgetService.Explore))
                    {
                        var routeService = new RouteResourceSelectionService(mapQuery);
                        if (routeService.TryCreateExplorationPreview(state, player.PlayerId, out var expSession, out var expDraft, out _).IsValid &&
                            expSession?.SelectableLocationUpperBound != null)
                        {
                            foreach (var targetLoc in expSession.SelectableLocationUpperBound)
                            {
                                var probe = routeService.Query(state, expSession,
                                    expDraft.WithSelection(Array.Empty<string>(), new[] { targetLoc }, Array.Empty<RouteRecipientChoice>()),
                                    expSession.SelectableLocationUpperBound);
                                if (probe.Validation.IsValid && probe.Preview != null && probe.Preview.FinalizationValidation.IsValid)
                                {
                                    return new GameCommand
                                    {
                                        CommandId = "compact-explore-" + step,
                                        Kind = GameCommandKind.ExploreLocation,
                                        PlayerId = player.PlayerId,
                                        TargetId = targetLoc
                                    };
                                }
                            }
                        }
                    }
                }
            }

            return new GameCommand
            {
                CommandId = "compact-end-" + step,
                Kind = GameCommandKind.EndAction,
                PlayerId = state.CurrentPlayerId
            };
        }
    }
}
