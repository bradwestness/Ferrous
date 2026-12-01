using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0438</c>) detecting lifetime escapes of
/// <c>IMemoryOwner&lt;T&gt;.Memory</c> and <c>MemoryHandle.Pointer</c> past their owning
/// <c>using</c> / <c>Dispose()</c> scope (use-after-free / use-after-unpin, Rust <c>E0597</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MemoryPoolSafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for <c>IMemoryOwner&lt;T&gt;.Memory</c> or <c>MemoryHandle.Pointer</c> escaping its owner's lifetime.</summary>
    public const string DiagnosticId = FerrousDiagnostics.MemoryPoolEscape;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor EscapedMemoryViewRule = new(
        id: DiagnosticId,
        title: "Memory view or pinned pointer escapes its owning IMemoryOwner/MemoryHandle scope",
        messageFormat: "'{0}' derived from '{1}' escapes its owning 'using' scope and becomes a use-after-free when '{1}' is disposed; help: copy the needed data or transfer ownership of '{1}' instead",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [EscapedMemoryViewRule];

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
            INamedTypeSymbol? iMemoryOwner = compilationContext.Compilation.GetTypeByMetadataName("System.Buffers.IMemoryOwner`1");
            INamedTypeSymbol? memoryHandle = compilationContext.Compilation.GetTypeByMetadataName("System.Buffers.MemoryHandle");
            if (iMemoryOwner is null && memoryHandle is null)
            {
                return;
            }

            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeBlock(blockContext, iMemoryOwner, memoryHandle));
        });
    }

    private static void AnalyzeBlock(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? iMemoryOwner,
        INamedTypeSymbol? memoryHandle)
    {
        foreach (IOperation block in context.OperationBlocks)
        {
            var ownedUsingLocals = new Dictionary<ILocalSymbol, OwnerScopeInfo>(SymbolEqualityComparer.Default);
            CollectUsingOwners(block, iMemoryOwner, memoryHandle, ownedUsingLocals);
            if (ownedUsingLocals.Count == 0)
            {
                continue;
            }

            // Track local variables assigned from owner.Memory or handle.Pointer
            var derivedViews = new Dictionary<ILocalSymbol, OwnerScopeInfo>(SymbolEqualityComparer.Default);
            CollectDerivedViews(block, ownedUsingLocals, derivedViews);

            CheckEscapes(block, ownedUsingLocals, derivedViews, context);
        }
    }

    private static void CollectUsingOwners(
        IOperation root,
        INamedTypeSymbol? iMemoryOwner,
        INamedTypeSymbol? memoryHandle,
        Dictionary<ILocalSymbol, OwnerScopeInfo> owners)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IUsingDeclarationOperation usingDecl)
            {
                foreach (IVariableDeclaratorOperation decl in usingDecl.DeclarationGroup.Declarations.SelectMany(static d => d.Declarators))
                {
                    if (IsOwnerType(decl.Symbol.Type, iMemoryOwner, memoryHandle, out string? memberName))
                    {
                        owners[decl.Symbol] = new OwnerScopeInfo(decl.Symbol, memberName!, usingDecl.Parent, decl.Syntax.GetLocation());
                    }
                }
            }
            else if (op is IUsingOperation usingOp)
            {
                if (usingOp.Resources is IVariableDeclarationGroupOperation group)
                {
                    foreach (IVariableDeclaratorOperation decl in group.Declarations.SelectMany(static d => d.Declarators))
                    {
                        if (IsOwnerType(decl.Symbol.Type, iMemoryOwner, memoryHandle, out string? memberName))
                        {
                            owners[decl.Symbol] = new OwnerScopeInfo(decl.Symbol, memberName!, usingOp.Body, decl.Syntax.GetLocation());
                        }
                    }
                }
                else if (usingOp.Resources is ILocalReferenceOperation localRef
                    && IsOwnerType(localRef.Local.Type, iMemoryOwner, memoryHandle, out string? memberName))
                {
                    owners[localRef.Local] = new OwnerScopeInfo(localRef.Local, memberName!, usingOp.Body, localRef.Syntax.GetLocation());
                }
            }
        }
    }

    private static void CollectDerivedViews(
        IOperation root,
        Dictionary<ILocalSymbol, OwnerScopeInfo> owners,
        Dictionary<ILocalSymbol, OwnerScopeInfo> derived)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IVariableDeclaratorOperation { Initializer.Value: not null } decl
                && TryGetOwnerFromExpression(decl.Initializer.Value, owners, derived) is { } ownerInfo)
            {
                derived[decl.Symbol] = ownerInfo;
            }
            else if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation targetLocal } assign
                && TryGetOwnerFromExpression(assign.Value, owners, derived) is { } assignedInfo)
            {
                derived[targetLocal.Local] = assignedInfo;
            }
        }
    }

    private static void CheckEscapes(
        IOperation root,
        Dictionary<ILocalSymbol, OwnerScopeInfo> owners,
        Dictionary<ILocalSymbol, OwnerScopeInfo> derived,
        OperationBlockAnalysisContext context)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            switch (op)
            {
                case IReturnOperation { ReturnedValue: not null } ret:
                    if (TryGetOwnerFromExpression(ret.ReturnedValue, owners, derived) is { } retOwner
                        && IsInsideScope(ret, retOwner.ScopeOperation))
                    {
                        ReportEscape(context, ret.ReturnedValue.Syntax.GetLocation(), retOwner);
                    }

                    break;

                case ISimpleAssignmentOperation assign:
                    if (TryGetOwnerFromExpression(assign.Value, owners, derived) is { } assignOwner)
                    {
                        if (assign.Target is IFieldReferenceOperation or IPropertyReferenceOperation)
                        {
                            ReportEscape(context, assign.Syntax.GetLocation(), assignOwner);
                        }
                        else if (assign.Target is ILocalReferenceOperation targetLocal
                            && targetLocal.Local.DeclaringSyntaxReferences.Length > 0
                            && assignOwner.ScopeOperation is not null
                            && !assignOwner.ScopeOperation.Syntax.Span.Contains(targetLocal.Local.DeclaringSyntaxReferences[0].Span))
                        {
                            ReportEscape(context, assign.Syntax.GetLocation(), assignOwner);
                        }
                    }

                    break;
            }
        }
    }

    private static void ReportEscape(OperationBlockAnalysisContext context, Location location, OwnerScopeInfo owner)
    {
        context.ReportDiagnostic(Diagnostic.Create(
            EscapedMemoryViewRule,
            location,
            additionalLocations: [owner.DeclLocation],
            $"{owner.Owner.Name}.{owner.MemberName}",
            owner.Owner.Name));
    }

    private static OwnerScopeInfo? TryGetOwnerFromExpression(
        IOperation expr,
        Dictionary<ILocalSymbol, OwnerScopeInfo> owners,
        Dictionary<ILocalSymbol, OwnerScopeInfo> derived)
    {
        IOperation current = Unwrap(expr);
        if (current is ILocalReferenceOperation localRef && derived.TryGetValue(localRef.Local, out OwnerScopeInfo fromDerived))
        {
            return fromDerived;
        }

        if (current is IPropertyReferenceOperation { Instance: not null } propRef
            && Unwrap(propRef.Instance) is ILocalReferenceOperation ownerRef
            && owners.TryGetValue(ownerRef.Local, out OwnerScopeInfo info)
            && propRef.Property.Name == info.MemberName)
        {
            return info;
        }

        // Handle owner.Memory.Slice(...) or derived.Slice(...)
        if (current is IInvocationOperation { TargetMethod.Name: "Slice", Instance: not null } sliceInv)
        {
            return TryGetOwnerFromExpression(sliceInv.Instance, owners, derived);
        }

        return null;
    }

    private static bool IsInsideScope(IOperation op, IOperation? scope)
    {
        if (scope is null)
        {
            return false;
        }

        for (IOperation? cur = op; cur is not null; cur = cur.Parent)
        {
            if (ReferenceEquals(cur, scope))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOwnerType(
        ITypeSymbol type,
        INamedTypeSymbol? iMemoryOwner,
        INamedTypeSymbol? memoryHandle,
        out string? memberName)
    {
        if (memoryHandle is not null && SymbolEqualityComparer.Default.Equals(type, memoryHandle))
        {
            memberName = "Pointer";
            return true;
        }

        if (iMemoryOwner is not null)
        {
            if (type is INamedTypeSymbol named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, iMemoryOwner))
            {
                memberName = "Memory";
                return true;
            }

            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, iMemoryOwner))
                {
                    memberName = "Memory";
                    return true;
                }
            }
        }

        memberName = null;
        return false;
    }

    private static IOperation Unwrap(IOperation op)
    {
        IOperation current = op;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
    }

    private readonly struct OwnerScopeInfo(ILocalSymbol owner, string memberName, IOperation? scopeOperation, Location declLocation)
    {
        public ILocalSymbol Owner { get; } = owner;

        public string MemberName { get; } = memberName;

        public IOperation? ScopeOperation { get; } = scopeOperation;

        public Location DeclLocation { get; } = declLocation;
    }
}
