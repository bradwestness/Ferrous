using System.Collections.Immutable;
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
    public const string InvalidUnionDiagnosticId = FerrousDiagnostics.InvalidDiscriminatedUnion;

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

            UnionModel model = item.Union.Model;
            string source = model.IsRecordClass
                ? RecordUnionEmitter.Emit(model, item.Caps.HasSystemTextJson)
                : StructUnionEmitter.Emit(model, item.Caps.HasNativeUnion, item.Caps.HasSystemTextJson);
            spc.AddSource($"{model.HintName}.g.cs", source);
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
        Diagnostic? declarationError = ValidateDeclaration(context.TargetNode, typeSymbol, location, isRecordClass);
        if (declarationError is not null)
        {
            return new UnionParseResult(null, declarationError);
        }

        (bool emitNativeProtocol, bool generateJsonConverter) = ParseAttributeOptions(context.Attributes);
        ImmutableArray<VariantModel> variants = ParseVariants(typeSymbol);
        if (variants.Length == 0)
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
            ns: ns,
            accessibility: typeAccessibility,
            isReadOnly: typeSymbol.IsReadOnly,
            isRecordClass: isRecordClass,
            name: typeSymbol.Name,
            typeParameters: typeParams,
            hintName: hintName,
            emitNativeProtocol: emitNativeProtocol,
            generateJsonConverter: generateJsonConverter,
            variants: variants);

        return new UnionParseResult(model, null);
    }

    private static Diagnostic? ValidateDeclaration(
        SyntaxNode targetNode,
        INamedTypeSymbol typeSymbol,
        Location location,
        bool isRecordClass)
    {
        if (!typeSymbol.IsValueType && (!isRecordClass || !typeSymbol.IsAbstract))
        {
            return Diagnostic.Create(
                InvalidUnionRule,
                location,
                typeSymbol.Name,
                "type must be a 'partial struct' or an 'abstract partial record'",
                $"change '{typeSymbol.Name}' to a 'readonly partial struct' or 'abstract partial record'");
        }

        if (targetNode is TypeDeclarationSyntax typeDecl &&
            !typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return Diagnostic.Create(
                InvalidUnionRule,
                location,
                typeSymbol.Name,
                "type is missing the 'partial' modifier",
                $"add the 'partial' keyword to '{typeSymbol.Name}'");
        }

        return null;
    }

    private static (bool EmitNativeProtocol, bool GenerateJsonConverter) ParseAttributeOptions(
        ImmutableArray<AttributeData> attributes)
    {
        bool emitNativeProtocol = true;
        bool generateJsonConverter = false;
        foreach (AttributeData attr in attributes)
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

        return (emitNativeProtocol, generateJsonConverter);
    }

    private static ImmutableArray<VariantModel> ParseVariants(INamedTypeSymbol typeSymbol)
    {
        var variants = ImmutableArray.CreateBuilder<VariantModel>();
        foreach (ISymbol member in typeSymbol.GetMembers())
        {
            if (member is IMethodSymbol method
                && method.IsStatic
                && method.IsPartialDefinition
                && SymbolEqualityComparer.Default.Equals(method.ReturnType, typeSymbol))
            {
                variants.Add(ParseVariantMethod(method, typeSymbol));
            }
        }

        return variants.ToImmutable();
    }

    private static VariantModel ParseVariantMethod(IMethodSymbol method, INamedTypeSymbol typeSymbol)
    {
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

        string? errorMessage = GetErrorMessage(method);
        bool isSingleNonInterfaceNonObject = method.Parameters.Length == 1
            && method.Parameters[0].Type.TypeKind != TypeKind.Interface
            && method.Parameters[0].Type.SpecialType != SpecialType.System_Object
            && !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, typeSymbol);

        return new VariantModel(method.Name, accessibility, parameters.ToImmutable(), errorMessage, isSingleNonInterfaceNonObject);
    }

    private static string? GetErrorMessage(IMethodSymbol method)
    {
        foreach (AttributeData mAttr in method.GetAttributes())
        {
            if (mAttr.AttributeClass?.ToDisplayString() == "Ferrous.ErrorMessageAttribute"
                && mAttr.ConstructorArguments.Length == 1
                && mAttr.ConstructorArguments[0].Value is string tmpl)
            {
                return tmpl;
            }
        }

        return null;
    }
}
