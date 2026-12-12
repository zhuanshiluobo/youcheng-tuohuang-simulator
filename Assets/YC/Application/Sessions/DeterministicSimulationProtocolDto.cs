using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Domain.Commands;
using YC.Domain.Rules;

namespace YC.Application.Sessions
{
    [Serializable]
    public sealed class DeterministicSimulationSessionOptions
    {
        public bool IsHost;
        public int LocalPlayerId;
        public string GameId = string.Empty;
        public string ContentPackHash = string.Empty;
        public long SimulationEpoch = 1;
        public int MembershipVersion = 1;
        public List<int> FrozenPlayerIds = new List<int>();
        public List<string> RequiredReplicaIds = new List<string>();
        public List<int> BotPlayerIds = new List<int>();
        public long CheckpointGlobalSequence;
        public string CheckpointPrefixDigest = string.Empty;
        public int MaximumQueuedCommands = 256;
        // 正式对局的累计历史不能变成操作次数上限；乱序和传输分段仍有各自的容量控制。
        public int MaximumLogCommands = int.MaxValue;
        public int MaximumRegisteredWindows = int.MaxValue;
        public int MaximumBoundaryFacts = int.MaxValue;
        public int MaximumWindowBatchCommands = 4096;
        public int PumpCommandsPerFrame = 8;

        public bool IsBotPlayer(int playerId) => BotPlayerIds != null && BotPlayerIds.Contains(playerId);
        public bool IsLocallyControlledPlayer(int playerId) => playerId == LocalPlayerId || (IsHost && IsBotPlayer(playerId));

        public static string ReplicaIdForPlayer(int playerId) => "player." + playerId.ToString(CultureInfo.InvariantCulture);
        public static DeterministicSimulationSessionOptions CreateInitial(
            bool isHost,
            int localPlayerId,
            GameSession session,
            IEnumerable<int> frozenPlayerIds,
            IEnumerable<int> botPlayerIds = null)
        {
            if (session == null || frozenPlayerIds == null) throw new ArgumentNullException(nameof(session));
            var players = frozenPlayerIds.OrderBy(player => player).ToList();
            var bots = botPlayerIds == null ? new List<int>() : botPlayerIds.Distinct().OrderBy(player => player).ToList();
            var botSet = new HashSet<int>(bots);
            return new DeterministicSimulationSessionOptions { IsHost = isHost, LocalPlayerId = localPlayerId,
                GameId = session.State.GameId, ContentPackHash = session.State.ContentPackHash, FrozenPlayerIds = players,
                BotPlayerIds = bots,
                RequiredReplicaIds = players.Where(id => !botSet.Contains(id)).Select(ReplicaIdForPlayer).ToList(),
                CheckpointPrefixDigest = OperationCommandCanonicalizer.EmptyPrefixDigest };
        }
        public DeterministicSimulationSessionOptions Snapshot()
        {
            var copy = (DeterministicSimulationSessionOptions)MemberwiseClone();
            copy.FrozenPlayerIds = FrozenPlayerIds == null ? null : new List<int>(FrozenPlayerIds);
            copy.RequiredReplicaIds = RequiredReplicaIds == null ? null : new List<string>(RequiredReplicaIds);
            copy.BotPlayerIds = BotPlayerIds == null ? new List<int>() : new List<int>(BotPlayerIds);
            return copy;
        }
    }

    [Serializable]
    public class SimulationIdentityDto
    {
        public int ProtocolVersion = OperationCommandProtocol.Version;
        public string GameId = string.Empty;
        public long SimulationEpoch;
        public int MembershipVersion;
    }

    [Serializable]
    public sealed class SimulationProposalResultDto : SimulationIdentityDto
    {
        public OperationCommandProposalDto Proposal;
        public OperationAdmissionStatus Status;
        public CommandErrorCode ErrorCode;
        public string Reason = string.Empty;
        public bool RequiresRefresh;
        public long HostSequencedThrough;
        public long ExpectedClientSubmissionSequence;
        public OrderedOperationCommandDto OrderedCommand;
    }

    [Serializable]
    public sealed class SimulationWindowFactDto
    {
        public OperationWindowDescriptorDto Window;
        public List<int> AvailablePlayerIds = new List<int>();
        public bool IsClosed;
        public bool IsNewWindow;
        public bool RequiresPermit;
        public long FinalCommandSequence;
        public long CommandCount;
        public string WindowPrefixDigest = string.Empty;
    }

    [Serializable]
    public sealed class SimulationBoundaryDto : SimulationIdentityDto
    {
        public long GlobalFenceSequence;
        public string CommandPrefixDigest = string.Empty;
        public string RuleStateDigestVersion = string.Empty;
        public string RuleStateDigest = string.Empty;
        public string FactDigest = string.Empty;
        public List<SimulationWindowFactDto> Windows = new List<SimulationWindowFactDto>();
    }

