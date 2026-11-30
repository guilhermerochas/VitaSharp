using Microsoft.CodeAnalysis;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace VitaSharp.Core.Generators;

/// <summary>
/// Emits the body of every <c>[Bool32FieldReport]</c> partial method <c>M(in TStruct features, List&lt;string&gt;
/// missing, List&lt;string&gt;? have)</c>: one direct field read per public <c>Silk.NET.Core.Bool32</c> field of the
/// struct, in declaration order, adding the field's name (first letter in lower case, the Vulkan spelling) to
/// <c>missing</c> when false and to <c>have</c> when true. Replaces walking the struct with <c>typeof(T).GetFields()</c>
/// and <c>FieldInfo.GetValue</c> (a boxed copy and a reflection call per field) when the renderer logs the device's
/// Vulkan features at start-up.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class Bool32ReportGenerator : IIncrementalGenerator
{
    private const string AttributeName = "VitaSharp.Renderer.Vulkan.Bool32FieldReportAttribute";
    private const string Bool32Name = "Silk.NET.Core.Bool32";

    private static readonly DiagnosticDescriptor s_badShape = new(
        "VSVK001", "Bool32 report method has the wrong shape",
        "{0}: a [Bool32FieldReport] method is 'static partial void M(in TStruct features, List<string> missing, List<string>? have)' in a partial class",
        "VitaSharp.Vulkan", DiagnosticSeverity.Error, true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<Report?> reports = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            static (node, _) => true,
            static (ctx, _) => Describe((IMethodSymbol)ctx.TargetSymbol));
        context.RegisterSourceOutput(reports.Collect(), static (spc, list) => Emit(spc, list));
    }

    private static Report? Describe(IMethodSymbol method)
    {
        INamedTypeSymbol? owner = method.ContainingType;
        if (!method.IsStatic || !method.IsPartialDefinition || !method.ReturnsVoid || method.Parameters.Length != 3 || owner == null
            || method.Parameters[0].Type is not INamedTypeSymbol structType || structType.TypeKind != TypeKind.Struct
            || method.Parameters[0].RefKind != RefKind.In)
        {
            return new Report(method.Name, method.Locations.FirstOrDefault());
        }

        ImmutableArray<string>.Builder fields = ImmutableArray.CreateBuilder<string>();
        foreach (ISymbol member in structType.GetMembers())
        {
            if (member is IFieldSymbol field && !field.IsStatic && field.DeclaredAccessibility == Accessibility.Public
                && field.Type.ToDisplayString() == Bool32Name)
            {
                fields.Add(field.Name);
            }
        }

        string ns = owner.ContainingNamespace.IsGlobalNamespace ? "" : owner.ContainingNamespace.ToDisplayString();
        string modifiers = AccessibilityText(method.DeclaredAccessibility);
        string signature = $"{modifiers} static partial void {method.Name}(in {structType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {method.Parameters[0].Name}, "
            + $"global::System.Collections.Generic.List<string> {method.Parameters[1].Name}, global::System.Collections.Generic.List<string>? {method.Parameters[2].Name})";
        return new Report(method.Name, null)
        {
            Ns = ns,
            Owner = owner.Name,
            Kind = owner.IsStatic ? "static partial class" : "partial class",
            Signature = signature,
            Fields = fields.ToImmutable(),
            Features = method.Parameters[0].Name,
            Missing = method.Parameters[1].Name,
            Have = method.Parameters[2].Name,
        };
    }

    private static string AccessibilityText(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => "public",
        Accessibility.Internal => "internal",
        Accessibility.Protected => "protected",
        Accessibility.ProtectedOrInternal => "protected internal",
        Accessibility.ProtectedAndInternal => "private protected",
        _ => "private",
    };

    private static void Emit(SourceProductionContext spc, ImmutableArray<Report?> reports)
    {
        var byOwner = new System.Collections.Generic.Dictionary<string, StringBuilder>();
        var headers = new System.Collections.Generic.Dictionary<string, (string Ns, string Owner, string Kind)>();
        foreach (Report? report in reports)
        {
            if (report == null)
            {
                continue;
            }

            if (report.Signature == null)
            {
                spc.ReportDiagnostic(Diagnostic.Create(s_badShape, report.ErrorLocation, report.Method));
                continue;
            }

            string key = report.Ns + "." + report.Owner;
            if (!byOwner.TryGetValue(key, out StringBuilder? body))
            {
                body = new StringBuilder();
                byOwner[key] = body;
                headers[key] = (report.Ns!, report.Owner!, report.Kind!);
            }

            body.AppendLine($"    {report.Signature}");
            body.AppendLine("    {");
            foreach (string field in report.Fields)
            {
                string name = char.ToLowerInvariant(field[0]) + field.Substring(1);
                body.AppendLine($"        if ({report.Features}.{field}.Value != 0)");
                body.AppendLine("        {");
                body.AppendLine($"            {report.Have}?.Add(\"{name}\");");
                body.AppendLine("        }");
                body.AppendLine("        else");
                body.AppendLine("        {");
                body.AppendLine($"            {report.Missing}.Add(\"{name}\");");
                body.AppendLine("        }");
            }
            body.AppendLine("    }");
            body.AppendLine();
        }

        foreach (System.Collections.Generic.KeyValuePair<string, StringBuilder> pair in byOwner)
        {
            (string ns, string owner, string kind) = headers[pair.Key];
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/> by VitaSharp.Core.Generators.Bool32ReportGenerator");
            sb.AppendLine("#nullable enable");
            if (ns.Length > 0)
            {
                sb.AppendLine($"namespace {ns};");
            }
            sb.AppendLine();
            sb.AppendLine($"{kind} {owner}");
            sb.AppendLine("{");
            sb.Append(pair.Value);
            sb.AppendLine("}");
            spc.AddSource($"{owner}.Bool32Report.g.cs", sb.ToString());
        }
    }

    /// <summary>One report method: its signature and the struct's Bool32 fields, or only its name and location when
    /// it has the wrong shape (<see cref="Signature"/> null).</summary>
    private sealed class Report
    {
        public Report(string method, Location? errorLocation)
        {
            Method = method;
            ErrorLocation = errorLocation;
        }

        public string Method { get; }

        public Location? ErrorLocation { get; }

        public string? Ns { get; set; }

        public string? Owner { get; set; }

        public string? Kind { get; set; }

        public string? Signature { get; set; }

        public ImmutableArray<string> Fields { get; set; } = ImmutableArray<string>.Empty;

        public string Features { get; set; } = "";

        public string Missing { get; set; } = "";

        public string Have { get; set; } = "";
    }
}
