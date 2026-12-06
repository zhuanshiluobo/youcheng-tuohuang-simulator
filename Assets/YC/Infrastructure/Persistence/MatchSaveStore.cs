using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using YC.Application.Sessions;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Infrastructure.Persistence
{
    public enum MatchSaveSizePhase { None, Started, Prepared, Committed, Completed, Failed, Cancelled }

    // 仅含标量；各阶段携带本笔入队序号，旧准备/落盘值不能归到后来的失败或取消。
    public readonly struct MatchSaveSizeStatistics
    {
        public readonly bool Enabled;
        public readonly long LastEnqueuedSequence, LastStartedSequence, LastPreparedSequence, LastCommittedSequence, LastFinishedSequence;
        public readonly MatchSaveSizePhase LastStartedPhase, LastFinishedPhase;
        public readonly int? LastPreparedArchiveChars, LastPreparedContinuationChars;
        public readonly long? LastCommittedFileBytes;
        internal MatchSaveSizeStatistics(bool enabled, long enqueuedSequence, long startedSequence, MatchSaveSizePhase startedPhase,
            long preparedSequence, int? archiveChars, int? continuationChars, long committedSequence, long? fileBytes,
            long finishedSequence, MatchSaveSizePhase finishedPhase)
        {
            Enabled = enabled; LastEnqueuedSequence = enqueuedSequence; LastStartedSequence = startedSequence; LastStartedPhase = startedPhase;
            LastPreparedSequence = preparedSequence; LastPreparedArchiveChars = archiveChars; LastPreparedContinuationChars = continuationChars;
            LastCommittedSequence = committedSequence; LastCommittedFileBytes = fileBytes;
            LastFinishedSequence = finishedSequence; LastFinishedPhase = finishedPhase;
        }
    }

    public sealed class MatchSaveSlot
    {
        public int Index;
        public string SaveId;
        public bool IsAutomatic;
        public bool IsLatest;
        public bool Exists;
        public MatchSaveData Data;
        public string Error;
    }

    /// <summary>双文件压缩存档仓库（.meta.json 轻量头 + .save.gz 压缩本体），支持 5 个滚动自动槽与动态多手动槽。</summary>
    public sealed class MatchSaveStore
    {
        public const int AutomaticSlotCount = 5;
        public const int MaxManualSaves = 100;
        private const int LegacyManualAliasCount = 3;
        private static readonly Regex ValidSaveIdPattern = new Regex(@"^(auto-[1-5]|manual-[a-z0-9-]+)$", RegexOptions.Compiled);
        private static readonly Regex LegacySaveFilePattern = new Regex(@"^(manual|auto)-[1-3]\.json(\.tmp|\.bak)?$", RegexOptions.Compiled);
        private static readonly Regex ManagedFilePattern = new Regex(@"^(auto-[1-5]|manual-[a-z0-9-]+)\.(meta\.json|save\.gz)(\.tmp)?$", RegexOptions.Compiled);

        private sealed class SaveFieldsResolver : DefaultContractResolver
        {
            protected override List<MemberInfo> GetSerializableMembers(Type objectType)
            {
                var fields = new List<MemberInfo>(objectType.GetFields(BindingFlags.Instance | BindingFlags.Public));
                if (objectType == typeof(EffectRuntimeState))
                    fields.Insert(fields.FindIndex(field => field.Name == nameof(EffectRuntimeState.LastFaultCode)),
                        objectType.GetProperty(nameof(EffectRuntimeState.Journal)));
                return fields;
            }
        }

        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new SaveFieldsResolver(),
            TypeNameHandling = TypeNameHandling.None,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            MaxDepth = 1024,
            MissingMemberHandling = MissingMemberHandling.Error
        };

        [Serializable]
        private sealed class SaveHeaderEnvelope
        {
            public string Format;
            public int Version;
            public int SnapshotSchemaVersion;
            public int JournalSchemaVersion;
            public string SaveId = string.Empty;
            public bool IsAutomatic;
            public long SavedUtcTicks;
            public LaunchMode Mode;
            public bool LocalTestNetwork;
            public int LocalPlayerId;
            public ulong HostSteamId;
            public string MapId = string.Empty;
            public string GameId = string.Empty;
            public int Round;
            public string ContentHash = string.Empty;
            public string PayloadSha256 = string.Empty;
            public long PayloadCompressedBytes;
            public List<MatchSaveSeat> Seats = new List<MatchSaveSeat>();
            public MatchSavePreviewDto Preview;
        }

        internal readonly struct FileIdentity
        {
            internal readonly string Digest;
            internal readonly long Bytes;
            internal FileIdentity(string digest, long bytes) { Digest = digest; Bytes = bytes; }
        }

        public sealed class ResumeReadObservation
        {
            internal readonly MatchSaveStore owner;
            internal readonly string saveId;
            internal readonly string gameId;
            internal readonly FileIdentity identity;
            internal ResumeReadObservation(MatchSaveStore owner, string saveId, string gameId, FileIdentity identity)
            { this.owner = owner; this.saveId = saveId; this.gameId = gameId; this.identity = identity; }
        }

        private sealed class ValidatedPreview
        {
            internal readonly MatchSaveData Data;
            internal readonly FileIdentity File;
            internal readonly string SaveId;
            internal readonly bool IsAutomatic;
            internal ValidatedPreview(string saveId, bool isAutomatic, MatchSaveData data, FileIdentity file)
            { SaveId = saveId; IsAutomatic = isAutomatic; Data = data; File = file; }
        }

        private const long MaxResumeCacheCharacters = 64L * 1024 * 1024;
        private sealed class ValidatedResume
        {
            internal readonly string SaveId;
            internal readonly FileIdentity File;
            internal readonly MatchSaveData Data;
            internal ValidatedResume(string saveId, FileIdentity file, MatchSaveData data)
            { SaveId = saveId; File = file; Data = data; }
        }

        // 保留 BoundedUtf8Writer 与 HashUtf8Bounded/Hash 合同（供流式压缩写盘与校验复测使用）。
        private static string Hash(string value) => HashUtf8Bounded(value);

        private static string HashUtf8Bounded(string value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            using (var writer = new BoundedUtf8Writer(null, true, true))
            {
                writer.Write(value);
                return writer.Complete().Digest;
            }
        }

        private sealed class BoundedUtf8Writer : TextWriter
        {
            private const int CharacterBlock = 4096;
            private readonly Stream output;
            private readonly Encoding utf8 = new UTF8Encoding(false);
            private readonly Encoder encoder;
            private readonly char[] characters = new char[CharacterBlock];
            private readonly byte[] encoded;
            private readonly bool hashRequired;
            private SHA256 hash;
            private long bytes;
            private int characterCount;
            private bool completed, disposed;
            private FileIdentity identity;

            internal BoundedUtf8Writer(Stream output, bool identify, bool hashRequired = false)
            {
                this.output = output; this.hashRequired = hashRequired;
                encoder = utf8.GetEncoder(); encoded = new byte[utf8.GetMaxByteCount(CharacterBlock)];
                if (identify)
                {
                    if (hashRequired) hash = SHA256.Create() ?? throw new CryptographicException("无法建立存档校验哈希。");
                    else { try { hash = SHA256.Create(); } catch { } }
                }
            }
            public override Encoding Encoding => utf8;
            public override IFormatProvider FormatProvider => CultureInfo.InvariantCulture;
            private void EnsureWriting()
            { if (disposed || completed) throw new ObjectDisposedException(nameof(BoundedUtf8Writer)); }
            private void DropOptionalHash()
            {
                var old = hash; hash = null;
                try { old?.Dispose(); } catch { }
            }
            private void WriteEncoded(int count)
            {
                if (count == 0) return;
                output?.Write(encoded, 0, count);
                bytes += count;
                if (hash == null) return;
                if (hashRequired) hash.TransformBlock(encoded, 0, count, encoded, 0);
                else { try { hash.TransformBlock(encoded, 0, count, encoded, 0); } catch { DropOptionalHash(); } }
            }
            private void EncodePending(bool flush)
            {
                WriteEncoded(encoder.GetBytes(characters, 0, characterCount, encoded, 0, flush));
                characterCount = 0;
            }
            public override void Write(char value)
            {
                EnsureWriting(); characters[characterCount++] = value;
                if (characterCount == CharacterBlock) EncodePending(false);
            }
            public override void Write(string value)
            {
                EnsureWriting(); if (value == null) return;
                for (int offset = 0; offset < value.Length;)
                {
                    int count = Math.Min(CharacterBlock - characterCount, value.Length - offset);
                    value.CopyTo(offset, characters, characterCount, count);
                    characterCount += count; offset += count;
                    if (characterCount == CharacterBlock) EncodePending(false);
                }
            }
            public override void Write(char[] buffer, int index, int count)
            {
                EnsureWriting();
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (index < 0 || count < 0 || index > buffer.Length - count) throw new ArgumentOutOfRangeException();
                while (count != 0)
                {
                    int part = Math.Min(CharacterBlock - characterCount, count);
                    Array.Copy(buffer, index, characters, characterCount, part);
                    characterCount += part; index += part; count -= part;
                    if (characterCount == CharacterBlock) EncodePending(false);
                }
            }
            public override void Flush()
            {
                if (disposed) throw new ObjectDisposedException(nameof(BoundedUtf8Writer));
                if (!completed) EncodePending(true);
            }
            internal FileIdentity Complete()
            {
                if (completed) return identity;
                Flush();
                if (hash != null)
                {
                    if (hashRequired)
                    {
                        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        identity = new FileIdentity(Convert.ToBase64String(hash.Hash), bytes);
                    }
                    else
                    {
                        try
                        {
                            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            identity = new FileIdentity(Convert.ToBase64String(hash.Hash), bytes);
                        }
                        catch { DropOptionalHash(); }
                    }
                }
                completed = true; return identity;
            }
            protected override void Dispose(bool disposing)
            {
                disposed = true;
                if (disposing && hash != null)
                {
                    if (hashRequired) hash.Dispose();
                    else DropOptionalHash();
                    hash = null;
                }
                base.Dispose(disposing);
            }
        }

        private sealed class IdentityReadStream : Stream
        {
            private readonly Stream inner;
            private readonly SHA256 hash = SHA256.Create();
            private long bytes;
            internal IdentityReadStream(Stream inner) { this.inner = inner; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = inner.Read(buffer, offset, count);
                if (read != 0) { hash.TransformBlock(buffer, offset, read, buffer, offset); bytes += read; }
                return read;
            }
            internal FileIdentity Complete()
            { hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0); return new FileIdentity(Convert.ToBase64String(hash.Hash), bytes); }
            protected override void Dispose(bool disposing) { if (disposing) hash.Dispose(); base.Dispose(disposing); }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private readonly string directory;
        private readonly object queueLock = new object();
        private readonly object previewLock = new object();
        private readonly object resumeLock = new object();
        private readonly object purgeLock = new object();
        private readonly Dictionary<string, ValidatedPreview> previewCache = new Dictionary<string, ValidatedPreview>(StringComparer.Ordinal);
        private ValidatedResume resumeCache;
        private Task tail = Task.CompletedTask;
        private readonly bool trackStatistics;
        private bool legacyMigrationPurged;
        private long enqueued, started, completed, failed, cancelled, pending, active, outstanding, peakOutstanding;
        private long sizeStartedSequence, sizePreparedSequence, sizeCommittedSequence, sizeFinishedSequence;
        private MatchSaveSizePhase sizePhase, sizeFinishedPhase;
        private int? sizePreparedArchiveChars, sizePreparedContinuationChars;
        private long? sizeCommittedFileBytes;

        public MatchSaveStore(string directory) : this(directory, false) { }
        public MatchSaveStore(string directory, bool trackStatistics) { this.directory = directory; this.trackStatistics = trackStatistics; }

        public MatchSaveQueueStatistics ReadQueueStatistics()
        {
            lock (queueLock) return new MatchSaveQueueStatistics(trackStatistics, enqueued, started, completed, failed,
                cancelled, pending, active, outstanding, peakOutstanding);
        }

        public MatchSaveSizeStatistics ReadSizeStatistics()
        {
            lock (queueLock) return new MatchSaveSizeStatistics(trackStatistics, enqueued, sizeStartedSequence, sizePhase,
                sizePreparedSequence, sizePreparedArchiveChars, sizePreparedContinuationChars, sizeCommittedSequence,
                sizeCommittedFileBytes, sizeFinishedSequence, sizeFinishedPhase);
        }

        public static bool IsValidSaveId(string saveId)
            => !string.IsNullOrEmpty(saveId) && saveId.Length <= 80 && ValidSaveIdPattern.IsMatch(saveId);

        public static bool IsAutomaticSaveId(string saveId)
            => !string.IsNullOrEmpty(saveId) && saveId.StartsWith("auto-", StringComparison.Ordinal);

        private static string AutomaticSlotId(int slotNumber)
        {
            if (slotNumber < 1 || slotNumber > AutomaticSlotCount) throw new ArgumentOutOfRangeException(nameof(slotNumber));
            return "auto-" + slotNumber.ToString(CultureInfo.InvariantCulture);
        }

        private string MetaPathForId(string saveId)
        {
            if (!IsValidSaveId(saveId)) throw new ArgumentException("存档标识无效。", nameof(saveId));
            return Path.Combine(directory, saveId + ".meta.json");
        }

        private string PayloadPathForId(string saveId)
        {
            if (!IsValidSaveId(saveId)) throw new ArgumentException("存档标识无效。", nameof(saveId));
            return Path.Combine(directory, saveId + ".save.gz");
        }

        // 兼容辅助：供性能路径校验和旧整数槽位映射。
        private string PathFor(int slot)
        {
            if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
            if (slot < LegacyManualAliasCount) return MetaPathForId("manual-" + (slot + 1));
            if (slot < LegacyManualAliasCount + AutomaticSlotCount)
                return MetaPathForId(AutomaticSlotId(slot - LegacyManualAliasCount + 1));
            throw new ArgumentOutOfRangeException(nameof(slot));
        }

        public void BeginMatch(string gameId, bool isNewMatch)
        {
            if (isNewMatch) lock (resumeLock) resumeCache = null;
        }
        public void SetRestoreSource(int slot, string gameId) { }
        public void SetRestoreSourceById(string saveId, string gameId) { }
        public void ProtectAutomaticSlot(int slot) { }
        public void EnsureResumeCapacity(string gameId) { }
        public void EnsureResumeCapacityForRead(string gameId, ResumeReadObservation observation) { }

        public bool HasSaves()
        {
            EnsureVersionMigrationPurgedOnce();
            if (!Directory.Exists(directory)) return false;
            foreach (var file in Directory.EnumerateFiles(directory, "*.meta.json", SearchOption.TopDirectoryOnly))
            {
                var saveId = ExtractSaveIdFromMetaPath(file);
                if (saveId != null) return true;
            }
            return false;
        }

        public Task PurgeOutdatedSavesAsync(Func<GameRuleConfiguration, string> expectedContentHashResolver = null)
        {
            lock (queueLock)
            {
                var previous = tail;
                tail = Task.Run(async () =>
                {
                    try { await previous.ConfigureAwait(false); } catch { }
                    PurgeOutdatedSavesCore(expectedContentHashResolver);
                });
                return tail;
            }
        }

        public void PurgeOutdatedSaves(Func<GameRuleConfiguration, string> expectedContentHashResolver = null)
            => PurgeOutdatedSavesCore(expectedContentHashResolver);

        private void EnsureVersionMigrationPurgedOnce()
        {
            lock (purgeLock)
            {
                if (legacyMigrationPurged) return;
                PurgeOutdatedSavesCore(null, deleteBrokenUnreadableMeta: false);
                legacyMigrationPurged = true;
            }
        }

        private void PurgeOutdatedSavesCore(Func<GameRuleConfiguration, string> expectedContentHashResolver, bool deleteBrokenUnreadableMeta = true)
        {
            if (!Directory.Exists(directory)) return;
            var metaFiles = new HashSet<string>(StringComparer.Ordinal);
            var payloadFiles = new HashSet<string>(StringComparer.Ordinal);

            foreach (var fullPath in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(fullPath);
                if (LegacySaveFilePattern.IsMatch(fileName))
                {
                    TryDeleteSingleFile(fullPath);
                    continue;
                }
                var match = ManagedFilePattern.Match(fileName);
                if (!match.Success) continue;
                string saveId = match.Groups[1].Value;
                string kind = match.Groups[2].Value;
                bool isTemp = match.Groups[3].Success;
                if (isTemp) continue; // 不打扰在途原子写盘的临时文件。
                if (kind == "meta.json") metaFiles.Add(saveId);
                else if (kind == "save.gz") payloadFiles.Add(saveId);
            }

            // 仅凭孤立 .save.gz（无 .meta.json）无法读取元数据：清理残余体文件。
            foreach (var orphanPayloadId in payloadFiles.Where(id => !metaFiles.Contains(id)).ToList())
            {
                TryDeleteSingleFile(PayloadPathForId(orphanPayloadId));
                InvalidateCaches(orphanPayloadId);
            }

            foreach (var saveId in metaFiles)
            {
                string metaPath = MetaPathForId(saveId);
                string payloadPath = PayloadPathForId(saveId);
                bool hasPayload = payloadFiles.Contains(saveId);
                bool shouldDelete = false;
                try
                {
                    var header = ReadHeaderEnvelope(metaPath, out _);
                    if (header.Format != "YC.MatchSave" ||
                        header.Version != MatchSaveData.CurrentVersion ||
                        header.SnapshotSchemaVersion != HostSnapshotDto.CurrentSchemaVersion ||
                        header.JournalSchemaVersion != HostJournalDto.CurrentSchemaVersion ||
                        !string.Equals(header.SaveId, saveId, StringComparison.Ordinal))
                    {
                        shouldDelete = true;
                    }
                    else if (!hasPayload)
                    {
                        // 未传哈希解析器时保留缺 payload 的同版本 meta 供诊断显错；显式清理时清除孤立 meta。
                        shouldDelete = deleteBrokenUnreadableMeta;
                    }
                    else if (expectedContentHashResolver != null && header.Preview?.RuleConfiguration != null)
                    {
                        string expectedHash = expectedContentHashResolver(header.Preview.RuleConfiguration);
                        if (!string.IsNullOrEmpty(expectedHash) &&
                            !string.Equals(expectedHash, header.ContentHash, StringComparison.Ordinal))
                        {
                            shouldDelete = true;
                        }
                    }
                }
                catch (Exception ex) when (ex is JsonException || ex is InvalidDataException || ex is FormatException)
                {
                    // 显式升级清理时删除损坏/旧结构 meta；懒加载只删除明确旧版本号，保留损坏 v4 给显错测试。
                    if (IsOutdatedVersionHeader(metaPath) || deleteBrokenUnreadableMeta)
                        shouldDelete = true;
                }
                catch { }

                if (shouldDelete)
                {
                    TryDeleteSavePair(saveId);
                    InvalidateCaches(saveId);
                }
            }
        }

        private static bool IsOutdatedVersionHeader(string metaPath)
        {
            try
            {
                string text = File.ReadAllText(metaPath, Encoding.UTF8);
                var obj = JObject.Parse(text);
                string format = (string)obj["Format"];
                int? version = (int?)obj["Version"];
                int? snap = (int?)obj["SnapshotSchemaVersion"];
                int? journal = (int?)obj["JournalSchemaVersion"];
                if (format != "YC.MatchSave") return true;
                if (version != MatchSaveData.CurrentVersion) return true;
                if (snap != null && snap != HostSnapshotDto.CurrentSchemaVersion) return true;
                if (journal != null && journal != HostJournalDto.CurrentSchemaVersion) return true;
                return false;
            }
            catch { return false; }
        }

        private static string ExtractSaveIdFromMetaPath(string path)
        {
            string name = Path.GetFileName(path);
            if (!name.EndsWith(".meta.json", StringComparison.Ordinal)) return null;
            string id = name.Substring(0, name.Length - ".meta.json".Length);
            return IsValidSaveId(id) ? id : null;
        }

        private List<string> EnumerateSaveIds()
        {
            if (!Directory.Exists(directory)) return new List<string>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(directory, "*.meta.json", SearchOption.TopDirectoryOnly))
            {
                var id = ExtractSaveIdFromMetaPath(file);
                if (id != null) ids.Add(id);
            }
            foreach (var file in Directory.EnumerateFiles(directory, "*.save.gz", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                string id = name.Substring(0, name.Length - ".save.gz".Length);
                if (IsValidSaveId(id)) ids.Add(id);
            }
            return ids.ToList();
        }

        // ============ 读取入口 ============

        public MatchSaveData Read(int slot) => ReadById(ResolveSaveIdForIndexOrLegacySlot(slot), null, out _);

        public MatchSaveData ReadWithValidation(int slot, MatchSaveData.ValidationScope validation)
        {
            if (validation == null) throw new ArgumentNullException(nameof(validation));
            return ReadById(ResolveSaveIdForIndexOrLegacySlot(slot), validation, out _);
        }

        public MatchSaveData ReadForResume(int slot, MatchSaveData.ValidationScope validation, out ResumeReadObservation observation)
            => ReadForResumeById(ResolveSaveIdForIndexOrLegacySlot(slot), validation, out observation);

        public MatchSaveData ReadById(string saveId) => ReadById(saveId, null, out _);

        public MatchSaveData ReadWithValidationById(string saveId, MatchSaveData.ValidationScope validation)
        {
            if (validation == null) throw new ArgumentNullException(nameof(validation));
            return ReadById(saveId, validation, out _);
        }

        public MatchSaveData ReadForResumeById(string saveId, MatchSaveData.ValidationScope validation, out ResumeReadObservation observation)
        {
            EnsureVersionMigrationPurgedOnce();
            var cached = ReadUnchangedResume(saveId);
            if (cached != null)
            {
                var copy = cached.Data.CreateDetachedCopy();
                if (validation == null) copy.Validate(); else validation.Validate(copy);
                observation = new ResumeReadObservation(this, saveId, copy.GameId, cached.File);
                return copy;
            }
            lock (resumeLock) resumeCache = null;
            var data = ReadById(saveId, validation, out var identity);
            long retained = (long)(data.ArchiveJson?.Length ?? 0) + (data.ContinuationJson?.Length ?? 0) +
                (data.SimulationBaselineJson?.Length ?? 0) + (data.SimulationCheckpointJson?.Length ?? 0) +
                (data.ReplayCommandsJson?.Length ?? 0) + (data.BotStateJson?.Length ?? 0);
            var snapshot = identity.Digest != null && retained <= MaxResumeCacheCharacters
                ? new ValidatedResume(saveId, identity, data.CreateDetachedCopy()) : null;
            lock (resumeLock) resumeCache = snapshot;
            observation = identity.Digest == null ? null : new ResumeReadObservation(this, saveId, data.GameId, identity);
            return data;
        }

        private string ResolveSaveIdForIndexOrLegacySlot(int slot)
        {
            if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
            if (slot < LegacyManualAliasCount)
            {
                string legacyManual = "manual-" + (slot + 1);
                if (File.Exists(MetaPathForId(legacyManual)) || File.Exists(PayloadPathForId(legacyManual)))
                    return legacyManual;
            }
            else if (slot < LegacyManualAliasCount + AutomaticSlotCount)
            {
                string legacyAuto = AutomaticSlotId(slot - LegacyManualAliasCount + 1);
                if (File.Exists(MetaPathForId(legacyAuto)) || File.Exists(PayloadPathForId(legacyAuto)))
                    return legacyAuto;
            }
            var previews = ListPreviews();
            if (slot < previews.Count && !string.IsNullOrEmpty(previews[slot].SaveId))
                return previews[slot].SaveId;
            return slot < LegacyManualAliasCount ? "manual-" + (slot + 1) :
                slot < LegacyManualAliasCount + AutomaticSlotCount ? AutomaticSlotId(slot - LegacyManualAliasCount + 1) :
                throw new FileNotFoundException("找不到指定存档槽位。", slot.ToString(CultureInfo.InvariantCulture));
        }

        private ValidatedResume ReadUnchangedResume(string saveId)
        {
            ValidatedResume cached;
            lock (resumeLock) cached = resumeCache;
            if (cached == null || !string.Equals(cached.SaveId, saveId, StringComparison.Ordinal)) return null;
            try
            {
                var current = ReadPairIdentity(saveId);
                return current.HasValue && current.Value.Bytes == cached.File.Bytes && current.Value.Digest == cached.File.Digest
                    ? cached : null;
            }
            catch (Exception error) when (!(error is OutOfMemoryException)) { return null; }
        }

        private MatchSaveData ReadById(string saveId, MatchSaveData.ValidationScope validation, out FileIdentity pairIdentity)
        {
            EnsureVersionMigrationPurgedOnce();
            if (!IsValidSaveId(saveId)) throw new ArgumentException("存档标识无效。", nameof(saveId));
            string metaPath = MetaPathForId(saveId);
            string payloadPath = PayloadPathForId(saveId);
            var header = ReadHeaderEnvelope(metaPath, out var metaIdentity);
            ValidateHeaderEnvelope(header, saveId);

            MatchSaveData data;
            FileIdentity payloadFileIdentity;
            string decompressedSha256;
            using (var fileStream = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var rawHashStream = new IdentityReadStream(fileStream))
            using (var gzip = new GZipStream(rawHashStream, CompressionMode.Decompress, leaveOpen: true))
            using (var payloadHashStream = new IdentityReadStream(gzip))
            using (var textReader = new StreamReader(payloadHashStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true))
            using (var jsonReader = new JsonTextReader(textReader) { CloseInput = false, MaxDepth = JsonSettings.MaxDepth })
            {
                data = JsonSerializer.CreateDefault(JsonSettings).Deserialize<MatchSaveData>(jsonReader);
                while (jsonReader.Read())
                    if (jsonReader.TokenType != JsonToken.Comment)
                        throw new InvalidDataException("存档正文包含额外非法的 JSON 内容。");
                decompressedSha256 = payloadHashStream.Complete().Digest;
                // 读取可能残留在 gzip 尾部的字节，确保文件哈希完整。
                byte[] drain = new byte[256];
                while (rawHashStream.Read(drain, 0, drain.Length) > 0) { }
                payloadFileIdentity = rawHashStream.Complete();
            }

            if (data == null) throw new InvalidDataException("对局存档内容为空。");
            if (!string.Equals(decompressedSha256, header.PayloadSha256, StringComparison.Ordinal))
                throw new InvalidDataException("存档完整性检查失败（SHA-256 不匹配），无法读取。");
            if (data.GameId != header.GameId || data.ContentHash != header.ContentHash ||
                data.Round != header.Round || data.LocalPlayerId != header.LocalPlayerId ||
                data.SavedUtcTicks != header.SavedUtcTicks)
                throw new InvalidDataException("存档元数据与压缩正文不一致。");

            if (validation == null) data.Validate(); else validation.Validate(data);
            pairIdentity = CombineIdentity(metaIdentity, payloadFileIdentity);
            return data;
        }

        private FileIdentity? ReadPairIdentity(string saveId)
        {
            string metaPath = MetaPathForId(saveId);
            string payloadPath = PayloadPathForId(saveId);
            if (!File.Exists(metaPath) || !File.Exists(payloadPath)) return null;
            FileIdentity meta, payload;
            using (var s = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                meta = ReadFileIdentity(s);
            using (var s = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                payload = ReadFileIdentity(s);
            return CombineIdentity(meta, payload);
        }

        private static FileIdentity CombineIdentity(FileIdentity meta, FileIdentity payload)
            => new FileIdentity(meta.Digest + ":" + payload.Digest, meta.Bytes + payload.Bytes);

        private static SaveHeaderEnvelope ReadHeaderEnvelope(string metaPath, out FileIdentity fileIdentity)
        {
            using (var stream = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var hashing = new IdentityReadStream(stream))
            using (var textReader = new StreamReader(hashing, Encoding.UTF8, true, 4096, true))
            using (var reader = new JsonTextReader(textReader) { CloseInput = false, MaxDepth = JsonSettings.MaxDepth })
            {
                var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                while (reader.Read())
                    if (reader.TokenType != JsonToken.Comment)
                        throw new InvalidDataException("存档元数据包含额外内容。");
                var envelope = root.ToObject<SaveHeaderEnvelope>(JsonSerializer.CreateDefault(JsonSettings));
                fileIdentity = hashing.Complete();
                return envelope;
            }
        }

        private static void ValidateHeaderEnvelope(SaveHeaderEnvelope header, string expectedSaveId)
        {
            if (header == null || header.Format != "YC.MatchSave" ||
                header.Version != MatchSaveData.CurrentVersion ||
                header.SnapshotSchemaVersion != HostSnapshotDto.CurrentSchemaVersion ||
                header.JournalSchemaVersion != HostJournalDto.CurrentSchemaVersion ||
                !string.Equals(header.SaveId, expectedSaveId, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(header.GameId) || string.IsNullOrEmpty(header.ContentHash) ||
                string.IsNullOrEmpty(header.PayloadSha256) || header.SavedUtcTicks <= 0 ||
                header.Preview == null)
            {
                throw new InvalidDataException("不支持此存档版本或存档元数据损坏。");
            }
        }

        private static MatchSaveData HeaderToPreviewData(SaveHeaderEnvelope header)
        {
            var skeleton = new MatchSaveData
            {
                Format = header.Format,
                Version = header.Version,
                SavedUtcTicks = header.SavedUtcTicks,
                Mode = header.Mode,
                LocalTestNetwork = header.LocalTestNetwork,
                LocalPlayerId = header.LocalPlayerId,
                HostSteamId = header.HostSteamId,
                MapId = header.MapId,
                GameId = header.GameId,
                Round = header.Round,
                ContentHash = header.ContentHash,
                Seats = header.Seats?.Select(s => s?.Clone()).ToList() ?? new List<MatchSaveSeat>(),
                Preview = header.Preview
            };
            return MatchSaveData.CreateMetadataPreviewFromHeader(skeleton);
        }

        // ============ 列表枚举（仅读轻量 .meta.json） ============

        public List<MatchSaveSlot> List()
        {
            EnsureVersionMigrationPurgedOnce();
            var previews = ListPreviews();
            var result = new List<MatchSaveSlot>(previews.Count);
            foreach (var item in previews)
            {
                var full = new MatchSaveSlot
                {
                    Index = item.Index,
                    SaveId = item.SaveId,
                    IsAutomatic = item.IsAutomatic,
                    IsLatest = item.IsLatest,
                    Exists = item.Exists
                };
                if (item.Exists)
                {
                    try { full.Data = ReadById(item.SaveId, null, out _); }
                    catch (Exception ex) { full.Error = YC.Domain.Presentation.LocalizedErrorCatalog.FormatExceptionForPlayer("读取存档失败", ex); }
                }
                result.Add(full);
            }
            return result;
        }

        public Task<List<MatchSaveSlot>> ListAsync() => Task.Run(List);

        public List<MatchSaveSlot> ListPreviews()
        {
            EnsureVersionMigrationPurgedOnce();
            var ids = EnumerateSaveIds();
            if (ids.Count == 0) return new List<MatchSaveSlot>();

            var items = new MatchSaveSlot[ids.Count];
            using (var gate = new SemaphoreSlim(4, 4))
            {
                var tasks = new Task[ids.Count];
                for (int i = 0; i < ids.Count; i++)
                {
                    int idx = i;
                    string id = ids[i];
                    tasks[i] = Task.Run(() =>
                    {
                        gate.Wait();
                        try { items[idx] = ReadPreviewById(id); }
                        finally { gate.Release(); }
                    });
                }
                Task.WhenAll(tasks).GetAwaiter().GetResult();
            }

            var autoList = items.Where(s => s.IsAutomatic).OrderByDescending(s => s.Data?.SavedUtcTicks ?? long.MinValue)
                .ThenBy(s => s.SaveId, StringComparer.Ordinal).ToList();
            var manualList = items.Where(s => !s.IsAutomatic).OrderByDescending(s => s.Data?.SavedUtcTicks ?? long.MinValue)
                .ThenBy(s => s.SaveId, StringComparer.Ordinal).ToList();

            bool markedLatest = false;
            foreach (var slot in autoList)
            {
                if (!markedLatest && slot.Data != null && slot.Error == null)
                {
                    slot.IsLatest = true;
                    markedLatest = true;
                }
            }

            var ordered = new List<MatchSaveSlot>(autoList.Count + manualList.Count);
            ordered.AddRange(autoList);
            ordered.AddRange(manualList);
            for (int i = 0; i < ordered.Count; i++) ordered[i].Index = i;
            return ordered;
        }

        public Task<List<MatchSaveSlot>> ListPreviewsAsync() => Task.Run(ListPreviews);

        private MatchSaveSlot ReadPreviewById(string saveId)
        {
            bool isAuto = IsAutomaticSaveId(saveId);
            string metaPath = MetaPathForId(saveId);
            string payloadPath = PayloadPathForId(saveId);
            var slot = new MatchSaveSlot
            {
                SaveId = saveId,
                IsAutomatic = isAuto,
                Exists = File.Exists(metaPath) || File.Exists(payloadPath)
            };
            if (!slot.Exists)
            {
                lock (previewLock) previewCache.Remove(saveId);
                return slot;
            }
            try
            {
                if (!File.Exists(metaPath) || !File.Exists(payloadPath))
                    throw new FileNotFoundException("存档文件不完整，缺少元数据或压缩正文。");

                ValidatedPreview cached;
                lock (previewLock) previewCache.TryGetValue(saveId, out cached);
                FileIdentity metaId;
                using (var s = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    metaId = ReadFileIdentity(s);

                if (cached != null && cached.File.Bytes == metaId.Bytes && cached.File.Digest == metaId.Digest)
                {
                    slot.Data = cached.Data.CreateMetadataPreview();
                    return slot;
                }

                var header = ReadHeaderEnvelope(metaPath, out _);
                ValidateHeaderEnvelope(header, saveId);
                var preview = HeaderToPreviewData(header);
                slot.Data = preview.CreateMetadataPreview();
                lock (previewLock) previewCache[saveId] = new ValidatedPreview(saveId, isAuto, preview, metaId);
            }
            catch (Exception ex)
            {
                lock (previewLock) previewCache.Remove(saveId);
                slot.Data = null;
                slot.Error = ex.Message;
            }
            return slot;
        }

        // ============ 写入与自动/手动槽位调度 ============

        public Task SaveAsync(MatchSaveData data, int manualSlot = -1)
        {
            if (manualSlot < -1) throw new ArgumentOutOfRangeException(nameof(manualSlot));
            string targetId = manualSlot < 0 ? null : "manual-" + (manualSlot + 1);
            return SaveInternalAsync(data, isAutomatic: manualSlot < 0, targetSaveId: targetId);
        }

        public Task SaveManualAsync(MatchSaveData data, string targetSaveId = null)
        {
            if (targetSaveId != null && (!IsValidSaveId(targetSaveId) || IsAutomaticSaveId(targetSaveId)))
                throw new ArgumentException("手动存档目标标识无效。", nameof(targetSaveId));
            return SaveInternalAsync(data, isAutomatic: false, targetSaveId: targetSaveId);
        }

        private Task SaveInternalAsync(MatchSaveData data, bool isAutomatic, string targetSaveId)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            data.Validate();
            var cloned = CloneDataForBackground(data);
            string gameId = cloned.GameId, contentHash = cloned.ContentHash;
            int? archiveChars = trackStatistics ? cloned.ArchiveJson?.Length : null;
            int? continuationChars = trackStatistics ? cloned.ContinuationJson?.Length : null;
            return EnqueueSave(() => Task.FromResult(new PreparedSaveInput(cloned, archiveChars, continuationChars)),
                gameId, contentHash, isAutomatic, targetSaveId, CancellationToken.None, null, null, 0);
        }

        public Task SavePreparedAsync(Func<Task<MatchSaveData>> prepare, string gameId, string contentHash, int manualSlot = -1,
            CancellationToken cancellation = default)
        {
            if (prepare == null) throw new ArgumentNullException(nameof(prepare));
            return SavePreparedWithValidationAsync(_ => prepare(), gameId, contentHash, manualSlot, cancellation);
        }

        public Task SavePreparedWithValidationAsync(Func<MatchSaveData.ValidationScope, Task<MatchSaveData>> prepare,
            string gameId, string contentHash, int manualSlot = -1, CancellationToken cancellation = default, IMatchSaveTrace trace = null,
            MatchSaveWeakObservation weak = null)
        {
            if (manualSlot < -1) throw new ArgumentOutOfRangeException(nameof(manualSlot));
            string targetId = manualSlot < 0 ? null : "manual-" + (manualSlot + 1);
            return SavePreparedCoreAsync(prepare, gameId, contentHash, isAutomatic: manualSlot < 0, targetSaveId: targetId, cancellation, trace, weak);
        }

        public Task SavePreparedManualAsync(Func<MatchSaveData.ValidationScope, Task<MatchSaveData>> prepare,
            string gameId, string contentHash, string targetSaveId = null, CancellationToken cancellation = default,
            IMatchSaveTrace trace = null, MatchSaveWeakObservation weak = null)
        {
            if (targetSaveId != null && (!IsValidSaveId(targetSaveId) || IsAutomaticSaveId(targetSaveId)))
                throw new ArgumentException("手动存档目标标识无效。", nameof(targetSaveId));
            return SavePreparedCoreAsync(prepare, gameId, contentHash, isAutomatic: false, targetSaveId: targetSaveId, cancellation, trace, weak);
        }

        private Task SavePreparedCoreAsync(Func<MatchSaveData.ValidationScope, Task<MatchSaveData>> prepare,
            string gameId, string contentHash, bool isAutomatic, string targetSaveId, CancellationToken cancellation,
            IMatchSaveTrace trace, MatchSaveWeakObservation weak)
        {
            if (prepare == null) throw new ArgumentNullException(nameof(prepare));
            long weakId = weak?.CandidateId ?? 0;
            return EnqueueSave(async () =>
            {
                using var validation = new MatchSaveData.ValidationScope(trace);
                MatchSaveTraceScope.Point(trace, "save.prepare.begin");
                MatchSaveData data;
                try { data = await prepare(validation).ConfigureAwait(false) ?? throw new InvalidDataException("确认存档内容为空。"); }
                finally { MatchSaveTraceScope.Point(trace, "save.prepare.end"); }
                if (data.GameId != gameId || data.ContentHash != contentHash)
                    throw new InvalidDataException("确认存档与入队对局身份不一致。");
                weak?.Prepared(weakId, data, ReadQueueStatistics());
                validation.Validate(data);
                validation.Dispose();
                return new PreparedSaveInput(data, trackStatistics ? data.ArchiveJson?.Length : null,
                    trackStatistics ? data.ContinuationJson?.Length : null);
            }, gameId, contentHash, isAutomatic, targetSaveId, cancellation, trace, weak, weakId);
        }

        private readonly struct PreparedSaveInput
        {
            internal readonly MatchSaveData Data;
            internal readonly int? ArchiveChars, ContinuationChars;
            internal PreparedSaveInput(MatchSaveData data, int? archiveChars, int? continuationChars)
            { Data = data; ArchiveChars = archiveChars; ContinuationChars = continuationChars; }
        }

        private static MatchSaveData CloneDataForBackground(MatchSaveData source)
        {
            var copy = source.CreateDetachedCopy();
            if (copy.Preview == null && !string.IsNullOrEmpty(copy.ArchiveJson))
                copy.Preview = MatchSaveData.CreatePreviewFromState(copy.ReadArchiveState().ToObject<GameState>());
            return copy;
        }

        private Task EnqueueSave(Func<Task<PreparedSaveInput>> prepareInput, string gameId, string contentHash,
            bool isAutomatic, string targetSaveId, CancellationToken cancellation, IMatchSaveTrace trace,
            MatchSaveWeakObservation weak, long weakId)
        {
            MatchSaveTraceScope.Point(trace, "save.enqueue");
            weak?.Enqueued(weakId, ReadQueueStatistics());
            lock (queueLock)
            {
                if (trackStatistics) { enqueued++; pending++; outstanding++; peakOutstanding = Math.Max(peakOutstanding, outstanding); }
                long sequence = trackStatistics ? enqueued : 0;
                var previous = tail;
                tail = Task.Run(async () =>
                {
                    bool entered = false;
                    try
                    {
                        try { await previous.ConfigureAwait(false); } catch { }
                        finally { previous = null; }

                        if (trackStatistics) lock (queueLock)
                        {
                            pending--; active++; started++;
                            sizeStartedSequence = sequence; sizePhase = MatchSaveSizePhase.Started;
                        }
                        entered = true;
                        MatchSaveTraceScope.Point(trace, "save.start");
                        EnsureVersionMigrationPurgedOnce();

                        MatchSaveData data;
                        try
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var prepared = await prepareInput().ConfigureAwait(false);
                            data = prepared.Data;
                            if (trackStatistics) lock (queueLock)
                            {
                                sizePreparedSequence = sequence;
                                sizePreparedArchiveChars = prepared.ArchiveChars;
                                sizePreparedContinuationChars = prepared.ContinuationChars;
                                sizePhase = MatchSaveSizePhase.Prepared;
                            }
                        }
                        finally { prepareInput = null; }

                        if (data.Preview == null)
                            data.Preview = MatchSaveData.CreatePreviewFromState(data.ReadArchiveState().ToObject<GameState>());

                        string saveId;
                        List<string> extraAutoDuplicates = null;
                        using (MatchSaveTraceScope.Begin(trace, "save.readslot"))
                        {
                            if (isAutomatic)
                                saveId = SelectAutomaticSaveId(gameId, out extraAutoDuplicates);
                            else
                                saveId = SelectManualSaveId(targetSaveId);
                        }

                        cancellation.ThrowIfCancellationRequested();
                        InvalidateCaches(saveId);

                        long totalBytesWritten;
                        string payloadSha256;
                        using (MatchSaveTraceScope.Begin(trace, "save.write"))
                        {
                            (payloadSha256, totalBytesWritten) = WriteSavePairAtomic(saveId, isAutomatic, data);
                        }
                        weak?.WriteIdentity(weakId, isAutomatic ? 3 : 0, payloadSha256, ReadQueueStatistics());

                        if (extraAutoDuplicates != null)
                        {
                            foreach (var dupId in extraAutoDuplicates)
                            {
                                TryDeleteSavePair(dupId);
                                InvalidateCaches(dupId);
                            }
                        }

                        if (trackStatistics) lock (queueLock)
                        {
                            sizeCommittedSequence = sequence;
                            sizeCommittedFileBytes = totalBytesWritten > 0 ? totalBytesWritten : (long?)null;
                            sizePhase = MatchSaveSizePhase.Committed;
                        }
                        if (trackStatistics) lock (queueLock)
                        {
                            completed++; sizeFinishedSequence = sequence;
                            sizePhase = sizeFinishedPhase = MatchSaveSizePhase.Completed;
                        }
                        weak?.QueueFinished(weakId, true, false, ReadQueueStatistics());
                        MatchSaveTraceScope.Point(trace, "save.queue.complete");
                    }
                    catch (OperationCanceledException)
                    {
                        if (trackStatistics) lock (queueLock)
                        {
                            cancelled++; sizeFinishedSequence = sequence;
                            sizePhase = sizeFinishedPhase = MatchSaveSizePhase.Cancelled;
                        }
                        weak?.QueueFinished(weakId, false, true, ReadQueueStatistics());
                        MatchSaveTraceScope.Point(trace, "save.queue.cancel"); throw;
                    }
                    catch
                    {
                        if (trackStatistics) lock (queueLock)
                        {
                            failed++; sizeFinishedSequence = sequence;
                            sizePhase = sizeFinishedPhase = MatchSaveSizePhase.Failed;
                        }
                        weak?.QueueFinished(weakId, false, false, ReadQueueStatistics());
                        MatchSaveTraceScope.Point(trace, "save.queue.fail"); throw;
                    }
                    finally
                    {
                        prepareInput = null; previous = null; trace = null; weak = null;
                        if (trackStatistics) lock (queueLock) { if (entered) active--; else pending--; outstanding--; }
                    }
                });
                return tail;
            }
        }

        private string SelectAutomaticSaveId(string gameId, out List<string> duplicateIds)
        {
            duplicateIds = null;
            var sameGame = new List<(string Id, long Ticks)>();
            var emptyIds = new List<string>();
            var brokenIds = new List<string>();
            var validOthers = new List<(string Id, long Ticks)>();

            for (int n = 1; n <= AutomaticSlotCount; n++)
            {
                string id = AutomaticSlotId(n);
                string metaPath = MetaPathForId(id);
                string payloadPath = PayloadPathForId(id);
                if (!File.Exists(metaPath) && !File.Exists(payloadPath))
                {
                    emptyIds.Add(id);
                    continue;
                }
                if (!File.Exists(metaPath) || !File.Exists(payloadPath))
                {
                    brokenIds.Add(id);
                    continue;
                }
                try
                {
                    var header = ReadHeaderEnvelope(metaPath, out _);
                    ValidateHeaderEnvelope(header, id);
                    if (string.Equals(header.GameId, gameId, StringComparison.Ordinal))
                        sameGame.Add((id, header.SavedUtcTicks));
                    else
                        validOthers.Add((id, header.SavedUtcTicks));
                }
                catch
                {
                    brokenIds.Add(id);
                }
            }

            if (sameGame.Count > 0)
            {
                sameGame.Sort((a, b) => b.Ticks.CompareTo(a.Ticks));
                if (sameGame.Count > 1)
                    duplicateIds = sameGame.Skip(1).Select(x => x.Id).ToList();
                return sameGame[0].Id;
            }
            if (emptyIds.Count > 0) return emptyIds[0];
            if (brokenIds.Count > 0) return brokenIds[0];
            validOthers.Sort((a, b) => a.Ticks.CompareTo(b.Ticks));
            return validOthers[0].Id;
        }

        private string SelectManualSaveId(string targetSaveId)
        {
            if (!string.IsNullOrEmpty(targetSaveId))
            {
                if (!IsValidSaveId(targetSaveId) || IsAutomaticSaveId(targetSaveId))
                    throw new ArgumentException("手动存档标识无效。", nameof(targetSaveId));
                return targetSaveId;
            }

            int manualCount = EnumerateSaveIds().Count(id => !IsAutomaticSaveId(id));
            if (manualCount >= MaxManualSaves)
                throw new IOException($"手动存档数量已达上限（{MaxManualSaves} 个），请覆盖或删除旧的手动存档后再新建。");

            string timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            for (int attempt = 0; attempt < 16; attempt++)
            {
                string suffix = Guid.NewGuid().ToString("N").Substring(0, 6).ToLowerInvariant();
                string candidate = "manual-" + timestamp + "-" + suffix;
                if (!File.Exists(MetaPathForId(candidate)) && !File.Exists(PayloadPathForId(candidate)))
                    return candidate;
            }
            return "manual-" + timestamp + "-" + Guid.NewGuid().ToString("N").ToLowerInvariant();
        }

        private (string PayloadSha256, long TotalBytes) WriteSavePairAtomic(string saveId, bool isAutomatic, MatchSaveData data)
        {
            Directory.CreateDirectory(directory);
            string payloadPath = PayloadPathForId(saveId);
            string payloadTemp = payloadPath + ".tmp";
            string metaPath = MetaPathForId(saveId);
            string metaTemp = metaPath + ".tmp";

            var serializer = JsonSerializer.CreateDefault(JsonSettings);
            FileIdentity uncompressedIdentity;
            using (var stream = new FileStream(payloadTemp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                using (var bounded = new BoundedUtf8Writer(gzip, identify: true, hashRequired: true))
                using (var writer = new JsonTextWriter(bounded) { Formatting = Formatting.None, CloseOutput = false, AutoCompleteOnClose = false })
                {
                    serializer.Serialize(writer, data);
                    writer.Flush();
                    uncompressedIdentity = bounded.Complete();
                }
                stream.Flush(true);
            }
            long compressedBytes = new FileInfo(payloadTemp).Length;

            var header = new SaveHeaderEnvelope
            {
                Format = "YC.MatchSave",
                Version = MatchSaveData.CurrentVersion,
                SnapshotSchemaVersion = HostSnapshotDto.CurrentSchemaVersion,
                JournalSchemaVersion = HostJournalDto.CurrentSchemaVersion,
                SaveId = saveId,
                IsAutomatic = isAutomatic,
                SavedUtcTicks = data.SavedUtcTicks,
                Mode = data.Mode,
                LocalTestNetwork = data.LocalTestNetwork,
                LocalPlayerId = data.LocalPlayerId,
                HostSteamId = data.HostSteamId,
                MapId = data.MapId ?? string.Empty,
                GameId = data.GameId ?? string.Empty,
                Round = data.Round,
                ContentHash = data.ContentHash ?? string.Empty,
                PayloadSha256 = uncompressedIdentity.Digest,
                PayloadCompressedBytes = compressedBytes,
                Seats = data.Seats?.Select(s => s?.Clone()).ToList() ?? new List<MatchSaveSeat>(),
                Preview = data.Preview
            };

            byte[] metaBytes = new UTF8Encoding(false).GetBytes(JsonConvert.SerializeObject(header, Formatting.None, JsonSettings));
            using (var metaStream = new FileStream(metaTemp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                metaStream.Write(metaBytes, 0, metaBytes.Length);
                metaStream.Flush(true);
            }

            if (File.Exists(payloadPath)) File.Replace(payloadTemp, payloadPath, null, true);
            else File.Move(payloadTemp, payloadPath);

            if (File.Exists(metaPath)) File.Replace(metaTemp, metaPath, null, true);
            else File.Move(metaTemp, metaPath);

            return (uncompressedIdentity.Digest, compressedBytes + metaBytes.Length);
        }

        public Task FlushAsync() { lock (queueLock) return tail; }

        public Task DeleteAsync(int slot) => DeleteByIdAsync(ResolveSaveIdForIndexOrLegacySlot(slot));

        public Task DeleteByIdAsync(string saveId)
        {
            if (!IsValidSaveId(saveId)) throw new ArgumentException("存档标识无效。", nameof(saveId));
            lock (queueLock)
            {
                var previous = tail;
                tail = Task.Run(async () =>
                {
                    try { await previous.ConfigureAwait(false); } catch { }
                    InvalidateCaches(saveId);
                    TryDeleteSavePair(saveId);
                });
                return tail;
            }
        }

        private void InvalidateCaches(string saveId)
        {
            lock (previewLock) previewCache.Remove(saveId);
            lock (resumeLock) if (resumeCache != null && string.Equals(resumeCache.SaveId, saveId, StringComparison.Ordinal)) resumeCache = null;
        }

        private void TryDeleteSavePair(string saveId)
        {
            string metaPath = MetaPathForId(saveId);
            string payloadPath = PayloadPathForId(saveId);
            TryDeleteSingleFile(metaPath);
            TryDeleteSingleFile(metaPath + ".tmp");
            TryDeleteSingleFile(payloadPath);
            TryDeleteSingleFile(payloadPath + ".tmp");
        }

        private static void TryDeleteSingleFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private static FileIdentity ReadFileIdentity(Stream stream)
        {
            using (var hashing = new IdentityReadStream(stream))
            {
                byte[] buffer = new byte[8192];
                while (hashing.Read(buffer, 0, buffer.Length) != 0) { }
                return hashing.Complete();
            }
        }
    }
}
