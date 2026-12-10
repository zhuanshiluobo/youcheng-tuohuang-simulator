using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace YC.Tools
{
    [Generator]
    public sealed class StatePlanGenerator : ISourceGenerator
    {
        public void Initialize(GeneratorInitializationContext context) { }

        public void Execute(GeneratorExecutionContext context)
        {
            var compilation = context.Compilation;
            if (compilation.AssemblyName != "YC.Domain") return;
            var root = compilation.GetTypeByMetadataName("YC.Domain.State.GameState");
            if (root == null) return;
            var queue = new Queue<ITypeSymbol>();
            var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            var plans = new Dictionary<INamedTypeSymbol, IFieldSymbol[]>(SymbolEqualityComparer.Default);
            var history = new Dictionary<INamedTypeSymbol, IFieldSymbol[]>(SymbolEqualityComparer.Default);
            var listItems = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            var listDefinition = compilation.GetTypeByMetadataName("System.Collections.Generic.List`1");
            queue.Enqueue(root);
            var viewRoot = compilation.GetTypeByMetadataName("YC.Domain.State.GameStateView");
            if (viewRoot != null) queue.Enqueue(viewRoot);
            while (queue.Count > 0)
            {
                var next = queue.Dequeue();
                if (!seen.Add(next)) continue;
                if (next is IArrayTypeSymbol array) queue.Enqueue(array.ElementType);
                if (!(next is INamedTypeSymbol type)) continue;
                foreach (var arg in type.TypeArguments) queue.Enqueue(arg);
                if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, listDefinition) &&
                    compilation.IsSymbolAccessibleWithin(type, root) && !type.IsUnboundGenericType &&
                    !HasTypeParameter(type.TypeArguments[0]))
                    listItems.Add(type.TypeArguments[0]);
                if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, root.ContainingAssembly)) continue;
                var fields = type.GetMembers().OfType<IFieldSymbol>()
                    .Where(f => !f.IsStatic && !HasAttribute(f, "System.NonSerializedAttribute"))
                    .OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
                foreach (var field in fields) queue.Enqueue(field.Type);
                if (type.BaseType != null) queue.Enqueue(type.BaseType);
                if (!type.IsSealed || type.TypeKind != TypeKind.Class || type.IsGenericType ||
                    type.ContainingType != null || type.BaseType?.SpecialType != SpecialType.System_Object ||
                    !HasAttribute(type, "System.SerializableAttribute") || type.AllInterfaces.Any(
                        i => i.SpecialType == SpecialType.System_Collections_IEnumerable) ||
                    fields.Length == 0 || fields.Any(f => f.IsReadOnly || f.IsImplicitlyDeclared || !f.CanBeReferencedByName ||
                        (f.DeclaredAccessibility != Accessibility.Public && f.DeclaredAccessibility != Accessibility.Internal))) continue;
                var name = type.ToDisplayString();
                if (HistoryDigestPlans.Includes(name)) history.Add(type, fields);
                if (name != "YC.Domain.State.NormalizedValue" && name != "YC.Domain.State.NormalizedValueEntry")
                    plans.Add(type, fields);
            }

            var code = new StringBuilder();
            code.AppendLine("#if ENABLE_IL2CPP || UNITY_EDITOR");
            code.AppendLine("using System; using System.Collections.Generic;");
            code.AppendLine("namespace YC.Domain.State { public static partial class GameStateCloneService {");
            code.AppendLine("static partial void FindNativeStatePlan(Type type, ref NativeStatePlan plan) {");
            var sorted = plans.Keys.OrderBy(Name, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < sorted.Length; i++)
                code.AppendLine($"if (type == typeof({Name(sorted[i])})) {{ plan = NativePlan{i}(); return; }}");
            code.AppendLine("}");
            code.AppendLine("static partial void FindNativeListPlan(Type type, ref NativeListPlan plan) {");
            foreach (var item in listItems.OrderBy(Name, StringComparer.Ordinal))
            {
                string element = Name(item);
                bool known = item is INamedTypeSymbol dto && plans.ContainsKey(dto);
                string method = known ? "VisitKnownPublicationList" : "VisitPublicationList";
                string visit = IsScalar(item) ? "(value, seen) => true" :
                    $"(value, seen) => {method}((List<{element}>)value, seen)";
                code.AppendLine($"if (type == typeof(List<{element}>)) {{ plan = MakeNativeListPlan<{element}>({(IsScalar(item) ? "true" : "false")}, {visit}); return; }}");
            }
            code.AppendLine("}");
            for (int i = 0; i < sorted.Length; i++)
                EmitPlan(code, i, sorted[i], plans, compilation);
            code.AppendLine("} }");
            code.AppendLine("#endif");
            context.AddSource("NativeStatePlans.g.cs", SourceText.From(code.ToString(), Encoding.UTF8));
            var digestTypes = new Dictionary<INamedTypeSymbol, IFieldSymbol[]>(plans, SymbolEqualityComparer.Default);
            foreach (var pair in history) digestTypes[pair.Key] = pair.Value;
            HistoryDigestPlans.Emit(context, digestTypes, listDefinition);
        }

        private static string Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        private static bool HasTypeParameter(ITypeSymbol type) => type is ITypeParameterSymbol ||
            type is IArrayTypeSymbol array && HasTypeParameter(array.ElementType) ||
            type is INamedTypeSymbol named && named.TypeArguments.Any(HasTypeParameter);
        private static bool HasAttribute(ISymbol symbol, string name) =>
            symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == name);

        private static bool IsScalar(ITypeSymbol type) => type.TypeKind == TypeKind.Enum ||
            type.SpecialType >= SpecialType.System_Boolean && type.SpecialType <= SpecialType.System_String ||
            type.SpecialType == SpecialType.System_IntPtr || type.SpecialType == SpecialType.System_UIntPtr;

        private static void EmitPlan(StringBuilder code, int index, INamedTypeSymbol type,
            Dictionary<INamedTypeSymbol, IFieldSymbol[]> plans, Compilation compilation)
        {
            string owner = Name(type);
            var fields = plans[type];
            string pair = $"var a = ({owner})left; var b = ({owner})right;";
            code.AppendLine($"private static NativeStatePlan NativePlan{index}() => new NativeStatePlan {{");
            if (type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public))
                code.AppendLine($"Create = () => new {owner}(),");
            code.AppendLine($"Equivalent = (left, right, visited, ignore, root) => {{ {pair}");
            foreach (var f in fields)
            {
                string left = "a.@" + f.Name, right = "b.@" + f.Name;
                string equality = IsScalar(f.Type) ?
                    $"EqualityComparer<{Name(f.Type)}>.Default.Equals({left}, {right})" :
                    $"AreEquivalentValue({left}, {right}, typeof({Name(f.Type)}), visited, ignore, false)";
                if (f.Name == "EffectRuntime") equality = $"(root && ignore) || {equality}";
                code.AppendLine($"if (!({equality})) return false;");
            }
            code.AppendLine("return true; },");
            foreach (bool isClone in new[] { true, false })
            {
                code.AppendLine((isClone ? "Clone = (left, right, path, active)" : "Copy = (left, right, path, visited, active)") +
                    " => { " + pair);
                foreach (var f in fields)
                {
                    string field = "@" + f.Name;
                    string pathField = (type.ToDisplayString() == "YC.Domain.State.EffectRuntimeState" && f.Name == "JournalStorage") ? "@Journal" : field;
                    string dest = "a." + field, src = "b." + field, ft = Name(f.Type);
                    if (IsScalar(f.Type)) { code.AppendLine($"{dest} = {src};"); continue; }
                    string args = isClone ? "active" : "visited, active";
                    string path = $"path.AtField(nameof({owner}.{pathField}))";
                    string common = isClone ? $"CloneValue({src}, typeof({ft}), {path}, {args})" :
                        $"CopyValueInto({dest}, {src}, typeof({ft}), {path}, {args})";
                    string expr = $"({ft}){common}";
                    string typeName = f.Type.ToDisplayString();
                    if (typeName == "YC.Domain.State.NormalizedValue")
                        expr = isClone ? $"CloneNormalizedField({src}, {path}, {args})" : $"CopyNormalizedField({dest}, {src}, {path}, {args})";
                    else if (f.Type is INamedTypeSymbol dto && plans.ContainsKey(dto))
                        expr = isClone ? $"CloneKnownDto({src}, {path}, {args})" : $"CopyKnownDto({dest}, {src}, {path}, {args})";
                    else if (f.Type is INamedTypeSymbol list && list.IsGenericType &&
                        SymbolEqualityComparer.Default.Equals(list.OriginalDefinition,
                            compilation.GetTypeByMetadataName("System.Collections.Generic.List`1")))
                    {
                        var arg = list.TypeArguments[0];
                        string argName = arg.ToDisplayString();
                        string known = null;
                        if (arg.SpecialType == SpecialType.System_String)
                            known = isClone ? $"CloneStringList({src}, {path}, {args})" : $"CopyStringList({dest}, {src}, {path}, {args})";
                        else if (arg.SpecialType == SpecialType.System_Int32)
                            known = isClone ? $"CloneIntList({src}, {path}, {args})" : $"CopyIntList({dest}, {src}, {path}, {args})";
                        else if (argName == "YC.Domain.State.NormalizedValue" || argName == "YC.Domain.State.NormalizedValueEntry")
                            known = isClone ? $"CloneDtoList({src}, {path}, {args})" : $"CopyDtoList({dest}, {src}, {path}, {args})";
                        else if (arg is INamedTypeSymbol item && plans.ContainsKey(item))
                            known = isClone ? $"CloneKnownList({src}, {path}, {args})" : $"CopyKnownList({dest}, {src}, {path}, {args})";
                        if (known != null)
                            expr = $"{src}.GetType() == typeof({ft}) ? {known} : {expr}";
                    }
                    code.AppendLine(f.Type.IsReferenceType ? $"{dest} = {src} == null ? null : {expr};" : $"{dest} = {expr};");
                }
                code.AppendLine("},");
            }
            foreach (bool readOnly in new[] { false, true })
            {
                code.AppendLine((readOnly ? "ReadOnlyIdentical" : "Identical") + " = (left, right) => { " + pair);
                string mode = readOnly ? "true" : "false";
                foreach (var f in fields)
                {
                    string left = "a.@" + f.Name, right = "b.@" + f.Name;
                    string equal;
                    if (f.Type.SpecialType == SpecialType.System_String) equal = $"ReferenceEquals({left}, {right})";
                    else if (IsScalar(f.Type) && f.Type.SpecialType != SpecialType.System_Single &&
                             f.Type.SpecialType != SpecialType.System_Double && f.Type.SpecialType != SpecialType.System_Decimal)
                        equal = $"{left} == {right}";
                    else if (f.Type.ToDisplayString() == "YC.Domain.State.NormalizedValue")
                        equal = $"IdenticalNormalizedField({left}, {right}, {mode})";
                    else if (f.Type is INamedTypeSymbol child && plans.ContainsKey(child))
                        equal = $"IdenticalKnownDto({left}, {right}, {mode})";
                    else if (f.Type is INamedTypeSymbol list && SymbolEqualityComparer.Default.Equals(
                        list.OriginalDefinition, compilation.GetTypeByMetadataName("System.Collections.Generic.List`1")) &&
                        list.TypeArguments[0] is INamedTypeSymbol element)
                    {
                        string elementName = element.ToDisplayString();
                        if (element.SpecialType == SpecialType.System_Int32)
                            equal = $"IdenticalIntList({left}, {right}, {mode})";
                        else if (elementName == "YC.Domain.State.NormalizedValue")
                            equal = $"IdenticalNormalizedList({left}, {right}, {mode})";
                        else if (elementName == "YC.Domain.State.NormalizedValueEntry")
                            equal = $"IdenticalNormalizedEntryList({left}, {right}, {mode})";
                        else if (element.SpecialType == SpecialType.System_String || plans.ContainsKey(element))
                            equal = $"IdenticalNativeList({left}, {right}, {mode})";
                        else equal = readOnly ? $"HaveIdenticalReadOnlyFields({left}, {right})" :
                            $"HasIdenticalCopyValue({left}, {right}, typeof({Name(f.Type)}))";
                    }
                    else equal = readOnly ? $"HaveIdenticalReadOnlyFields({left}, {right})" :
                        $"HasIdenticalCopyValue({left}, {right}, typeof({Name(f.Type)}))";
                    code.AppendLine($"if (!({equal})) return false;");
                }
                code.AppendLine("return true; },");
            }
            code.AppendLine($"Visit = (value, seen) => {{ var a = ({owner})value;");
            foreach (var f in fields.Where(f => !IsScalar(f.Type)))
            {
                string method = f.Type is INamedTypeSymbol dto && plans.ContainsKey(dto) ? "VisitKnownPublicationDto" : "VisitPublicationShape";
                code.AppendLine($"if (!{method}(a.@{f.Name}, seen)) return false;");
            }
            code.AppendLine("return true; } };");
        }
    }
}
