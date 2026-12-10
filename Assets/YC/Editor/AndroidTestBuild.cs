#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Android;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using YC.Infrastructure.Lua;

namespace YC.Editor
{
    public sealed class AndroidTestBuild : BuildPlayerProcessor, IPostGenerateGradleAndroidProject, IUnityLinkerProcessor
    {
        public override int callbackOrder => 0;
        private static string EosConfig => Environment.GetEnvironmentVariable("NOMADCITY_ANDROID_EOS_CONFIG");

        public override void PrepareForBuild(BuildPlayerContext context)
        {
            if (context.BuildPlayerOptions.target != BuildTarget.Android) return;
            if (!File.Exists(EosConfig)) throw new BuildFailedException("缺少安卓 EOS 测试配置，请使用安卓测试包构建脚本。");
            context.AddAdditionalPathToStreamingAssets(EosConfig, "EOS/crossplay.json");
            var labConfig = Environment.GetEnvironmentVariable("YC_TABLET_LAB_CONFIG");
            if (!string.IsNullOrEmpty(labConfig))
                context.AddAdditionalPathToStreamingAssets(labConfig, "tablet-lab.json");
            var packs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in Directory.GetDirectories(Path.GetFullPath("内置DIY/包")))
            {
                var manifest = Path.Combine(source, "pack.json");
                var pack = DiyPackManifest.Parse(JObject.Parse(File.ReadAllText(manifest)), manifest);
                if (!packs.Add(pack.PackId)) throw new BuildFailedException("内置 DIY 包 ID 重复：" + pack.PackId);
                context.AddAdditionalPathToStreamingAssets(source, "BuiltinDiy/" + pack.PackId + "/" + pack.Version);
            }
        }

        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityEditor.UnityLinker.UnityLinkerBuildPipelineData data) =>
            report.summary.platform == BuildTarget.Android ? Path.GetFullPath("Assets/YC/Editor/AndroidSerialization.xml") : null;

        public void OnPostGenerateGradleAndroidProject(string path)
        {
            var config = JObject.Parse(File.ReadAllText(EosConfig));
            var location = Path.Combine(path, "src/main/res/values/nomadcity_eos.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(location));
            new XDocument(new XElement("resources", new XElement("string", new XAttribute("name", "eos_login_protocol_scheme"),
                "eos." + ((string)config["ClientId"]).ToLowerInvariant()))).Save(location);
        }

        public static void Build()
        {
            var output = Environment.GetEnvironmentVariable("NOMADCITY_ANDROID_OUTPUT");
            if (string.IsNullOrWhiteSpace(output)) throw new BuildFailedException("缺少 APK 输出路径。");
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            var backend = PlayerSettings.GetScriptingBackend(BuildTargetGroup.Android);
            var orientation = PlayerSettings.defaultInterfaceOrientation;
            var oldArchitecture = PlayerSettings.Android.targetArchitectures;
            var oldId = PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android);
            var oldCode = PlayerSettings.Android.bundleVersionCode;
            var oldMin = PlayerSettings.Android.minSdkVersion;
            var oldTarget = PlayerSettings.Android.targetSdkVersion;
            var oldBundle = EditorUserBuildSettings.buildAppBundle;
            var oldCompilerConfig = PlayerSettings.GetIl2CppCompilerConfiguration(BuildTargetGroup.Android);
            bool enableNativeO2 = Environment.GetEnvironmentVariable("YC_ANDROID_DISABLE_OPT") != "1";
            string oldIl2CppArgs = enableNativeO2 ? PlayerSettings.GetAdditionalIl2CppArgs() : null;
            try
            {
                PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, "com.zhuanshiluobo.youchengtuohuangsimulator");
                PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
                PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
                PlayerSettings.Android.bundleVersionCode = int.Parse(Environment.GetEnvironmentVariable("NOMADCITY_ANDROID_VERSION_CODE"));
                PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel23;
                PlayerSettings.Android.targetSdkVersion = (AndroidSdkVersions)35;
                PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
                EditorUserBuildSettings.buildAppBundle = false;
                if (enableNativeO2)
                {
                    PlayerSettings.SetIl2CppCompilerConfiguration(BuildTargetGroup.Android, Il2CppCompilerConfiguration.Release);
                    PlayerSettings.SetAdditionalIl2CppArgs((oldIl2CppArgs + " --compiler-flags=-O2").TrimStart());
                }
                var defines = new System.Collections.Generic.List<string>();
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("YC_TABLET_LAB_CONFIG")))
                {
                    defines.Add("YC_CROSSPLAY_TABLET");
                    if (Environment.GetEnvironmentVariable("YC_QA_PREVIOUS_FIELD_COMPARISON") == "1")
                        defines.Add("YC_QA_PREVIOUS_FIELD_COMPARISON");
                    if (Environment.GetEnvironmentVariable("YC_QA_GENERIC_PAYLOAD_COMPARISON") == "1")
                        defines.Add("YC_QA_GENERIC_PAYLOAD_COMPARISON");
                }
                if (Environment.GetEnvironmentVariable("YC_CROSSPLAY_FIXTURE") == "1")
                {
                    defines.Add("YC_CROSSPLAY_FIXTURE");
                }
                var result = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
                    scenes = EditorBuildSettings.scenes.Where(scene => scene.enabled).Select(scene => scene.path).ToArray(),
                    locationPathName = output, target = BuildTarget.Android, options = BuildOptions.None,
                    extraScriptingDefines = defines.ToArray()
                });
                if (result.summary.result != BuildResult.Succeeded) throw new BuildFailedException("安卓构建失败。");
            }
            finally
            {
                PlayerSettings.defaultInterfaceOrientation = orientation;
                PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, backend);
                PlayerSettings.Android.targetArchitectures = oldArchitecture;
                PlayerSettings.Android.minSdkVersion = oldMin;
                PlayerSettings.Android.targetSdkVersion = oldTarget;
                PlayerSettings.Android.bundleVersionCode = oldCode;
                PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, oldId);
                EditorUserBuildSettings.buildAppBundle = oldBundle;
                if (enableNativeO2)
                {
                    PlayerSettings.SetIl2CppCompilerConfiguration(BuildTargetGroup.Android, oldCompilerConfig);
                    PlayerSettings.SetAdditionalIl2CppArgs(oldIl2CppArgs ?? string.Empty);
                }
            }
        }
    }
}
#endif
