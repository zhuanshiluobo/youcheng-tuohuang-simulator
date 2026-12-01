#if ENABLE_IL2CPP || UNITY_EDITOR
using System;
using System.Collections.Generic;

namespace YC.Domain.State
{
    public static partial class GameStateCloneService
    {
        // 调用方先执行 MemberwiseClone，再按名字排序的全部可变字段选择计划。
        // 增加标量会自然复制。增加或改变引用字段时，继续使用通用字段计划。
        internal static Action<object, object, DiagnosticPath, HashSet<object>> GetHistoryShellClone(
            Type type, StateCopyField[] references)
        {
            if (type == typeof(RuleJournalEntry) && references.Length == 1 &&
                IsField<NormalizedValue>(references[0], nameof(RuleJournalEntry.Payload)))
                return CloneJournalReferences;

            if (type == typeof(OperationCommandContext) && references.Length == 1 &&
                IsField<OperationWindowState>(references[0], nameof(OperationCommandContext.WindowFacts)))
                return CloneContextReferences;

            if (type == typeof(OperationWindowState) && references.Length == 2 &&
                IsField<List<int>>(references[0], nameof(OperationWindowState.AuthorizedPlayerIds)) &&
                IsField<List<int>>(references[1], nameof(OperationWindowState.AvailablePlayerIds)))
                return CloneWindowReferences;

            if (type == typeof(RuleEvent) && references.Length == 3 &&
                IsField<NormalizedValue>(references[0], nameof(RuleEvent.HostOnlyPayload)) &&
                IsField<OperationCommandContext>(references[1], nameof(RuleEvent.OperationContext)) &&
                IsField<NormalizedValue>(references[2], nameof(RuleEvent.Payload)))
                return CloneEventReferences;

            return null;
        }

        private static bool IsField<T>(StateCopyField field, string name) =>
            field.Name == name && field.FieldType == typeof(T) && !field.Info.IsInitOnly;

        private static void CloneJournalReferences(object target, object source, DiagnosticPath path, HashSet<object> active)
        {
            var entry = (RuleJournalEntry)source;
            if (entry.Payload != null)
                ((RuleJournalEntry)target).Payload = (NormalizedValue)CloneValue(
                    entry.Payload, typeof(NormalizedValue), path.AtField(nameof(entry.Payload)), active);
        }

        private static void CloneContextReferences(object target, object source, DiagnosticPath path, HashSet<object> active)
        {
            var context = (OperationCommandContext)source;
            if (context.WindowFacts != null)
                ((OperationCommandContext)target).WindowFacts = CloneKnownDto(
                    context.WindowFacts, path.AtField(nameof(context.WindowFacts)), active);
        }

        private static void CloneWindowReferences(object target, object source, DiagnosticPath path, HashSet<object> active)
        {
            var window = (OperationWindowState)source;
            var copy = (OperationWindowState)target;
            copy.AuthorizedPlayerIds = CloneWindowSeats(window.AuthorizedPlayerIds, path, nameof(window.AuthorizedPlayerIds), active);
            copy.AvailablePlayerIds = CloneWindowSeats(window.AvailablePlayerIds, path, nameof(window.AvailablePlayerIds), active);
        }

        private static List<int> CloneWindowSeats(List<int> seats, DiagnosticPath path, string field, HashSet<object> active)
        {
            if (seats == null) return null;
            if (seats.GetType() == typeof(List<int>) && (seats.Count > 0 || !IsCompactQueryBaseline(active)))
                return new List<int>(seats);
            return (List<int>)CloneValue(seats, typeof(List<int>), path.AtField(field), active);
        }

        private static void CloneEventReferences(object target, object source, DiagnosticPath path, HashSet<object> active)
        {
            var entry = (RuleEvent)source;
            var copy = (RuleEvent)target;
            if (entry.HostOnlyPayload != null)
                copy.HostOnlyPayload = (NormalizedValue)CloneValue(entry.HostOnlyPayload, typeof(NormalizedValue),
                    path.AtField(nameof(entry.HostOnlyPayload)), active);
            if (entry.OperationContext != null)
                copy.OperationContext = CloneKnownDto(entry.OperationContext, path.AtField(nameof(entry.OperationContext)), active);
            if (entry.Payload != null)
                copy.Payload = (NormalizedValue)CloneValue(entry.Payload, typeof(NormalizedValue), path.AtField(nameof(entry.Payload)), active);
        }
    }
}
#endif
