using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Unions;

/// <summary>
/// Incremental Roslyn source generator for <c>[TypedBuilder]</c> (inspired by Rust's
/// <c>bon</c> / <c>typed-builder</c>). Generates a zero-allocation <c>readonly struct</c>
/// typestate builder chain so <c>Build()</c> cannot be called until all required fields are set.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class TypedBuilderGenerator : IIncrementalGenerator
{
    /// <summary>Diagnostic ID reported for invalid <c>[TypedBuilder]</c> declarations.</summary>
    public const string InvalidTypedBuilderDiagnosticId = FerrousDiagnostics.InvalidTypedBuilder;

    private const string AttributeName = "Ferrous.TypedBuilderAttribute";
    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Discriminated-Unions";

    private static readonly DiagnosticDescriptor InvalidBuilderRule = new(
        id: InvalidTypedBuilderDiagnosticId,
        title: "Invalid [TypedBuilder] declaration",
        messageFormat: "[TypedBuilder] type '{0}' {1}; help: {2}",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<BuilderResult> models = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => ExtractModel(ctx));

        context.RegisterSourceOutput(models, static (spc, result) =>
        {
            if (result.Diagnostic is not null)
            {
                spc.ReportDiagnostic(result.Diagnostic);
                return;
            }

            if (result.Model is not null)
            {
                spc.AddSource($"{result.Model.HintName}.TypedBuilder.g.cs", Emit(result.Model));
            }
        });
    }

    private static BuilderResult ExtractModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol || ctx.TargetNode is not TypeDeclarationSyntax typeDecl)
        {
            return default;
        }

        if (!typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return BuilderResult.Error(Diagnostic.Create(
                InvalidBuilderRule,
                typeDecl.Identifier.GetLocation(),
                typeSymbol.Name,
                "must be declared 'partial'",
                $"add the 'partial' modifier to '{typeSymbol.Name}'"));
        }

        if (typeSymbol.IsAbstract || typeSymbol.IsStatic)
        {
            return BuilderResult.Error(Diagnostic.Create(
                InvalidBuilderRule,
                typeDecl.Identifier.GetLocation(),
                typeSymbol.Name,
                "cannot be abstract or static",
                $"remove 'abstract'/'static' or remove [TypedBuilder] from '{typeSymbol.Name}'"));
        }

        var requiredMembers = new List<BuilderMember>();
        var optionalMembers = new List<BuilderMember>();
        bool useCtor = false;

        IMethodSymbol? primaryCtor = typeSymbol.InstanceConstructors
            .Where(static c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length > 0 && !IsCopyConstructor(c))
            .OrderByDescending(static c => c.Parameters.Length)
            .FirstOrDefault();

        if (primaryCtor is not null)
        {
            useCtor = true;
            foreach (IParameterSymbol p in primaryCtor.Parameters)
            {
                var member = new BuilderMember(
                    ToPascalCase(p.Name),
                    p.Name,
                    p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    p.HasExplicitDefaultValue ? FormatDefault(p.ExplicitDefaultValue, p.Type) : null);

                if (p.HasExplicitDefaultValue)
                {
                    optionalMembers.Add(member);
                }
                else
                {
                    requiredMembers.Add(member);
                }
            }
        }
        else
        {
            foreach (IPropertySymbol prop in typeSymbol.GetMembers().OfType<IPropertySymbol>())
            {
                if (prop.IsStatic || prop.IsIndexer || prop.SetMethod is null || prop.SetMethod.DeclaredAccessibility == Accessibility.Private)
                {
                    continue;
                }

                var member = new BuilderMember(
                    prop.Name,
                    ToCamelCase(prop.Name),
                    prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    "default!");

                if (prop.IsRequired)
                {
                    requiredMembers.Add(member);
                }
                else
                {
                    optionalMembers.Add(member);
                }
            }
        }

        if (requiredMembers.Count == 0 && optionalMembers.Count == 0)
        {
            return BuilderResult.Error(Diagnostic.Create(
                InvalidBuilderRule,
                typeDecl.Identifier.GetLocation(),
                typeSymbol.Name,
                "has no public constructor parameters or settable properties to build",
                "add constructor parameters or settable/required properties to the type"));
        }

        bool hasMustUse = ctx.SemanticModel.Compilation.GetTypeByMetadataName("Ferrous.MustUseAttribute") is not null;
        string ns = typeSymbol.ContainingNamespace.IsGlobalNamespace ? string.Empty : typeSymbol.ContainingNamespace.ToDisplayString();
        string keyword = GetTypeKeyword(typeDecl);
        string accessibility = typeSymbol.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        string hintName = string.IsNullOrEmpty(ns) ? typeSymbol.Name : $"{ns}.{typeSymbol.Name}";

        return BuilderResult.Success(new BuilderModel(
            ns,
            accessibility,
            keyword,
            typeSymbol.Name,
            hintName,
            useCtor,
            hasMustUse,
            requiredMembers.ToImmutableArray(),
            optionalMembers.ToImmutableArray()));
    }

    private static string Emit(BuilderModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        sb.Append(model.Accessibility).Append(" partial ").Append(model.TypeKeyword).Append(' ').AppendLine(model.TypeName);
        sb.AppendLine("{");

        string firstStage = model.Required.Length == 0 ? "ReadyBuilder" : "BuilderStage0";
        sb.Append("    /// <summary>Creates a compile-time typestate builder for <see cref=\"").Append(model.TypeName).AppendLine("\"/>.</summary>");
        sb.Append("    public static ").Append(firstStage).AppendLine(" CreateBuilder() => default;");

        for (int i = 0; i < model.Required.Length; i++)
        {
            string stageName = $"BuilderStage{i}";
            string nextStage = i + 1 < model.Required.Length ? $"BuilderStage{i + 1}" : "ReadyBuilder";
            BuilderMember current = model.Required[i];

            sb.AppendLine();
            sb.Append("    /// <summary>Builder stage ").Append(i).Append(" awaiting <c>").Append(current.PropertyName).AppendLine("</c>.</summary>");
            sb.Append("    public readonly struct ").AppendLine(stageName);
            sb.AppendLine("    {");

            for (int j = 0; j < i; j++)
            {
                sb.Append("        private readonly ").Append(model.Required[j].TypeName).Append(" _").Append(model.Required[j].ParamName).AppendLine(";");
            }

            if (i > 0)
            {
                sb.AppendLine();
                sb.Append("        internal ").Append(stageName).Append('(');
                for (int j = 0; j < i; j++)
                {
                    if (j > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(model.Required[j].TypeName).Append(' ').Append(model.Required[j].ParamName);
                }

                sb.AppendLine(")");
                sb.AppendLine("        {");
                for (int j = 0; j < i; j++)
                {
                    sb.Append("            _").Append(model.Required[j].ParamName).Append(" = ").Append(model.Required[j].ParamName).AppendLine(";");
                }

                sb.AppendLine("        }");
            }

            sb.AppendLine();
            sb.Append("        /// <summary>Sets required <c>").Append(current.PropertyName).AppendLine("</c> and advances the builder typestate.</summary>");
            sb.Append("        public ").Append(nextStage).Append(" With").Append(current.PropertyName).Append('(').Append(current.TypeName).AppendLine(" value)");
            sb.Append("            => new(");
            for (int j = 0; j < i; j++)
            {
                sb.Append('_').Append(model.Required[j].ParamName).Append(", ");
            }

            sb.AppendLine("value);");
            sb.AppendLine("    }");
        }

        EmitReadyBuilder(sb, model);
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitReadyBuilder(StringBuilder sb, BuilderModel model)
    {
        sb.AppendLine();
        sb.Append("    /// <summary>Terminal builder stage with all required fields populated; call <see cref=\"Build\"/> to construct <see cref=\"").Append(model.TypeName).AppendLine("\"/>.</summary>");
        sb.AppendLine("    public readonly struct ReadyBuilder");
        sb.AppendLine("    {");

        foreach (BuilderMember req in model.Required)
        {
            sb.Append("        private readonly ").Append(req.TypeName).Append(" _").Append(req.ParamName).AppendLine(";");
        }

        foreach (BuilderMember opt in model.Optional)
        {
            sb.Append("        private readonly ").Append(opt.TypeName).Append(" _").Append(opt.ParamName).AppendLine(";");
            sb.Append("        private readonly bool _has").Append(opt.PropertyName).AppendLine(";");
        }

        if (model.Required.Length > 0)
        {
            sb.AppendLine();
            sb.Append("        internal ReadyBuilder(");
            for (int i = 0; i < model.Required.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(model.Required[i].TypeName).Append(' ').Append(model.Required[i].ParamName);
            }

            sb.AppendLine(")");
            sb.AppendLine("        {");
            foreach (BuilderMember req in model.Required)
            {
                sb.Append("            _").Append(req.ParamName).Append(" = ").Append(req.ParamName).AppendLine(";");
            }

            foreach (BuilderMember opt in model.Optional)
            {
                sb.Append("            _").Append(opt.ParamName).Append(" = ").Append(opt.DefaultExpression ?? "default!").AppendLine(";");
                sb.Append("            _has").Append(opt.PropertyName).AppendLine(" = false;");
            }

            sb.AppendLine("        }");
        }

        if (model.Optional.Length > 0)
        {
            sb.AppendLine();
            sb.Append("        private ReadyBuilder(");
            var ctorParams = new List<string>();
            foreach (BuilderMember req in model.Required)
            {
                ctorParams.Add($"{req.TypeName} {req.ParamName}");
            }

            foreach (BuilderMember opt in model.Optional)
            {
                ctorParams.Add($"{opt.TypeName} {opt.ParamName}");
                ctorParams.Add($"bool has{opt.PropertyName}");
            }

            sb.Append(string.Join(", ", ctorParams)).AppendLine(")");
            sb.AppendLine("        {");
            foreach (BuilderMember req in model.Required)
            {
                sb.Append("            _").Append(req.ParamName).Append(" = ").Append(req.ParamName).AppendLine(";");
            }

            foreach (BuilderMember opt in model.Optional)
            {
                sb.Append("            _").Append(opt.ParamName).Append(" = ").Append(opt.ParamName).AppendLine(";");
                sb.Append("            _has").Append(opt.PropertyName).Append(" = has").Append(opt.PropertyName).AppendLine(";");
            }

            sb.AppendLine("        }");

            foreach (BuilderMember opt in model.Optional)
            {
                sb.AppendLine();
                sb.Append("        /// <summary>Sets optional <c>").Append(opt.PropertyName).AppendLine("</c>.</summary>");
                sb.Append("        public ReadyBuilder With").Append(opt.PropertyName).Append('(').Append(opt.TypeName).AppendLine(" value)");
                sb.Append("            => new(");
                var args = new List<string>();
                foreach (BuilderMember req in model.Required)
                {
                    args.Add($"_{req.ParamName}");
                }

                foreach (BuilderMember o in model.Optional)
                {
                    if (o.PropertyName == opt.PropertyName)
                    {
                        args.Add("value");
                        args.Add("true");
                    }
                    else
                    {
                        args.Add($"_{o.ParamName}");
                        args.Add($"_has{o.PropertyName}");
                    }
                }

                sb.Append(string.Join(", ", args)).AppendLine(");");
            }
        }

        sb.AppendLine();
        sb.Append("        /// <summary>Constructs the <see cref=\"").Append(model.TypeName).AppendLine("\"/> instance.</summary>");
        if (model.HasMustUse)
        {
            sb.AppendLine("        [global::Ferrous.MustUse(\"Constructed instance from TypedBuilder must not be discarded.\")]");
        }

        sb.Append("        public ").Append(model.TypeName).AppendLine(" Build()");
        sb.AppendLine("        {");
        if (model.UseConstructor)
        {
            sb.Append("            return new ").Append(model.TypeName).Append('(');
            var args = new List<string>();
            foreach (BuilderMember req in model.Required)
            {
                args.Add($"{req.ParamName}: _{req.ParamName}");
            }

            foreach (BuilderMember opt in model.Optional)
            {
                args.Add($"{opt.ParamName}: _has{opt.PropertyName} ? _{opt.ParamName} : ({opt.DefaultExpression ?? "default!"})");
            }

            sb.Append(string.Join(", ", args)).AppendLine(");");
        }
        else
        {
            sb.Append("            var result = new ").Append(model.TypeName).AppendLine();
            sb.AppendLine("            {");
            foreach (BuilderMember req in model.Required)
            {
                sb.Append("                ").Append(req.PropertyName).Append(" = _").Append(req.ParamName).AppendLine(",");
            }

            sb.AppendLine("            };");
            foreach (BuilderMember opt in model.Optional)
            {
                sb.Append("            if (_has").Append(opt.PropertyName).Append(") { result.").Append(opt.PropertyName).Append(" = _").Append(opt.ParamName).AppendLine("; }");
            }

            sb.AppendLine("            return result;");
        }

        sb.AppendLine("        }");
        sb.AppendLine("    }");
    }

    private static bool IsCopyConstructor(IMethodSymbol ctor)
    {
        return ctor.Parameters.Length == 1
            && SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, ctor.ContainingType);
    }

    private static string GetTypeKeyword(TypeDeclarationSyntax decl)
    {
        return decl switch
        {
            RecordDeclarationSyntax r when r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
            RecordDeclarationSyntax => "record",
            StructDeclarationSyntax => "struct",
            _ => "class",
        };
    }

    private static string FormatDefault(object? value, ITypeSymbol type)
    {
        if (value is null)
        {
            return "default!";
        }

        return value switch
        {
            string s => SymbolDisplay.FormatLiteral(s, quote: true),
            char c => SymbolDisplay.FormatLiteral(c, quote: true),
            bool b => b ? "true" : "false",
            _ => $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)}",
        };
    }

    private static string ToPascalCase(string name)
        => string.IsNullOrEmpty(name) ? name : char.ToUpperInvariant(name[0]) + name.Substring(1);

    private static string ToCamelCase(string name)
        => string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);

    private readonly struct BuilderResult(BuilderModel? model, Diagnostic? diagnostic)
    {
        public BuilderModel? Model { get; } = model;

        public Diagnostic? Diagnostic { get; } = diagnostic;

        public static BuilderResult Success(BuilderModel model) => new(model, null);

        public static BuilderResult Error(Diagnostic diagnostic) => new(null, diagnostic);
    }

    private sealed class BuilderModel(
        string ns,
        string accessibility,
        string typeKeyword,
        string typeName,
        string hintName,
        bool useConstructor,
        bool hasMustUse,
        ImmutableArray<BuilderMember> required,
        ImmutableArray<BuilderMember> optional)
    {
        public string Namespace { get; } = ns;

        public string Accessibility { get; } = accessibility;

        public string TypeKeyword { get; } = typeKeyword;

        public string TypeName { get; } = typeName;

        public string HintName { get; } = hintName;

        public bool UseConstructor { get; } = useConstructor;

        public bool HasMustUse { get; } = hasMustUse;

        public ImmutableArray<BuilderMember> Required { get; } = required;

        public ImmutableArray<BuilderMember> Optional { get; } = optional;
    }

    private readonly struct BuilderMember(string propertyName, string paramName, string typeName, string? defaultExpression)
    {
        public string PropertyName { get; } = propertyName;

        public string ParamName { get; } = paramName;

        public string TypeName { get; } = typeName;

        public string? DefaultExpression { get; } = defaultExpression;
    }
}
