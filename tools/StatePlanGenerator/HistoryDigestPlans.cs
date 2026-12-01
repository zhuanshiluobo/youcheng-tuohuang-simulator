using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace YC.Tools
{
    internal static class HistoryDigestPlans
    {
        // 正式后期存档里重复遍历的七种持久化记录；其余可序列化封闭 DTO 也一并生成 AOT 摘要计划。
        private static readonly HashSet<string> HistoryTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "YC.Domain.State.DispatchReceipt", "YC.Domain.State.EffectNodeRuntimeState",
            "YC.Domain.State.InteractionRequest", "YC.Domain.State.RuleEvent",
            "YC.Domain.State.RuleJournalEntry", "YC.Domain.State.NormalizedValue",
            "YC.Domain.State.NormalizedValueEntry"
        };

        internal static bool Includes(string name) => HistoryTypes.Contains(name);

        private static bool IsOptionalOmittedField(string ownerDisplayName, string fieldName) =>
            (ownerDisplayName == "YC.Domain.Rules.GameSetupRecipe" && fieldName == "Preparation") ||
            (ownerDisplayName == "YC.Domain.State.GameState" && fieldName == "PreparationRuntime") ||
            (ownerDisplayName == "YC.Domain.Rules.GameRuleConfiguration" && fieldName == "OfficialPreparationContract") ||
            (ownerDisplayName == "YC.Domain.State.EffectRuntimeState" && fieldName == "Compaction");

        private static bool IsDirectDigestScalar(SpecialType specialType)
        {
            switch (specialType)
            {
                case SpecialType.System_String:
                case SpecialType.System_Boolean:
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_Char:
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                case SpecialType.System_Decimal:
                    return true;
                default:
                    return false;
            }
        }

        internal static void Emit(GeneratorExecutionContext context,
            Dictionary<INamedTypeSymbol, IFieldSymbol[]> history, INamedTypeSymbol listDefinition)
        {
            var code = new StringBuilder();
            code.AppendLine("#if ENABLE_IL2CPP || UNITY_EDITOR");
            code.AppendLine("using System; using System.IO; using System.Collections.Generic;");
            code.AppendLine("namespace YC.Domain.State { public static partial class RuleStateDigestService {");
            code.AppendLine("static partial void FindHistoryWriter(Type type, FieldPlan[] fields, ref Action<BinaryWriter,object,HashSet<object>,bool,bool> result) {");
            var sorted = history.OrderBy(p => p.Key.ToDisplayString(), StringComparer.Ordinal).ToArray();
            for (int index = 0; index < sorted.Length; index++)
            {
                string typeName = sorted[index].Key.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                code.AppendLine($"if (type == typeof({typeName})) {{ result = CreateHistoryWriter{index}(fields); return; }}");
            }
            code.AppendLine("}");
            for (int index = 0; index < sorted.Length; index++)
            {
                var type = sorted[index].Key;
                var fields = sorted[index].Value;
                string ownerDisplayName = type.ToDisplayString();
                string name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                code.AppendLine($"private static Action<BinaryWriter,object,HashSet<object>,bool,bool> CreateHistoryWriter{index}(FieldPlan[] fields) {{");
                code.AppendLine($"if (fields.Length != {fields.Length}) return null;");
                for (int i = 0; i < fields.Length; i++)
                    code.AppendLine($"if (fields[{i}].Field.Name != nameof({name}.@{fields[i].Name})) return null;");
                code.AppendLine("return (writer, source, active, root, logs) => {");
                code.AppendLine($"var value = ({name})source;");
                for (int i = 0; i < fields.Length; i++)
                {
                    var field = fields[i];
                    string source = "value.@" + field.Name;
                    bool isOptional = IsOptionalOmittedField(ownerDisplayName, field.Name);
                    bool isLogMessage = ownerDisplayName == "YC.Domain.State.GameLogEntry" && field.Name == "Message";
                    string nextLogsExpr = (ownerDisplayName == "YC.Domain.State.GameState" && field.Name == "Logs") ? "root" : "false";
                    var sb = new StringBuilder();
                    sb.Append($"writer.Write(fields[{i}].Record); ");
                    if (IsDirectDigestScalar(field.Type.SpecialType))
                    {
                        sb.Append($"WriteHistoryScalar(writer, {source});");
                    }
                    else if (field.Type is INamedTypeSymbol enumType && enumType.TypeKind == TypeKind.Enum && enumType.EnumUnderlyingType != null)
                    {
                        string enumName = enumType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        string underlyingName = enumType.EnumUnderlyingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        sb.Append($"WriteHistoryEnumHeader(writer, typeof({enumName})); WriteHistoryScalar(writer, ({underlyingName}){source});");
                    }
                    else
                    {
                        var named = field.Type as INamedTypeSymbol;
                        if (named != null && history.ContainsKey(named))
                            sb.Append($"WriteKnownDto(writer, {source}, active, {nextLogsExpr});");
                        else if (named != null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, listDefinition) &&
                                 named.TypeArguments[0] is INamedTypeSymbol element && history.ContainsKey(element))
                            sb.Append($"WriteKnownList(writer, {source}, active, {nextLogsExpr});");
                        else
                            sb.Append($"WriteValue(writer, {source}, active, false, {nextLogsExpr});");
                    }

                    string stmt = sb.ToString();
                    if (isOptional) stmt = $"if ({source} != null) {{ {stmt} }}";
                    if (isLogMessage) stmt = $"if (!logs) {{ {stmt} }}";
                    code.AppendLine(stmt);
                }
                code.AppendLine("}; }");
            }
            code.AppendLine("} }");
            code.AppendLine("#endif");
            context.AddSource("HistoryDigestPlans.g.cs", SourceText.From(code.ToString(), Encoding.UTF8));
        }
    }
}
