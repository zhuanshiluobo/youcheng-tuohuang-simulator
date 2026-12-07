using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using YC.Presentation;

namespace YC.Editor
{
    public static class UiThemeBuildReadiness
    {
        public const string CatalogAssetPath = "Assets/YC/Presentation/Content/UiThemeCatalog.asset";
        public const string TypographyCatalogAssetPath =
            "Assets/YC/Presentation/CommonUi/Content/UiTypographyCatalog.asset";
        public const string GameSettingsPrefabPath =
            "Assets/YC/Presentation/Prefabs/GameSettings/GameSettingsMenu.prefab";
        internal static readonly string[] ProductionScenePaths =
        {
            "Assets/Scenes/StartScene.unity",
            "Assets/Scenes/SampleScene.unity",
            "Assets/Scenes/ThreePlayerScene.unity"
        };
        internal static readonly string[] StandaloneScenePaths =
        {
            "Assets/Scenes/LoadingScene.unity",
            "Assets/Scenes/CollectionRoom.unity"
        };

        public static UiThemeCatalog LoadRequiredCatalog()
        {
            var catalog = AssetDatabase.LoadAssetAtPath<UiThemeCatalog>(CatalogAssetPath);
            var reason = string.Empty;
            if (catalog == null || !catalog.TryValidateConfiguration(out reason))
            {
                throw new InvalidOperationException("缺少有效的 UiThemeCatalog：" + reason);
            }

            var assets = AssetDatabase.LoadAllAssetsAtPath(CatalogAssetPath);
            if (assets.Length != 1 || assets[0] != catalog || !AssetDatabase.Contains(catalog))
            {
                throw new InvalidOperationException("UiThemeCatalog 必须是唯一持久主资产。");
            }

            return catalog;
        }

        public static UiThemeCatalog RebuildCatalogAsset()
        {
            var catalog = AssetDatabase.LoadAssetAtPath<UiThemeCatalog>(CatalogAssetPath);
            if (catalog == null)
            {
                catalog = ScriptableObject.CreateInstance<UiThemeCatalog>();
                AssetDatabase.CreateAsset(catalog, CatalogAssetPath);
            }

            catalog.ConfigureCanonicalValuesForEditor();
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            return LoadRequiredCatalog();
        }

        public static UiThemeCatalog InitializeRequiredTheme()
        {
            var catalog = LoadRequiredCatalog();
            UiTheme.Initialize(catalog);
            return catalog;
        }

        public static UiTypographyCatalog LoadRequiredTypographyCatalog()
        {
            var typography = AssetDatabase.LoadAssetAtPath<UiTypographyCatalog>(TypographyCatalogAssetPath);
            var reason = string.Empty;
            if (typography == null || !typography.TryValidateConfiguration(out reason))
            {
                throw new InvalidOperationException("缺少有效的 UiTypographyCatalog：" + reason);
            }

            return typography;
        }

        public static void ValidateReadyForBuild()
        {
            try
            {
                var catalog = LoadRequiredCatalog();
                LoadRequiredTypographyCatalog();
                foreach (var prefabPath in GameSettingsAssetSources.PrefabPaths)
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                    if (prefab == null || !prefab.activeSelf)
                    {
                        throw new InvalidOperationException("GameSettings Prefab 缺失或根对象被禁用。");
                    }

                    var bootstraps = prefab.GetComponentsInChildren<UiThemeBootstrap>(true);
                    var reason = string.Empty;
                    if (bootstraps.Length != 1 || bootstraps[0].gameObject != prefab ||
                        !bootstraps[0].enabled || bootstraps[0].Catalog != catalog ||
                        !bootstraps[0].TryValidateConfiguration(out reason))
                    {
                        throw new InvalidOperationException("UiThemeBootstrap 数量、位置、启用状态或目录引用无效：" + reason);
                    }

                    var themeOrder = GetExecutionOrder(typeof(UiThemeBootstrap));
                    if (themeOrder >= GetExecutionOrder(typeof(CityStyleSpecialActionCatalogBootstrap)) ||
                        themeOrder >= GetExecutionOrder(typeof(FacilityCatalogBootstrap)))
                    {
                        throw new InvalidOperationException("UiThemeBootstrap 必须早于其他内容 bootstrap 执行。");
                    }

                    ValidateSavedProductionSceneConnections(prefab, catalog, bootstraps[0]);
                }

                ValidateStandaloneSceneConnections(catalog);
                ValidateUiTextAssetCompliance();
            }
            catch (BuildFailedException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new BuildFailedException("UiTheme build readiness 失败：" + exception.Message);
            }
        }

