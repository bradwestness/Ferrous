using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0434</c>) enforcing Rust-style automatic <c>Drop</c> glue:
/// flags types that own locally instantiated <c>IDisposable</c> or <c>IAsyncDisposable</c> fields
/// without implementing <c>IDisposable</c>/<c>IAsyncDisposable</c> or without disposing them.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnedDisposableFieldAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for an owned disposable field that is not disposed by its containing type.</summary>
    public const string DiagnosticId = FerrousDiagnostics.OwnedDisposableFieldNotDisposed;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor UndisposedFieldRule = new(
        id: DiagnosticId,
        title: "Owned disposable field is not disposed by its containing type",
        messageFormat: "type '{0}' owns disposable field '{1}' of type '{2}' {3}; help: implement 'IDisposable'/'IAsyncDisposable' and dispose '{1}'",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UndisposedFieldRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            INamedTypeSymbol? iDisposable = compilationContext.Compilation.GetTypeByMetadataName("System.IDisposable");
            INamedTypeSymbol? iAsyncDisposable = compilationContext.Compilation.GetTypeByMetadataName("System.IAsyncDisposable");
            if (iDisposable is null && iAsyncDisposable is null)
            {
                return;
            }

            compilationContext.RegisterSymbolAction(
                symContext => AnalyzeNamedType(symContext, iDisposable, iAsyncDisposable),
                SymbolKind.NamedType);
        });
    }

    private static void AnalyzeNamedType(
        SymbolAnalysisContext context,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsStatic)
        {
            return;
        }

        if (HasDisposableSuppression(type) || HasDisposeMethodSuppression(type))
        {
            return;
        }

        var ownedFields = CollectOwnedDisposableFields(type, iDisposable, iAsyncDisposable);
        if (ownedFields.Count == 0)
        {
            return;
        }

        bool typeImplementsDisposable = (iDisposable is not null && Implements(type, iDisposable))
            || (iAsyncDisposable is not null && Implements(type, iAsyncDisposable));

        if (!typeImplementsDisposable)
        {
            foreach (IFieldSymbol field in ownedFields)
            {
                Location loc = field.Locations.Length > 0 ? field.Locations[0] : Location.None;
                context.ReportDiagnostic(Diagnostic.Create(
                    UndisposedFieldRule,
                    loc,
                    type.Name,
                    field.Name,
                    field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    "without implementing IDisposable/IAsyncDisposable"));
            }

            return;
        }

        string disposeBodyText = CollectDisposeMethodsSource(type);
        foreach (IFieldSymbol field in ownedFields)
        {
            if (!disposeBodyText.Contains(field.Name, StringComparison.Ordinal))
            {
                Location loc = field.Locations.Length > 0 ? field.Locations[0] : Location.None;
                context.ReportDiagnostic(Diagnostic.Create(
                    UndisposedFieldRule,
                    loc,
                    type.Name,
                    field.Name,
                    field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    "but never disposes it in Dispose()/DisposeAsync()"));
            }
        }
    }

    private static List<IFieldSymbol> CollectOwnedDisposableFields(
        INamedTypeSymbol type,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable)
    {
        var result = new List<IFieldSymbol>();
        var ctorNewAssigned = CollectFieldsInitializedWithNewInCtors(type);
        bool accessesWaitHandle = TypeAccessesAvailableWaitHandle(type);

        foreach (ISymbol member in type.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false, IsImplicitlyDeclared: false } field)
            {
                continue;
            }

            if (HasDisposableSuppression(field))
            {
                continue;
            }

            if (!IsDisposableType(field.Type, iDisposable, iAsyncDisposable, accessesWaitHandle))
            {
                continue;
            }

            bool initializedWithNew = FieldHasNewInitializer(field) || ctorNewAssigned.Contains(field.Name);
            if (initializedWithNew)
            {
                result.Add(field);
            }
        }

        return result;
    }

    private static bool TypeAccessesAvailableWaitHandle(INamedTypeSymbol type)
    {
        foreach (SyntaxReference syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax().ToString().Contains("AvailableWaitHandle", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool FieldHasNewInitializer(IFieldSymbol field)
    {
        foreach (SyntaxReference syntaxRef in field.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: BaseObjectCreationExpressionSyntax })
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> CollectFieldsInitializedWithNewInCtors(INamedTypeSymbol type)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (IMethodSymbol ctor in type.InstanceConstructors)
        {
            foreach (SyntaxReference syntaxRef in ctor.DeclaringSyntaxReferences)
            {
                SyntaxNode node = syntaxRef.GetSyntax();
                foreach (AssignmentExpressionSyntax assign in node.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (assign.Right is BaseObjectCreationExpressionSyntax)
                    {
                        string targetName = assign.Left switch
                        {
                            IdentifierNameSyntax id => id.Identifier.ValueText,
                            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax id } => id.Identifier.ValueText,
                            _ => string.Empty,
                        };
                        if (targetName.Length > 0)
                        {
                            names.Add(targetName);
                        }
                    }
                }
            }
        }

        return names;
    }

    private static string CollectDisposeMethodsSource(INamedTypeSymbol type)
    {
        var methodsByName = new Dictionary<string, List<SyntaxNode>>(StringComparer.Ordinal);
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
            {
                continue;
            }

            if (!methodsByName.TryGetValue(method.Name, out List<SyntaxNode>? nodes))
            {
                nodes = [];
                methodsByName[method.Name] = nodes;
            }

            foreach (SyntaxReference syntaxRef in method.DeclaringSyntaxReferences)
            {
                nodes.Add(syntaxRef.GetSyntax());
            }
        }

        var parts = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue("Dispose");
        queue.Enqueue("DisposeAsync");

        while (queue.Count > 0)
        {
            string name = queue.Dequeue();
            if (!visited.Add(name) || !methodsByName.TryGetValue(name, out List<SyntaxNode>? decls))
            {
                continue;
            }

            foreach (SyntaxNode decl in decls)
            {
                parts.Add(decl.ToString());
                EnqueueCalledHelpers(decl, methodsByName, visited, queue);
            }
        }

        return string.Join("\n", parts);
    }

    private static void EnqueueCalledHelpers(
        SyntaxNode decl,
        Dictionary<string, List<SyntaxNode>> methodsByName,
        HashSet<string> visited,
        Queue<string> queue)
    {
        foreach (InvocationExpressionSyntax inv in decl.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            string? calleeName = inv.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax id } => id.Identifier.ValueText,
                _ => null,
            };

            if (calleeName is not null && !visited.Contains(calleeName) && methodsByName.ContainsKey(calleeName))
            {
                queue.Enqueue(calleeName);
            }
        }
    }

    private static bool IsDisposableType(
        ITypeSymbol type,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        bool accessesWaitHandle)
    {
        string origName = type.OriginalDefinition.ToDisplayString();
        if (origName is "System.Threading.Tasks.Task"
            or "System.Threading.Tasks.Task<TResult>"
            or "System.Threading.Tasks.ValueTask"
            or "System.Threading.Tasks.ValueTask<TResult>")
        {
            return false;
        }

        if (origName == "System.Threading.SemaphoreSlim" && !accessesWaitHandle)
        {
            return false;
        }

        return (iDisposable is not null && Implements(type, iDisposable))
            || (iAsyncDisposable is not null && Implements(type, iAsyncDisposable));
    }

    private static bool HasDisposeMethodSuppression(INamedTypeSymbol type)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IMethodSymbol { Name: "Dispose" or "DisposeAsync" } method
                && HasDisposableSuppression(method))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDisposableSuppression(ISymbol symbol)
    {
        for (ISymbol? current = symbol; current is not null; current = current is INamedTypeSymbol ? current.ContainingType : null)
        {
            foreach (AttributeData attr in current.GetAttributes())
            {
                if (attr.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute"
                    && attr.ConstructorArguments.Length >= 2
                    && attr.ConstructorArguments[1].Value is string checkId
                    && IsDisposableRuleCheckId(checkId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsDisposableRuleCheckId(string checkId)
    {
        return checkId.Equals("CA2213", StringComparison.OrdinalIgnoreCase)
            || checkId.StartsWith("CA2213:", StringComparison.OrdinalIgnoreCase)
            || checkId.Equals("S2930", StringComparison.OrdinalIgnoreCase)
            || checkId.StartsWith("S2930:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Implements(ITypeSymbol type, INamedTypeSymbol iface)
    {
        if (SymbolEqualityComparer.Default.Equals(type, iface))
        {
            return true;
        }

        foreach (INamedTypeSymbol implemented in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented, iface))
            {
                return true;
            }
        }

        return false;
    }
}
