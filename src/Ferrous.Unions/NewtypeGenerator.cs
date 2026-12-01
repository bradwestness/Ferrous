using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Unions;

/// <summary>
/// Incremental Roslyn source generator that turns a <c>[Newtype(typeof(T))]</c>
/// <c>readonly partial struct</c> into a zero-overhead strongly typed wrapper implementing
/// <c>IEquatable&lt;T&gt;</c>, <c>IComparable&lt;T&gt;</c>, <c>IParsable&lt;T&gt;</c>,
/// <c>ISpanFormattable</c>, <c>[NoDefault]</c>, and a NativeAOT-safe <c>System.Text.Json</c> converter.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class NewtypeGenerator : IIncrementalGenerator
{
    /// <summary>Diagnostic ID reported when <c>[Newtype]</c> is misapplied.</summary>
    public const string InvalidNewtypeDiagnosticId = FerrousDiagnostics.InvalidNewtype;

    private const string AttributeMetadataName = "Ferrous.NewtypeAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Discriminated-Unions";

    private static readonly DiagnosticDescriptor InvalidNewtypeRule = new(
        id: InvalidNewtypeDiagnosticId,
        title: "Invalid newtype declaration",
        messageFormat: "cannot generate newtype '{0}': {1}; help: {2}",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<(bool HasSystemTextJson, bool HasFerrousResults)> capabilities = context.CompilationProvider
            .Select(static (compilation, _) => (
                compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonConverter`1") is not null,
                compilation.GetTypeByMetadataName("Ferrous.Results.Result`2") is not null));

        IncrementalValuesProvider<NewtypeParseResult> newtypes = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeMetadataName,
                predicate: static (node, _) => node is StructDeclarationSyntax,
                transform: static (ctx, _) => ParseNewtype(ctx));

        context.RegisterSourceOutput(newtypes.Combine(capabilities), static (spc, item) =>
        {
            if (item.Left.Diagnostic is not null)
            {
                spc.ReportDiagnostic(item.Left.Diagnostic);
                return;
            }

            if (item.Left.Model is null)
            {
                return;
            }

            string source = EmitNewtype(item.Left.Model, item.Right.HasSystemTextJson, item.Right.HasFerrousResults);
            spc.AddSource($"{item.Left.Model.HintName}.g.cs", source);
        });
    }

    private static NewtypeParseResult ParseNewtype(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol typeSymbol ||
            context.TargetNode is not StructDeclarationSyntax structDecl)
        {
            return default;
        }

        Location location = structDecl.GetLocation();

        if (!structDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return new NewtypeParseResult(
                null,
                Diagnostic.Create(
                    InvalidNewtypeRule,
                    location,
                    typeSymbol.Name,
                    "type is missing the 'partial' modifier",
                    $"add the 'partial' keyword to '{typeSymbol.Name}'"));
        }

        if (!structDecl.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))
        {
            return new NewtypeParseResult(
                null,
                Diagnostic.Create(
                    InvalidNewtypeRule,
                    location,
                    typeSymbol.Name,
                    "newtype structs must be 'readonly'",
                    $"declare '{typeSymbol.Name}' as 'readonly partial struct'"));
        }

        ITypeSymbol? innerType = null;
        bool generateJson = true;
        bool allowDefault = false;

        foreach (AttributeData attr in context.Attributes)
        {
            if (attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Value is ITypeSymbol ts)
            {
                innerType = ts;
            }

            foreach (KeyValuePair<string, TypedConstant> namedArg in attr.NamedArguments)
            {
                if (namedArg.Key == "GenerateJsonConverter" && namedArg.Value.Value is bool gj)
                {
                    generateJson = gj;
                }
                else if (namedArg.Key == "AllowDefault" && namedArg.Value.Value is bool ad)
                {
                    allowDefault = ad;
                }
            }
        }

        if (innerType is null)
        {
            return new NewtypeParseResult(
                null,
                Diagnostic.Create(
                    InvalidNewtypeRule,
                    location,
                    typeSymbol.Name,
                    "underlying type argument could not be resolved",
                    "pass a valid type such as [Newtype(typeof(Guid))]"));
        }

        string accessibility = typeSymbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            _ => "internal",
        };

        string? ns = typeSymbol.ContainingNamespace is { IsGlobalNamespace: false }
            ? typeSymbol.ContainingNamespace.ToDisplayString()
            : null;

        string innerDisplay = innerType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool implementsComparable = ImplementsGenericInterface(innerType, "System.IComparable`1", innerType);
        bool implementsParsable = ImplementsGenericInterface(innerType, "System.IParsable`1", innerType);
        bool implementsSpanFormattable = ImplementsInterface(innerType, "System.ISpanFormattable");
        bool hasTryValidate = typeSymbol.GetMembers("TryValidate")
            .OfType<IMethodSymbol>()
            .Any(static m => m.IsStatic && m.ReturnType.SpecialType == SpecialType.System_Boolean && m.Parameters.Length == 2);

        string hintName = ns is null ? $"{typeSymbol.Name}.Newtype" : $"{ns}.{typeSymbol.Name}.Newtype";

        return new NewtypeParseResult(
            new NewtypeModel(
                hintName,
                ns,
                accessibility,
                typeSymbol.Name,
                innerDisplay,
                innerType.IsValueType,
                generateJson,
                allowDefault,
                implementsComparable,
                implementsParsable,
                implementsSpanFormattable,
                hasTryValidate),
            null);
    }

    private static string EmitNewtype(NewtypeModel m, bool hasSystemTextJson, bool hasFerrousResults)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (m.Namespace is not null)
        {
            sb.Append("namespace ").Append(m.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        if (!m.AllowDefault)
        {
            sb.AppendLine("[global::Ferrous.NoDefault]");
        }

        bool emitJson = m.GenerateJsonConverter && hasSystemTextJson;
        if (emitJson)
        {
            sb.Append("[global::System.Text.Json.Serialization.JsonConverter(typeof(")
              .Append(m.Name).Append('.').Append(m.Name).AppendLine("JsonConverter))]");
        }

        var interfaces = new List<string> { $"global::System.IEquatable<{m.Name}>" };
        if (m.ImplementsComparable)
        {
            interfaces.Add($"global::System.IComparable<{m.Name}>");
        }

        if (m.ImplementsParsable)
        {
            interfaces.Add($"global::System.IParsable<{m.Name}>");
        }

        if (m.ImplementsSpanFormattable)
        {
            interfaces.Add("global::System.ISpanFormattable");
        }

        sb.Append(m.Accessibility).Append(" readonly partial struct ").Append(m.Name)
          .Append(" : ").AppendLine(string.Join(", ", interfaces));
        sb.AppendLine("{");

        sb.Append("    public ").Append(m.InnerType).AppendLine(" Value { get; }");
        sb.AppendLine();

        sb.Append("    public ").Append(m.Name).Append('(').Append(m.InnerType).AppendLine(" value)");
        sb.AppendLine("    {");
        sb.AppendLine("        Value = value;");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.Append("    public static ").Append(m.Name).Append(" From(").Append(m.InnerType).Append(" value) => new ").Append(m.Name).AppendLine("(value);");
        sb.AppendLine();

        if (m.HasTryValidate)
        {
            sb.Append("    public static bool TryCreate(").Append(m.InnerType).Append(" value, out ").Append(m.Name).AppendLine(" result, out string error)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (TryValidate(value, out error))");
            sb.AppendLine("        {");
            sb.Append("            result = new ").Append(m.Name).AppendLine("(value);");
            sb.AppendLine("            return true;");
            sb.AppendLine("        }");
            sb.AppendLine("        result = default;");
            sb.AppendLine("        return false;");
            sb.AppendLine("    }");
            sb.AppendLine();

            if (hasFerrousResults)
            {
                sb.Append("    public static global::Ferrous.Results.Result<").Append(m.Name).Append(", string> TryCreate(").Append(m.InnerType).AppendLine(" value)");
                sb.AppendLine("    {");
                sb.Append("        return TryValidate(value, out string error) ? global::Ferrous.Results.Result<").Append(m.Name)
                  .Append(", string>.Ok(new ").Append(m.Name).Append("(value)) : global::Ferrous.Results.Result<").Append(m.Name)
                  .AppendLine(", string>.Err(error);");
                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        sb.Append("    public bool Equals(").Append(m.Name).Append(" other) => global::System.Collections.Generic.EqualityComparer<")
          .Append(m.InnerType).AppendLine(">.Default.Equals(Value, other.Value);");
        sb.AppendLine();

        sb.Append("    public override bool Equals(object? obj) => obj is ").Append(m.Name).AppendLine(" other && Equals(other);");
        sb.AppendLine();

        if (m.InnerIsValueType)
        {
            sb.Append("    public override int GetHashCode() => global::System.Collections.Generic.EqualityComparer<")
              .Append(m.InnerType).AppendLine(">.Default.GetHashCode(Value);");
        }
        else
        {
            sb.Append("    public override int GetHashCode() => Value is null ? 0 : global::System.Collections.Generic.EqualityComparer<")
              .Append(m.InnerType).AppendLine(">.Default.GetHashCode(Value);");
        }

        sb.AppendLine();

        sb.Append("    public static bool operator ==(").Append(m.Name).Append(" left, ").Append(m.Name).AppendLine(" right) => left.Equals(right);");
        sb.Append("    public static bool operator !=(").Append(m.Name).Append(" left, ").Append(m.Name).AppendLine(" right) => !left.Equals(right);");
        sb.AppendLine();

        if (m.InnerIsValueType)
        {
            sb.AppendLine("    public override string ToString() => Value.ToString() ?? string.Empty;");
        }
        else
        {
            sb.AppendLine("    public override string ToString() => Value?.ToString() ?? string.Empty;");
        }

        if (m.ImplementsComparable)
        {
            sb.AppendLine();
            sb.Append("    public int CompareTo(").Append(m.Name).Append(" other) => global::System.Collections.Generic.Comparer<")
              .Append(m.InnerType).AppendLine(">.Default.Compare(Value, other.Value);");
            sb.Append("    public static bool operator <(").Append(m.Name).Append(" left, ").Append(m.Name).AppendLine(" right) => left.CompareTo(right) < 0;");
            sb.Append("    public static bool operator <=(").Append(m.Name).Append(" left, ").Append(m.Name).AppendLine(" right) => left.CompareTo(right) <= 0;");
            sb.Append("    public static bool operator >(").Append(m.Name).Append(" left, ").Append(m.Name).AppendLine(" right) => left.CompareTo(right) > 0;");
            sb.Append("    public static bool operator >=(").Append(m.Name).Append(" left, ").Append(m.Name).AppendLine(" right) => left.CompareTo(right) >= 0;");
        }

        if (m.ImplementsParsable)
        {
            sb.AppendLine();
            sb.Append("    public static ").Append(m.Name).Append(" Parse(string s, global::System.IFormatProvider? provider) => new ")
              .Append(m.Name).Append("(ParseCore<").Append(m.InnerType).AppendLine(">(s, provider));");
            sb.AppendLine();
            sb.Append("    public static bool TryParse([global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? s, global::System.IFormatProvider? provider, out ")
              .Append(m.Name).AppendLine(" result)");
            sb.AppendLine("    {");
            sb.Append("        if (TryParseCore<").Append(m.InnerType).AppendLine(">(s, provider, out var inner))");
            sb.AppendLine("        {");
            sb.Append("            result = new ").Append(m.Name).AppendLine("(inner);");
            sb.AppendLine("            return true;");
            sb.AppendLine("        }");
            sb.AppendLine("        result = default;");
            sb.AppendLine("        return false;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static T ParseCore<T>(string s, global::System.IFormatProvider? provider) where T : global::System.IParsable<T> => T.Parse(s, provider);");
            sb.AppendLine("    private static bool TryParseCore<T>([global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? s, global::System.IFormatProvider? provider, [global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T result) where T : global::System.IParsable<T> => T.TryParse(s, provider, out result);");
        }

        if (m.ImplementsSpanFormattable)
        {
            sb.AppendLine();
            sb.AppendLine("    public string ToString(string? format, global::System.IFormatProvider? formatProvider) => FormatCore(Value, format, formatProvider);");
            sb.AppendLine();
            sb.AppendLine("    public bool TryFormat(global::System.Span<char> destination, out int charsWritten, global::System.ReadOnlySpan<char> format, global::System.IFormatProvider? provider) => TryFormatCore(Value, destination, out charsWritten, format, provider);");
            sb.AppendLine();
            sb.AppendLine("    private static string FormatCore<T>(T value, string? format, global::System.IFormatProvider? provider) where T : global::System.IFormattable => value.ToString(format, provider);");
            sb.AppendLine("    private static bool TryFormatCore<T>(T value, global::System.Span<char> destination, out int charsWritten, global::System.ReadOnlySpan<char> format, global::System.IFormatProvider? provider) where T : global::System.ISpanFormattable => value.TryFormat(destination, out charsWritten, format, provider);");
        }

        if (emitJson)
        {
            sb.AppendLine();
            sb.Append("    public sealed class ").Append(m.Name).Append("JsonConverter : global::System.Text.Json.Serialization.JsonConverter<").Append(m.Name).AppendLine(">");
            sb.AppendLine("    {");
            sb.Append("        public override ").Append(m.Name).AppendLine(" Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)");
            sb.AppendLine("        {");
            sb.Append("            var info = (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(m.InnerType).Append(">)options.GetTypeInfo(typeof(").Append(m.InnerType).AppendLine("));");
            sb.Append("            var inner = global::System.Text.Json.JsonSerializer.Deserialize(ref reader, info);");
            sb.AppendLine();
            if (!m.InnerIsValueType)
            {
                sb.AppendLine("            if (inner is null) throw new global::System.Text.Json.JsonException(\"Unexpected null value for newtype.\");");
            }

            sb.Append("            return new ").Append(m.Name).AppendLine("(inner);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.Append("        public override void Write(global::System.Text.Json.Utf8JsonWriter writer, ").Append(m.Name).AppendLine(" value, global::System.Text.Json.JsonSerializerOptions options)");
            sb.AppendLine("        {");
            sb.Append("            var info = (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(m.InnerType).Append(">)options.GetTypeInfo(typeof(").Append(m.InnerType).AppendLine("));");
            sb.AppendLine("            global::System.Text.Json.JsonSerializer.Serialize(writer, value.Value, info);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static bool ImplementsGenericInterface(ITypeSymbol type, string interfaceMetadataName, ITypeSymbol typeArg)
    {
        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            string full = iface.OriginalDefinition.ContainingNamespace is { IsGlobalNamespace: false }
                ? iface.OriginalDefinition.ContainingNamespace.ToDisplayString() + "." + iface.OriginalDefinition.MetadataName
                : iface.OriginalDefinition.MetadataName;
            if (full == interfaceMetadataName && iface.TypeArguments.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(iface.TypeArguments[0], typeArg))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ImplementsInterface(ITypeSymbol type, string interfaceFullName)
    {
        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            if (iface.ToDisplayString() == interfaceFullName)
            {
                return true;
            }
        }

        return false;
    }

    private readonly struct NewtypeParseResult
    {
        public NewtypeParseResult(NewtypeModel? model, Diagnostic? diagnostic)
        {
            Model = model;
            Diagnostic = diagnostic;
        }

        public NewtypeModel? Model { get; }

        public Diagnostic? Diagnostic { get; }
    }

    private sealed class NewtypeModel
    {
        public NewtypeModel(
            string hintName,
            string? ns,
            string accessibility,
            string name,
            string innerType,
            bool innerIsValueType,
            bool generateJsonConverter,
            bool allowDefault,
            bool implementsComparable,
            bool implementsParsable,
            bool implementsSpanFormattable,
            bool hasTryValidate)
        {
            HintName = hintName;
            Namespace = ns;
            Accessibility = accessibility;
            Name = name;
            InnerType = innerType;
            InnerIsValueType = innerIsValueType;
            GenerateJsonConverter = generateJsonConverter;
            AllowDefault = allowDefault;
            ImplementsComparable = implementsComparable;
            ImplementsParsable = implementsParsable;
            ImplementsSpanFormattable = implementsSpanFormattable;
            HasTryValidate = hasTryValidate;
        }

        public string HintName { get; }

        public string? Namespace { get; }

        public string Accessibility { get; }

        public string Name { get; }

        public string InnerType { get; }

        public bool InnerIsValueType { get; }

        public bool GenerateJsonConverter { get; }

        public bool AllowDefault { get; }

        public bool ImplementsComparable { get; }

        public bool ImplementsParsable { get; }

        public bool ImplementsSpanFormattable { get; }

        public bool HasTryValidate { get; }
    }
}
