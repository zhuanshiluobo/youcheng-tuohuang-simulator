using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using YC.Application.Presentation;
using YC.Domain.Presentation;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode
{
    public sealed class TextDisplayPhase3And4GuardTests
    {
        private static Type Runtime(string name) => Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
        private static Type EditorType(string name) => Type.GetType("YC.Editor." + name + ", Assembly-CSharp-Editor", true);

        [Test]
        public void AllEnabledBuildScenes_PassBuildReadinessThemeFontAndTextAssetGuards()
        {
            var readiness = EditorType("UiThemeBuildReadiness");
            Assert.DoesNotThrow(() => readiness.GetMethod("ValidateReadyForBuild").Invoke(null, null));

            var enabledScenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path.Replace('\\', '/')).ToArray();
            Assert.That(enabledScenes, Does.Contain("Assets/Scenes/StartScene.unity"));
            Assert.That(enabledScenes, Does.Contain("Assets/Scenes/SampleScene.unity"));
            Assert.That(enabledScenes, Does.Contain("Assets/Scenes/ThreePlayerScene.unity"));
            Assert.That(enabledScenes, Does.Contain("Assets/Scenes/LoadingScene.unity"));
            Assert.That(enabledScenes, Does.Contain("Assets/Scenes/CollectionRoom.unity"));
        }

        [Test]
        public void UiTypographyCatalog_ExistsAndDefinesValidSevenTierScale()
        {
            var catalogType = Runtime("UiTypographyCatalog");
            var catalog = AssetDatabase.LoadAssetAtPath("Assets/YC/Presentation/CommonUi/Content/UiTypographyCatalog.asset", catalogType);
            Assert.That(catalog, Is.Not.Null, "缺少 UiTypographyCatalog.asset");

            var args = new object[] { null };
            Assert.That((bool)catalogType.GetMethod("TryValidateConfiguration").Invoke(catalog, args), Is.True, args[0] as string);
            Assert.That((int)catalogType.GetProperty("MinimumReadableFontSize").GetValue(catalog), Is.GreaterThanOrEqualTo(12));
            Assert.That((int)catalogType.GetProperty("PageTitle").GetValue(catalog), Is.GreaterThan((int)catalogType.GetProperty("DialogTitle").GetValue(catalog)));
            Assert.That((int)catalogType.GetProperty("DialogTitle").GetValue(catalog), Is.GreaterThan((int)catalogType.GetProperty("SectionHeading").GetValue(catalog)));
            Assert.That((int)catalogType.GetProperty("SectionHeading").GetValue(catalog), Is.GreaterThan((int)catalogType.GetProperty("Body").GetValue(catalog)));
            Assert.That((int)catalogType.GetProperty("Body").GetValue(catalog), Is.GreaterThan((int)catalogType.GetProperty("SubHint").GetValue(catalog)));
        }

        [Test]
        public void AllProductionScenesPrefabsAndProfiles_EnforceZeroPseudoBoldZeroLegacyZeroFallbackAndValidBestFit()
        {
            const string textGuid = "5f7201a12d95ffc409449d95f23cf332";
            const string semanticLabelGuid = "8794106eabe49b74694172d3466b5417";
            const string inlineLayoutGuid = "360b78fe498a44cfa481cb6d9a00ae43";
            const string semanticTextGuid = "4d1747f7b708ad54696515993174a2c2";
            const string gtvGuid = "8c2d9c7528d44c0eb391b505524b6128";
            const string notoFallbackGuid = "36dc20363ed04374b8e0ffab577935af";
            const string yaheiGuid = "583ab100aa403d043b49362948eef356";
            const string novNarrowGuid = "3eddf79db7bec9c4193e00ae800bfd4e";
            const string novWideGuid = "0a6c131175d7afb4daca1a87a679f835";

            var files = new List<string>
            {
                "Assets/Scenes/StartScene.unity",
                "Assets/Scenes/SampleScene.unity",
                "Assets/Scenes/ThreePlayerScene.unity",
                "Assets/Scenes/LoadingScene.unity",
                "Assets/Scenes/CollectionRoom.unity"
            };
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets/YC/Presentation" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path)) files.Add(path);
            }

            var violations = new List<string>();
            foreach (var path in files)
            {
                Assert.That(File.Exists(path), Is.True, path);
                var yaml = File.ReadAllText(path);

                if (yaml.IndexOf(semanticLabelGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                    violations.Add(path + ": 残留已退役组件 UiSemanticLabel");
                if (yaml.IndexOf(inlineLayoutGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                    violations.Add(path + ": 残留已退役组件 UiInlineTextLayout");

                var gtvGos = new HashSet<string>(StringComparer.Ordinal);
                var semTextGos = new HashSet<string>(StringComparer.Ordinal);
                var blocks = Regex.Matches(yaml, @"^--- !u!114 &.*?(?=^--- !u!|\z)", RegexOptions.Multiline | RegexOptions.Singleline);
                foreach (Match block in blocks)
                {
                    var body = block.Value;
                    var goMatch = Regex.Match(body, @"m_GameObject:\s*\{fileID:\s*(-?\d+)\}");
                    var goId = goMatch.Success ? goMatch.Groups[1].Value : string.Empty;

                    if (body.IndexOf(gtvGuid, StringComparison.OrdinalIgnoreCase) >= 0 && goId.Length > 0)
                        gtvGos.Add(goId);
                    if (body.IndexOf(semanticTextGuid, StringComparison.OrdinalIgnoreCase) >= 0 && goId.Length > 0)
                        semTextGos.Add(goId);

                    if (body.IndexOf(textGuid, StringComparison.OrdinalIgnoreCase) < 0 || !body.Contains("m_FontSize:"))
                        continue;

                    if (Regex.IsMatch(body, @"m_FontStyle:\s*[1-9]"))
                        violations.Add(path + ": 存在伪粗体/斜体 m_FontStyle != 0");
                    if (body.IndexOf(notoFallbackGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                        violations.Add(path + ": UI.Text 直接绑定 MissingGlyphFallback (NotoSansCJKsc)");
                    if (body.IndexOf(yaheiGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                        violations.Add(path + ": UI.Text 仍绑定已退役字体 MicrosoftYaHei");

                    if (body.IndexOf(novNarrowGuid, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        body.IndexOf(novWideGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var textMatch = Regex.Match(body, @"m_Text:\s*(.*)");
                        var rawText = textMatch.Success ? textMatch.Groups[1].Value : string.Empty;
                        if (Regex.IsMatch(rawText, @"[\u4e00-\u9fff\u2014]|\\u2014|\\u[4-9][0-9a-fA-F]{3}"))
                            violations.Add(path + ": Novecento 数字字体承接中文或全角破折号: " + rawText);
                    }

                    var bf = Regex.Match(body, @"m_BestFit:\s*(\d+)");
                    if (bf.Success && bf.Groups[1].Value == "1")
                    {
                        var vo = Regex.Match(body, @"m_VerticalOverflow:\s*(\d+)");
                        if (vo.Success && vo.Groups[1].Value == "1")
                            violations.Add(path + ": BestFit=1 && VerticalOverflow=1 矛盾配置");
                        var min = int.Parse(Regex.Match(body, @"m_MinSize:\s*(\d+)").Groups[1].Value);
                        var max = int.Parse(Regex.Match(body, @"m_MaxSize:\s*(\d+)").Groups[1].Value);
                        var fs = int.Parse(Regex.Match(body, @"m_FontSize:\s*(\d+)").Groups[1].Value);
                        if (min < 12) violations.Add(path + ": BestFit MinSize=" + min + " < 12");
                        if (max < fs || max < min) violations.Add(path + ": BestFit MaxSize=" + max + " < FontSize=" + fs);
                    }
                }

                foreach (var conflictGo in gtvGos.Intersect(semTextGos))
                    violations.Add(path + ": GameplayTextView 与 UiSemanticText 共挂于同一 GO(" + conflictGo + ")");
            }

            // EventChoiceDialogLayoutProfile & manifest SHA check
            var builderType = EditorType("EventChoiceDialogLayoutEditorAssetBuilder");
            Assert.DoesNotThrow(() => builderType.GetMethod("LoadRequiredProfile").Invoke(null, null));
            var profileYaml = File.ReadAllText("Assets/YC/Presentation/Content/EventChoiceDialogLayoutProfile.asset");
            Assert.That(Regex.IsMatch(profileYaml, @"^\s*FontStyle:\s*[1-9]", RegexOptions.Multiline), Is.False,
                "EventChoiceDialogLayoutProfile.asset 不得含伪粗体 FontStyle != 0");

            // StartScene override sanity check
            var startSceneYaml = File.ReadAllText("Assets/Scenes/StartScene.unity");
            Assert.That(Regex.IsMatch(startSceneYaml, @"propertyPath:\s*m_FontData\.m_MinSize\r?\n\s*value:\s*([0-9]|1[01])\r?\n"),
                Is.False, "StartScene.unity 不得残留 MinSize < 12 的异常覆盖");
            Assert.That(Regex.IsMatch(startSceneYaml, @"propertyPath:\s*m_FontData\.m_MaxSize\r?\n\s*value:\s*300\r?\n"),
                Is.False, "StartScene.unity 不得残留 MaxSize=300 异常覆盖");

            Assert.That(violations, Is.Empty, string.Join("\n", violations.Take(20)));
        }

        [Test]
        public void MigratedIncrementalContentPresentations_ResolveAllEventsCityStylesFacilitiesAndAwards()
        {
            var coreRoot = Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core");
            var basePack = ExternalContentPack.Load(coreRoot);
            var pack = basePack.CreateActiveSnapshot(new YC.Domain.Rules.GameRuleConfiguration
            {
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" }
            });
            var resolver = new GameplayTextResolver(pack.Presentation);
            var ctx = new GameplayTextContext { Catalog = pack.Presentation };
            resolver.Precompile();

            var baseEvents = basePack.CreateEvents();
            var expansionEvents = pack.CreateEvents();
            Assert.That(baseEvents.Count, Is.EqualTo(22));
            Assert.That(expansionEvents.Count, Is.EqualTo(22));
            var allEvents = baseEvents.Concat(expansionEvents)
                .GroupBy(e => e.CardId, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
            Assert.That(allEvents.Count, Is.EqualTo(24));
            foreach (var ev in allEvents)
            {
                Assert.That(ev.DescriptionRef, Is.Not.Null, "事件缺少 DescriptionRef: " + ev.CardId);
                var doc = resolver.Resolve(ev.DescriptionRef, ctx);
                Assert.That(doc.ToPlainText(), Is.Not.Empty, ev.CardId);
                foreach (var choice in ev.Choices)
                {
                    Assert.That(choice.DescriptionRef, Is.Not.Null, "事件选项缺少 DescriptionRef: " + ev.CardId + "/" + choice.ChoiceId);
                    var cdoc = resolver.Resolve(choice.DescriptionRef, ctx);
                    Assert.That(cdoc.ToPlainText(), Is.Not.Empty);
                }
            }

            var styles = pack.CreateCityStyles();
            Assert.That(styles.Count, Is.EqualTo(15));
            foreach (var cs in styles)
            {
                Assert.That(cs.DescriptionRef, Is.Not.Null, "城市样式缺少 DescriptionRef: " + cs.CityStyleId);
                Assert.That(cs.EffectDescriptionRef, Is.Not.Null, "城市样式缺少 EffectDescriptionRef: " + cs.CityStyleId);
                Assert.That(resolver.Resolve(cs.DescriptionRef, ctx).ToPlainText(), Is.Not.Empty);
                Assert.That(resolver.Resolve(cs.EffectDescriptionRef, ctx).ToPlainText(), Is.Not.Empty);
            }

            var facilities = pack.CreateFacilities();
            Assert.That(facilities.Count, Is.GreaterThanOrEqualTo(11));
            foreach (var fac in facilities)
            {
                Assert.That(fac.DescriptionRef, Is.Not.Null, "设施缺少 DescriptionRef: " + fac.FacilityId);
                Assert.That(resolver.Resolve(fac.DescriptionRef, ctx).ToPlainText(), Is.Not.Empty);
            }

            foreach (var key in new[]
            {
                "core:award.infected.award.enterprise_special.description",
                "core:award.infected.award.permanent_support.description",
                "core:award.infected.award.roads.description",
                "core:award.infected.award.score.description",
                "core:contract.infected.contract.lifetime_security.description"
            })
            {
                var doc = resolver.Resolve(new GameplayTextRef(key), ctx);
                Assert.That(doc.ToPlainText(), Is.Not.Empty, key);
            }
        }

        [Test]
        public void GameplayTextView_RespectsHierarchyScaleAndSmallScoreOverlayDoesNotCollapseLine()
        {
            var viewType = Runtime("GameplayTextView");
            var styleType = Runtime("GameplayTextStyle");
            var iconType = Runtime("GameplayIconCatalog");
            var semTextType = Runtime("UiSemanticText");
            var style = AssetDatabase.LoadAssetAtPath("Assets/YC/Presentation/Text/Content/GameplayTextStyle.asset", styleType);
            var icons = AssetDatabase.LoadAssetAtPath("Assets/YC/Presentation/Text/Content/GameplayIconCatalog.asset", iconType);
            var roles = styleType.GetProperty("FontRoles").GetValue(style);
            var regular = (Font)roles.GetType().GetProperty("Regular").GetValue(roles);

            var canvasNode = new GameObject("Phase4TextEngineProbe", typeof(RectTransform), typeof(Canvas));
            var scaledParent = new GameObject("ScaledGroup", typeof(RectTransform));
            scaledParent.transform.SetParent(canvasNode.transform, false);
            var hostNode = new GameObject("Host", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            hostNode.transform.SetParent(scaledParent.transform, false);
            try
            {
                var host = hostNode.GetComponent<Text>();
                host.font = regular;
                host.fontSize = 15;
                host.horizontalOverflow = HorizontalWrapMode.Wrap;
                host.rectTransform.sizeDelta = new Vector2(430f, 36f);

                // 共挂 UiSemanticText 时，GameplayTextView.SuspendLegacy 必须屏蔽它并在清除后恢复
                var legacySem = (Behaviour)hostNode.AddComponent(semTextType);
                Assert.That(legacySem.enabled, Is.True);

                var view = hostNode.AddComponent(viewType);
                var coreRoot = Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core");
                var catalog = ExternalContentPack.Load(coreRoot).Presentation;
                viewType.GetMethod("Configure").Invoke(view, new object[] { host, style, icons, catalog });

                var doc = new GameplayTextDocument(new GameplayTextRun[]
                {
                    new TextRun("获得"),
                    new IconRun("core:resource.score", "123分", 123)
                }, "small-overlay-probe");
                viewType.GetMethod("Bind").Invoke(view, new object[] { doc });
                Canvas.ForceUpdateCanvases(); Canvas.ForceUpdateCanvases();

                Assert.That(legacySem.enabled, Is.False, "GameplayTextView 绑定期间必须停用同对象 UiSemanticText");
                Assert.That((bool)viewType.GetMethod("FitsAtFontSize").Invoke(view, new object[] { 15 }), Is.True,
                    "15px 宿主带 3 位数分数叠数时不得因叠数框过窄级联判失败");

                var keyBefore = (string)viewType.GetProperty("MeasurementCacheKey").GetValue(view);
                scaledParent.transform.localScale = new Vector3(0.75f, 0.75f, 1f);
                var keyAfter = (string)viewType.GetProperty("MeasurementCacheKey").GetValue(view);
                Assert.That(keyAfter, Is.Not.EqualTo(keyBefore), "父级 localScale 变化必须反映到采样与缓存键");

                viewType.GetMethod("ClearBinding").Invoke(view, null);
                Canvas.ForceUpdateCanvases();
                Assert.That(legacySem.enabled, Is.True, "ClearBinding 后应恢复原 UiSemanticText 状态");
            }
            finally { UnityEngine.Object.DestroyImmediate(canvasNode); }
        }

        [Test]
        public void HighFrequencyOverflowFixes_ActionLogExpandsAndNarrowSettlementChipStaysReadable()
        {
            // 1. ActionLogRowView 动态测高，不再硬锁 58f
            foreach (var prefabPath in new[]
            {
                "Assets/YC/Presentation/Prefabs/Viewers/ActionLogViewer.prefab",
                "Assets/YC/Presentation/Prefabs/Gameplay/InGame/InGameActionLogViewer.prefab"
            })
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                var canvasNode = new GameObject("ActionLogProbe", typeof(RectTransform), typeof(Canvas));
                try
                {
                    var inst = UnityEngine.Object.Instantiate(prefab, canvasNode.transform, false);
                    var rowType = Runtime("ActionLogRowView");
                    var template = inst.GetComponentInChildren(rowType, true);
                    Assert.That(template, Is.Not.Null, prefabPath);
                    var rowInstance = UnityEngine.Object.Instantiate(template.gameObject, canvasNode.transform, false);
                    rowInstance.SetActive(true);
                    var rowRect = (RectTransform)rowInstance.transform;
                    rowRect.sizeDelta = new Vector2(420f, 58f);
                    var rowComp = rowInstance.GetComponent(rowType);
                    var longMsg = "玩家1 在长测试行动日志中连续发动了多个复杂效果并结算了超过三行的详细拓荒记录说明文本，验证动态行高不会在58px处截断。";
                    rowType.GetMethod("Bind").Invoke(rowComp, new object[] { longMsg, Color.white, 58f });
                    Canvas.ForceUpdateCanvases();
                    var measured = LayoutUtility.GetPreferredHeight(rowRect);
                    Assert.That(measured, Is.GreaterThan(58f), prefabPath + " 长行动日志应动态撑高超过 58px");
                }
                finally { UnityEngine.Object.DestroyImmediate(canvasNode); }
            }

            // 2. SettlementEffectChipView 窄视口下 icon_text 模式保留充足文本宽度
            var chipPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/YC/Presentation/Settlement/Prefabs/SettlementEffectChip.prefab");
            var chipRoot = UnityEngine.Object.Instantiate(chipPrefab);
            try
            {
                var chipType = Runtime("SettlementEffectChipView");
                var chip = chipRoot.GetComponent(chipType);
                var opt = new YC.Application.Sessions.SettlementOptionView
                {
                    OptionId = "narrow-chip",
                    StateRevision = 1,
                    IsEnabled = true,
                    VisibleToViewer = true,
                    Presentation = new SettlementPresentationDefinition
                    {
                        ContentMode = "icon_text",
                        IconKey = "core:settlement.chain_link",
                        Label = new GameplayTextRef("core:name"),
                        Description = new GameplayTextRef("core:desc")
                    }
                };
                chipType.GetField("option", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(chip, opt);
                chipType.GetField("measuredLabelWidth", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(chip, 140f);
                chipType.GetMethod("FitWidth").Invoke(chip, new object[] { 90f });
                var avail = (float)chipType.GetProperty("LabelAvailableWidth").GetValue(chip);
                Assert.That(avail, Is.GreaterThanOrEqualTo(60f), "窄视口下带图标结算芯片仍应保障可读文本宽度");
            }
            finally { UnityEngine.Object.DestroyImmediate(chipRoot); }
        }

        [TestCase(1920, 1080)]
        [TestCase(2560, 1080)]
        [TestCase(2048, 1536)]
        [TestCase(1280, 720)]
        public void FourViewportRegression_PlayerSelectionScalerAndLongSingleLineEllipsisStayWithinBounds(int width, int height)
        {
            var playerSelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/PlayerSelectionPage.prefab");
            var scaler = playerSelPrefab.GetComponent<CanvasScaler>();
            Assert.That(scaler, Is.Not.Null);
            Assert.That(scaler.uiScaleMode, Is.EqualTo(CanvasScaler.ScaleMode.ScaleWithScreenSize));
            Assert.That(scaler.referenceResolution, Is.EqualTo(new Vector2(1920f, 1080f)));

            var viewType = Runtime("GameplayTextView");
            var styleType = Runtime("GameplayTextStyle");
            var iconType = Runtime("GameplayIconCatalog");
            var style = AssetDatabase.LoadAssetAtPath("Assets/YC/Presentation/Text/Content/GameplayTextStyle.asset", styleType);
            var icons = AssetDatabase.LoadAssetAtPath("Assets/YC/Presentation/Text/Content/GameplayIconCatalog.asset", iconType);
            var roles = styleType.GetProperty("FontRoles").GetValue(style);
            var regular = (Font)roles.GetType().GetProperty("Regular").GetValue(roles);

            var canvasNode = new GameObject($"Viewport_{width}x{height}", typeof(RectTransform), typeof(Canvas));
            var canvas = canvasNode.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.scaleFactor = Math.Min(width / 1920f, height / 1080f);
            var hostNode = new GameObject("EllipsisHost", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            hostNode.transform.SetParent(canvasNode.transform, false);
            try
            {
                float maxAllowedWidth = Math.Min(260f, width * 0.25f);
                var host = hostNode.GetComponent<Text>();
                host.font = regular;
                host.fontSize = 18;
                host.rectTransform.sizeDelta = new Vector2(maxAllowedWidth, 32f);

                var view = hostNode.AddComponent(viewType);
                var coreRoot = Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core");
                var catalog = ExternalContentPack.Load(coreRoot).Presentation;
                viewType.GetMethod("Configure").Invoke(view, new object[] { host, style, icons, catalog });

                var extremeLongDoc = new GameplayTextDocument(new GameplayTextRun[]
                {
                    new TextRun("超长自定义玩家昵称测试三十个汉字一二三四五六七八九十零壹贰叁："),
                    new IconRun("core:resource.score", "999分", 999),
                    new TextRun(" 以及超长DIY扩展规则说明文字防溢出验证")
                }, $"viewport-{width}x{height}");

                viewType.GetMethod("BindSingleLineEllipsized").Invoke(view, new object[] { extremeLongDoc, maxAllowedWidth });
                Canvas.ForceUpdateCanvases(); Canvas.ForceUpdateCanvases();

                float measuredWidth = (float)viewType.GetProperty("preferredWidth").GetValue(view);
                Assert.That(measuredWidth, Is.LessThanOrEqualTo(maxAllowedWidth + 0.5f),
                    $"视口 {width}x{height} 下单行省略宽度不得越界");
            }
            finally { UnityEngine.Object.DestroyImmediate(canvasNode); }
        }

        [Test]
        public void PlayerDetailEntries_ObeySingleTimingAndPurityRulesAcrossCoreAndDiy()
        {
            var coreRoot = Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core");
            var corePack = ExternalContentPack.Load(coreRoot);
            var catalog = corePack.Presentation;
            var allDefs = PlayerDetailDisplayCatalog.Read(corePack.Definitions, catalog);

            // 1. 全量 core PlayerEffect 条目：零立即/快动/特动图标，剩余游戏+分数结算时 <= 1，追加子句 == 0
            string[] forbidden = { "[icon:core:timing.immediate]", "[icon:core:timing.quick_action]", "[icon:core:timing.special_action]" };
            string[] single = { "[icon:core:timing.remaining_game]", "[icon:core:timing.score_settlement]" };
            void CheckTemplateKey(string owner, string key, int maxTiming)
            {
                Assert.That(catalog.TryGetTemplate(key, out var tpl), Is.True, owner + " 模板缺失: " + key);
                foreach (var bad in forbidden)
                    Assert.That(tpl.Template, Does.Not.Contain(bad), $"{owner} ({key}) 不得包含 {bad}");
                int count = single.Sum(tok => Regex.Matches(tpl.Template, Regex.Escape(tok)).Count);
                Assert.That(count, Is.LessThanOrEqualTo(maxTiming), $"{owner} ({key}) 剩余游戏/分数结算时图标数超限");
            }

            foreach (var def in allDefs.Where(d => d.DisplayCategory == YC.Domain.Cards.PlayerDetailDisplayCategory.PlayerEffect))
            {
                Assert.That(def.EffectTextRef, Is.Not.Null, $"{def.DefinitionId}/{def.AbilityId} 应使用 effectTextRef");
                CheckTemplateKey($"{def.DefinitionId}/{def.AbilityId}", def.EffectTextRef.Key, 1);
                if (def.RuleAggregation != null)
                {
                    if (!string.IsNullOrEmpty(def.RuleAggregation.BaseTemplateKey))
                        CheckTemplateKey($"{def.DefinitionId}/{def.AbilityId}.base", def.RuleAggregation.BaseTemplateKey, 1);
                    foreach (var v in def.RuleAggregation.TemplateVariants)
                        CheckTemplateKey($"{def.DefinitionId}/{def.AbilityId}.variant", v.TemplateKey, 1);
                    foreach (var c in def.RuleAggregation.AppendedClauses)
                        CheckTemplateKey($"{def.DefinitionId}/{def.AbilityId}.clause", c.TextRef.Key, 0);
                }
            }

            // 2. 重点企业家收口结构检查：M13 仅留建设图纸仓储，T09 合并为 1 条带标记，D.1/D.3/D.5 修改面不再产出独立详细条目
            Assert.That(allDefs.Where(d => d.DefinitionId == "entrepreneur.ability.M13" &&
                (d.DisplayCategory == YC.Domain.Cards.PlayerDetailDisplayCategory.PlayerEffect || d.DisplayCategory == YC.Domain.Cards.PlayerDetailDisplayCategory.StorageArea))
                .Select(d => d.AbilityId), Is.EqualTo(new[] { "entrepreneur.M13.blueprint_source" }));
            var t09Visible = allDefs.Where(d => d.DefinitionId == "entrepreneur.ability.T09" && d.DisplayCategory == YC.Domain.Cards.PlayerDetailDisplayCategory.PlayerEffect).ToList();
            Assert.That(t09Visible, Has.Count.EqualTo(1));
            Assert.That(t09Visible[0].AbilityId, Is.EqualTo("entrepreneur.T09.cleanup"));
            Assert.That(t09Visible[0].StorageLocalZoneIds, Is.EqualTo(new[] { "markers" }));
            Assert.That(allDefs.Where(d => (d.DefinitionId == "entrepreneur.round.D.3" || d.DefinitionId == "entrepreneur.round.D.5") &&
                d.DisplayCategory == YC.Domain.Cards.PlayerDetailDisplayCategory.PlayerEffect), Is.Empty);
        }

        [Test]
        public void PlayerDetailRuleAggregation_SummarizesTiagoInvestmentExchangeAndPaulGangRules()
        {
            var coreRoot = Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core");
            var corePack = ExternalContentPack.Load(coreRoot);
            var definitions = PlayerDetailDisplayCatalog.Read(corePack.Definitions, corePack.Presentation);
            var resolver = new GameplayTextResolver(corePack.Presentation);
            var textCtx = new GameplayTextContext { Catalog = corePack.Presentation };

            string RenderEntry(YC.Presentation.Workflows.PlayerDetailEntry entry)
            {
                var text = resolver.Resolve(entry.EffectTextRef, textCtx).ToPlainText();
                foreach (var clause in entry.AppendedTextRefs)
                    text += resolver.Resolve(clause, textCtx).ToPlainText();
                return text;
            }

            // --- 1. 骰子哥（蒂亚戈）D09 + D01/D03/D06 与 D02/D04/D05 动态汇总 ---
            var tiagoView = new YC.Domain.State.GameStateView
            {
                ViewerRole = YC.Domain.State.GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                HasAbilityActionCatalog = true
            };
            tiagoView.Players.Add(new YC.Domain.State.PlayerStateView { PlayerId = 1, Name = "玩家1" });
            tiagoView.Entrepreneurs.Players.Add(new YC.Domain.Rules.EntrepreneurPlayerView { PlayerId = 1, AbilityItemId = "item.D09" });
            tiagoView.ItemZones.Items.Add(new YC.Domain.Items.ItemInstanceState { ItemId = "item.D09", DefinitionId = "entrepreneur.ability.D09" });
            tiagoView.ItemZones.Items.Add(new YC.Domain.Items.ItemInstanceState { ItemId = "item.D1", DefinitionId = "entrepreneur.round.D.1" });
            tiagoView.ItemZones.Items.Add(new YC.Domain.Items.ItemInstanceState { ItemId = "item.D3", DefinitionId = "entrepreneur.round.D.3" });
            tiagoView.ItemZones.Items.Add(new YC.Domain.Items.ItemInstanceState { ItemId = "item.D5", DefinitionId = "entrepreneur.round.D.5" });
            tiagoView.PlayerEffects.Add(new YC.Domain.State.PlayerEffectFactView
            {
                FactId = "fact.D09.inv", SourceItemId = "item.D09", DefinitionId = "entrepreneur.ability.D09",
                AbilityId = "entrepreneur.D09.investment", DetailPlayerId = 1, Activation = YC.Domain.Cards.PlayerDetailActivation.Held
            });

            var baseEntries = YC.Presentation.Workflows.PlayerDetailEntryProjector.Project(tiagoView, definitions);
            Assert.That(baseEntries, Has.Count.EqualTo(1));
            var baseEntryId = baseEntries[0].EntryId;
            Assert.That(RenderEntry(baseEntries[0]), Does.Contain("支付4金券").And.Contain("掷2个骰子，获得1声望"));

            // 激活 D01(-2金) + D03(+4金,+2声望,额外选骰) + D06(+4金,+1声望,3骰) + D01.exchange
            tiagoView.PlayerEffects.Add(new YC.Domain.State.PlayerEffectFactView
            {
                FactId = "fact.D01.face", SourceItemId = "item.D1", DefinitionId = "entrepreneur.round.D.1",
                AbilityId = "entrepreneur.face.D01", DetailPlayerId = 1, Activation = YC.Domain.Cards.PlayerDetailActivation.Held
            });
            tiagoView.PlayerEffects.Add(new YC.Domain.State.PlayerEffectFactView
            {
                FactId = "fact.D01.ex", SourceItemId = "item.D1", DefinitionId = "entrepreneur.round.D.1",
                AbilityId = "entrepreneur.D01.exchange", DetailPlayerId = 1, Activation = YC.Domain.Cards.PlayerDetailActivation.Held
            });
            tiagoView.PlayerEffects.Add(new YC.Domain.State.PlayerEffectFactView
            {
                FactId = "fact.D03", SourceItemId = "item.D3", DefinitionId = "entrepreneur.round.D.3",
                AbilityId = "entrepreneur.face.D03", DetailPlayerId = 1, Activation = YC.Domain.Cards.PlayerDetailActivation.Held
            });
            tiagoView.PlayerEffects.Add(new YC.Domain.State.PlayerEffectFactView
            {
                FactId = "fact.D06", SourceItemId = "item.D5", DefinitionId = "entrepreneur.round.D.5",
                AbilityId = "entrepreneur.face.D06", DetailPlayerId = 1, Activation = YC.Domain.Cards.PlayerDetailActivation.Held
            });
            tiagoView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "r1", SourceItemId = "item.D1", RuleOwnerItemId = "item.D09", RuleRef = "entrepreneur.face.D01", DetailPlayerId = 1 });
            tiagoView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "r3", SourceItemId = "item.D3", RuleOwnerItemId = "item.D09", RuleRef = "entrepreneur.face.D03", DetailPlayerId = 1 });
            tiagoView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "r5", SourceItemId = "item.D5", RuleOwnerItemId = "item.D09", RuleRef = "entrepreneur.face.D06", DetailPlayerId = 1 });

            var comboA = YC.Presentation.Workflows.PlayerDetailEntryProjector.Project(tiagoView, definitions);
            Assert.That(comboA, Has.Count.EqualTo(2), "D01+D03+D06 应仅呈现基金投资与声望换分 2 条");
            var invA = comboA.Single(e => e.AbilityId == "entrepreneur.D09.investment");
            Assert.That(invA.EntryId, Is.EqualTo(baseEntryId), "汇总更新不得破坏原有行 EntryId 稳定性");
            var invAText = RenderEntry(invA);
            Assert.That(invAText, Does.Contain("支付10金券").And.Contain("掷3个骰子，获得4声望").And.Contain("额外选择1个点数不同的骰子"));
            Assert.That(RenderEntry(comboA.Single(e => e.AbilityId == "entrepreneur.D01.exchange")), Does.Contain("支付3声望"));

            // 切换为 D02 + D04(+1基础资源,+1声望,±1) + D05(+1基础资源,换分-1声望)
            tiagoView.PlayerRules.Clear();
            tiagoView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "r1b", SourceItemId = "item.D1", RuleOwnerItemId = "item.D09", RuleRef = "entrepreneur.face.D02", DetailPlayerId = 1 });
            tiagoView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "r3b", SourceItemId = "item.D3", RuleOwnerItemId = "item.D09", RuleRef = "entrepreneur.face.D04", DetailPlayerId = 1 });
            tiagoView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "r5b", SourceItemId = "item.D5", RuleOwnerItemId = "item.D09", RuleRef = "entrepreneur.face.D05", DetailPlayerId = 1 });

            var comboB = YC.Presentation.Workflows.PlayerDetailEntryProjector.Project(tiagoView, definitions);
            Assert.That(comboB, Has.Count.EqualTo(2));
            var invBText = RenderEntry(comboB.Single(e => e.AbilityId == "entrepreneur.D09.investment"));
            Assert.That(invBText, Does.Contain("支付4金券与合计2个源岩／源石／异铁").And.Contain("掷2个骰子，获得2声望").And.Contain("骰子点数+1或-1"));
            Assert.That(RenderEntry(comboB.Single(e => e.AbilityId == "entrepreneur.D01.exchange")), Does.Contain("支付2声望"));

            // --- 2. 保罗（P09）1A + 3A 汇总至帮派标记行且不重复挂供应标记 ---
            var paulView = new YC.Domain.State.GameStateView
            {
                ViewerRole = YC.Domain.State.GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                HasAbilityActionCatalog = true
            };
            paulView.Players.Add(new YC.Domain.State.PlayerStateView { PlayerId = 1, Name = "玩家1" });
            paulView.ItemZones.Items.Add(new YC.Domain.Items.ItemInstanceState { ItemId = "item.P09", DefinitionId = "entrepreneur.ability.P09" });
            paulView.ItemZones.Items.Add(new YC.Domain.Items.ItemInstanceState { ItemId = "item.P1", DefinitionId = "entrepreneur.round.P.1" });
            paulView.ItemZones.Items.Add(new YC.Domain.Items.ItemInstanceState { ItemId = "item.P3", DefinitionId = "entrepreneur.round.P.3" });
            paulView.PlayerEffects.Add(new YC.Domain.State.PlayerEffectFactView
            {
                FactId = "fact.P09.place", SourceItemId = "item.P09", DefinitionId = "entrepreneur.ability.P09",
                AbilityId = "entrepreneur.P09.place", DetailPlayerId = 1, Activation = YC.Domain.Cards.PlayerDetailActivation.Held,
                GrantingRuleFactIds = new List<string> { "rp3" }
            });
            paulView.PlayerEffects.Add(new YC.Domain.State.PlayerEffectFactView
            {
                FactId = "fact.P09.dep", SourceItemId = "item.P09", DefinitionId = "entrepreneur.ability.P09",
                AbilityId = "entrepreneur.P09.departure", DetailPlayerId = 1, Activation = YC.Domain.Cards.PlayerDetailActivation.Held,
                GrantingRuleFactIds = new List<string> { "rp1" }
            });
            paulView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "rp1", SourceItemId = "item.P1", RuleOwnerItemId = "item.P09", RuleRef = "entrepreneur.face.P01", DetailPlayerId = 1 });
            paulView.PlayerRules.Add(new YC.Domain.State.PlayerRuleFactView { FactId = "rp3", SourceItemId = "item.P3", RuleOwnerItemId = "item.P09", RuleRef = "entrepreneur.face.P03", DetailPlayerId = 1 });

            var paulEntries = YC.Presentation.Workflows.PlayerDetailEntryProjector.Project(paulView, definitions);
            Assert.That(paulEntries, Has.Count.EqualTo(2), "P03 应汇总至 P09.place 行，不额外生成冲突行");
            var paulPlace = paulEntries.Single(e => e.AbilityId == "entrepreneur.P09.place");
            var paulDep = paulEntries.Single(e => e.AbilityId == "entrepreneur.P09.departure");
            Assert.That(paulPlace.IncludeSupplyMarkers, Is.True);
            Assert.That(paulDep.IncludeSupplyMarkers, Is.False, "授权规则行不得重复渲染供应区帮派标记");
            Assert.That(RenderEntry(paulPlace), Does.Contain("只能放置帮派影响力"));
        }
    }
}
