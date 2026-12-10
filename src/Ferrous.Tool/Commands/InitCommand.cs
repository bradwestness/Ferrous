using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal static class InitCommand
{
    private const string EditorConfigMarker = "# Ferrous Rust-style diagnostics";

    internal static readonly string[] ErrorRules =
    [
        FerrousDiagnostics.InvalidDiscriminatedUnion, FerrousDiagnostics.InvalidNewtype, FerrousDiagnostics.InvalidTypedBuilder, FerrousDiagnostics.InvalidTryFromEnum, FerrousDiagnostics.InvalidInlineVec,
        FerrousDiagnostics.UseAfterMove, FerrousDiagnostics.ConditionalUseAfterMove, FerrousDiagnostics.ConflictingBorrow, FerrousDiagnostics.BorrowEscape,
        FerrousDiagnostics.DirectTypestateConstruction,
        FerrousDiagnostics.DefaultValueForbidden,
    ];

    internal static readonly string[] WarningRules =
    [
        FerrousDiagnostics.MustUseValueDiscarded,
        FerrousDiagnostics.CollectionMutatedWhileBorrowed,
        FerrousDiagnostics.MissingConsumesSelfOnTransition, FerrousDiagnostics.DiscardedTypestateTransition, FerrousDiagnostics.LeakedTypestate,
        FerrousDiagnostics.NonExhaustiveSwitch, FerrousDiagnostics.UnwrapUsed, FerrousDiagnostics.ThrowInNoThrow, FerrousDiagnostics.CapturingScopeGuardClosure,
        FerrousDiagnostics.UnsafeLockTarget, FerrousDiagnostics.NullForgivingOperator, FerrousDiagnostics.AsyncVoid, FerrousDiagnostics.UnawaitedTask, FerrousDiagnostics.SyncOverAsync,
        FerrousDiagnostics.ThrowingBclCallInNoThrow, FerrousDiagnostics.EmptyCatchBlock, FerrousDiagnostics.DefensiveStructCopy, FerrousDiagnostics.AllocationInNoAlloc, FerrousDiagnostics.UncheckedArithmetic, FerrousDiagnostics.LossyNumericCast, FerrousDiagnostics.FloatingPointEquality, FerrousDiagnostics.UndocumentedUnsafe, FerrousDiagnostics.ImmutableMutation, FerrousDiagnostics.ResourceLeak,
        FerrousDiagnostics.UncheckedIndexing, FerrousDiagnostics.InterproceduralThrowInNoThrow, FerrousDiagnostics.InterproceduralAllocInNoAlloc, FerrousDiagnostics.LargeUnionVariant, FerrousDiagnostics.NotImplementedStub, FerrousDiagnostics.NeedlessCollectionAllocation, FerrousDiagnostics.ConsoleWriteInLibrary, FerrousDiagnostics.UnnecessaryUnwrap, FerrousDiagnostics.MutableCollectionProperty, FerrousDiagnostics.UncheckedEnumCast,
        FerrousDiagnostics.UnsafeStackOrPinnedMemory, FerrousDiagnostics.UnsafeMemoryTransmute, FerrousDiagnostics.UnguardedDivisionByZero, FerrousDiagnostics.MutableHashCodeKey, FerrousDiagnostics.OwnedDisposableFieldNotDisposed, FerrousDiagnostics.UnconditionalRecursion, FerrousDiagnostics.NonEquatableStructHashKey, FerrousDiagnostics.MemoryPoolEscape, FerrousDiagnostics.ArrayPoolLifecycleViolation, FerrousDiagnostics.ReadOnlyMemoryMutation, FerrousDiagnostics.InlineArrayPassedByValue, FerrousDiagnostics.UnmanagedMemorySafety,
        FerrousDiagnostics.FormatStringMismatch, FerrousDiagnostics.CultureDependentFormatting, FerrousDiagnostics.AmbientClockAccess, FerrousDiagnostics.ReflectionJsonSerialization,
        FerrousDiagnostics.ThreadConfinedCapture, FerrousDiagnostics.MutableStaticState, FerrousDiagnostics.LockHeldAcrossAwait, FerrousDiagnostics.DetachedTaskInScope, FerrousDiagnostics.DisposedBeforeAwait, FerrousDiagnostics.LockOrderDeadlock, FerrousDiagnostics.MissingCancellationPropagation, FerrousDiagnostics.ValueTaskSafetyViolation, FerrousDiagnostics.UncancellableAsyncLoop,
    ];

    public static Result<string, string> Run(string[] args)
    {
        bool strict = args.Any(static a => a.Equals("--strict", StringComparison.OrdinalIgnoreCase));
        bool analyzersOnly = args.Any(static a => a.Equals("--analyzers-only", StringComparison.OrdinalIgnoreCase));
        bool writeProps = strict || analyzersOnly || args.Any(static a => a.Equals("--props", StringComparison.OrdinalIgnoreCase));
        string dir = args.FirstOrDefault(static a => !a.StartsWith('-')) ?? Directory.GetCurrentDirectory();

        if (!Directory.Exists(dir))
        {
            return Result.Err<string, string>($"Directory '{dir}' does not exist.");
        }

        string editorConfigPath = Path.Combine(dir, ".editorconfig");
        string existing = File.Exists(editorConfigPath) ? File.ReadAllText(editorConfigPath) : string.Empty;
        var summary = new StringBuilder();

        if (existing.Contains(EditorConfigMarker, StringComparison.Ordinal))
        {
            summary.AppendLine(CultureInfo.InvariantCulture, $".editorconfig at '{editorConfigPath}' already contains Ferrous diagnostic settings.");
        }
        else
        {
            string warnSeverity = strict ? "error" : "warning";
            var block = new StringBuilder();
            if (string.IsNullOrEmpty(existing))
            {
                block.AppendLine("root = true");
                block.AppendLine();
            }
            else if (!existing.EndsWith('\n'))
            {
                block.AppendLine();
            }

            block.AppendLine("[*.cs]");
            block.AppendLine(EditorConfigMarker);
            foreach (string id in ErrorRules)
            {
                block.Append("dotnet_diagnostic.").Append(id).AppendLine(".severity = error");
            }

            foreach (string id in WarningRules)
            {
                block.Append("dotnet_diagnostic.").Append(id).Append(".severity = ").AppendLine(warnSeverity);
            }

            File.AppendAllText(editorConfigPath, block.ToString());
            string mode = strict ? "strict (warnings as errors)" : "default";
            summary.AppendLine(CultureInfo.InvariantCulture, $"Configured Ferrous ({mode}) in '{editorConfigPath}'.");
        }

        if (writeProps)
        {
            string propsPath = Path.Combine(dir, "Directory.Build.props");
            EnsureStrictBuildProps(propsPath, strict, analyzersOnly);
            summary.AppendLine(CultureInfo.InvariantCulture, $"Configured strict MSBuild properties in '{propsPath}'.");
        }

        summary.Append(analyzersOnly
            ? "Next: dotnet restore (zero-dependency Ferrous.Analyzers configured in Directory.Build.props)"
            : "Next: dotnet add package Ferrous");
        return Result.Ok<string, string>(summary.ToString());
    }

    private static void EnsureStrictBuildProps(string propsPath, bool strict, bool analyzersOnly)
    {
        if (!File.Exists(propsPath))
        {
            var sb = new StringBuilder();
            sb.AppendLine("<Project>");
            sb.AppendLine("  <PropertyGroup>");
            sb.AppendLine("    <Nullable>enable</Nullable>");
            sb.AppendLine("    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>");
            sb.AppendLine("    <AnalysisLevel>latest-recommended</AnalysisLevel>");
            if (strict)
            {
                sb.AppendLine("    <FerrousPedantic>true</FerrousPedantic>");
            }

            sb.AppendLine("  </PropertyGroup>");
            if (analyzersOnly)
            {
                sb.AppendLine("  <ItemGroup>");
                sb.AppendLine("    <PackageReference Include=\"Ferrous.Analyzers\" Version=\"3.4.0\" PrivateAssets=\"all\" />");
                sb.AppendLine("  </ItemGroup>");
            }

            sb.AppendLine("</Project>");
            File.WriteAllText(propsPath, sb.ToString());
            return;
        }

        XDocument doc = XDocument.Load(propsPath);
        XElement root = doc.Root ?? new XElement("Project");
        if (doc.Root is null)
        {
            doc.Add(root);
        }

        XElement? propGroup = root.Elements("PropertyGroup")
            .FirstOrDefault(static pg => pg.Attribute("Condition") is null);
        if (propGroup is null)
        {
            propGroup = new XElement("PropertyGroup");
            root.AddFirst(propGroup);
        }

        EnsureProperty(propGroup, "Nullable", "enable");
        EnsureProperty(propGroup, "TreatWarningsAsErrors", "true");
        EnsureProperty(propGroup, "AnalysisLevel", "latest-recommended");
        if (strict)
        {
            EnsureProperty(propGroup, "FerrousPedantic", "true");
        }

        if (analyzersOnly)
        {
            EnsureAnalyzerPackageReference(root);
        }

        doc.Save(propsPath);
    }

    private static void EnsureAnalyzerPackageReference(XElement root)
    {
        bool alreadyReferenced = root
            .Descendants("PackageReference")
            .Any(static pr => string.Equals(
                pr.Attribute("Include")?.Value,
                "Ferrous.Analyzers",
                StringComparison.OrdinalIgnoreCase));

        if (alreadyReferenced)
        {
            return;
        }

        var itemGroup = new XElement(
            "ItemGroup",
            new XElement(
                "PackageReference",
                new XAttribute("Include", "Ferrous.Analyzers"),
                new XAttribute("Version", "3.4.0"),
                new XAttribute("PrivateAssets", "all")));
        root.Add(itemGroup);
    }

    private static void EnsureProperty(XElement propGroup, string name, string value)
    {
        if (propGroup.Element(name) is null)
        {
            propGroup.Add(new XElement(name, value));
        }
    }
}
