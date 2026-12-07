using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using YC.Application.Sessions;

namespace YC.Tests.EditMode
{
    // 使用项目内独立夹具验证存档读取，不访问用户存档，也不替代正常界面测试。
    public sealed class MatchSaveReadMemoryR1Tests
    {
        private static Type StoreType => Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
        private static object Store(string root) => Activator.CreateInstance(StoreType, root);
        private static MatchSaveData Read(object store, int slot) =>
            (MatchSaveData)StoreType.GetMethod("Read").Invoke(store, new object[] { slot });
        private static void SaveSlot(object store, MatchSaveData data, int slot) =>
            ((Task)StoreType.GetMethod("SaveAsync").Invoke(store, new object[] { data, slot })).GetAwaiter().GetResult();

        private static string Digest(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(bytes));
        }

        [Test]
        public void HashMatchesUtf8AcrossBlockAndSurrogateBoundaries()
        {
            var hash = StoreType.GetMethod("Hash", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(hash, Is.Not.Null);
            foreach (string value in new[] { "", "中文与换行\n", new string('a', 4095) + "😀后续",
                new string('x', 4095) + "\ud800后续", new string('z', 4096) + "\udc00结束", new string('中', 32780) })
                Assert.That((string)hash.Invoke(null, new object[] { value }), Is.EqualTo(Digest(Encoding.UTF8.GetBytes(value))));
        }

        [Test]
        public void ReadKeepsIntegrityChecksAndRejectsDamagedMetaOrCompressedPayload()
        {
            var save = MatchSaveResumeTests.Save();
            var root = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "MemoryReadFixture-r1", "integrity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = Store(root);
                SaveSlot(store, save, 0);
                string metaPath = Path.Combine(root, "manual-1.meta.json");
                string payloadPath = Path.Combine(root, "manual-1.save.gz");
                Assert.That(File.Exists(metaPath), Is.True);
                Assert.That(File.Exists(payloadPath), Is.True);

                string originalMeta = File.ReadAllText(metaPath);
                byte[] originalPayload = File.ReadAllBytes(payloadPath);
                Assert.That(Read(store, 0).GameId, Is.EqualTo(save.GameId));

                File.WriteAllText(metaPath, originalMeta + " \r\n");
                Assert.That(Read(store, 0).GameId, Is.EqualTo(save.GameId));

                File.WriteAllText(metaPath, originalMeta + "{}");
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));