        internal static void ValidateSavedProductionSceneConnections(
            GameObject prefab, UiThemeCatalog catalog, UiThemeBootstrap bootstrap)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab, out var prefabGuid, out long rootId) ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(bootstrap, out var componentGuid, out long bootstrapId) ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(catalog, out var catalogGuid, out long catalogId) ||
                prefabGuid != componentGuid || rootId == 0 || bootstrapId == 0 || catalogId == 0)
            {
                throw new InvalidOperationException("无法解析 UiTheme prefab 或 catalog 的持久标识。");
            }

            var script = MonoScript.FromMonoBehaviour(bootstrap);
            if (script == null || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(
                    script, out var scriptGuid, out long scriptId) || scriptId == 0)
            {
                throw new InvalidOperationException("无法解析 UiThemeBootstrap 脚本标识。");
            }

            var enabledScenes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scene in EditorBuildSettings.scenes)
            {
                if (scene.enabled) enabledScenes.Add(scene.path.Replace('\\', '/'));
            }

            foreach (var scenePath in ProductionScenePaths)
            {
                if (GameSettingsAssetSources.ForScene(scenePath) != AssetDatabase.GetAssetPath(prefab))
                    continue;
                if (!enabledScenes.Contains(scenePath) || !File.Exists(scenePath))
                {
                    throw new InvalidOperationException("正式场景未启用或缺失：" + scenePath);
                }

                ValidateSavedSceneYaml(scenePath, File.ReadAllText(scenePath), prefabGuid, rootId,
                    bootstrapId, catalogGuid, catalogId, scriptGuid);
            }
        }

        internal static void ValidateStandaloneSceneConnections(UiThemeCatalog catalog)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(catalog, out var catalogGuid, out long catalogId) ||
                catalogId == 0)
            {
                throw new InvalidOperationException("无法解析 UiThemeCatalog 持久标识。");
            }

            var enabledScenes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scene in EditorBuildSettings.scenes)
            {
                if (scene.enabled) enabledScenes.Add(scene.path.Replace('\\', '/'));
            }

            var themeScriptGuid = AssetDatabase.AssetPathToGUID("Assets/YC/Presentation/UiThemeBootstrap.cs");
            var fontScriptGuid = AssetDatabase.AssetPathToGUID("Assets/YC/Presentation/FontRefreshDriver.cs");
            foreach (var scenePath in StandaloneScenePaths)
            {
                if (!enabledScenes.Contains(scenePath) || !File.Exists(scenePath))
                {
                    throw new InvalidOperationException("独立正式场景未启用或缺失：" + scenePath);
                }

                var yaml = File.ReadAllText(scenePath);
                if (!Regex.IsMatch(yaml, @"m_Script:\s*\{fileID:\s*11500000,\s*guid:\s*" + Regex.Escape(themeScriptGuid) + @",\s*type:\s*3\}", RegexOptions.IgnoreCase) ||
                    !Regex.IsMatch(yaml, @"themeCatalog:\s*\{fileID:\s*" + catalogId + @",\s*guid:\s*" + Regex.Escape(catalogGuid) + @",\s*type:\s*\d+\}", RegexOptions.IgnoreCase))
                {
                    throw new InvalidOperationException(scenePath + " 缺少有效的 UiThemeBootstrap 或 UiThemeCatalog 接线。");
                }

                if (!Regex.IsMatch(yaml, @"m_Script:\s*\{fileID:\s*11500000,\s*guid:\s*" + Regex.Escape(fontScriptGuid) + @",\s*type:\s*3\}", RegexOptions.IgnoreCase))
                {
                    throw new InvalidOperationException(scenePath + " 缺少 FontRefreshDriver 组件。");
                }
            }
        }

        internal static void ValidateSavedSceneYaml(string scenePath, string yaml, string prefabGuid,
            long rootId, long bootstrapId, string catalogGuid, long catalogId, string scriptGuid)
        {
            var blocks = Regex.Matches(yaml ?? string.Empty, @"^--- !u!1001 &.*?(?=^--- !u!|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline);
            var source = "m_SourcePrefab: {fileID: 100100000, guid: " + prefabGuid + ", type: 3}";
            var matches = new List<string>();
            foreach (Match block in blocks) if (block.Value.Contains(source)) matches.Add(block.Value);
            if (matches.Count != 1) throw new InvalidOperationException(scenePath + " 必须保留唯一 GameSettings prefab 实例。");
            if (Regex.IsMatch(yaml, @"m_Script:\s*\{fileID:\s*-?\d+,\s*guid:\s*" + Regex.Escape(scriptGuid) + @",\s*type:\s*3\}", RegexOptions.IgnoreCase))
                throw new InvalidOperationException(scenePath + " 包含额外的 UiThemeBootstrap 组件。");

            var blockText = matches[0];
            var removed = Regex.Match(blockText,
                @"m_RemovedComponents:\s*(?<items>.*?)(?=\s*m_RemovedGameObjects:|\z)",
                RegexOptions.Singleline).Groups["items"].Value;
            if (Regex.IsMatch(removed, @"fileID:\s*" + bootstrapId + @",\s*guid:\s*" + Regex.Escape(prefabGuid), RegexOptions.IgnoreCase))
            {
                throw new InvalidOperationException("UiThemeBootstrap 已被场景 override 删除。");
            }
            RejectOverride(scenePath, blockText, prefabGuid, rootId, "m_IsActive", "0");
            RejectOverride(scenePath, blockText, prefabGuid, bootstrapId, "m_Enabled", "0");
            var pattern = @"target:\s*\{fileID:\s*" + bootstrapId + @",\s*guid:\s*" + Regex.Escape(prefabGuid) + @",\s*type:\s*\d+\}\s*\r?\n\s*propertyPath:\s*themeCatalog\s*\r?\n\s*value:.*?\r?\n\s*objectReference:\s*\{fileID:\s*(?<id>-?\d+)(?:,\s*guid:\s*(?<guid>[0-9a-f]+),\s*type:\s*\d+)?\}";
            foreach (Match match in Regex.Matches(blockText, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                if (long.Parse(match.Groups["id"].Value) != catalogId || !string.Equals(match.Groups["guid"].Value, catalogGuid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(scenePath + " 覆盖了 UiThemeBootstrap 的 themeCatalog 引用。");
            }
        }

        private static void RejectOverride(string scenePath, string block, string prefabGuid, long targetId, string property, string forbidden)
        {
            var pattern = @"target:\s*\{fileID:\s*" + targetId + @",\s*guid:\s*" + Regex.Escape(prefabGuid) + @",\s*type:\s*\d+\}\s*\r?\n\s*propertyPath:\s*" + property + @"\s*\r?\n\s*value:\s*" + forbidden;
            if (Regex.IsMatch(block, pattern, RegexOptions.IgnoreCase)) throw new InvalidOperationException(scenePath + " 禁用了 UiTheme prefab 内容。");
        }

        internal static void ValidateUiTextAssetCompliance()
        {
            const string textScriptGuid = "5f7201a12d95ffc409449d95f23cf332";
            const string semanticLabelGuid = "8794106eabe49b74694172d3466b5417";
            const string notoFallbackGuid = "36dc20363ed04374b8e0ffab577935af";
            const string yaheiGuid = "583ab100aa403d043b49362948eef356";

            var files = new List<string>();
            files.AddRange(ProductionScenePaths);
            files.AddRange(StandaloneScenePaths);
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets/YC/Presentation" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path)) files.Add(path);
            }

            var violations = new List<string>();
            foreach (var assetPath in files)
            {
                if (!File.Exists(assetPath)) continue;
                var yaml = File.ReadAllText(assetPath);
                if (yaml.IndexOf(semanticLabelGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                    violations.Add(assetPath + ": 存在已退役组件 UiSemanticLabel");

                var blocks = Regex.Matches(yaml, @"^--- !u!114 &.*?(?=^--- !u!|\z)",
                    RegexOptions.Multiline | RegexOptions.Singleline);
                foreach (Match block in blocks)
                {
                    var text = block.Value;
                    if (text.IndexOf(textScriptGuid, StringComparison.OrdinalIgnoreCase) < 0 ||
                        text.IndexOf("m_FontSize:", StringComparison.Ordinal) < 0)
                        continue;

                    if (Regex.IsMatch(text, @"m_FontStyle:\s*[1-9]"))
                        violations.Add(assetPath + ": 存在伪加粗/斜体 m_FontStyle != 0");
                    if (text.IndexOf(notoFallbackGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                        violations.Add(assetPath + ": Text 直接绑定了兜底字体 NotoSansCJKsc-Regular");
                    if (text.IndexOf(yaheiGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                        violations.Add(assetPath + ": Text 仍绑定已退役字体 MicrosoftYaHei");

                    var bestFit = Regex.Match(text, @"m_BestFit:\s*(\d+)");
                    if (bestFit.Success && bestFit.Groups[1].Value == "1")
                    {
                        var vo = Regex.Match(text, @"m_VerticalOverflow:\s*(\d+)");
                        if (vo.Success && vo.Groups[1].Value == "1")
                            violations.Add(assetPath + ": 存在 BestFit=1 && VerticalOverflow=1 矛盾配置");
                        var min = Regex.Match(text, @"m_MinSize:\s*(\d+)");
                        var max = Regex.Match(text, @"m_MaxSize:\s*(\d+)");
                        var fs = Regex.Match(text, @"m_FontSize:\s*(\d+)");
                        if (min.Success && int.Parse(min.Groups[1].Value) < UiTypographyCatalog.CanonicalMinimumReadableFontSize)
                            violations.Add(assetPath + ": BestFit MinSize 低于 12");
                        if (max.Success && fs.Success && int.Parse(max.Groups[1].Value) < int.Parse(fs.Groups[1].Value))
                            violations.Add(assetPath + ": BestFit MaxSize 小于 FontSize");
                    }
                }
            }

            const string eventProfilePath = "Assets/YC/Presentation/Content/EventChoiceDialogLayoutProfile.asset";
            if (File.Exists(eventProfilePath))
            {
                var profileYaml = File.ReadAllText(eventProfilePath);
                if (Regex.IsMatch(profileYaml, @"^\s*FontStyle:\s*[1-9]", RegexOptions.Multiline))
                    violations.Add(eventProfilePath + ": 存在伪粗体 FontStyle != 0");
            }

            if (violations.Count > 0)
            {
                throw new InvalidOperationException("UI 文本与字体合规性预检失败（" + violations.Count + " 项）：" +
                    string.Join("；", violations.GetRange(0, Math.Min(10, violations.Count))));
            }
        }

        private static int GetExecutionOrder(Type type)
        {
            var attribute = (DefaultExecutionOrder)Attribute.GetCustomAttribute(
                type, typeof(DefaultExecutionOrder));
            if (attribute == null)
            {
                throw new InvalidOperationException(type.Name + " 缺少 DefaultExecutionOrder。");
            }

            return attribute.order;
        }
    }
}
