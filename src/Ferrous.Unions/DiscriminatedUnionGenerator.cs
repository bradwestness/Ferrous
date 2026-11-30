using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Unions;

/// <summary>
/// Incremental Roslyn source generator that turns a <c>[DiscriminatedUnion]</c> partial struct
/// with <c>static partial</c> variant factory declarations into a zero-boxing tagged union
/// with structural equality, <c>TryGet*</c> accessors, exhaustive <c>Match</c>, and automatic
/// <c>System.Runtime.CompilerServices.UnionAttribute</c> light-up when available.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class DiscriminatedUnionGenerator : IIncrementalGenerator
{
    /// <summary>
    /// Diagnostic ID reported when <c>[DiscriminatedUnion]</c> is misapplied.
    /// </summary>
    public const string InvalidUnionDiagnosticId = "FE0100";

    private const string AttributeMetadataName = "Ferrous.DiscriminatedUnionAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Discriminated-Unions";

    private static readonly DiagnosticDescriptor InvalidUnionRule = new(
        id: InvalidUnionDiagnosticId,
        title: "Invalid discriminated union declaration",
        messageFormat: "cannot generate discriminated union '{0}': {1}; help: {2}",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Types annotated with [DiscriminatedUnion] must be partial structs declaring at least one static partial variant factory method returning the union type.",
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<(bool HasNativeUnion, bool HasSystemTextJson)> capabilities = context.CompilationProvider
            .Select(static (compilation, _) => (
                compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.UnionAttribute") is not null,
                compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonConverter`1") is not null));

        IncrementalValuesProvider<UnionParseResult> unions = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeMetadataName,
                predicate: static (node, _) => node is StructDeclarationSyntax or RecordDeclarationSyntax,
                transform: static (ctx, _) => ParseUnion(ctx));

        IncrementalValuesProvider<(UnionParseResult Union, (bool HasNativeUnion, bool HasSystemTextJson) Caps)> combined =
            unions.Combine(capabilities);

        context.RegisterSourceOutput(combined, static (spc, item) =>
        {
            if (item.Union.Diagnostic is not null)
            {
                spc.ReportDiagnostic(item.Union.Diagnostic);
                return;
            }

            if (item.Union.Model is null)
            {
                return;
            }

            string source = EmitUnion(item.Union.Model, item.Caps.HasNativeUnion, item.Caps.HasSystemTextJson);
            spc.AddSource($"{item.Union.Model.HintName}.g.cs", source);
        });
    }

    private static UnionParseResult ParseUnion(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol typeSymbol)
        {
            return default;
        }

        Location location = context.TargetNode.GetLocation();

        bool isRecordClass = !typeSymbol.IsValueType && typeSymbol.IsRecord;
        if (!typeSymbol.IsValueType && (!isRecordClass || !typeSymbol.IsAbstract))
        {
            return new UnionParseResult(
                null,
                Diagnostic.Create(
                    InvalidUnionRule,
                    location,
                    typeSymbol.Name,
                    "type must be a 'partial struct' or an 'abstract partial record'",
                    $"change '{typeSymbol.Name}' to a 'readonly partial struct' or 'abstract partial record'"));
        }

        if (context.TargetNode is TypeDeclarationSyntax typeDecl &&
            !typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return new UnionParseResult(
                null,
                Diagnostic.Create(
                    InvalidUnionRule,
                    location,
                    typeSymbol.Name,
                    "type is missing the 'partial' modifier",
                    $"add the 'partial' keyword to '{typeSymbol.Name}'"));
        }

        bool emitNativeProtocol = true;
        bool generateJsonConverter = false;
        foreach (AttributeData attr in context.Attributes)
        {
            foreach (KeyValuePair<string, TypedConstant> namedArg in attr.NamedArguments)
            {
                if (namedArg.Key == "EmitNativeUnionProtocol" && namedArg.Value.Value is bool flag)
                {
                    emitNativeProtocol = flag;
                }
                else if (namedArg.Key == "GenerateJsonConverter" && namedArg.Value.Value is bool jsonFlag)
                {
                    generateJsonConverter = jsonFlag;
                }
            }
        }

        var variants = ImmutableArray.CreateBuilder<VariantModel>();
        foreach (ISymbol member in typeSymbol.GetMembers())
        {
            if (member is not IMethodSymbol method)
            {
                continue;
            }

            if (!method.IsStatic || !method.IsPartialDefinition)
            {
                continue;
            }

            if (!SymbolEqualityComparer.Default.Equals(method.ReturnType, typeSymbol))
            {
                continue;
            }

            var parameters = ImmutableArray.CreateBuilder<ParameterModel>(method.Parameters.Length);
            foreach (IParameterSymbol param in method.Parameters)
            {
                parameters.Add(new ParameterModel(
                    param.Name,
                    param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    param.Type.IsReferenceType || param.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T));
            }

            string accessibility = SyntaxFacts.GetText(method.DeclaredAccessibility switch
            {
                Accessibility.Public => SyntaxKind.PublicKeyword,
                Accessibility.Internal => SyntaxKind.InternalKeyword,
                Accessibility.Private => SyntaxKind.PrivateKeyword,
                _ => SyntaxKind.PublicKeyword,
            });

            string? errorMessage = null;
            foreach (AttributeData mAttr in method.GetAttributes())
            {
                if (mAttr.AttributeClass?.ToDisplayString() == "Ferrous.ErrorMessageAttribute"
                    && mAttr.ConstructorArguments.Length == 1
                    && mAttr.ConstructorArguments[0].Value is string tmpl)
                {
                    errorMessage = tmpl;
                }
            }

            bool isSingleNonInterfaceNonObject = method.Parameters.Length == 1
                && method.Parameters[0].Type.TypeKind != TypeKind.Interface
                && method.Parameters[0].Type.SpecialType != SpecialType.System_Object
                && !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, typeSymbol);

            variants.Add(new VariantModel(method.Name, accessibility, parameters.ToImmutable(), errorMessage, isSingleNonInterfaceNonObject));
        }

        if (variants.Count == 0)
        {
            return new UnionParseResult(
                null,
                Diagnostic.Create(
                    InvalidUnionRule,
                    location,
                    typeSymbol.Name,
                    "no 'static partial' variant factory methods found",
                    $"declare at least one method like 'public static partial {typeSymbol.Name} Variant(...);'"));
        }

        string? ns = typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? null
            : typeSymbol.ContainingNamespace.ToDisplayString();

        string typeAccessibility = typeSymbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Private => "private",
            _ => "internal",
        };

        string typeParams = typeSymbol.TypeParameters.Length > 0
            ? "<" + string.Join(", ", typeSymbol.TypeParameters.Select(static tp => tp.Name)) + ">"
            : string.Empty;

        string hintName = (ns is null ? typeSymbol.Name : $"{ns}.{typeSymbol.Name}")
            .Replace('<', '_')
            .Replace('>', '_')
            .Replace('.', '_');

        var model = new UnionModel(
            Namespace: ns,
            Accessibility: typeAccessibility,
            IsReadOnly: typeSymbol.IsReadOnly,
            IsRecordClass: isRecordClass,
            Name: typeSymbol.Name,
            TypeParameters: typeParams,
            HintName: hintName,
            EmitNativeProtocol: emitNativeProtocol,
            GenerateJsonConverter: generateJsonConverter,
            Variants: variants.ToImmutable());

        return new UnionParseResult(model, null);
    }

    private static string EmitUnion(UnionModel model, bool hasNativeUnionAttr, bool hasSystemTextJson)
    {
        if (model.IsRecordClass)
        {
            return EmitRecordUnion(model, hasSystemTextJson);
        }

        var sb = new StringBuilder(2048);
        string fullTypeName = model.Name + model.TypeParameters;
        string readonlyMod = model.IsReadOnly ? "readonly " : string.Empty;
        bool emitJson = model.GenerateJsonConverter && hasSystemTextJson && string.IsNullOrEmpty(model.TypeParameters);

        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS8618");
        sb.AppendLine();

        if (model.Namespace is not null)
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        if (hasNativeUnionAttr && model.EmitNativeProtocol)
        {
            sb.AppendLine("[global::System.Runtime.CompilerServices.Union]");
        }

        if (emitJson)
        {
            sb.Append("[global::System.Text.Json.Serialization.JsonConverter(typeof(")
              .Append(model.Name).Append('.').Append(model.Name).AppendLine("JsonConverter))]");
        }

        sb.Append(model.Accessibility).Append(' ').Append(readonlyMod).Append("partial struct ")
            .Append(fullTypeName).Append(" : global::System.IEquatable<").Append(fullTypeName).AppendLine(">");
        sb.AppendLine("{");

        // Kind enum
        sb.AppendLine("    /// <summary>Identifies the active variant of this discriminated union.</summary>");
        sb.AppendLine("    public enum Kind : byte");
        sb.AppendLine("    {");
        sb.AppendLine("        /// <summary>The union was default-initialized and holds no valid variant.</summary>");
        sb.AppendLine("        Uninitialized = 0,");
        for (int i = 0; i < model.Variants.Length; i++)
        {
            sb.Append("        /// <summary>The ").Append(model.Variants[i].Name).AppendLine(" variant.</summary>");
            sb.Append("        ").Append(model.Variants[i].Name).Append(" = ").Append(i + 1).AppendLine(",");
        }

        sb.AppendLine("    }");
        sb.AppendLine();

        // Fields
        sb.AppendLine("    private readonly Kind _tag;");
        foreach (VariantModel variant in model.Variants)
        {
            foreach (ParameterModel param in variant.Parameters)
            {
                string fieldType = param.IsNullable ? param.TypeName + "?" : param.TypeName;
                sb.Append("    private readonly ").Append(fieldType).Append(' ').Append(FieldName(variant, param)).AppendLine(";");
            }
        }

        sb.AppendLine();

        // Private tag-only constructor for unit variants
        sb.Append("    private ").Append(model.Name).AppendLine("(Kind tag)");
        sb.AppendLine("    {");
        sb.AppendLine("        _tag = tag;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Private constructor per payload variant (distinct marker struct prevents CS0111 on duplicate payload types)
        for (int i = 0; i < model.Variants.Length; i++)
        {
            VariantModel variant = model.Variants[i];
            if (variant.Parameters.Length == 0)
            {
                continue;
            }

            sb.Append("    private readonly struct _V").Append(i).AppendLine(" { }");
            sb.Append("    private ").Append(model.Name).Append("(Kind tag, ");
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(variant.Parameters[p].TypeName).Append(' ').Append(variant.Parameters[p].Name);
            }

            sb.Append(", _V").Append(i).AppendLine(" _)");
            sb.AppendLine("    {");
            sb.AppendLine("        _tag = tag;");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append("        ").Append(FieldName(variant, param)).Append(" = ").Append(param.Name).AppendLine(";");
            }

            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // Native C# 15 [Union] protocol light-up (case structs, creation constructors, Value, HasValue, TryGetValue)
        if (hasNativeUnionAttr && model.EmitNativeProtocol)
        {
            for (int i = 0; i < model.Variants.Length; i++)
            {
                VariantModel variant = model.Variants[i];
                sb.Append("    /// <summary>Native union case payload for <see cref=\"Kind.").Append(variant.Name).AppendLine("\"/>.</summary>");
                sb.Append("    public readonly record struct ").Append(variant.Name).Append("Case(");
                for (int p = 0; p < variant.Parameters.Length; p++)
                {
                    if (p > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(variant.Parameters[p].TypeName).Append(' ').Append(variant.Parameters[p].Name);
                }

                sb.AppendLine(");");
                sb.AppendLine();

                sb.Append("    /// <summary>Creates a <see cref=\"").Append(model.Name).Append("\"/> from a <see cref=\"")
                    .Append(variant.Name).AppendLine("Case\"/>.</summary>");
                sb.Append("    public ").Append(model.Name).Append('(').Append(variant.Name).AppendLine("Case value)");
                sb.AppendLine("    {");
                sb.Append("        _tag = Kind.").Append(variant.Name).AppendLine(";");
                foreach (ParameterModel param in variant.Parameters)
                {
                    sb.Append("        ").Append(FieldName(variant, param)).Append(" = value.").Append(param.Name).AppendLine(";");
                }

                sb.AppendLine("    }");
                sb.AppendLine();

                sb.Append("    /// <summary>Attempts to extract the <see cref=\"").Append(variant.Name).AppendLine("Case\"/> payload.</summary>");
                sb.Append("    public bool TryGetValue(out ").Append(variant.Name).AppendLine("Case value)");
                sb.AppendLine("    {");
                sb.Append("        if (_tag == Kind.").Append(variant.Name).AppendLine(")");
                sb.AppendLine("        {");
                sb.Append("            value = new ").Append(variant.Name).Append("Case(");
                for (int p = 0; p < variant.Parameters.Length; p++)
                {
                    if (p > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(FieldName(variant, variant.Parameters[p])).Append('!');
                }

                sb.AppendLine(");");
                sb.AppendLine("            return true;");
                sb.AppendLine("        }");
                sb.AppendLine();
                sb.AppendLine("        value = default;");
                sb.AppendLine("        return false;");
                sb.AppendLine("    }");
                sb.AppendLine();
            }

            sb.AppendLine("    /// <summary>Gets a value indicating whether this union holds an initialized variant.</summary>");
            sb.AppendLine("    public bool HasValue => _tag != Kind.Uninitialized;");
            sb.AppendLine();

            sb.AppendLine("    /// <summary>Gets the active union case value (for C# 15 union protocol interop).</summary>");
            sb.AppendLine("    public object? Value => _tag switch");
            sb.AppendLine("    {");
            foreach (VariantModel variant in model.Variants)
            {
                sb.Append("        Kind.").Append(variant.Name).Append(" => new ").Append(variant.Name).Append("Case(");
                for (int p = 0; p < variant.Parameters.Length; p++)
                {
                    if (p > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(FieldName(variant, variant.Parameters[p])).Append('!');
                }

                sb.AppendLine("),");
            }

            sb.AppendLine("        _ => null,");
            sb.AppendLine("    };");
            sb.AppendLine();
        }

        // Tag & Is* properties
        sb.AppendLine("    /// <summary>Gets the active variant tag.</summary>");
        sb.AppendLine("    public Kind Tag => _tag;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Gets a value indicating whether this union was default-initialized.</summary>");
        sb.AppendLine("    public bool IsUninitialized => _tag == Kind.Uninitialized;");
        sb.AppendLine();

        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("    /// <summary>Gets a value indicating whether this union holds the <see cref=\"Kind.")
                .Append(variant.Name).AppendLine("\"/> variant.</summary>");
            sb.Append("    public bool Is").Append(variant.Name).Append(" => _tag == Kind.").Append(variant.Name).AppendLine(";");
            sb.AppendLine();
        }

        // Factory method implementations
        for (int i = 0; i < model.Variants.Length; i++)
        {
            VariantModel variant = model.Variants[i];
            sb.Append("    ").Append(variant.Accessibility).Append(" static partial ").Append(fullTypeName)
                .Append(' ').Append(variant.Name).Append('(');

            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(variant.Parameters[p].TypeName).Append(' ').Append(variant.Parameters[p].Name);
            }

            sb.Append(") => new(Kind.").Append(variant.Name);
            if (variant.Parameters.Length > 0)
            {
                foreach (ParameterModel param in variant.Parameters)
                {
                    sb.Append(", ").Append(param.Name);
                }

                sb.Append(", default(_V").Append(i).Append(')');
            }

            sb.AppendLine(");");
            sb.AppendLine();
        }

        // TryGet* methods for payload variants
        foreach (VariantModel variant in model.Variants)
        {
            if (variant.Parameters.Length == 0)
            {
                continue;
            }

            sb.Append("    /// <summary>Attempts to extract the payload for the <see cref=\"Kind.")
                .Append(variant.Name).AppendLine("\"/> variant.</summary>");
            sb.Append("    public bool TryGet").Append(variant.Name).Append('(');
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                ParameterModel param = variant.Parameters[p];
                sb.Append("[global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out ")
                    .Append(param.TypeName).Append(' ').Append(param.Name);
            }

            sb.AppendLine(")");
            sb.AppendLine("    {");
            sb.Append("        if (_tag == Kind.").Append(variant.Name).AppendLine(")");
            sb.AppendLine("        {");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append("            ").Append(param.Name).Append(" = ").Append(FieldName(variant, param)).AppendLine("!;");
            }

            sb.AppendLine("            return true;");
            sb.AppendLine("        }");
            sb.AppendLine();
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append("        ").Append(param.Name).AppendLine(" = default!;");
            }

            sb.AppendLine("        return false;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // Exhaustive Match<TResult>
        sb.AppendLine("    /// <summary>Exhaustively matches all variants of this union and returns a result.</summary>");
        sb.Append("    public TResult Match<TResult>(");
        for (int i = 0; i < model.Variants.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            VariantModel variant = model.Variants[i];
            sb.Append("global::System.Func<");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append(param.TypeName).Append(", ");
            }

            sb.Append("TResult> on").Append(variant.Name);
        }

        sb.AppendLine(")");
        sb.AppendLine("    {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("        if (on").Append(variant.Name).Append(" is null) { throw new global::System.ArgumentNullException(nameof(on")
                .Append(variant.Name).AppendLine(")); }");
        }

        sb.AppendLine();
        sb.AppendLine("        return _tag switch");
        sb.AppendLine("        {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("            Kind.").Append(variant.Name).Append(" => on").Append(variant.Name).Append('(');
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(FieldName(variant, variant.Parameters[p])).Append('!');
            }

            sb.AppendLine("),");
        }

        sb.AppendLine("            _ => throw CreateUninitializedException(),");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Exhaustive void Match
        sb.AppendLine("    /// <summary>Exhaustively matches all variants of this union for side effects.</summary>");
        sb.Append("    public void Match(");
        for (int i = 0; i < model.Variants.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            VariantModel variant = model.Variants[i];
            if (variant.Parameters.Length == 0)
            {
                sb.Append("global::System.Action on").Append(variant.Name);
            }
            else
            {
                sb.Append("global::System.Action<");
                for (int p = 0; p < variant.Parameters.Length; p++)
                {
                    if (p > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(variant.Parameters[p].TypeName);
                }

                sb.Append("> on").Append(variant.Name);
            }
        }

        sb.AppendLine(")");
        sb.AppendLine("    {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("        if (on").Append(variant.Name).Append(" is null) { throw new global::System.ArgumentNullException(nameof(on")
                .Append(variant.Name).AppendLine(")); }");
        }

        sb.AppendLine();
        sb.AppendLine("        switch (_tag)");
        sb.AppendLine("        {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("            case Kind.").Append(variant.Name).AppendLine(":");
            sb.Append("                on").Append(variant.Name).Append('(');
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(FieldName(variant, variant.Parameters[p])).Append('!');
            }

            sb.AppendLine(");");
            sb.AppendLine("                break;");
        }

        sb.AppendLine("            default:");
        sb.AppendLine("                throw CreateUninitializedException();");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Equals(T)
        sb.AppendLine("    /// <inheritdoc />");
        sb.Append("    public bool Equals(").Append(fullTypeName).AppendLine(" other)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (_tag != other._tag)");
        sb.AppendLine("        {");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        return _tag switch");
        sb.AppendLine("        {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("            Kind.").Append(variant.Name).Append(" => ");
            if (variant.Parameters.Length == 0)
            {
                sb.AppendLine("true,");
            }
            else
            {
                for (int p = 0; p < variant.Parameters.Length; p++)
                {
                    if (p > 0)
                    {
                        sb.Append(" && ");
                    }

                    ParameterModel param = variant.Parameters[p];
                    string field = FieldName(variant, param);
                    sb.Append("global::System.Collections.Generic.EqualityComparer<").Append(param.TypeName)
                        .Append(">.Default.Equals(").Append(field).Append(", other.").Append(field).Append(')');
                }

                sb.AppendLine(",");
            }
        }

        sb.AppendLine("            _ => true,");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Equals(object?)
        sb.AppendLine("    /// <inheritdoc />");
        sb.Append("    public override bool Equals(object? obj) => obj is ").Append(fullTypeName).AppendLine(" other && Equals(other);");
        sb.AppendLine();

        // GetHashCode
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public override int GetHashCode()");
        sb.AppendLine("    {");
        sb.AppendLine("        var hash = new global::System.HashCode();");
        sb.AppendLine("        hash.Add(_tag);");
        sb.AppendLine("        switch (_tag)");
        sb.AppendLine("        {");
        foreach (VariantModel variant in model.Variants)
        {
            if (variant.Parameters.Length == 0)
            {
                continue;
            }

            sb.Append("            case Kind.").Append(variant.Name).AppendLine(":");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append("                hash.Add(").Append(FieldName(variant, param)).AppendLine(");");
            }

            sb.AppendLine("                break;");
        }

        sb.AppendLine("        }");
        sb.AppendLine("        return hash.ToHashCode();");
        sb.AppendLine("    }");
        sb.AppendLine();

        // ToString
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public override string ToString() => _tag switch");
        sb.AppendLine("    {");
        foreach (VariantModel variant in model.Variants)
        {
            if (variant.Parameters.Length == 0)
            {
                sb.Append("        Kind.").Append(variant.Name).Append(" => \"").Append(variant.Name).AppendLine("\",");
            }
            else
            {
                sb.Append("        Kind.").Append(variant.Name).Append(" => $\"").Append(variant.Name).Append('(');
                for (int p = 0; p < variant.Parameters.Length; p++)
                {
                    if (p > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append('{').Append(FieldName(variant, variant.Parameters[p])).Append('}');
                }

                sb.AppendLine(")\",");
            }
        }

        sb.AppendLine("        _ => \"Uninitialized\",");
        sb.AppendLine("    };");
        sb.AppendLine();

        // Operators
        sb.Append("    /// <summary>Determines whether two <see cref=\"").Append(model.Name).AppendLine("\"/> values are equal.</summary>");
        sb.Append("    public static bool operator ==(").Append(fullTypeName).Append(" left, ").Append(fullTypeName).AppendLine(" right) => left.Equals(right);");
        sb.AppendLine();
        sb.Append("    /// <summary>Determines whether two <see cref=\"").Append(model.Name).AppendLine("\"/> values are not equal.</summary>");
        sb.Append("    public static bool operator !=(").Append(fullTypeName).Append(" left, ").Append(fullTypeName).AppendLine(" right) => !left.Equals(right);");
        sb.AppendLine();

        // Implicit From conversions for unique single-parameter payload variants (thiserror #[from]-style)
        if (string.IsNullOrEmpty(model.TypeParameters))
        {
            var singlePayloadCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (VariantModel v in model.Variants)
            {
                if (v.CanEmitImplicitFrom && v.Parameters.Length == 1)
                {
                    string pt = v.Parameters[0].TypeName;
                    singlePayloadCounts[pt] = singlePayloadCounts.TryGetValue(pt, out int c) ? c + 1 : 1;
                }
            }

            foreach (VariantModel v in model.Variants)
            {
                if (v.CanEmitImplicitFrom && v.Parameters.Length == 1
                    && singlePayloadCounts.TryGetValue(v.Parameters[0].TypeName, out int count) && count == 1)
                {
                    sb.Append("    /// <summary>Implicitly converts a <see cref=\"").Append(v.Parameters[0].TypeName)
                      .Append("\"/> into <see cref=\"").Append(model.Name).Append('.').Append(v.Name).AppendLine("\"/>.</summary>");
                    sb.Append("    public static implicit operator ").Append(fullTypeName).Append('(')
                      .Append(v.Parameters[0].TypeName).Append(" value) => ").Append(v.Name).AppendLine("(value);");
                    sb.AppendLine();
                }
            }
        }

        // thiserror-style FormatError() when any variant declares [ErrorMessage(...)]
        if (model.Variants.Any(static v => v.ErrorMessage is not null))
        {
            sb.AppendLine("    /// <summary>Formats this union using the variant's <c>[ErrorMessage]</c> template.</summary>");
            sb.AppendLine("    public string FormatError() => _tag switch");
            sb.AppendLine("    {");
            foreach (VariantModel v in model.Variants)
            {
                if (v.ErrorMessage is not null)
                {
                    string expr = BuildErrorFormatExpression(v, isRecord: false);
                    sb.Append("        Kind.").Append(v.Name).Append(" => ").Append(expr).AppendLine(",");
                }
                else
                {
                    sb.Append("        Kind.").Append(v.Name).Append(" => \"").Append(v.Name).AppendLine("\",");
                }
            }

            sb.AppendLine("        _ => throw CreateUninitializedException(),");
            sb.AppendLine("    };");
            sb.AppendLine();
        }

        sb.AppendLine("    private static global::System.InvalidOperationException CreateUninitializedException() =>");
        sb.Append("        new(\"Cannot operate on a default-initialized ").Append(model.Name).AppendLine(".\");");

        if (emitJson)
        {
            EmitUnionJsonConverter(sb, model, isRecord: false);
        }

        sb.AppendLine("}");

        return sb.ToString();
    }

    private static string EmitRecordUnion(UnionModel model, bool hasSystemTextJson)
    {
        var sb = new StringBuilder(1024);
        string fullTypeName = model.Name + model.TypeParameters;
        bool emitJson = model.GenerateJsonConverter && hasSystemTextJson && string.IsNullOrEmpty(model.TypeParameters);

        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS8618");
        sb.AppendLine();

        if (model.Namespace is not null)
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        if (emitJson)
        {
            sb.Append("[global::System.Text.Json.Serialization.JsonConverter(typeof(")
              .Append(model.Name).Append('.').Append(model.Name).AppendLine("JsonConverter))]");
        }

        sb.Append(model.Accessibility).Append(" abstract partial record ").AppendLine(fullTypeName);
        sb.AppendLine("{");
        sb.Append("    private ").Append(model.Name).AppendLine("() { }");
        sb.AppendLine();

        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("    /// <summary>Record variant case for <c>").Append(variant.Name).AppendLine("</c>.</summary>");
            sb.Append("    public sealed record ").Append(variant.Name).Append("Case(");
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(variant.Parameters[p].TypeName).Append(' ').Append(variant.Parameters[p].Name);
            }

            sb.Append(") : ").Append(fullTypeName).AppendLine(";");
            sb.AppendLine();

            sb.Append("    ").Append(variant.Accessibility).Append(" static partial ").Append(fullTypeName)
                .Append(' ').Append(variant.Name).Append('(');
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(variant.Parameters[p].TypeName).Append(' ').Append(variant.Parameters[p].Name);
            }

            sb.Append(") => new ").Append(variant.Name).Append("Case(");
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(variant.Parameters[p].Name);
            }

            sb.AppendLine(");");
            sb.AppendLine();
        }

        // Exhaustive Match<TResult>
        sb.AppendLine("    /// <summary>Exhaustively matches all variants of this union and returns a result.</summary>");
        sb.Append("    public TResult Match<TResult>(");
        for (int i = 0; i < model.Variants.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            VariantModel variant = model.Variants[i];
            sb.Append("global::System.Func<");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append(param.TypeName).Append(", ");
            }

            sb.Append("TResult> on").Append(variant.Name);
        }

        sb.AppendLine(")");
        sb.AppendLine("    {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("        if (on").Append(variant.Name).Append(" is null) { throw new global::System.ArgumentNullException(nameof(on")
                .Append(variant.Name).AppendLine(")); }");
        }

        sb.AppendLine();
        sb.AppendLine("        return this switch");
        sb.AppendLine("        {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("            ").Append(variant.Name).Append("Case c => on").Append(variant.Name).Append('(');
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append("c.").Append(variant.Parameters[p].Name);
            }

            sb.AppendLine("),");
        }

        sb.AppendLine("            _ => throw new global::System.InvalidOperationException(\"Unknown union variant.\"),");
        sb.AppendLine("        };");
        sb.AppendLine("    }");

        if (emitJson)
        {
            EmitUnionJsonConverter(sb, model, isRecord: true);
        }

        sb.AppendLine("}");

        return sb.ToString();
    }

    private static void EmitUnionJsonConverter(StringBuilder sb, UnionModel model, bool isRecord)
    {
        sb.AppendLine();
        sb.Append("    /// <summary>NativeAOT-safe discriminator-tagged JSON converter for <see cref=\"").Append(model.Name).AppendLine("\"/>.</summary>");
        sb.Append("    public sealed class ").Append(model.Name).Append("JsonConverter : global::System.Text.Json.Serialization.JsonConverter<").Append(model.Name).AppendLine(">");
        sb.AppendLine("    {");
        sb.Append("        public override ").Append(model.Name).AppendLine(" Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("        {");
        sb.AppendLine("            using var doc = global::System.Text.Json.JsonDocument.ParseValue(ref reader);");
        sb.AppendLine("            var root = doc.RootElement;");
        sb.AppendLine("            if (!root.TryGetProperty(\"$type\", out var typeProp) || typeProp.ValueKind != global::System.Text.Json.JsonValueKind.String)");
        sb.AppendLine("            {");
        sb.AppendLine("                throw new global::System.Text.Json.JsonException(\"Missing '$type' discriminator property.\");");
        sb.AppendLine("            }");
        sb.AppendLine("            switch (typeProp.GetString())");
        sb.AppendLine("            {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("                case \"").Append(variant.Name).AppendLine("\":");
            sb.AppendLine("                {");
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                ParameterModel param = variant.Parameters[p];
                sb.Append("                    var p").Append(p).Append("Info = (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(param.TypeName).Append(">)options.GetTypeInfo(typeof(").Append(param.TypeName).AppendLine("));");
                sb.Append("                    var p").Append(p).Append(" = root.TryGetProperty(\"").Append(param.Name).Append("\", out var el").Append(p).Append(") ? global::System.Text.Json.JsonSerializer.Deserialize(el").Append(p).Append(".GetRawText(), p").Append(p).AppendLine("Info)! : default!;");
            }

            sb.Append("                    return ").Append(model.Name).Append('.').Append(variant.Name).Append('(');
            for (int p = 0; p < variant.Parameters.Length; p++)
            {
                if (p > 0)
                {
                    sb.Append(", ");
                }

                sb.Append('p').Append(p);
            }

            sb.AppendLine(");");
            sb.AppendLine("                }");
        }

        sb.AppendLine("                default:");
        sb.AppendLine("                    throw new global::System.Text.Json.JsonException($\"Unknown union variant '{typeProp.GetString()}'.\");");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.Append("        public override void Write(global::System.Text.Json.Utf8JsonWriter writer, ").Append(model.Name).AppendLine(" value, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("        {");
        sb.AppendLine("            writer.WriteStartObject();");
        if (isRecord)
        {
            sb.AppendLine("            switch (value)");
            sb.AppendLine("            {");
            foreach (VariantModel variant in model.Variants)
            {
                sb.Append("                case ").Append(variant.Name).AppendLine("Case c:");
                sb.Append("                    writer.WriteString(\"$type\", \"").Append(variant.Name).AppendLine("\");");
                foreach (ParameterModel param in variant.Parameters)
                {
                    sb.Append("                    writer.WritePropertyName(\"").Append(param.Name).AppendLine("\");");
                    sb.Append("                    global::System.Text.Json.JsonSerializer.Serialize(writer, c.").Append(param.Name)
                      .Append(", (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(param.TypeName)
                      .Append(">)options.GetTypeInfo(typeof(").Append(param.TypeName).AppendLine(")));");
                }

                sb.AppendLine("                    break;");
            }

            sb.AppendLine("                default:");
            sb.AppendLine("                    throw new global::System.Text.Json.JsonException(\"Unknown union variant.\");");
            sb.AppendLine("            }");
        }
        else
        {
            sb.AppendLine("            switch (value._tag)");
            sb.AppendLine("            {");
            foreach (VariantModel variant in model.Variants)
            {
                sb.Append("                case Kind.").Append(variant.Name).AppendLine(":");
                sb.Append("                    writer.WriteString(\"$type\", \"").Append(variant.Name).AppendLine("\");");
                foreach (ParameterModel param in variant.Parameters)
                {
                    sb.Append("                    writer.WritePropertyName(\"").Append(param.Name).AppendLine("\");");
                    sb.Append("                    global::System.Text.Json.JsonSerializer.Serialize(writer, value.").Append(FieldName(variant, param))
                      .Append("!, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(param.TypeName)
                      .Append(">)options.GetTypeInfo(typeof(").Append(param.TypeName).AppendLine(")));");
                }

                sb.AppendLine("                    break;");
            }

            sb.AppendLine("                default:");
            sb.AppendLine("                    throw CreateUninitializedException();");
            sb.AppendLine("            }");
        }

        sb.AppendLine("            writer.WriteEndObject();");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
    }

    private static string BuildErrorFormatExpression(VariantModel variant, bool isRecord)
    {
        string template = variant.ErrorMessage ?? variant.Name;
        string escaped = template.Replace("\\", "\\\\").Replace("\"", "\\\"");
        foreach (ParameterModel param in variant.Parameters)
        {
            string accessor = isRecord ? $"c.{param.Name}" : $"{FieldName(variant, param)}";
            escaped = escaped.Replace("{" + param.Name + "}", "{" + accessor + "}");
        }

        return "$\"" + escaped + "\"";
    }

    private static string FieldName(VariantModel variant, ParameterModel param) => $"_{variant.Name}_{param.Name}";

    private readonly struct UnionParseResult
    {
        public UnionParseResult(UnionModel? model, Diagnostic? diagnostic)
        {
            Model = model;
            Diagnostic = diagnostic;
        }

        public UnionModel? Model { get; }

        public Diagnostic? Diagnostic { get; }
    }

    private sealed class UnionModel
    {
        public UnionModel(
            string? Namespace,
            string Accessibility,
            bool IsReadOnly,
            bool IsRecordClass,
            string Name,
            string TypeParameters,
            string HintName,
            bool EmitNativeProtocol,
            bool GenerateJsonConverter,
            ImmutableArray<VariantModel> Variants)
        {
            this.Namespace = Namespace;
            this.Accessibility = Accessibility;
            this.IsReadOnly = IsReadOnly;
            this.IsRecordClass = IsRecordClass;
            this.Name = Name;
            this.TypeParameters = TypeParameters;
            this.HintName = HintName;
            this.EmitNativeProtocol = EmitNativeProtocol;
            this.GenerateJsonConverter = GenerateJsonConverter;
            this.Variants = Variants;
        }

        public string? Namespace { get; }

        public string Accessibility { get; }

        public bool IsReadOnly { get; }

        public bool IsRecordClass { get; }

        public string Name { get; }

        public string TypeParameters { get; }

        public string HintName { get; }

        public bool EmitNativeProtocol { get; }

        public bool GenerateJsonConverter { get; }

        public ImmutableArray<VariantModel> Variants { get; }
    }

    private sealed class VariantModel
    {
        public VariantModel(
            string name,
            string accessibility,
            ImmutableArray<ParameterModel> parameters,
            string? errorMessage = null,
            bool canEmitImplicitFrom = false)
        {
            Name = name;
            Accessibility = accessibility;
            Parameters = parameters;
            ErrorMessage = errorMessage;
            CanEmitImplicitFrom = canEmitImplicitFrom;
        }

        public string Name { get; }

        public string Accessibility { get; }

        public ImmutableArray<ParameterModel> Parameters { get; }

        public string? ErrorMessage { get; }

        public bool CanEmitImplicitFrom { get; }
    }

    private sealed class ParameterModel
    {
        public ParameterModel(string name, string typeName, bool isNullable)
        {
            Name = name;
            TypeName = typeName;
            IsNullable = isNullable;
        }

        public string Name { get; }

        public string TypeName { get; }

        public bool IsNullable { get; }
    }
}