                var damaged = JObject.Parse(originalMeta); damaged["PayloadSha256"] = "not-a-valid-checksum";
                File.WriteAllText(metaPath, damaged.ToString(Formatting.None));
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));

                damaged = JObject.Parse(originalMeta); damaged.Remove("Format");
                File.WriteAllText(metaPath, damaged.ToString(Formatting.None));
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));

                damaged = JObject.Parse(originalMeta); damaged["Version"] = 3;
                File.WriteAllText(metaPath, damaged.ToString(Formatting.None));
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));

                damaged = JObject.Parse(originalMeta); damaged["Unrecognized"] = true;
                File.WriteAllText(metaPath, damaged.ToString(Formatting.None));
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));

                File.WriteAllText(metaPath, originalMeta.Substring(0, originalMeta.Length - 1));
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));

                File.WriteAllText(metaPath, originalMeta);
                Assert.That(Read(store, 0).GameId, Is.EqualTo(save.GameId));

                byte[] badPayload = (byte[])originalPayload.Clone();
                badPayload[badPayload.Length / 2] ^= 0xFF;
                File.WriteAllBytes(payloadPath, badPayload);
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));

                File.WriteAllBytes(payloadPath, originalPayload);
                Assert.That(Read(store, 0).GameId, Is.EqualTo(save.GameId));

                var coldStore = Store(root);
                SaveSlot(coldStore, save, 0);
                Assert.That(Read(coldStore, 0).GameId, Is.EqualTo(save.GameId));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        public void PreviewListReadsOnlyMetadataWithoutRetainingArchiveOrAllowingValidation()
        {
            var save = MatchSaveResumeTests.Save();
            var root = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "MemoryReadFixture-r1", "preview-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = Store(root);
                SaveSlot(store, save, 0);
                object FirstPreview() => ((System.Collections.IEnumerable)StoreType.GetMethod("ListPreviews").Invoke(store, null)).Cast<object>().First();
                var slot = FirstPreview();
                var preview = (MatchSaveData)slot.GetType().GetField("Data").GetValue(slot);
                Assert.That(preview, Is.Not.Null);
                Assert.That(preview.GameId, Is.EqualTo(save.GameId));
                Assert.That(preview.ContentHash, Is.EqualTo(save.ContentHash));
                Assert.That(preview.ArchiveJson, Is.Null);
                Assert.That(preview.ContinuationJson, Is.Null);
                Assert.That(preview.SimulationBaselineJson, Is.Null);
                Assert.That(preview.SimulationCheckpointJson, Is.Null);
                Assert.That(JToken.DeepEquals(preview.ReadArchiveMetadata(), save.ReadArchiveMetadata()), Is.True);

                preview.ReadArchiveMetadata()["CurrentPlayerId"] = -123;
                Assert.That(JToken.DeepEquals(preview.ReadArchiveMetadata(), save.ReadArchiveMetadata()), Is.True,
                    "调用方更改展示副本不得污染后续读取。");

                preview.Seats[0].PlayerName = "修改预览";
                var secondPreview = (MatchSaveData)FirstPreview().GetType().GetField("Data").GetValue(FirstPreview());
                Assert.That(secondPreview.Seats[0].PlayerName, Is.EqualTo(save.Seats[0].PlayerName),
                    "缓存的展示数据不能被调用方修改。");
                Assert.Throws<InvalidOperationException>(() => preview.Validate(), "展示副本不能作为完整存档恢复。");

                Assert.That(Read(store, 0).ArchiveJson, Is.EqualTo(save.ArchiveJson));

                string payloadPath = Path.Combine(root, "manual-1.save.gz");
                byte[] bytes = File.ReadAllBytes(payloadPath);
                bytes[bytes.Length - 2] ^= 0x0F;
                File.WriteAllBytes(payloadPath, bytes);
                Assert.Throws<TargetInvocationException>(() => Read(store, 0));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        public void AutomaticSlotsRollOverOldestAndNeverBlockManualResumeRead()
        {
            var save = MatchSaveResumeTests.Save();
            var root = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "MemoryReadFixture-r1", "capacity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = Store(root);
                SaveSlot(store, save, 0);
                int autoCount = (int)StoreType.GetField("AutomaticSlotCount").GetValue(null);

                for (int i = 1; i <= autoCount; i++)
                {
                    File.Copy(Path.Combine(root, "manual-1.meta.json"), Path.Combine(root, $"auto-{i}.meta.json"));
                    File.Copy(Path.Combine(root, "manual-1.save.gz"), Path.Combine(root, $"auto-{i}.save.gz"));
                    var meta = JObject.Parse(File.ReadAllText(Path.Combine(root, $"auto-{i}.meta.json")));
                    meta["SaveId"] = $"auto-{i}";
                    meta["IsAutomatic"] = true;
                    meta["GameId"] = $"other-game-{i}";
                    meta["SavedUtcTicks"] = DateTime.UtcNow.AddMinutes(i).Ticks;
                    File.WriteAllText(Path.Combine(root, $"auto-{i}.meta.json"), meta.ToString(Formatting.None));
                }

                var readById = StoreType.GetMethod("ReadForResumeById");
                var args = new object[] { "manual-1", null, null };
                var loaded = (MatchSaveData)readById.Invoke(store, args);
                Assert.That(loaded.GameId, Is.EqualTo(save.GameId));
                Assert.That(args[2], Is.Not.Null);

                loaded.Seats[0].PlayerName = "外部修改";
                loaded.ArchiveJson = "外部修改";
                var repeatArgs = new object[] { "manual-1", null, null };
                var repeated = (MatchSaveData)readById.Invoke(store, repeatArgs);
                Assert.That(repeated.Seats[0].PlayerName, Is.EqualTo(save.Seats[0].PlayerName));
                Assert.That(repeated.ArchiveJson, Is.EqualTo(save.ArchiveJson));

                string metaFile = Path.Combine(root, "manual-1.meta.json");
                var tampered = JObject.Parse(File.ReadAllText(metaFile));
                tampered["PayloadSha256"] = "tampered";
                File.WriteAllText(metaFile, tampered.ToString(Formatting.None));
                Assert.Throws<TargetInvocationException>(() => readById.Invoke(store, new object[] { "manual-1", null, null }));
                Assert.That(StoreType.GetField("resumeCache", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(store), Is.Null);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }
}
