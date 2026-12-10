using System.Collections.Generic;
using YC.Domain.Rules;

namespace YC.Domain.State
{
    public static partial class GameStateCloneService
    {
        // ItemZoneQuery.TryValidateCore及其PlayerAreaPolicy、PlayerMarkerTrackPolicy、
        // FacilityLayerQuery和AbilitySourceSelection调用链的完整只读输入。
        // 新增实体校验依赖时必须同步此集合；诊断模式仍对每次命中执行原完整校验。
        private static readonly HashSet<string> EntityWorldInputFields=new HashSet<string>(System.StringComparer.Ordinal)
        {
            nameof(GameState.GameId),nameof(GameState.MapId),nameof(GameState.EntitySchemaVersion),
            nameof(GameState.ItemZones),nameof(GameState.Players),nameof(GameState.Map),nameof(GameState.Decks),
            nameof(GameState.GameBox),nameof(GameState.SetupRecipe),nameof(GameState.ContentDefinitions)
        };
        private static GameContentDefinitions CloneEntityDefinitions(GameContentDefinitions source)
        {
            if(source==null)return null;
            return new GameContentDefinitions
            {
                Awards=DeepClone(source.Awards),
                UsageTracks=DeepClone(source.UsageTracks)
            };
        }
        private static bool SameEntityDefinitions(GameContentDefinitions baseline,GameContentDefinitions current)
        {
            if(ReferenceEquals(baseline,current))return true;
            if(baseline==null || current==null)return false;
#if ENABLE_IL2CPP || UNITY_EDITOR
            return IdenticalNativeList(baseline.Awards,current.Awards,true) && IdenticalNativeList(baseline.UsageTracks,current.UsageTracks,true);
#else
            return HaveIdenticalReadOnlyFields(baseline.Awards,current.Awards) && HaveIdenticalReadOnlyFields(baseline.UsageTracks,current.UsageTracks);
#endif
        }
        // 私有基线不执行绑定，所选输入全部独立复制，其他字段保持独立默认值，不借用原世界。
        internal static GameState CloneEntityWorld(GameState source)
        {
            var result = (GameState)StateCopyMetadata.For(typeof(GameState)).Create();
            result.EffectRuntime = null;
            var active = new HashSet<object>(ReferenceEqualityComparer.Instance) { source };
            var path = new DiagnosticPath(nameof(GameState));
            result.GameId = source.GameId;
            result.MapId = source.MapId;
            result.EntitySchemaVersion = source.EntitySchemaVersion;
            result.ItemZones = source.ItemZones == null ? null : CloneKnownDto(source.ItemZones, path.AtField(nameof(GameState.ItemZones)), active);
            result.Players = source.Players == null ? null :
                source.Players.GetType() == typeof(List<PlayerState>)
                    ? CloneKnownList(source.Players, path.AtField(nameof(GameState.Players)), active)
                    : (List<PlayerState>)CloneValue(source.Players, typeof(List<PlayerState>), path.AtField(nameof(GameState.Players)), active);
            result.Map = source.Map == null ? null : CloneKnownDto(source.Map, path.AtField(nameof(GameState.Map)), active);
            result.Decks = source.Decks == null ? null : CloneKnownDto(source.Decks, path.AtField(nameof(GameState.Decks)), active);
            result.GameBox = source.GameBox == null ? null : CloneKnownDto(source.GameBox, path.AtField(nameof(GameState.GameBox)), active);
            result.SetupRecipe = source.SetupRecipe == null ? null : CloneKnownDto(source.SetupRecipe, path.AtField(nameof(GameState.SetupRecipe)), active);
            result.ContentDefinitions = CloneEntityDefinitions(source.ContentDefinitions);
            return result;
        }
        internal static bool HaveIdenticalEntityWorld(GameState baseline,GameState current)
        {
            if (!ReferenceEquals(baseline.GameId, current.GameId))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.GameId)); return false; }
            if (!ReferenceEquals(baseline.MapId, current.MapId))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.MapId)); return false; }
            if (baseline.EntitySchemaVersion != current.EntitySchemaVersion)
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.EntitySchemaVersion)); return false; }
#if ENABLE_IL2CPP || UNITY_EDITOR
            if (!IdenticalKnownDto(baseline.ItemZones, current.ItemZones, true))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.ItemZones)); return false; }
            if (!IdenticalNativeList(baseline.Players, current.Players, true))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.Players)); return false; }
            if (!IdenticalKnownDto(baseline.Map, current.Map, true))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.Map)); return false; }
            if (!IdenticalKnownDto(baseline.Decks, current.Decks, true))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.Decks)); return false; }
            if (!IdenticalKnownDto(baseline.GameBox, current.GameBox, true))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.GameBox)); return false; }
            if (!IdenticalKnownDto(baseline.SetupRecipe, current.SetupRecipe, true))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.SetupRecipe)); return false; }
#else
            if (!HaveIdenticalReadOnlyFields(baseline.ItemZones, current.ItemZones))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.ItemZones)); return false; }
            if (!HaveIdenticalReadOnlyFields(baseline.Players, current.Players))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.Players)); return false; }
            if (!HaveIdenticalReadOnlyFields(baseline.Map, current.Map))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.Map)); return false; }
            if (!HaveIdenticalReadOnlyFields(baseline.Decks, current.Decks))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.Decks)); return false; }
            if (!HaveIdenticalReadOnlyFields(baseline.GameBox, current.GameBox))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.GameBox)); return false; }
            if (!HaveIdenticalReadOnlyFields(baseline.SetupRecipe, current.SetupRecipe))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.SetupRecipe)); return false; }
#endif
            if (!SameEntityDefinitions(baseline.ContentDefinitions, current.ContentDefinitions))
            { using var changed = MeasureDiagnostic("entity.validation.different_world", nameof(GameState.ContentDefinitions)); return false; }
            return true;
        }
        // 来源选择收据只读取这些请求字段；revision、展示、别的请求不参与实体授权证明。
        internal static bool HaveIdenticalEntitySelectionRequest(InteractionRequest baseline,InteractionRequest current) =>
            ReferenceEquals(baseline.InteractionId,current.InteractionId) && ReferenceEquals(baseline.RequestId,current.RequestId) &&
            ReferenceEquals(baseline.OwnerEffectId,current.OwnerEffectId) && baseline.AnsweringPlayerId==current.AnsweringPlayerId &&
            ReferenceEquals(baseline.Status,current.Status) &&
#if ENABLE_IL2CPP || UNITY_EDITOR
            IdenticalNormalizedField(baseline.NormalizedAnswer,current.NormalizedAnswer,true) &&
            IdenticalNativeList(baseline.CandidateIds,current.CandidateIds,true) &&
            IdenticalNormalizedField(baseline.PromptParameters,current.PromptParameters,true);
#else
            HaveIdenticalReadOnlyFields(baseline.NormalizedAnswer,current.NormalizedAnswer) &&
            HaveIdenticalReadOnlyFields(baseline.CandidateIds,current.CandidateIds) && HaveIdenticalReadOnlyFields(baseline.PromptParameters,current.PromptParameters);
#endif
    }
}
