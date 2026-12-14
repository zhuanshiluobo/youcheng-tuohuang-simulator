using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Application.Sessions
{
    [Serializable]
    public sealed class MatchSavePreviewPlayerDto
    {
        public int PlayerId;
        public PlayerColor Color;
        public string Name = string.Empty;
        public int Score;
        public ResourceSet Resources = new ResourceSet();
    }

    [Serializable]
    public sealed class MatchSavePreviewDto
    {
        public int CurrentPlayerId = -1;
        public int ActionRound;
        public GamePhase Phase;
        public int EventDeckSeed;
        public List<int> LaunchPlayerOrder = new List<int>();
        public GameRuleConfiguration RuleConfiguration;
        public GameplayRandomState RandomRuntime;
        public List<MatchSavePreviewPlayerDto> Players = new List<MatchSavePreviewPlayerDto>();
    }

    [Serializable]
    public sealed class MatchSaveSeat
    {
        public int PlayerId;
        public ulong SteamId;
        public string OperatorId;
        public string PlayerName;
        public PlayerColor Color;
        public bool IsBot;
        public BotSeatProfile BotProfile;

        public MatchSaveSeat Clone() => new MatchSaveSeat
        {
            PlayerId = PlayerId,
            SteamId = SteamId,
            OperatorId = OperatorId,
            PlayerName = PlayerName,
            Color = Color,
            IsBot = IsBot,
            BotProfile = BotProfile?.Clone()
        };

        public PlayerSeat ToSeat() => new PlayerSeat
        {
            PlayerId = PlayerId,
            SteamId = SteamId,
            OperatorId = OperatorId,
            PlayerName = PlayerName,
            Color = Color,
            IsBot = IsBot,
            BotProfile = BotProfile?.Clone()
        };
    }

    /// <summary>本机存档。规则原包使用正式 Host 序列化器；联机续接原包不得进入房间广播。</summary>
    [Serializable]
    public sealed class MatchSaveData
    {
        /// <summary>一次操作内复用不可变归档解析；仅显式启用的读档流程复用未变化数据的校验结果。</summary>
        public sealed class ValidationScope : IDisposable
        {
            private readonly object gate = new object();
            private string archiveJson;
            private JObject archive;
            private bool archiveIsLocalProjection;
            private bool archiveIncludesPreview;
            private string baselineJson;
            private SimulationRecoveryBaselineDto baseline;
            private readonly bool reuseUnchangedValidation;
            private ValidatedHeader validated;
            private bool disposed;
            private IMatchSaveTrace trace;
            public ValidationScope() { }
            public ValidationScope(IMatchSaveTrace trace) { this.trace = trace; }
            public ValidationScope(bool reuseUnchangedValidation) { this.reuseUnchangedValidation = reuseUnchangedValidation; }
            public ValidationScope(bool reuseUnchangedValidation, IMatchSaveTrace trace)
            { this.reuseUnchangedValidation = reuseUnchangedValidation; this.trace = trace; }

            // 存档头和席位可变，完整复制其值；大 JSON 是不可变字符串，按引用识别。
            private sealed class ValidatedHeader
            {
                private readonly MatchSaveData source;
                private readonly string format, map, game, content, archive, continuation, baseline, checkpoint, previewJson, replayCommands, botState;
                private readonly int version, local, round;
                private readonly long ticks;
                private readonly LaunchMode mode;
                private readonly bool localNetwork;
                private readonly ulong host;
                private readonly MatchSaveSeat[] seats;
                public ValidatedHeader(MatchSaveData data)
                {
                    source = data; format = data.Format; version = data.Version; ticks = data.SavedUtcTicks;
                    mode = data.Mode; localNetwork = data.LocalTestNetwork; local = data.LocalPlayerId; host = data.HostSteamId;
                    map = data.MapId; game = data.GameId; round = data.Round; content = data.ContentHash;
                    archive = data.ArchiveJson; continuation = data.ContinuationJson;
                    baseline = data.SimulationBaselineJson; checkpoint = data.SimulationCheckpointJson;
                    replayCommands = data.ReplayCommandsJson; botState = data.BotStateJson;
                    previewJson = data.Preview == null ? null : JsonConvert.SerializeObject(data.Preview);
                    seats = data.Seats?.Select(s => s?.Clone()).ToArray();
                    botProfilesJson = data.Seats?.Select(s => s?.BotProfile == null ? string.Empty : JsonConvert.SerializeObject(s.BotProfile)).ToArray();
                }
                private readonly string[] botProfilesJson;
                public bool Matches(MatchSaveData data)
                {
                    if (!ReferenceEquals(source, data) || format != data.Format || version != data.Version || ticks != data.SavedUtcTicks ||
                        mode != data.Mode || localNetwork != data.LocalTestNetwork || local != data.LocalPlayerId || host != data.HostSteamId ||
                        map != data.MapId || game != data.GameId || round != data.Round || content != data.ContentHash ||
                        !ReferenceEquals(archive, data.ArchiveJson) || !ReferenceEquals(continuation, data.ContinuationJson) ||
                        !ReferenceEquals(baseline, data.SimulationBaselineJson) || !ReferenceEquals(checkpoint, data.SimulationCheckpointJson) ||
                        !ReferenceEquals(replayCommands, data.ReplayCommandsJson) || !ReferenceEquals(botState, data.BotStateJson) ||
                        seats == null || data.Seats == null || seats.Length != data.Seats.Count)
                        return false;
                    string currentPreview = data.Preview == null ? null : JsonConvert.SerializeObject(data.Preview);
                    if (!string.Equals(previewJson, currentPreview, StringComparison.Ordinal))
                        return false;
                    for (int i = 0; i < seats.Length; i++)
                    {
                        var a = seats[i]; var b = data.Seats[i];
                        if (a == null || b == null) { if (!ReferenceEquals(a, b)) return false; continue; }
                        if (a.PlayerId != b.PlayerId || a.SteamId != b.SteamId || a.OperatorId != b.OperatorId ||
                            a.PlayerName != b.PlayerName || a.Color != b.Color || a.IsBot != b.IsBot) return false;
                        string currentBotJson = b.BotProfile == null ? string.Empty : JsonConvert.SerializeObject(b.BotProfile);
                        if (!string.Equals(botProfilesJson[i], currentBotJson, StringComparison.Ordinal)) return false;
                    }
                    return true;
                }
            }
            internal MatchSaveTraceScope BeginStage(string stage) => MatchSaveTraceScope.Begin(trace, stage);
            internal void Point(string stage) => MatchSaveTraceScope.Point(trace, stage);
            internal void Source(int revision) => MatchSaveTraceScope.Source(trace, revision);
            internal JObject ReadArchive(string json, bool localProjection, bool includePreviewFields = false)
            {
                if (!ReferenceEquals(archiveJson, json) || archiveIsLocalProjection != localProjection ||
                    (includePreviewFields && !archiveIncludesPreview))
                {
                    var parsed = ReadValidationArchive(json, localProjection, includePreviewFields);
                    archiveJson = json; archive = parsed; archiveIsLocalProjection = localProjection;
                    archiveIncludesPreview = includePreviewFields;
                }
                return archive;
            }
            internal SimulationRecoveryBaselineDto ReadValidatedBaseline(string json)
            {
                if (!ReferenceEquals(baselineJson, json))
                {
                    baseline = SimulationConfirmedRecoveryInstaller.ReadBaselineFromJson(json);
                    baselineJson = json;
                }
                return OperationCommandCanonicalizer.SnapshotRecoveryBaseline(baseline);
            }
            public void Validate(MatchSaveData data)
            {
                if (data == null) throw new ArgumentNullException(nameof(data));
                lock (gate)
                {
                    if (disposed) throw new ObjectDisposedException(nameof(ValidationScope));
                    using var marker = BeginStage("save.validate");
                    if (reuseUnchangedValidation && Newtonsoft.Json.JsonConvert.DefaultSettings == null && validated?.Matches(data) == true)
                    { Point("save.validate.reused"); return; }
                    validated = null;
                    data.ValidateCore(this);
                    if (reuseUnchangedValidation && Newtonsoft.Json.JsonConvert.DefaultSettings == null) validated = new ValidatedHeader(data);
                }
            }
            public SimulationRecoveryBaselineDto ReadRecoveryBaseline(MatchSaveData data)
            {
                lock (gate)
                {
                    Validate(data);
                    if (data.Mode != LaunchMode.Host)
                        throw new InvalidOperationException("此存档不包含联机确认边界。");
                    return ReadValidatedBaseline(data.SimulationBaselineJson);
                }
            }
            public void Dispose()
            {
                lock (gate) { archiveJson = null; archive = null; baselineJson = null; baseline = null;
                    validated = null; archiveIsLocalProjection = false; trace = null; disposed = true; }
            }
        }

        /// <summary>热座专用：调用方转交独占的稳定捕获，后台只访问该捕获和复制后的席位头。</summary>
        public static Task<MatchSaveData> CreateFromLocalCaptureAsync(MatchSaveData header, GameSessionRecoveryExport capture)
            => CreateFromLocalCaptureAsync(header, capture, null);
        public static Task<MatchSaveData> CreateFromLocalCaptureAsync(MatchSaveData header, GameSessionRecoveryExport capture, ValidationScope validation)
        {
            if (header == null || capture?.Archive?.Snapshot?.State == null || header.Mode != LaunchMode.Local ||
                header.GameId != capture.Archive.Snapshot.State.GameId || header.ContentHash != capture.Archive.Snapshot.State.ContentPackHash)
                throw new ArgumentException("local_save_identity_invalid");
            var data = new MatchSaveData { Format = header.Format, Version = header.Version, SavedUtcTicks = header.SavedUtcTicks,
                Mode = header.Mode, LocalTestNetwork = header.LocalTestNetwork, LocalPlayerId = header.LocalPlayerId, HostSteamId = header.HostSteamId,
                ReplayCommandsJson = header.ReplayCommandsJson, BotStateJson = header.BotStateJson,
                Seats = header.Seats?.Select(s => s?.Clone()).ToList() };
            return Task.Run(() => {
                var source = capture.Archive.Snapshot.State;
                validation?.Source(source.EffectRuntime?.StateRevision ?? 0);
                using var marker = validation?.BeginStage("save.prepare.local");
                data.GameId = source.GameId; data.ContentHash = source.ContentPackHash; data.MapId = source.MapId; data.Round = source.Round;
                if (data.SavedUtcTicks <= 0) data.SavedUtcTicks = DateTime.UtcNow.Ticks;
                data.Preview = CreatePreviewFromState(source);
                data.ArchiveJson = HostRecoveryService.SerializeArchive(capture.Archive);
                data.ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(capture.Continuation);
                data.SimulationBaselineJson = null;
                data.SimulationCheckpointJson = null;
                if (validation == null) data.Validate(); else validation.Validate(data);
                return data;
            });
        }

        public static Task<MatchSaveData> CreateFromWindowSavePointAsync(MatchSaveData header, SimulationWindowSavePoint point)
            => CreateFromWindowSavePointAsync(header, point, null);
        public static async Task<MatchSaveData> CreateFromWindowSavePointAsync(MatchSaveData header, SimulationWindowSavePoint point, ValidationScope validation)
        {
            if (header == null || point == null || header.Mode != LaunchMode.Host || header.LocalPlayerId != point.LocalPlayerId || header.GameId != point.GameId)
                throw new ArgumentException("window_save_identity_invalid");
            var data = new MatchSaveData { Format = header.Format, Version = header.Version, SavedUtcTicks = header.SavedUtcTicks,
                Mode = header.Mode, LocalTestNetwork = header.LocalTestNetwork, LocalPlayerId = header.LocalPlayerId, HostSteamId = header.HostSteamId,
                ReplayCommandsJson = header.ReplayCommandsJson, BotStateJson = header.BotStateJson,
                Seats = header.Seats?.Select(s => s?.Clone()).ToList() };
            validation?.Point("save.checkpoint.begin");
            SimulationRecoveryCheckpointDto checkpoint;
            try { checkpoint = await point.CreateCheckpointAsync().ConfigureAwait(false); }
            finally { validation?.Point("save.checkpoint.end"); }
            return await Task.Run(() => {
                validation?.Source(checkpoint.Archive.Snapshot.State.EffectRuntime?.StateRevision ?? 0);
                using var marker = validation?.BeginStage("save.prepare.window");
                data.GameId = point.GameId; data.ContentHash = point.ContentHash; data.MapId = point.MapId; data.Round = point.Round;
                if (data.SavedUtcTicks <= 0) data.SavedUtcTicks = DateTime.UtcNow.Ticks;
                data.Preview = CreatePreviewFromState(checkpoint.Archive.Snapshot.State);
                data.ArchiveJson = HostRecoveryService.SerializeArchive(checkpoint.Archive);
                data.ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(checkpoint.Continuation);
                data.SimulationBaselineJson = SimulationConfirmedRecoveryInstaller.SerializeBaseline(checkpoint.Baseline);
                data.SimulationCheckpointJson = null;
                if (validation == null) data.Validate(); else validation.Validate(data);
                return data;
            }).ConfigureAwait(false);
        }
        /// <summary>联机专用：只读已发布固定确认点，序列化与Validate全部在后台完成。</summary>
        public static Task<MatchSaveData> CreateFromPublishedSnapshotAsync(MatchSaveData header, SimulationPublishedSnapshot snapshot)
            => CreateFromPublishedSnapshotAsync(header, snapshot, null);
        public static async Task<MatchSaveData> CreateFromPublishedSnapshotAsync(MatchSaveData header, SimulationPublishedSnapshot snapshot, ValidationScope validation)
        {
            if (header == null || snapshot == null || !snapshot.IsHost || header.Mode != LaunchMode.Host ||
                header.LocalPlayerId != snapshot.LocalPlayerId || !string.IsNullOrEmpty(header.GameId) && header.GameId != snapshot.GameId)
                throw new ArgumentException("published_save_identity_invalid");
            // 入口只复制少量身份元数据，旧存档的大JSON不进入主线程复制路径。
            var data = new MatchSaveData { Format = header.Format, Version = header.Version, SavedUtcTicks = header.SavedUtcTicks,
                Mode = header.Mode, LocalTestNetwork = header.LocalTestNetwork, LocalPlayerId = header.LocalPlayerId, HostSteamId = header.HostSteamId,
                ReplayCommandsJson = header.ReplayCommandsJson, BotStateJson = header.BotStateJson,
                Seats = header.Seats?.Select(seat => seat?.Clone()).ToList() };
            validation?.Point("save.checkpoint.begin");
            SimulationRecoveryCheckpointDto checkpoint;
            try { checkpoint = await snapshot.CreateSaveCheckpointAsync().ConfigureAwait(false); }
            finally { validation?.Point("save.checkpoint.end"); }
            return await Task.Run(() =>
            {
                var checkpointState = checkpoint.Archive.Snapshot.State;
                validation?.Source(checkpointState.EffectRuntime?.StateRevision ?? 0);
                using var marker = validation?.BeginStage("save.prepare.snapshot");
                data.GameId = checkpointState.GameId; data.ContentHash = checkpointState.ContentPackHash;
                data.MapId = checkpointState.MapId; data.Round = checkpointState.Round;
                if (data.SavedUtcTicks <= 0) data.SavedUtcTicks = DateTime.UtcNow.Ticks;
                data.Preview = CreatePreviewFromState(checkpoint.Archive.Snapshot.State);
                data.ArchiveJson = HostRecoveryService.SerializeArchive(checkpoint.Archive);
                data.ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(checkpoint.Continuation);
                data.SimulationBaselineJson = SimulationConfirmedRecoveryInstaller.SerializeBaseline(checkpoint.Baseline);
                data.SimulationCheckpointJson = null;
                if (validation == null) data.Validate(); else validation.Validate(data);
                return data;
            }).ConfigureAwait(false);
        }

        /// <summary>联机通用：只读已发布固定确认点（Host/Client 均可），序列化与Validate全部在后台完成。</summary>
        public static Task<MatchSaveData> CreateFromOnlineSnapshotAsync(MatchSaveData header, SimulationPublishedSnapshot snapshot)
            => CreateFromOnlineSnapshotAsync(header, snapshot, null);
        public static async Task<MatchSaveData> CreateFromOnlineSnapshotAsync(MatchSaveData header, SimulationPublishedSnapshot snapshot, ValidationScope validation)
        {
            if (header == null || snapshot == null || header.Mode != LaunchMode.Host ||
                header.LocalPlayerId != snapshot.LocalPlayerId || !string.IsNullOrEmpty(header.GameId) && header.GameId != snapshot.GameId)
                throw new ArgumentException("published_save_identity_invalid");
            var data = new MatchSaveData { Format = header.Format, Version = header.Version, SavedUtcTicks = header.SavedUtcTicks,
                Mode = header.Mode, LocalTestNetwork = header.LocalTestNetwork, LocalPlayerId = header.LocalPlayerId, HostSteamId = header.HostSteamId,
                ReplayCommandsJson = header.ReplayCommandsJson, BotStateJson = header.BotStateJson,
                Seats = header.Seats?.Select(seat => seat?.Clone()).ToList() };
            validation?.Point("save.checkpoint.begin");
            SimulationRecoveryCheckpointDto checkpoint;
            try { checkpoint = await snapshot.CreateOnlineSaveCheckpointAsync().ConfigureAwait(false); }
            finally { validation?.Point("save.checkpoint.end"); }
            return await Task.Run(() =>
            {
                var checkpointState = checkpoint.Archive.Snapshot.State;
                validation?.Source(checkpointState.EffectRuntime?.StateRevision ?? 0);
                using var marker = validation?.BeginStage("save.prepare.snapshot");
                data.GameId = checkpointState.GameId; data.ContentHash = checkpointState.ContentPackHash;
                data.MapId = checkpointState.MapId; data.Round = checkpointState.Round;
                if (data.SavedUtcTicks <= 0) data.SavedUtcTicks = DateTime.UtcNow.Ticks;
                data.Preview = CreatePreviewFromState(checkpoint.Archive.Snapshot.State);
                data.ArchiveJson = HostRecoveryService.SerializeArchive(checkpoint.Archive);
                data.ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(checkpoint.Continuation);
                data.SimulationBaselineJson = SimulationConfirmedRecoveryInstaller.SerializeBaseline(checkpoint.Baseline);
                data.SimulationCheckpointJson = null;
                if (validation == null) data.Validate(); else validation.Validate(data);
                return data;
            }).ConfigureAwait(false);
        }

        public const int CurrentVersion = 4;
        public string Format = "YC.MatchSave";
        public int Version = CurrentVersion;
        public long SavedUtcTicks;
        public LaunchMode Mode;
        public bool LocalTestNetwork;
        public int LocalPlayerId;
        public ulong HostSteamId;
        public string MapId;
        public string GameId;
        public int Round;
        public string ContentHash;
        public List<MatchSaveSeat> Seats = new List<MatchSaveSeat>();
        public MatchSavePreviewDto Preview;
        public string ArchiveJson;
        public string ContinuationJson;
        public string SimulationBaselineJson;
        public string SimulationCheckpointJson;
        public string ReplayCommandsJson;
        public string BotStateJson;
        [NonSerialized] private JObject previewMetadata;
        [NonSerialized] private string previewVerifiedArchiveJson;

        public static MatchSavePreviewDto CreatePreviewFromState(GameState state)
        {
            if (state == null) return null;
            var preview = new MatchSavePreviewDto
            {
                CurrentPlayerId = state.CurrentPlayerId,
                ActionRound = state.ActionRound,
                Phase = state.Phase,
                EventDeckSeed = state.EventDeckSeed,
                LaunchPlayerOrder = state.LaunchPlayerOrder == null ? new List<int>() : new List<int>(state.LaunchPlayerOrder),
                RuleConfiguration = state.RuleConfiguration?.Clone(),
                RandomRuntime = state.RandomRuntime?.Clone(),
                Players = new List<MatchSavePreviewPlayerDto>()
            };
            if (state.Players != null)
            {
                foreach (var player in state.Players)
                {
                    if (player == null) continue;
                    preview.Players.Add(new MatchSavePreviewPlayerDto
                    {
                        PlayerId = player.PlayerId,
                        Color = player.Color,
                        Name = player.Name ?? string.Empty,
                        Score = player.Score,
                        Resources = new ResourceSet
                        {
                            Originium = player.Resources?.Originium ?? 0,
                            OriginiumShard = player.Resources?.OriginiumShard ?? 0,
                            Iron = player.Resources?.Iron ?? 0,
                            PureOriginium = player.Resources?.PureOriginium ?? 0,
                            GoldVoucher = player.Resources?.GoldVoucher ?? 0
                        }
                    });
                }
            }
            return preview;
        }

        private static JObject ToPreviewJObject(MatchSaveData owner, MatchSavePreviewDto preview)
        {
            var players = new JArray();
            if (preview.Players != null)
            {
                foreach (var player in preview.Players)
                {
                    players.Add(new JObject
                    {
                        ["PlayerId"] = player.PlayerId,
                        ["Color"] = (int)player.Color,
                        ["Name"] = player.Name ?? string.Empty,
                        ["Score"] = player.Score,
                        ["Resources"] = new JObject
                        {
                            ["Originium"] = player.Resources?.Originium ?? 0,
                            ["OriginiumShard"] = player.Resources?.OriginiumShard ?? 0,
                            ["Iron"] = player.Resources?.Iron ?? 0,
                            ["PureOriginium"] = player.Resources?.PureOriginium ?? 0,
                            ["GoldVoucher"] = player.Resources?.GoldVoucher ?? 0
                        }
                    });
                }
            }
            return new JObject
            {
                ["ContentPackHash"] = owner.ContentHash,
                ["GameId"] = owner.GameId,
                ["MapId"] = owner.MapId,
                ["Round"] = owner.Round,
                ["CurrentPlayerId"] = preview.CurrentPlayerId,
                ["ActionRound"] = preview.ActionRound,
                ["Phase"] = (int)preview.Phase,
                ["EventDeckSeed"] = preview.EventDeckSeed,
                ["LaunchPlayerOrder"] = new JArray(preview.LaunchPlayerOrder ?? new List<int>()),
                ["RuleConfiguration"] = preview.RuleConfiguration == null ? JValue.CreateNull() : JToken.FromObject(preview.RuleConfiguration),
                ["RandomRuntime"] = preview.RandomRuntime == null ? JValue.CreateNull() : JToken.FromObject(preview.RandomRuntime),
                ["Players"] = players
            };
        }

        public SimulationRecoveryBaselineDto ReadRecoveryBaseline()
        {
            if (Mode != LaunchMode.Host)
                throw new InvalidOperationException("此存档不包含联机确认边界。");
            if (!string.IsNullOrEmpty(SimulationBaselineJson))
                return SimulationConfirmedRecoveryInstaller.ReadBaselineFromJson(SimulationBaselineJson);
            throw new InvalidOperationException("联机存档缺少确认边界基线。");
        }

        public string GetOrBuildSimulationCheckpointJson()
        {
            if (Mode != LaunchMode.Host) return null;
            if (!string.IsNullOrEmpty(SimulationCheckpointJson)) return SimulationCheckpointJson;
            if (string.IsNullOrEmpty(SimulationBaselineJson) || string.IsNullOrEmpty(ArchiveJson) || string.IsNullOrEmpty(ContinuationJson))
                throw new InvalidOperationException("联机存档缺少确认边界。");
            using var text = new System.IO.StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            using (var writer = new JsonTextWriter(text) { Formatting = Formatting.None })
            {
                writer.WriteStartObject();
                writer.WritePropertyName("Baseline");
                writer.WriteRawValue(SimulationBaselineJson);
                writer.WritePropertyName("Archive");
                writer.WriteRawValue(ArchiveJson);
                writer.WritePropertyName("Continuation");
                writer.WriteRawValue(ContinuationJson);
                writer.WriteEndObject();
            }
            return text.ToString();
        }

        // 文件正文是不可变字符串；独立复制可变的席位和预览树，供受控的短期读档缓存使用。
        public MatchSaveData CreateDetachedCopy()
        {
            var copy = (MatchSaveData)MemberwiseClone();
            copy.Seats = Seats?.Select(s => s?.Clone()).ToList();
            copy.Preview = Preview == null ? null : JsonConvert.DeserializeObject<MatchSavePreviewDto>(JsonConvert.SerializeObject(Preview));
            copy.previewMetadata = previewMetadata == null ? null : (JObject)previewMetadata.DeepClone();
            return copy;
        }

        public JObject ReadArchiveState() => (JObject)JObject.Parse(ArchiveJson,
            new Newtonsoft.Json.Linq.JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error })["Snapshot"]?["State"];
        // 启动和列表只需要少量字段；不得为每个便利属性物化包含效果历史的整份归档。
        // 列表专用副本只保留展示字段；完整存档仍以磁盘为准，读取时重新校验。
        public MatchSaveData CreateMetadataPreview()
        {
            var metadata = ReadArchiveMetadata();
            return new MatchSaveData { Format = Format, Version = Version, SavedUtcTicks = SavedUtcTicks,
                Mode = Mode, LocalTestNetwork = LocalTestNetwork, LocalPlayerId = LocalPlayerId, HostSteamId = HostSteamId,
                MapId = MapId, GameId = GameId, Round = Round, ContentHash = ContentHash,
                Seats = Seats?.Select(s => s?.Clone()).ToList(),
                previewMetadata = metadata };
        }
        /// <summary>仅由已校验的轻量元数据头构建只读展示副本，不持有完整归档正文。</summary>
        public static MatchSaveData CreateMetadataPreviewFromHeader(MatchSaveData headerSkeleton)
        {
            if (headerSkeleton == null || headerSkeleton.Preview == null)
                throw new System.IO.InvalidDataException("存档元数据缺少预览摘要。");
            var metadata = ToPreviewJObject(headerSkeleton, headerSkeleton.Preview);
            return new MatchSaveData { Format = headerSkeleton.Format, Version = headerSkeleton.Version, SavedUtcTicks = headerSkeleton.SavedUtcTicks,
                Mode = headerSkeleton.Mode, LocalTestNetwork = headerSkeleton.LocalTestNetwork, LocalPlayerId = headerSkeleton.LocalPlayerId, HostSteamId = headerSkeleton.HostSteamId,
                MapId = headerSkeleton.MapId, GameId = headerSkeleton.GameId, Round = headerSkeleton.Round, ContentHash = headerSkeleton.ContentHash,
                Seats = headerSkeleton.Seats?.Select(s => s?.Clone()).ToList(),
                previewMetadata = metadata };
        }
        // 完整存档不缓存可变树；列表副本每次返回独立投影，不与调用方共享修改。
        public JObject ReadArchiveMetadata()
        {
            if (ArchiveJson == null && previewMetadata != null)
                return (JObject)previewMetadata.DeepClone();
            if (Preview != null && ReferenceEquals(ArchiveJson, previewVerifiedArchiveJson))
                return ToPreviewJObject(this, Preview);
            return (JObject)LocalArchiveValidationProjection.Read(ArchiveJson, true)["Snapshot"]?["State"];
        }
        public sealed class LaunchMetadata
        {
            public GameRuleConfiguration Configuration;
            public int EventDeckSeed;
            public GameplayRandomState RandomState;
            public List<int> LaunchPlayerOrder;
        }
        public LaunchMetadata ReadLaunchMetadata()
        {
            if (Preview != null && ReferenceEquals(ArchiveJson, previewVerifiedArchiveJson))
            {
                return new LaunchMetadata
                {
                    Configuration = Preview.RuleConfiguration?.Clone(),
                    EventDeckSeed = Preview.EventDeckSeed,
                    RandomState = Preview.RandomRuntime?.Clone(),
                    LaunchPlayerOrder = Preview.LaunchPlayerOrder == null ? new List<int>() : new List<int>(Preview.LaunchPlayerOrder)
                };
            }
            var state = ReadArchiveMetadata();
            return new LaunchMetadata { Configuration = state["RuleConfiguration"].ToObject<GameRuleConfiguration>(),
                EventDeckSeed = (int)state["EventDeckSeed"], RandomState = state["RandomRuntime"].ToObject<GameplayRandomState>(),
                LaunchPlayerOrder = state["LaunchPlayerOrder"].ToObject<List<int>>() };
        }
        public GameRuleConfiguration Configuration => ReadArchiveMetadata()["RuleConfiguration"].ToObject<GameRuleConfiguration>();
        public int EventDeckSeed => (int)ReadArchiveMetadata()["EventDeckSeed"];
        public GameplayRandomState RandomState => ReadArchiveMetadata()["RandomRuntime"].ToObject<GameplayRandomState>();
        public List<int> LaunchPlayerOrder => ReadArchiveMetadata()["LaunchPlayerOrder"].ToObject<List<int>>();

        private static JObject ReadValidationArchive(string json, bool localProjection, bool includePreviewFields = false)
            => localProjection ? LocalArchiveValidationProjection.Read(json, includePreviewFields) : JObject.Parse(json,
                new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });

        // 供本地和私密房主的ValidateCore及启动/列表元数据读取；完整语法和所有对象查重仍由逐token读取验证。
        // 公开ReadArchiveState与旧版联机DeepEquals继续构建完整树；不要把此投影传给正式恢复或DeepEquals。
        private static class LocalArchiveValidationProjection
        {
            private enum Shape { Discard, Full, Root, Snapshot, State, Players, Player, Journal }

            public static JObject Read(string json, bool metadata = false)
            {
                var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
                try
                {
                    using var text = new System.IO.StringReader(json);
                    using var reader = new Newtonsoft.Json.JsonTextReader(text);
                    // 不修改默认深度、日期、浮点、注释或多内容策略，与JObject.Parse一致。
                    if (!ReadContent(reader) || reader.TokenType != Newtonsoft.Json.JsonToken.StartObject)
                        throw new Newtonsoft.Json.JsonReaderException("需要完整JSON对象。");
                    var root = (JObject)ReadValue(reader, Shape.Root, settings, metadata);
                    while (reader.Read()) { } // 包括尾注释；多值/非法尾内容由原reader拒绝。
                    return root;
                }
                catch (Newtonsoft.Json.JsonReaderException)
                {
                    // 冷错误路径重新走原解析，保原错误类型/位置/先后顺序及宽松语法兼容。
                    return JObject.Parse(json, settings);
                }
            }

            private static bool ReadContent(Newtonsoft.Json.JsonReader reader)
            {
                while (reader.Read())
                    if (reader.TokenType != Newtonsoft.Json.JsonToken.Comment) return true;
                return false;
            }

            private static JToken ReadValue(Newtonsoft.Json.JsonReader reader, Shape shape, JsonLoadSettings settings, bool metadata)
            {
                if (shape == Shape.Full) return JToken.ReadFrom(reader, settings);
                if (reader.TokenType == Newtonsoft.Json.JsonToken.StartObject && shape != Shape.Players)
                {
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    var result = shape == Shape.Discard ? null : new JObject();
                    while (ReadContent(reader))
                    {
                        if (reader.TokenType == Newtonsoft.Json.JsonToken.EndObject) return result;
                        if (reader.TokenType != Newtonsoft.Json.JsonToken.PropertyName)
                            throw new Newtonsoft.Json.JsonReaderException("对象属性结构不完整。");
                        string name = (string)reader.Value;
                        if (!names.Add(name)) throw new Newtonsoft.Json.JsonReaderException("对象含重复属性。");
                        var childShape = Select(shape, name, metadata);
                        if (!ReadContent(reader)) throw new Newtonsoft.Json.JsonReaderException("属性值缺失。");
                        var child = ReadValue(reader, childShape, settings, metadata);
                        if (childShape != Shape.Discard) result.Add(name, child);
                    }
                    throw new Newtonsoft.Json.JsonReaderException("对象未结束。");
                }
                if (reader.TokenType == Newtonsoft.Json.JsonToken.StartArray && (shape == Shape.Players || shape == Shape.Discard))
                {
                    var result = shape == Shape.Players ? new JArray() : null;
                    while (ReadContent(reader))
                    {
                        if (reader.TokenType == Newtonsoft.Json.JsonToken.EndArray) return result;
                        var child = ReadValue(reader, shape == Shape.Players ? Shape.Player : Shape.Discard, settings, metadata);
                        if (result != null) result.Add(child);
                    }
                    throw new Newtonsoft.Json.JsonReaderException("数组未结束。");
                }
                // 保留字段遇错误形状时仍完整物化，使原转换/索引校验按原值拒绝。
                if (shape != Shape.Discard) return JToken.ReadFrom(reader, settings);
                if (reader.TokenType == Newtonsoft.Json.JsonToken.StartConstructor)
                {
                    while (ReadContent(reader))
                    {
                        if (reader.TokenType == Newtonsoft.Json.JsonToken.EndConstructor) return null;
                        ReadValue(reader, Shape.Discard, settings, metadata);
                    }
                    throw new Newtonsoft.Json.JsonReaderException("构造值未结束。");
                }
                switch (reader.TokenType)
                {
                    case Newtonsoft.Json.JsonToken.Integer:
                    case Newtonsoft.Json.JsonToken.Float:
                    case Newtonsoft.Json.JsonToken.String:
                    case Newtonsoft.Json.JsonToken.Boolean:
                    case Newtonsoft.Json.JsonToken.Null:
                    case Newtonsoft.Json.JsonToken.Undefined:
                    case Newtonsoft.Json.JsonToken.Date:
                    case Newtonsoft.Json.JsonToken.Bytes:
                        return null;
                    default:
                        throw new Newtonsoft.Json.JsonReaderException("JSON值结构不完整。");
                }
            }

            // ValidateCore新增读取归档字段时，必须同步更新此投影读集。
            private static Shape Select(Shape parent, string name, bool metadata)
            {
                switch (parent)
                {
                    case Shape.Root:
                        if (name == "Snapshot") return Shape.Snapshot;
                        if (name == "Journal") return Shape.Journal;
                        break;
                    case Shape.Snapshot:
                        if (name == "State") return Shape.State;
                        if (name == "SchemaVersion" || name == "ContentHash") return Shape.Full;
                        break;
                    case Shape.State:
                        if (metadata && (name == "CurrentPlayerId" || name == "ActionRound" || name == "Phase")) return Shape.Full;
                        if (name == "Players") return Shape.Players;
                        if (name == "ContentPackHash" || name == "GameId" || name == "MapId" || name == "Round" ||
                            name == "RuleConfiguration" || name == "RandomRuntime" || name == "EventDeckSeed" ||
                            name == "LaunchPlayerOrder") return Shape.Full;
                        break;
                    case Shape.Player:
                        if (metadata && (name == "Name" || name == "Score" || name == "Resources")) return Shape.Full;
                        if (name == "PlayerId" || name == "Color") return Shape.Full;
                        break;
                    case Shape.Journal:
                        if (name == "SchemaVersion") return Shape.Full;
                        break;
                }
                return Shape.Discard;
            }
        }

        public void Validate() => ValidateCore(null);
        private void ValidateCore(ValidationScope validation)
        {
            previewVerifiedArchiveJson = null;
            if (Format != "YC.MatchSave" || Version != CurrentVersion)
                throw new InvalidOperationException("不支持此存档版本；需要包含完整规则及联机续接状态的存档。");
            if (Mode != LaunchMode.Local && Mode != LaunchMode.Host || string.IsNullOrEmpty(ArchiveJson) ||
                string.IsNullOrEmpty(ContinuationJson) || SavedUtcTicks <= 0 || SavedUtcTicks > DateTime.MaxValue.Ticks)
                throw new InvalidOperationException("存档缺少完整的权威状态。");
            bool compactProjection = Newtonsoft.Json.JsonConvert.DefaultSettings == null;
            bool includePreviewFields = Preview != null;
            var root = validation == null ? ReadValidationArchive(ArchiveJson, compactProjection, includePreviewFields)
                : validation.ReadArchive(ArchiveJson, compactProjection, includePreviewFields);
            var state = root["Snapshot"]?["State"] as JObject;
            if (state == null || (int?)root["Snapshot"]?["SchemaVersion"] != HostSnapshotDto.CurrentSchemaVersion ||
                (int?)root["Journal"]?["SchemaVersion"] != HostJournalDto.CurrentSchemaVersion ||
                string.IsNullOrEmpty(GameId) || string.IsNullOrEmpty(ContentHash) ||
                (string)root["Snapshot"]?["ContentHash"] != ContentHash || (string)state["ContentPackHash"] != ContentHash ||
                (string)state["GameId"] != GameId || (string)state["MapId"] != MapId || (int?)state["Round"] != Round)
                throw new InvalidOperationException("存档摘要与规则快照不一致。");
            // 完整扫描一次归档；Local及Host均仅物化校验读集。
            var configuration = state["RuleConfiguration"].ToObject<GameRuleConfiguration>();
            // 此处只验证存档形状；正式恢复继续按锁定包重新装配并核对完整指纹。
            var randomState = state["RandomRuntime"].ToObject<GameplayRandomState>();
            if (configuration == null || !configuration.TryValidateFrozenShape(out _) || configuration.ContentPackHash != ContentHash ||
                configuration.MapId != MapId || !GameplayRandomRuntime.TryValidate(randomState,
                    GameId, (int)state["EventDeckSeed"], out _))
                throw new InvalidOperationException("存档的规则配置或随机状态无效。");
            var players = ((JArray)state["Players"]).Select(p => (int)p["PlayerId"]).OrderBy(id => id).ToArray();
            var launchOrder = state["LaunchPlayerOrder"].ToObject<List<int>>();
            if (Seats == null || Seats.Any(s => s == null || s.PlayerId <= 0) ||
                !Seats.Select(s => s.PlayerId).OrderBy(id => id).SequenceEqual(players) ||
                Seats.Select(s => s.PlayerId).Distinct().Count() != Seats.Count || configuration.PlayerCount != Seats.Count ||
                !players.Contains(LocalPlayerId) || !TurnOrderService.IsValidPlayerOrder(launchOrder, players))
                throw new InvalidOperationException("存档席位与规则玩家不一致。");
            if (Seats.Select(s => s.Color).Distinct().Count() != Seats.Count ||
                Seats.Any(s => (int?)((JArray)state["Players"]).Single(p => (int)p["PlayerId"] == s.PlayerId)["Color"] != (int)s.Color))
                throw new InvalidOperationException("存档席位颜色与规则玩家不一致。");
            if (Preview != null && !PreviewMatchesState(Preview, state, configuration, randomState, launchOrder))
                throw new InvalidOperationException("存档预览摘要与规则快照不一致。");
            foreach (var botSeat in Seats.Where(s => s.IsBot))
            {
                if (!BotSeatProfileCatalog.TryValidate(botSeat.BotProfile, out var botError))
                    throw new InvalidOperationException(botError);
            }
            if (Seats.Any(s => s.PlayerId == LocalPlayerId && s.IsBot))
                throw new InvalidOperationException("本地操作席位不能是人机。");
            ValidateBotStateJson();
            SimulationConfirmedRecoveryInstaller.ReadContinuation(ContinuationJson);
            if (Mode == LaunchMode.Host)
            {
                var humanSeats = Seats.Where(s => !s.IsBot).ToList();
                if (string.IsNullOrEmpty(SimulationBaselineJson) || !string.IsNullOrEmpty(SimulationCheckpointJson) ||
                    humanSeats.Count == 0 ||
                    humanSeats.Any(s => s.SteamId == 0) || humanSeats.Select(s => s.SteamId).Distinct().Count() != humanSeats.Count ||
                    Seats.Any(s => s.IsBot && s.SteamId != 0) ||
                    !humanSeats.Any(s => s.PlayerId == LocalPlayerId && s.SteamId == HostSteamId))
                    throw new InvalidOperationException("联机存档缺少确认边界或操作者身份。");
                if (LocalTestNetwork && (humanSeats.Any(s => string.IsNullOrEmpty(s.OperatorId)) || humanSeats.Select(s => s.OperatorId).Distinct().Count() != humanSeats.Count))
                    throw new InvalidOperationException("本地联机存档缺少原操作者身份。");
                var baseline = validation == null ? SimulationConfirmedRecoveryInstaller.ReadBaselineFromJson(SimulationBaselineJson)
                    : validation.ReadValidatedBaseline(SimulationBaselineJson);
                if (baseline.GameId != GameId || baseline.ContentPackHash != ContentHash)
                    throw new InvalidOperationException("规则快照与联机确认边界不是同一保存点。");
                var options = OptionsFor(baseline, true, LocalPlayerId);
                OperationCommandCanonicalizer.ValidateRecoveryBaseline(options, baseline);
            }
            else if (!string.IsNullOrEmpty(SimulationCheckpointJson) || !string.IsNullOrEmpty(SimulationBaselineJson))
                throw new InvalidOperationException("本地存档包含不适用的联机上下文。");
            if (Preview != null) previewVerifiedArchiveJson = ArchiveJson;
        }

        private void ValidateBotStateJson()
        {
            if (string.IsNullOrWhiteSpace(BotStateJson)) return;
            JObject botObj;
            try
            {
                botObj = JObject.Parse(BotStateJson);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("存档的人机状态 JSON 格式无效。", ex);
            }
            if (botObj == null)
                throw new InvalidOperationException("存档的人机状态无效或对局标识不匹配。");
            string botGameId = (string)botObj["GameId"];
            if (!string.IsNullOrEmpty(botGameId) && !string.Equals(botGameId, GameId, StringComparison.Ordinal))
                throw new InvalidOperationException("存档的人机状态无效或对局标识不匹配。");
            if (botObj["Seats"] != null && botObj["Seats"] is not JArray)
                throw new InvalidOperationException("存档的人机状态无效或对局标识不匹配。");
        }

        private static bool PreviewMatchesState(MatchSavePreviewDto preview, JObject state, GameRuleConfiguration configuration,
            GameplayRandomState randomState, List<int> launchOrder)
        {
            if (preview.CurrentPlayerId != ((int?)state["CurrentPlayerId"] ?? -1) ||
                preview.ActionRound != ((int?)state["ActionRound"] ?? 0) ||
                preview.Phase != (GamePhase)((int?)state["Phase"] ?? 0) ||
                preview.EventDeckSeed != ((int?)state["EventDeckSeed"] ?? 0) ||
                preview.LaunchPlayerOrder == null || !preview.LaunchPlayerOrder.SequenceEqual(launchOrder) ||
                preview.RuleConfiguration == null || preview.RandomRuntime == null ||
                JsonConvert.SerializeObject(preview.RuleConfiguration) != JsonConvert.SerializeObject(configuration) ||
                JsonConvert.SerializeObject(preview.RandomRuntime) != JsonConvert.SerializeObject(randomState) ||
                preview.Players == null || state["Players"] is not JArray rawPlayers || preview.Players.Count != rawPlayers.Count)
                return false;
            for (int i = 0; i < rawPlayers.Count; i++)
            {
                var p = preview.Players[i];
                var raw = rawPlayers[i];
                if (p == null || p.PlayerId != (int)raw["PlayerId"] || (int)p.Color != (int)raw["Color"] ||
                    p.Score != ((int?)raw["Score"] ?? 0) ||
                    !string.Equals(p.Name ?? string.Empty, (string)raw["Name"] ?? string.Empty, StringComparison.Ordinal))
                    return false;
                var res = raw["Resources"];
                if (p.Resources == null || res == null ||
                    p.Resources.Originium != ((int?)res["Originium"] ?? 0) ||
                    p.Resources.OriginiumShard != ((int?)res["OriginiumShard"] ?? 0) ||
                    p.Resources.Iron != ((int?)res["Iron"] ?? 0) ||
                    p.Resources.PureOriginium != ((int?)res["PureOriginium"] ?? 0) ||
                    p.Resources.GoldVoucher != ((int?)res["GoldVoucher"] ?? 0))
                    return false;
            }
            return true;
        }

        public static DeterministicSimulationSessionOptions OptionsFor(SimulationRecoveryBaselineDto baseline, bool host, int playerId)
        {
            var frozen = new List<int>(baseline.FrozenPlayerIds);
            var required = new List<string>(baseline.RequiredReplicaIds);
            var requiredSet = new HashSet<string>(required, StringComparer.Ordinal);
            var bots = frozen.Where(id => !requiredSet.Contains(DeterministicSimulationSessionOptions.ReplicaIdForPlayer(id))).ToList();
            return new DeterministicSimulationSessionOptions
            {
                IsHost = host,
                LocalPlayerId = playerId,
                GameId = baseline.GameId,
                ContentPackHash = baseline.ContentPackHash,
                SimulationEpoch = baseline.SimulationEpoch,
                MembershipVersion = baseline.MembershipVersion,
                CheckpointGlobalSequence = baseline.ConfirmedGlobalSequence,
                CheckpointPrefixDigest = baseline.CommandPrefixDigest,
                FrozenPlayerIds = frozen,
                RequiredReplicaIds = required,
                BotPlayerIds = bots
            };
        }
    }
}