    [Serializable]
    public sealed class SimulationWindowReadyDto : SimulationIdentityDto
    {
        public int PlayerId;
        public string ReplicaId = string.Empty;
        public SimulationBoundaryDto Boundary;
        // 瘦身网络载荷可选字段：传输层可仅发 GlobalFenceSequence + BoundaryFactDigest，省略重复的整棵 Boundary。
        public long GlobalFenceSequence;
        public string BoundaryFactDigest = string.Empty;
    }

    [Serializable]
    public sealed class SimulationWindowPermitDto : SimulationIdentityDto
    {
        public SimulationBoundaryDto Boundary;
        public long HostValidatedThroughSequence;
        public string HostValidationPrefixDigest = string.Empty;
        public List<string> ReadyReplicaIds = new List<string>();
    }

    [Serializable]
    public sealed class SimulationMissingRangeRequestDto : SimulationIdentityDto
    {
        public long FromSequence;
        public int MaximumCount = 32;
    }

    public sealed class SimulationCommandAppliedDto : SimulationIdentityDto
    {
        public GameCommandDto Command;
        public long GlobalCommandSequence;
        public string OperationWindowId;
        public int WindowGeneration;
        public long WindowCommandSequence;
        public CommandResult RuleResult;
    }

    public enum SimulationRecoveryPhase { Prepare, Prepared, Commit, Installed, Failed, Request, Receiving }

    [Serializable]
    public sealed class SimulationConfirmedCommandReceiptDto
    {
        public long SourceSimulationEpoch;
        public long ClientSubmissionSequence;
        public string ProposalDigest = string.Empty;
        public string OrderedDigest = string.Empty;
        public OperationCommandOutcomeDto Outcome;
    }

    [Serializable]
    public sealed class SimulationRecoveryBaselineDto : SimulationIdentityDto
    {
        public long SourceSimulationEpoch;
        public string CheckpointId = string.Empty;
        public long ConfirmedGlobalSequence;
        public string CommandPrefixDigest = string.Empty;
        public string ContentPackHash = string.Empty;
        public string RuleDigestVersion = string.Empty;
        public string RuleStateDigest = string.Empty;
        public List<int> FrozenPlayerIds = new List<int>();
        public List<string> RequiredReplicaIds = new List<string>();
        public List<SimulationWindowFactDto> Windows = new List<SimulationWindowFactDto>();
        public Dictionary<int, long> NextSubmissionSequences = new Dictionary<int, long>();
        public List<SimulationConfirmedCommandReceiptDto> ConfirmedCommands = new List<SimulationConfirmedCommandReceiptDto>();
        public string MetadataDigest = string.Empty;
    }

    [Serializable]
    public sealed class SimulationRecoveryCheckpointDto
    {
        // 续局与断线恢复共用同一份 UTF-8 检查点，收发和安装使用相同的原文上限。
        public const int MaximumUtf8Bytes = 128 * 1024 * 1024;
        private static readonly System.Text.UTF8Encoding Utf8 = new System.Text.UTF8Encoding(false, true);
        internal static bool FitsUtf8Limit(string json) => !string.IsNullOrEmpty(json) &&
            json.Length <= MaximumUtf8Bytes && Utf8.GetByteCount(json) <= MaximumUtf8Bytes;

        public SimulationRecoveryBaselineDto Baseline;
        public HostSessionArchiveDto Archive;
        public GameSessionLogContinuationDto Continuation;
    }

    [Serializable]
    public sealed class SimulationRecoveryNoticeDto : SimulationIdentityDto
    {
        public long SourceSimulationEpoch;
        public string CheckpointId = string.Empty;
        public long ConfirmedGlobalSequence;
        public string MetadataDigest = string.Empty;
        public SimulationRecoveryPhase Phase;
        public bool ResumeAllowed;
        public int CheckpointFlowVersion;
        public int CheckpointReceivedBytes;
        public string ConfirmedPrefixDigest = string.Empty;
        public bool SkipPackageTransfer;
        public string ErrorCode = string.Empty;
        public string Reason = string.Empty;
    }

    [Serializable]
    public sealed class SimulationRecoveryResultDto
    {
        public bool Succeeded;
        public string CheckpointId = string.Empty;
        public string ErrorCode = string.Empty;
        public string Reason = string.Empty;
    }

    public sealed class SimulationWindowPermissionDto
    {
        public OperationWindowDescriptorDto Window;
        public List<int> AvailablePlayerIds = new List<int>();
        public bool IsOpen;
        public bool IsPermitted;
        public bool CanSubmitForLocalPlayer;
        public long GlobalFenceSequence;
    }

    [Serializable]
    public sealed class SimulationProtocolFaultDto : SimulationIdentityDto
    {
        public string FaultCode = string.Empty;
        public string Diagnostic = string.Empty;
        public long FailureGlobalSequence;
        public GameCommandDto Command;
        public CommandErrorCode ErrorCode;
        public bool RequiresRecovery;
        [Newtonsoft.Json.JsonIgnore] public CommandResult LocalRuleResult;
    }
}
