#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using UnityEngine;

namespace YC.Presentation
{
    internal static class AndroidPackagedContent
    {
        private const string CorePrefix = "assets/Content/core/";
        private const string DiyPrefix = "assets/BuiltinDiy/";
        private static string prepared;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void LoadCore() { _ = ExternalContentRuntime.Pack; }

        internal static string Prepare()
        {
            if (prepared != null) return prepared;
            var root = Path.Combine(UnityEngine.Application.temporaryCachePath, "PackagedCore", UnityEngine.Application.buildGUID);
            using var apk = ZipFile.OpenRead(UnityEngine.Application.dataPath);
            if (!Directory.Exists(root)) InstallDirectory(apk, CorePrefix, root);
            var packages = apk.Entries.Where(e => e.FullName.StartsWith(DiyPrefix, StringComparison.Ordinal) &&
                e.FullName.EndsWith("/pack.json", StringComparison.Ordinal))
                .Select(e => e.FullName.Substring(DiyPrefix.Length).Split('/')).Where(parts => parts.Length == 3).ToArray();
            foreach (var parts in packages)
            {
                var id = parts[0];
                var version = parts[1];
                if (!YC.Infrastructure.Lua.DiyIdentifiers.ValidPackId(id) || id == "core")
                    throw new InvalidDataException("内置 DIY 包标识无效。");
                YC.Infrastructure.Lua.DiyVersion.Parse(version, id);
                var destination = Path.Combine(UnityEngine.Application.persistentDataPath, "Mods", id, version);
                if (!Directory.Exists(destination)) InstallDirectory(apk, DiyPrefix + id + "/" + version + "/", destination);
            }
            return prepared = root;
        }

        private static void InstallDirectory(ZipArchive apk, string prefix, string target)
        {
            // 包内容完整落盘后再公开给同步扫描器。中途退出后的临时目录不出现在 Mods 中。
            var staging = Path.Combine(Path.GetDirectoryName(target), ".staging-" + Guid.NewGuid().ToString("N"));
            if (prefix.StartsWith(DiyPrefix, StringComparison.Ordinal))
                staging = Path.Combine(UnityEngine.Application.persistentDataPath, "ModStaging", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var boundary = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            try
            {
                foreach (var entry in apk.Entries)
                {
                    if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.Name.Length == 0) continue;
                    var path = Path.GetFullPath(Path.Combine(staging, entry.FullName.Substring(prefix.Length)));
                    if (!path.StartsWith(boundary, StringComparison.Ordinal)) throw new InvalidDataException("包文件路径越界。");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using var source = entry.Open();
                    using var sink = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    source.CopyTo(sink);
                }
                if (!File.Exists(Path.Combine(staging, "pack.json"))) throw new InvalidDataException("安装包中缺少内容清单。");
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                Directory.Move(staging, target);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }
    }
}
#endif
