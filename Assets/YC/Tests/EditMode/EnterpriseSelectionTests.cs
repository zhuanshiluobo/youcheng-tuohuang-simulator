using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;
using YC.Infrastructure.Lua;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode
{
    public sealed class EnterpriseSelectionTests
    {
        [Test]
        public void InitialEnterpriseFrozenCandidatesProvideDetailsBeforePublicInstancesExist()
        {
            var core = System.Environment.GetEnvironmentVariable("YC_ENTERPRISE_UI_CORE") ??
                System.IO.Path.Combine(TestContext.CurrentContext.WorkDirectory, "Assets", "StreamingAssets", "Content", "core");
            var installed = YC.Infrastructure.Lua.ExternalContentPack.Load(core);
            var configuration = new YC.Domain.Rules.GameRuleConfiguration { PlayerCount = 3,
                EnabledExpansionIds = new System.Collections.Generic.List<string> { "core", "enterprise", "infected" } };
            var pack = installed.CreateActiveSnapshot(configuration);
            var definitions = YC.Infrastructure.Lua.LuaContentCatalog.CreateEnterpriseDefinitions(
                new YC.Domain.Effects.EffectRegistry(), pack.ActiveDefinitions, pack.GetScript);
            var identities = new[] { "infected.enterprise.rhodes_island", "infected.enterprise.maylander_foundation", "infected.enterprise.stonehoove_security" };
            var state = new GameState { GameId = "initial-enterprise-ui", CurrentPlayerId = 1,
                ContentPackHash = pack.ContentHash, RuleConfiguration = configuration,
                Players = new System.Collections.Generic.List<PlayerState> { new PlayerState { PlayerId = 1 }, new PlayerState { PlayerId = 2 } } };
            var request = new YC.Domain.State.InteractionRequest {
                InteractionId = "initial-enterprise-request", SourceNodeId = "enterprise-choice-node", OwnerEffectId = "setup-effect",
                InteractionTypeId = "setup.enterprise.choose", PromptKey = "enterprise.choose", AnsweringPlayerId = 1,
                Visibility = "owner", Status = "open", StateRevision = state.EffectRuntime.StateRevision,
                CandidateSetId = "frozen-enterprises", CandidateSetVersion = 1, MinSelections = 1, MaxSelections = 1,
                AnswerSchema = "candidate_ids", CandidateIds = new System.Collections.Generic.List<string> { "candidate-a", "candidate-b", "candidate-c" },
                PromptParameters = NormalizedValue.CreateObject(new[] { new NormalizedValueEntry {
                    Name = "candidateDefinitionIds", Value = NormalizedValue.CreateArray(System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(identities, NormalizedValue.CreateString))) } }) };
            state.EffectRuntime.InteractionRequests.Add(request);
            var visible = YC.Domain.State.GameStateViewProjector.ProjectForPlayer(state, 1);
            var projected = YC.Domain.Interactions.InteractionRequestProjector.ProjectForPlayer(request, 1);
            Assert.That(visible.ItemZones.Items, Is.Empty);
            var before = Newtonsoft.Json.JsonConvert.SerializeObject(state);
            var adapterType = System.Type.GetType("YC.Presentation.GameplayExpansionUi, Assembly-CSharp", true);
            var runtimeType = System.Type.GetType("YC.Presentation.ExternalContentRuntime, Assembly-CSharp", true);
            var coordinatorType = System.Type.GetType("YC.Presentation.EnterpriseInteractionUiCoordinator, Assembly-CSharp", true);
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var packField = runtimeType.GetField("pack", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var previousPack = packField.GetValue(null);
            try
            {
                packField.SetValue(null, installed);
                var adapter = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(adapterType);
                adapterType.GetField("getView", flags).SetValue(adapter, (System.Func<GameStateView>)(() => visible));
                adapterType.GetField("getPlayer", flags).SetValue(adapter, (System.Func<int>)(() => 1));
                adapterType.GetField("definitions", flags).SetValue(adapter, definitions);
                foreach (var name in new[] { "boards", "content" })
                    adapterType.GetField(name, flags).SetValue(adapter, System.Array.CreateInstance(adapterType.GetField(name, flags).FieldType.GetElementType(), 0));
                adapterType.GetField("copy", flags).SetValue(adapter, System.Activator.CreateInstance(adapterType.GetNestedType("GameplayCopy")));
                adapterType.GetField("levelAreas", flags).SetValue(adapter, new UnityEngine.Rect[6]);
                adapterType.GetField("enterpriseDetails", flags).SetValue(adapter, System.Activator.CreateInstance(adapterType.GetField("enterpriseDetails", flags).FieldType));
                adapterType.GetField("enterpriseDetailPack", flags).SetValue(adapter, pack);
                adapterType.GetField("enterpriseDetailInstalledPack", flags).SetValue(adapter, installed);
                adapterType.GetField("enterpriseDetailPackGameId", flags).SetValue(adapter, visible.GameId);
                adapterType.GetField("enterpriseDetailPackHash", flags).SetValue(adapter, visible.ContentPackHash);
                var coordinator = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(coordinatorType);
                coordinatorType.GetField("adapter", flags).SetValue(coordinator, adapter);
                coordinatorType.GetField("player", flags).SetValue(coordinator, (System.Func<int>)(() => 1));
                var projection = (EnterpriseSelectionProjection)coordinatorType.GetMethod("BuildProjection").Invoke(coordinator, new object[] { projected });
                Assert.That(projection.Targets.Length, Is.EqualTo(3));
                var context = new YC.Domain.Presentation.GameplayTextContext { Catalog = pack.Presentation, ContentHash = pack.Presentation.ContentHash,
                    Locale = pack.Presentation.Locale, ViewerPlayerId = 1, StateRevision = visible.StateRevision, VisibilityScopeId = visible.GameId + ":1" };
                var resolver = new YC.Application.Presentation.GameplayTextResolver(pack.Presentation);
                var consume = adapterType.GetMethod("ResolveEnterpriseDetails", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                for (int index = 0; index < projection.Targets.Length; index++)
                {
                    var target = projection.Targets[index];
                    Assert.That(target.Id, Is.EqualTo(request.CandidateIds[index]));
                    Assert.That(target.Details, Is.Not.Empty);
                    var expectedContext = new YC.Domain.Presentation.GameplayPresentationContext { Purpose = "enterprise_detail", SourceDefinitionId = identities[index],
                        SourceItemId = string.Empty, ViewerPlayerId = 1, StateRevision = visible.StateRevision,
                        Facts = NormalizedValue.CreateObject(new System.Collections.Generic.List<NormalizedValueEntry>()) };
                    Assert.That(pack.TryPresent(definitions.FindEnterprise(identities[index]).Presentation.DetailScript, expectedContext,
                        out var expected, out var code, out var diagnostic), Is.True, diagnostic);
                    Assert.That(target.Details.Length, Is.EqualTo(expected.Details.Count));
                    Assert.That(System.Linq.Enumerable.Select(target.Details, value => value.Key), Is.EqualTo(System.Linq.Enumerable.Select(expected.Details, value => value.Key)));
                    var document = (YC.Domain.Presentation.GameplayTextDocument)consume.Invoke(null, new object[] { target.Details,
                        (System.Func<YC.Domain.Presentation.GameplayTextRef, YC.Domain.Presentation.GameplayTextDocument>)(reference => resolver.Resolve(reference, context)) });
                    Assert.That(document.Runs.Count, Is.GreaterThan(0));
                    Assert.That(document.ToPlainText(), Is.Not.Empty);
                    var draft = new EnterpriseSelectionDraft(); draft.Refresh(projection); draft.Select(target.Id);
                    Assert.That(draft.TryBeginSubmit(out var intent), Is.True);
                    Assert.That(intent.CompanyId, Is.EqualTo(target.CompanyId));
                    Assert.That(intent.TargetId, Is.EqualTo(target.Id));
                }
                var untouchedKey = projection.Targets[0].Details[0].Key;
                projection.Targets[0].Details[0].Key = "mutated-return-only";
                var fresh = (EnterpriseSelectionProjection)coordinatorType.GetMethod("BuildProjection").Invoke(coordinator, new object[] { projected });
                Assert.That(fresh.Targets[0].Details[0].Key, Is.EqualTo(untouchedKey));
                Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(state), Is.EqualTo(before));
                var original = (EnterpriseBoardProjection)adapterType.GetMethod("ProjectBoard").Invoke(adapter,
                    new object[] { visible, request.CandidateIds[0], identities[0] });
                Assert.That(original.Details, Is.Empty, "没有授权候选请求的原只读入口不能读取未展示实例详情");
                var candidate = adapterType.GetMethod("ProjectCandidateBoard", flags);
                var mutations = new System.Action<YC.Domain.Interactions.InteractionRequestProjection>[] {
                    value => value.VisibleToViewer = false, value => value.AnsweringPlayerId = 2, value => value.Status = "closed",
                    value => value.CandidateSetVersion++, value => value.StateRevision++, value => value.InteractionTypeId = "enterprise.upgrade",
                    value => value.PromptParameters.Properties[0].Value.Items[0] = NormalizedValue.CreateString("enterprise.rhine_lab") };
                foreach (var mutate in mutations)
                {
                    var invalid = GameStateCloneService.DeepClone(projected); mutate(invalid);
                    var board = (EnterpriseBoardProjection)candidate.Invoke(adapter, new object[] { visible, request.CandidateIds[0], identities[0], invalid });
                    Assert.That(board.Details, Is.Empty);
                }
                foreach (var invalidView in new[] { YC.Domain.State.GameStateViewProjector.ProjectForPlayer(state, 2),
                    YC.Domain.State.GameStateViewProjector.ProjectForHost(state), YC.Domain.State.GameStateViewProjector.ProjectForSpectator(state) })
                    Assert.That(((EnterpriseBoardProjection)candidate.Invoke(adapter, new object[] { invalidView, request.CandidateIds[0], identities[0], projected })).Details, Is.Empty);
                Assert.That(((EnterpriseBoardProjection)candidate.Invoke(adapter, new object[] { visible, "not-a-candidate", identities[0], projected })).Details, Is.Empty);
                Assert.That(((EnterpriseBoardProjection)candidate.Invoke(adapter, new object[] { visible, request.CandidateIds[0], "enterprise.rhine_lab", projected })).Details, Is.Empty);
            }
            finally { packField.SetValue(null, previousPack); }
        }

        [Test]
        public void ExternalLogoUvAndCornerGeometryKeepSourceScale()
        {
            var type = System.Type.GetType("YC.Presentation.EnterpriseBoardCatalog, Assembly-CSharp", true);
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var map = type.GetMethod("MapLogoUv", flags);
            var source = new UnityEngine.Rect(.2f, .25f, .5f, .5f);
            var local = new UnityEngine.Rect(.1f, .7f, .3f, .2f);
            var mapped = (UnityEngine.Rect)map.Invoke(null, new object[] { source, local });
            Assert.That(mapped.x, Is.EqualTo(source.x + local.x * source.width).Within(.000001));
            Assert.That(mapped.y, Is.EqualTo(source.y + local.y * source.height).Within(.000001));
            Assert.That(mapped.width, Is.EqualTo(local.width * source.width).Within(.000001));
            Assert.That(mapped.height, Is.EqualTo(local.height * source.height).Within(.000001));
            var vertices = (UnityEngine.Vector2[])type.GetMethod("BuildLogoVertices", flags).Invoke(null,
                new object[] { new UnityEngine.Vector2(245, 249), .2f });
            Assert.That(vertices.Length, Is.EqualTo(5));
            Assert.That(vertices[0], Is.EqualTo(UnityEngine.Vector2.zero));
            Assert.That(vertices[2], Is.EqualTo(new UnityEngine.Vector2(245, 249)));
            foreach (var vertex in vertices)
            {
                Assert.That(vertex.x, Is.InRange(0f, 245f));
                Assert.That(vertex.y, Is.InRange(0f, 249f));
            }
            Assert.That(vertices[3].x, Is.GreaterThan(vertices[4].x));
            Assert.That(vertices[4].y, Is.LessThan(vertices[3].y));
            var validate = type.GetMethod("ValidCrop", flags);
            Assert.That(validate.Invoke(null, new object[] { local }), Is.EqualTo(true));
            foreach (var invalid in new[] { new UnityEngine.Rect(-.1f, 0, .2f, .2f), new UnityEngine.Rect(0, 0, 0, .2f),
                new UnityEngine.Rect(.9f, 0, .2f, .2f), new UnityEngine.Rect(0, float.NaN, .2f, .2f) })
                Assert.That(validate.Invoke(null, new object[] { invalid }), Is.EqualTo(false));
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator NativeFormalEnterpriseLogosCreateWithoutErrorsAndKeepCornerCrop()
        {
            // 在空测试场景中核实际运行时 Sprite 创建，不启动局内流程。
            UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);
            yield return new UnityEngine.TestTools.EnterPlayMode();
            Assert.That(UnityEngine.Application.isPlaying, Is.True);
            var type = System.Type.GetType("YC.Presentation.EnterpriseBoardCatalog, Assembly-CSharp", true);
            var source = UnityEditor.AssetDatabase.LoadAssetAtPath(
                "Assets/YC/Presentation/Enterprise/EnterpriseBoardCatalog.asset", type);
            Assert.That(source, Is.Not.Null);
            var catalog = UnityEngine.Object.Instantiate(source);
            var find = type.GetMethod("Find");
            var create = type.GetMethod("Logo");
            var identities = new[] { "infected.enterprise.rhodes_island", "infected.enterprise.maylander_foundation", "infected.enterprise.stonehoove_security" };
            var clipped = 0;
            try
            {
                foreach (var key in identities)
                {
                    var board = find.Invoke(catalog, new object[] { key });
                    Assert.That(board, Is.Not.Null, key);
                    var texture = (UnityEngine.Texture2D)board.GetType().GetField("texture").GetValue(board);
                    var crop = (UnityEngine.Rect)board.GetType().GetField("logoUv").GetValue(board);
                    var clip = (float)board.GetType().GetField("logoClipTopLeft").GetValue(board);
                    Assert.That(texture.width, Is.EqualTo(650), key);
                    Assert.That(texture.height, Is.EqualTo(1850), key);
                    var logo = (UnityEngine.Sprite)create.Invoke(catalog, new object[] { key });
                    Assert.That(logo, Is.Not.Null, key);
                    Assert.That(logo.texture, Is.SameAs(texture), key);
                    Assert.That(create.Invoke(catalog, new object[] { key }), Is.SameAs(logo), key);
                    Assert.That(logo.rect.x, Is.EqualTo(crop.x * texture.width).Within(.0002f), key);
                    Assert.That(logo.rect.y, Is.EqualTo(crop.y * texture.height).Within(.0002f), key);
                    Assert.That(logo.rect.width, Is.EqualTo(crop.width * texture.width).Within(.0002f), key);
                    Assert.That(logo.rect.height, Is.EqualTo(crop.height * texture.height).Within(.0002f), key);
                    var pixels = Array.ConvertAll(logo.vertices, vertex => vertex * logo.pixelsPerUnit + logo.pivot);
                    var uvs = logo.uv;
                    Assert.That(uvs.Length, Is.EqualTo(pixels.Length), key);
                    for (var i = 0; i < pixels.Length; i++)
                    {
                        var vertex = pixels[i];
                        Assert.That(vertex.x, Is.InRange(-.0001f, logo.rect.width + .0001f), key);
                        Assert.That(vertex.y, Is.InRange(-.0001f, logo.rect.height + .0001f), key);
                        Assert.That(uvs[i].x, Is.EqualTo((logo.rect.x + vertex.x) / texture.width).Within(.000001f), key);
                        Assert.That(uvs[i].y, Is.EqualTo((logo.rect.y + vertex.y) / texture.height).Within(.000001f), key);
                    }
                    if (clip > 0)
                    {
                        clipped++;
                        Assert.That(key, Is.EqualTo("infected.enterprise.maylander_foundation"));
                        Assert.That(pixels.Length, Is.EqualTo(5));
                        Assert.That(logo.triangles, Is.EqualTo(new ushort[] { 0, 1, 2, 0, 2, 3, 0, 3, 4 }));
                        var expected = new[] { UnityEngine.Vector2.zero, new UnityEngine.Vector2(logo.rect.width, 0),
                            logo.rect.size, new UnityEngine.Vector2(clip * logo.rect.width, logo.rect.height),
                            new UnityEngine.Vector2(0, (1 - clip) * logo.rect.height) };
                        for (var i = 0; i < pixels.Length; i++)
                            Assert.That(UnityEngine.Vector2.Distance(pixels[i], expected[i]), Is.LessThan(.0001f), key);
                        Assert.That(pixels[3].x, Is.GreaterThan(0));
                        Assert.That(pixels[4].y, Is.LessThan(logo.rect.height));
                    }
                    TestContext.Progress.WriteLine("正式Logo：" + key + "，纹理=" + texture.width + "×" + texture.height +
                        "，格式=" + texture.format + "，可读=" + texture.isReadable +
                        "，Sprite矩形=" + logo.rect + "，顶点=" + pixels.Length + "，角部裁切=" + clip);
                }
                Assert.That(clipped, Is.EqualTo(1));
                UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
            }
            finally { UnityEngine.Object.DestroyImmediate(catalog); }
            yield return null;
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
            yield return new UnityEngine.TestTools.ExitPlayMode();
        }

        private static EnterpriseSelectionProjection Projection(EnterpriseSelectionMode mode = EnterpriseSelectionMode.Company,
            string request = "a", int revision = 1) => new EnterpriseSelectionProjection
        {
            RequestId = request, Revision = revision, Mode = mode, SubmissionAvailable = true,
            Boards = new[] { new EnterpriseBoardProjection { Id = "board" } },
            Targets = new[] { new EnterpriseSelectionTarget { Id = "first", BoardId = "board", CompanyId = "company",
                DepartmentId = "department", EffectId = "special", Tier = 2, Available = true },
                new EnterpriseSelectionTarget { Id = "locked", BoardId = "board", CompanyId = "company-2",
                    DepartmentId = "department-2", EffectId = "special-2", Tier = 3, Available = false } }
        };

        [Test]
        public void RequiredEnterprisesStaySelectedAndStillNeedExplicitConfirmation()
        {
            var projection = Projection();
            projection.MinSelections = 2; projection.MaxSelections = 2;
            projection.Targets[1].Available = true;
            projection.RequiredTargetIds = new[] { "first" };
            var draft = new EnterpriseSelectionDraft();
            draft.Refresh(projection);
            Assert.That(draft.SelectedIds, Is.EqualTo(new[] { "first" }));
            Assert.That(draft.CanConfirm, Is.False);
            draft.Select("first");
            Assert.That(draft.SelectedIds, Is.EqualTo(new[] { "first" }));
            draft.Select("locked");
            Assert.That(draft.CanConfirm, Is.True);
            Assert.That(draft.TryBeginSubmit(out var intent), Is.True);
            Assert.That(intent.TargetIds, Is.EqualTo(new[] { "first", "locked" }));
            Assert.That(draft.Complete(intent), Is.True);
            draft.Refresh(projection);
            Assert.That(draft.SelectedIds, Is.EqualTo(new[] { "first", "locked" }));
        }

        [TestCase(EnterpriseSelectionMode.Company)] [TestCase(EnterpriseSelectionMode.Effect)]
        [TestCase(EnterpriseSelectionMode.InitialDepartment)] [TestCase(EnterpriseSelectionMode.SwitchDepartment)]
        public void Draft_PreservesStableSelectionButNeverConfirmsAnUnavailableTarget(EnterpriseSelectionMode mode)
        {
            var draft = new EnterpriseSelectionDraft(); var p = Projection(mode);
            draft.Refresh(p); Assert.That(draft.Select("first"),Is.True);
            draft.Inspect("locked"); Assert.That(draft.SelectedId,Is.EqualTo("first"));
            var next = Projection(mode,revision:2); Array.Reverse(next.Targets); draft.Refresh(next);
            Assert.That(draft.SelectedId,Is.EqualTo("first"));
            draft.Select("locked"); Assert.That(draft.CanConfirm,Is.False); Assert.That(draft.InspectedId,Is.EqualTo("locked"));
            draft.Select("first"); next = Projection(mode,revision:3); next.Targets = Array.Empty<EnterpriseSelectionTarget>();
            draft.Refresh(next); Assert.That(draft.SelectedId,Is.Null);
        }

        [Test] public void SharedDepartment_CurrentIsViewableButNotConfirmable_InitialMayHaveNoCurrent()
        {
            var draft = new EnterpriseSelectionDraft(); var p = Projection(EnterpriseSelectionMode.SwitchDepartment);
            p.CurrentDepartmentId = "department"; draft.Refresh(p);
            Assert.That(draft.Select("first"),Is.False); Assert.That(draft.InspectedId,Is.EqualTo("first"));
            p = Projection(EnterpriseSelectionMode.InitialDepartment); draft.Refresh(p);
            Assert.That(draft.Select("first"),Is.True);
        }

        [Test] public void Pending_DuplicateAndLateCompletionsCannotAffectNewRequest()
        {
            var draft = new EnterpriseSelectionDraft(); draft.Refresh(Projection()); draft.Select("first");
            Assert.That(draft.TryBeginSubmit(out var old),Is.True);
            Assert.That(draft.TryBeginSubmit(out _),Is.False); Assert.That(draft.Select("locked"),Is.False);
            draft.Refresh(Projection(request:"b")); draft.Select("first");
            Assert.That(draft.Complete(old),Is.False); Assert.That(draft.SelectedId,Is.EqualTo("first"));
            draft.TryBeginSubmit(out var current); Assert.That(draft.Complete(current),Is.True);
            Assert.That(draft.Complete(current),Is.False); Assert.That(draft.CanConfirm,Is.True);
        }

        [Test] public void MissingCapabilityAndOlderProjectionFailClosed()
        {
            var draft = new EnterpriseSelectionDraft(); var p = Projection(revision:5); p.SubmissionAvailable = false;
            draft.Refresh(p); draft.Select("first"); Assert.That(draft.TryBeginSubmit(out _),Is.False);
            Assert.That(draft.Refresh(Projection(revision:4)),Is.False); Assert.That(draft.CanConfirm,Is.False);
        }

        [Test] public void ProjectionMutationCannotRewriteDraftAndRemovedPendingTargetInvalidatesReply()
        {
            var p = Projection(); var draft = new EnterpriseSelectionDraft(); draft.Refresh(p); draft.Select("first");
            draft.TryBeginSubmit(out var intent);
            Assert.That(intent.CompanyId,Is.EqualTo("company")); Assert.That(intent.EffectId,Is.Null);
            Assert.That(intent.DepartmentId,Is.Null);
            p.RequestId="changed"; p.Targets[0].Available=false;
            Assert.That(draft.Projection.RequestId,Is.EqualTo("a")); Assert.That(draft.Selected.Available,Is.True);
            var next=Projection();next.Targets=Array.Empty<EnterpriseSelectionTarget>();draft.Refresh(next);
            Assert.That(draft.Complete(intent),Is.False);Assert.That(draft.IsPending,Is.False);
        }

        [TestCase(LuaDomainEffectTypeIds.UpgradeEnterprise)]
        [TestCase(LuaDomainEffectTypeIds.ActivateEnterpriseSpecial)]
        [TestCase(LuaDomainEffectTypeIds.SwitchDepartment)]
        public void HostCapabilityRejectsIncompleteInputWithoutApplyingRewards(string type)
        {
            var registry = new EffectRegistry(); GenericLuaEffectExecutor.Register(registry);
            var state = new GameState(); var executor = new EffectTreeExecutor(state,registry);
            var id = executor.CreateRoot(new EffectSpec(type)); var result = executor.RunUntilQuiescent();
            Assert.That(result.Faulted,Is.False); Assert.That(executor.GetNode(id).Status,Is.EqualTo(EffectNodeStatus.Failed));
            Assert.That(executor.GetNode(id).FailureReason,Is.Not.Empty);
            Assert.That(state.EffectRuntime.RuleEvents,Has.Count.EqualTo(1));
            Assert.That(state.EffectRuntime.RuleEvents[0].EventType,Is.EqualTo("EffectCompleted"));
            Assert.That(state.EffectRuntime.RuleEvents[0].Payload.Properties.Find(field => field.Name == "outcome").Value.StringValue,
                Is.EqualTo("failed"));
            Assert.That(state.Players,Is.Empty);
        }

        [Test]
        public void MountainStrategyThenTacticContinueOpensEnterpriseSpecialDialogThroughRouter()
        {
            var state = CreateMountainEnterpriseTestState(out var pack, out var registry, out var definitions);
            RunMountainLua(state, registry, pack, "lua/characters/mountain.strategy.lua");
            var strategyReq = state.EffectRuntime.InteractionRequests.Last(r => r.Status == "open");
            AnswerEffectRequest(state, registry, strategyReq, strategyReq.CandidateIds[0]);
            Assert.That(state.ItemZones.Items.Any(i => i.TypeId == "core.road_token"), Is.True);

            RunMountainLua(state, registry, pack, "lua/characters/mountain.tactic.lua");
            var confirmReq = state.EffectRuntime.InteractionRequests.Last(r => r.Status == "open");
            AnswerEffectRequest(state, registry, confirmReq, "continue");

            var specialReq = state.EffectRuntime.InteractionRequests.Last(r => r.Status == "open");
            Assert.That(specialReq.InteractionTypeId, Is.EqualTo("enterprise.special"));
            Assert.That(specialReq.CandidateIds, Is.Not.Empty);

            WithEnterpriseHudRouter(state, pack, definitions, new Dictionary<string, YC.Domain.Cards.CharacterModeContract>(),
                _ => { }, (router, coordinator, _, getDialog) =>
                {
                    var visible = VisibleInteractionRequestSource.Read(null, YC.Domain.State.GameStateViewProjector.ProjectForPlayer(state, 1), 1);
                    Assert.That(router.RouteOpen(visible, 1), Is.True);
                    var dialog = getDialog();
                    Assert.That(dialog, Is.Not.Null);
                    Assert.That((bool)dialog.GetType().GetProperty("IsShowing").GetValue(dialog), Is.True);
                    var draft = (EnterpriseSelectionDraft)dialog.GetType().GetProperty("Draft").GetValue(dialog);
                    Assert.That(draft.Projection.Mode, Is.EqualTo(EnterpriseSelectionMode.Effect));
                    Assert.That(draft.Projection.Targets, Is.Not.Empty);
                });
        }

        [Test]
        public void StaleEnterpriseIntentAndEarlyRejectDoNotBlockMountainEnterpriseSpecialDialog()
        {
            var state = CreateMountainEnterpriseTestState(out var pack, out var registry, out var definitions);
            var oldUpgrade = new InteractionRequest
            {
                InteractionId = "stale-upgrade-req", SourceNodeId = "stale-node", OwnerEffectId = "stale-owner",
                InteractionTypeId = "enterprise.upgrade", PromptKey = "enterprise.upgrade.choose",
                AnsweringPlayerId = 1, Visibility = "owner", Status = "open",
                StateRevision = state.EffectRuntime.StateRevision, CandidateSetId = "stale-set",
                CandidateSetVersion = 1, MinSelections = 1, MaxSelections = 1, AnswerSchema = "candidate_id",
                CandidateIds = new System.Collections.Generic.List<string> { state.ItemZones.Items.First(i => i.DefinitionId == "enterprise.rhodes_island").ItemId }
            };
            state.EffectRuntime.InteractionRequests.Add(oldUpgrade);
            var specialReq = new InteractionRequest
            {
                InteractionId = "mountain-special-req", SourceNodeId = "mountain-node", OwnerEffectId = "mountain-owner",
                InteractionTypeId = "enterprise.special", PromptKey = "enterprise.special.choose",
                AnsweringPlayerId = 1, Visibility = "owner", Status = "open",
                StateRevision = state.EffectRuntime.StateRevision + 1, CandidateSetId = "special-set",
                CandidateSetVersion = 1, MinSelections = 1, MaxSelections = 1, AnswerSchema = "candidate_id",
                CandidateIds = new List<string> { StableIdFactory.Create("candidate",
                    state.ItemZones.Items.First(i => i.DefinitionId == "enterprise.rhodes_island").ItemId,
                    "enterprise.rhodes_island.level_1.special") },
                PromptParameters = NormalizedValue.CreateObject(new[]
                {
                    new NormalizedValueEntry { Name = "candidateEnterpriseItemIds", Value = NormalizedValue.CreateArray(new System.Collections.Generic.List<NormalizedValue> { NormalizedValue.CreateString(state.ItemZones.Items.First(i => i.DefinitionId == "enterprise.rhodes_island").ItemId) }) },
                    new NormalizedValueEntry { Name = "candidateSpecialIds", Value = NormalizedValue.CreateArray(new System.Collections.Generic.List<NormalizedValue> { NormalizedValue.CreateString("enterprise.rhodes_island.level_1.special") }) },
                    new NormalizedValueEntry { Name = "candidateLevelCeilings", Value = NormalizedValue.CreateArray(new System.Collections.Generic.List<NormalizedValue> { NormalizedValue.CreateInteger(1) }) },
                    new NormalizedValueEntry { Name = "candidateCurrentLevels", Value = NormalizedValue.CreateArray(new System.Collections.Generic.List<NormalizedValue> { NormalizedValue.CreateInteger(1) }) },
                    new NormalizedValueEntry { Name = "candidateDisplayNameKeys", Value = NormalizedValue.CreateArray(new System.Collections.Generic.List<NormalizedValue> { NormalizedValue.CreateString("core:enterprise.rhodes_island.level_1.special") }) }
                })
            };

            bool throwOnSubmit = true;
            var submitted = new System.Collections.Generic.List<YC.Domain.Commands.GameCommand>();
            WithEnterpriseHudRouter(state, pack, definitions, new Dictionary<string, YC.Domain.Cards.CharacterModeContract>(),
                cmd => { if (throwOnSubmit) throw new InvalidOperationException("simulated submit error"); submitted.Add(cmd); },
                (router, coordinator, flags, getDialog) =>
                {
                    // 1) Dispatch 抛异常后不应残留 confirmedIntent / inFlight 锁
                    var oldProjected = YC.Domain.Interactions.InteractionRequestProjector.ProjectForPlayer(oldUpgrade, 1);
                    Assert.That(router.Route(oldUpgrade, 1), Is.True);
                    var dialog = getDialog();
                    var draft = (EnterpriseSelectionDraft)dialog.GetType().GetProperty("Draft").GetValue(dialog);
                    Assert.That(draft.Select(oldUpgrade.CandidateIds[0]), Is.True);
                    Assert.That(draft.TryBeginSubmit(out var firstIntent), Is.True);
                    var sendMethod = coordinator.GetType().GetMethod("Send", flags);
                    var intentField = coordinator.GetType().GetField("confirmedIntent", flags);
                    coordinator.GetType().GetField("submittedIntent", flags).SetValue(coordinator, firstIntent);
                    coordinator.GetType().GetField("submittedDialog", flags).SetValue(coordinator, dialog);
                    Assert.Throws<System.Reflection.TargetInvocationException>(() =>
                        sendMethod.Invoke(coordinator, new object[] { oldProjected, EffectInteractionCommands.Answer(oldProjected, 1, new[] { oldUpgrade.CandidateIds[0] }) }));
                    var confirmedIntent = (InteractionCommandIntent)intentField.GetValue(coordinator);
                    Assert.That(confirmedIntent.IsBusy, Is.False);

                    // 2) 若遗留了旧请求的 confirmedIntent.IsBusy，切到山计谋 enterprise.special 时仍必须清掉旧锁并打开选择框
                    throwOnSubmit = false;
                    var staleCommand = EffectInteractionCommands.Answer(oldProjected, 1, new[] { oldUpgrade.CandidateIds[0] });
                    Assert.That(confirmedIntent.Begin(state.GameId, oldProjected, staleCommand, false), Is.True);
                    Assert.That(confirmedIntent.IsBusy, Is.True);

                    state.EffectRuntime.InteractionRequests.Remove(oldUpgrade);
                    state.EffectRuntime.InteractionRequests.Add(specialReq);
                    Assert.That(router.Route(specialReq, 1), Is.True);
                    dialog = getDialog();
                    Assert.That(dialog, Is.Not.Null);
                    Assert.That((bool)dialog.GetType().GetProperty("IsShowing").GetValue(dialog), Is.True);
                    draft = (EnterpriseSelectionDraft)dialog.GetType().GetProperty("Draft").GetValue(dialog);
                    Assert.That(draft.Projection.RequestId, Is.EqualTo(specialReq.InteractionId));
                    Assert.That(confirmedIntent.IsBusy, Is.False);

                    // 3) 停用状态的 CommandSubmissionController 早退时也必须回调 interactionCommandResolved 解锁
                    var session = new YC.Application.Sessions.GameSession(state);
                    var submissionType = Type.GetType("YC.Presentation.CommandSubmissionController, Assembly-CSharp", true);
                    var resolved = new System.Collections.Generic.List<string>();
                    var submission = Activator.CreateInstance(submissionType, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null,
                        new object[]
                        {
                            session, null, 1, null, (Action)(() => { }), (Action<string>)(_ => { }), (Action<string>)(_ => { }), null,
                            (Action<string, string, bool, CommandErrorCode>)((gameId, cmdId, ok, err) =>
                            {
                                resolved.Add(cmdId);
                                coordinator.GetType().GetMethod("NotifyInteractionCommandResolved").Invoke(coordinator, new object[] { gameId, cmdId, ok, err });
                            })
                        }, null);
                    var specialProjected = InteractionRequestProjector.ProjectForPlayer(specialReq, 1);
                    var nextCmd = EffectInteractionCommands.Answer(specialProjected, 1, new[] { specialReq.CandidateIds[0] });
                    Assert.That(confirmedIntent.Begin(state.GameId, specialProjected, nextCmd, false), Is.True);
                    submissionType.GetMethod("Dispose").Invoke(submission, null);
                    submissionType.GetMethod("Submit").Invoke(submission, new object[] { nextCmd, false });
                    Assert.That(resolved, Does.Contain(nextCmd.CommandId));
                    Assert.That(confirmedIntent.IsBusy, Is.False);
                });
        }

        private static GameState CreateMountainEnterpriseTestState(
            out ExternalContentPack pack,
            out EffectRegistry registry,
            out EnterpriseDefinitions definitions)
        {
            var root = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "Assets", "StreamingAssets", "Content", "core");
            var core = ExternalContentPack.Load(root);
            var manifest = core.Manifest;
            manifest["definitions"] = new JArray(new[] {
                "enterprise/enterprise.rhodes_island.json",
                "enterprise/enterprise.fussen_bank.json",
                "department/enterprise.department.structural.json",
                "component/enterprise.component.road.json",
                "character/mountain.json"
            });
            manifest["enabledExpansionIds"] = new JArray("core", "enterprise");
            manifest["setupRecipes"] = new JArray();
            manifest["scriptDependencies"] = new JArray();
            manifest["luaModules"] = new JArray();
            pack = core.CreateWithOverrides(new Dictionary<string, string> { ["pack.json"] = manifest.ToString() });

            var map = StaticMapDefinitions.CreateThreePlayerMap();
            registry = new EffectRegistry { ContentPackHash = pack.ContentHash };
            ResourceEffectExecutor.Register(registry);
            GenericLuaEffectExecutor.Register(registry);
            ItemTransferEffectExecutor.Register(registry);
            DeckShuffleEffectExecutor.Register(registry);
            var query = new MapQueryService(map);
            var influence = new InfluenceService(query);
            InfluenceEffectExecutor.Register(registry, influence);
            MapOperationEffectExecutor.Register(registry, query);
            ContentPrimitiveEffectExecutor.Register(registry, query, influence);
            FacilityEntryEffectExecutor.Register(registry);
            var travel = new TravelCostService(query);
            CityMoveEffectExecutor.Register(registry, query, influence, new CityMovementService(query, influence, travel), travel, new ResourceTokenService());
            ResourceCollectionEffectExecutor.Register(registry);
            CharacterCoverEffectExecutor.Register(registry);
            CharacterLifecycleService.Register(registry);
            CharacterCardLuaCatalog.Register(registry, pack);
            definitions = LuaContentCatalog.CreateEnterpriseDefinitions(registry, pack.ActiveDefinitions, pack.GetScript);
            EnterpriseEffectExecutor.Register(registry, definitions);
            EnterpriseSpecialSelectionExecutor.Register(registry);

            var contentDefinitions = new GameContentDefinitions
            {
                Components = pack.ActiveDefinitions.Where(d => d.ContentType == "component")
                    .Select(d => new ComponentContentDefinition { DefinitionId = d.DefinitionId, TypeId = d.ItemTypeId, QuantityPolicy = (string)d.Data["quantityPolicy"] }).ToList(),
                Characters = pack.CreateCharacters().ToList(),
                Facilities = core.CreateFacilities().ToList(),
                Events = core.CreateEvents().ToList(),
                CityStyles = core.CreateCityStyles().ToList()
            };
            var source = new GameState
            {
                GameId = "mountain-ui-repro",
                MapId = map.MapId,
                ContentPackHash = pack.ContentHash,
                Round = 1, ActionRound = 1, StartPlayerId = 1, CurrentPlayerId = 1, Phase = GamePhase.ActionRound1,
                ContentDefinitions = contentDefinitions,
                RuleConfiguration = new GameRuleConfiguration
                {
                    MapId = map.MapId, PlayerCount = 2, ContentPackHash = pack.ContentHash,
                    EnabledExpansionIds = new List<string> { "core", "enterprise" }
                }
            };
            source.RandomRuntime = GameplayRandomRuntime.Create(source.GameId);
            for (int p = 1; p <= 2; p++)
                source.Players.Add(new PlayerState { PlayerId = p, Resources = new ResourceSet { GoldVoucher = 80, Originium = 10, OriginiumShard = 10, Iron = 10 } });
            var entries = new List<ItemRecipeEntry>
            {
                new ItemRecipeEntry { EntryId = "supply", DefinitionId = "core.player_marker", TypeId = "core.player_marker", Quantity = 29, PerPlayer = true, InitialZoneRole = "supply" }
            };
            foreach (string id in new[] { "enterprise.rhodes_island", "enterprise.fussen_bank", "mountain" })
            {
                var def = pack.ActiveDefinitions.Single(d => d.DefinitionId == id);
                bool isChar = def.ContentType == "character";
                entries.Add(new ItemRecipeEntry
                {
                    EntryId = id, DefinitionId = id, TypeId = def.ItemTypeId, Quantity = 1,
                    PerPlayer = isChar, InitialZoneRole = isChar ? "hand" : "enterprises"
                });
            }
            var state = new ItemZoneStateFactory().CreateForSetup(source, map, entries,
                pack.ActiveDefinitions.Select(d => new ItemCardZoneDeclaration { DefinitionId = d.DefinitionId, CardZones = d.CardZones }).ToList());
            state.EffectRuntime.PlayerOrderSnapshot = new List<int> { 1, 2 };
            state.Map.OpenLocationIds.AddRange(map.Locations.Where(l => !l.IsRedZone).Select(l => l.LocationId));
            foreach (string enterpriseId in new[] { "enterprise.rhodes_island", "enterprise.fussen_bank" })
            {
                var board = state.ItemZones.Items.Single(i => i.DefinitionId == enterpriseId);
                var zoneDecl = new CardZoneDefinition
                {
                    LocalZoneId = "cooperation_1", ZoneTemplateId = "core.zone.board_marker_track",
                    AcceptedItemKinds = new List<ItemPhysicalKind> { ItemPhysicalKind.Cube },
                    AcceptedTypeIds = new List<string> { "core.player_marker" },
                    CapacityPolicy = "bounded", Capacity = 1, OrderingKind = ZoneOrderingKind.Track,
                    VisibilityPolicyId = ItemZoneVisibility.Public,
                    EntryPolicyId = "core.explicit_transfer", ExitPolicyId = "core.explicit_transfer",
                    CarrierExitPolicyId = "core.preserve_contents"
                };
                Assert.That(new ItemZoneStateFactory().TryCreateCardZone(state, board.ItemId, zoneDecl, out string zoneId, out string err), Is.True, err);
                var supplyZone = state.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.player_supply" && z.OwnerPlayerId == 1);
                var marker = state.ItemZones.Items.First(i => i.ZoneId == supplyZone.ZoneId);
                foreach (var order in state.ItemZones.Orders) if (order.ItemIds.Remove(marker.ItemId)) order.OrderRevision++;
                marker.ZoneId = zoneId;
                marker.SlotId = "level_1";
                var destinationOrder = state.ItemZones.Orders.SingleOrDefault(o => o.ZoneId == zoneId);
                if (destinationOrder != null) { destinationOrder.ItemIds.Add(marker.ItemId); destinationOrder.OrderRevision++; }
            }
            return state;
        }

        private static void RunMountainLua(GameState state, EffectRegistry registry, ExternalContentPack pack, string scriptPath)
        {
            string source = pack.GetScript(scriptPath);
            var result = new MoonSharpLuaRuntimeHost().Invoke(
                new LuaScriptDefinition(scriptPath, scriptPath, scriptPath, "1.0.0", source, LuaContentHasher.ComputeSha256(source)),
                new LuaInvocationContext(scriptPath, scriptPath, "p1", 1, "1.0.0", 2, state.Round, state.ActionRound));
            Assert.That(result.IsSuccess, Is.True, result.Diagnostic);
            Assert.That(new LuaEffectSpecCompiler().TryCompile(result, new LuaEffectCompilationContext { PlayerId = 1 }, out var specs, out var fault), Is.True, fault?.Diagnostic);
            var engine = new EffectTreeExecutor(state, registry);
            foreach (var spec in specs) engine.CreateRoot(spec);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
        }

        private static void AnswerEffectRequest(GameState state, EffectRegistry registry, InteractionRequest request, string optionId)
        {
            var engine = new EffectTreeExecutor(state, registry);
            Assert.That(engine.TrySubmitInteraction(request.GetStableInteractionId(), request.AnsweringPlayerId, request.StateRevision,
                NormalizedValue.CreateString(optionId), out string reason), Is.True, reason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
        }

        private static void WithEnterpriseHudRouter(
            GameState state,
            ExternalContentPack pack,
            EnterpriseDefinitions definitions,
            Dictionary<string, CharacterModeContract> contracts,
            Action<GameCommand> submit,
            Action<InteractionRequestRouter, object, BindingFlags, Func<object>> body)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            Type Runtime(string name) => Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
            object Read(object target, string name) => target.GetType().GetField(name, flags)?.GetValue(target) ?? target.GetType().GetProperty(name, flags)?.GetValue(target);
            object Call(object target, string name, params object[] args) => target.GetType().GetMethods(flags)
                .Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(target, args);

            var runtimeType = Runtime("ExternalContentRuntime");
            var packField = runtimeType.GetField("pack", flags);
            var previousPack = packField.GetValue(null);
            var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>("Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab");
            Assert.That(prefab, Is.Not.Null);
            var root = new UnityEngine.GameObject("MountainEnterpriseUiTestRoot", typeof(UnityEngine.RectTransform));
            root.SetActive(false);
            var hud = UnityEngine.Object.Instantiate(prefab, root.transform, false);
            var cityController = hud.GetComponentInChildren(Runtime("MobileCityInteractionController"), true);
            if (cityController != null) UnityEngine.Object.DestroyImmediate(cityController);
            root.SetActive(true);
            object coordinator = null, frame = null, adapter = null;
            try
            {
                packField.SetValue(null, pack);
                var hudView = hud.GetComponent(Runtime("GameplayInteractionHudView"));
                frame = Read(hudView, "Frame");
                Call(frame, "Awake");
                var textCatalog = Call(pack.Presentation, "WithContentHash", state.ContentPackHash);
                Call(frame, "ConfigureGameplayPresentation", textCatalog, new Dictionary<string, string>());
                adapter = hud.GetComponent(Runtime("GameplayExpansionUi"));
                Func<GameStateView> visibleView = () => GameStateViewProjector.ProjectForPlayer(state, 1);
                Func<IReadOnlyList<InteractionRequest>> visibleRequests = () => VisibleInteractionRequestSource.Read(null, visibleView(), 1);
                Call(adapter, "Configure", visibleView, (Func<int>)(() => 1), definitions, contracts, submit);
                coordinator = Activator.CreateInstance(Runtime("EnterpriseInteractionUiCoordinator"), flags, null,
                    new object[] { adapter, hudView, visibleRequests, (Func<int>)(() => 1), submit }, null);
                coordinator.GetType().GetProperty("CanSubmit", flags).SetValue(coordinator, (Func<bool>)(() => true));
                var router = new InteractionRequestRouter();
                router.Register((IInteractionRequestRenderer)coordinator);
                body(router, coordinator, flags, () => Read(coordinator, "enterprise"));
            }
            finally
            {
                if (coordinator != null)
                {
                    foreach (string fieldName in new[] { "enterprise", "department" })
                    {
                        var field = coordinator.GetType().GetField(fieldName, flags);
                        if (field?.GetValue(coordinator) is UnityEngine.Component dialogComp && dialogComp != null)
                        {
                            UnityEngine.Object.DestroyImmediate(dialogComp.gameObject);
                            field.SetValue(coordinator, null);
                        }
                    }
                    if (coordinator is IDisposable d) d.Dispose();
                }
                if (frame != null) Call(frame, "OnDestroy");
                if (adapter != null) Call(adapter, "OnDestroy");
                packField.SetValue(null, previousPack);
                UnityEngine.Object.DestroyImmediate(root);
            }
        }
    }
}
