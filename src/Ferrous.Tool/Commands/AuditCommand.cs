using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal static class AuditCommand
{
    public static Result<string, string> Run(string[] args)
    {
        string dir = args.FirstOrDefault(static a => !a.StartsWith('-')) ?? Directory.GetCurrentDirectory();
        if (!Directory.Exists(dir))
        {
            return Result.Err<string, string>($"Directory '{dir}' does not exist.");
        }

        List<string> xmlFiles = [.. Directory.EnumerateFiles(dir, "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(dir, "Directory.Build.props", SearchOption.AllDirectories))
            .Where(static p => !CliHelpers.IsBuildArtifactPath(p))];

        if (xmlFiles.Count == 0)
        {
            return Result.Err<string, string>($"No .csproj or Directory.Build.props files found under '{dir}'.");
        }

        string combined = string.Join('\n', xmlFiles.Select(File.ReadAllText));
        bool hasNullable = combined.Contains("<Nullable>enable</Nullable>", StringComparison.OrdinalIgnoreCase);
        bool hasTreatWarnings = combined.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", StringComparison.OrdinalIgnoreCase);
        bool hasAnalysisLevel = combined.Contains("<AnalysisLevel>", StringComparison.OrdinalIgnoreCase);
        bool hasFerrous = combined.Contains("Ferrous", StringComparison.Ordinal);

        var sb = new StringBuilder();
        var checks = new List<AuditCheck>
        {
            new("Nullable", hasNullable ? "PASS" : "FAIL", "Nullable reference types enabled (<Nullable>enable</Nullable>)"),
            new("TreatWarningsAsErrors", hasTreatWarnings ? "PASS" : "FAIL", "Warnings treated as errors (<TreatWarningsAsErrors>true</TreatWarningsAsErrors>)"),
            new("AnalysisLevel", hasAnalysisLevel ? "PASS" : "WARN", "Roslyn AnalysisLevel configured"),
            new("FerrousReferenced", hasFerrous ? "PASS" : "WARN", "Ferrous package referenced"),
        };

        sb.AppendLine(CultureInfo.InvariantCulture, $"Ferrous Audit ({xmlFiles.Count} project/props files scanned):");
        foreach (AuditCheck check in checks)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  [{check.Status}] {check.Message}");
        }

        bool failed = !hasNullable || !hasTreatWarnings;
        var suppressions = new List<SuppressionFinding>();
        failed |= RunOptionalAudits(args, dir, xmlFiles, combined, checks, suppressions, sb);

        string? format = CliHelpers.GetOptionValue(args, "--format");
        string output = format?.ToLowerInvariant() switch
        {
            "json" => SuppressionAuditor.FormatJson(xmlFiles.Count, !failed, checks, suppressions),
            "sarif" => SuppressionAuditor.FormatSarif(checks, suppressions),
            _ => sb.ToString().TrimEnd(),
        };

        return failed
            ? Result.Err<string, string>(output)
            : Result.Ok<string, string>(output);
    }

    private static bool RunOptionalAudits(
        string[] args,
        string dir,
        List<string> xmlFiles,
        string combined,
        List<AuditCheck> checks,
        List<SuppressionFinding> suppressions,
        StringBuilder sb)
    {
        bool failed = false;

        if (HasFlag(args, "--suppressions"))
        {
            failed |= AuditSuppressions(dir, checks, suppressions, sb);
        }

        bool checkPackages = HasFlag(args, "--packages");
        string? allowLicensesRaw = CliHelpers.GetOptionValue(args, "--allow-licenses");
        if (checkPackages || allowLicensesRaw is not null)
        {
            failed |= AuditPackages(dir, xmlFiles, allowLicensesRaw, sb);
        }

        if (HasFlag(args, "--lockfile"))
        {
            failed |= AuditLockfile(dir, combined, sb);
        }

        if (HasFlag(args, "--semver"))
        {
            failed |= AuditSemVer(combined, sb);
        }

        if (HasFlag(args, "--aot"))
        {
            failed |= AuditAot(combined, sb);
        }

        if (HasFlag(args, "--cve"))
        {
            failed |= AuditVulnerablePackages(dir, sb);
        }

        return failed;
    }

    private static bool AuditSuppressions(
        string dir,
        List<AuditCheck> checks,
        List<SuppressionFinding> suppressions,
        StringBuilder sb)
    {
        List<SuppressionFinding> found = SuppressionAuditor.ScanDirectory(dir);
        suppressions.AddRange(found);
        if (found.Count == 0)
        {
            const string passMsg = "No unjustified FE* suppressions found";
            checks.Add(new AuditCheck("Suppressions", "PASS", passMsg));
            sb.AppendLine(CultureInfo.InvariantCulture, $"  [PASS] {passMsg}");
            return false;
        }

        string failMsg = $"Found {found.Count} unjustified FE* suppression(s)";
        checks.Add(new AuditCheck("Suppressions", "FAIL", failMsg));
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [FAIL] {failMsg}:");
        foreach (SuppressionFinding f in found.Take(20))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"    - {f.FilePath}:{f.Line}: {f.Kind} ({f.Snippet})");
        }

        return true;
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
    }

    private static bool AuditLockfile(string dir, string combined, StringBuilder sb)
    {
        bool hasSetting = combined.Contains("<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>", StringComparison.OrdinalIgnoreCase);
        bool hasLockFile = Directory.EnumerateFiles(dir, "packages.lock.json", SearchOption.AllDirectories)
            .Any(static p => !CliHelpers.IsBuildArtifactPath(p));

        bool ok = hasSetting && hasLockFile;
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasSetting ? "PASS" : "FAIL")}] Lockfile restore enabled (<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasLockFile ? "PASS" : "FAIL")}] packages.lock.json present");
        return !ok;
    }

    private static bool AuditSemVer(string combined, StringBuilder sb)
    {
        bool hasValidation = combined.Contains("<EnablePackageValidation>true</EnablePackageValidation>", StringComparison.OrdinalIgnoreCase);
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasValidation ? "PASS" : "FAIL")}] Package SemVer validation enabled (<EnablePackageValidation>true</EnablePackageValidation>)");
        return !hasValidation;
    }

    private static bool AuditAot(string combined, StringBuilder sb)
    {
        bool hasAot = combined.Contains("<IsAotCompatible>true</IsAotCompatible>", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("<PublishAot>true</PublishAot>", StringComparison.OrdinalIgnoreCase);
        bool hasTrim = combined.Contains("<IsTrimmable>true</IsTrimmable>", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("<PublishTrimmed>true</PublishTrimmed>", StringComparison.OrdinalIgnoreCase);

        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasAot ? "PASS" : "FAIL")}] NativeAOT compatibility enabled (<IsAotCompatible> or <PublishAot>)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasTrim ? "PASS" : "FAIL")}] Trimming compatibility enabled (<IsTrimmable> or <PublishTrimmed>)");
        return !hasAot || !hasTrim;
    }

    private static bool AuditVulnerablePackages(string dir, StringBuilder sb)
    {
        var psi = new ProcessStartInfo("dotnet", "list package --vulnerable --deprecated")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using Process? process = Process.Start(psi);
        if (process is null)
        {
            sb.AppendLine("  [FAIL] Failed to run 'dotnet list package --vulnerable --deprecated'");
            return true;
        }

        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        bool hasVuln = stdout.Contains("has the following vulnerable packages", StringComparison.OrdinalIgnoreCase);
        bool hasDeprecated = stdout.Contains("has the following deprecated packages", StringComparison.OrdinalIgnoreCase);
        bool failed = process.ExitCode != 0 || hasVuln || hasDeprecated;

        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(failed ? "FAIL" : "PASS")}] NuGet CVE & deprecation check (dotnet list package --vulnerable --deprecated)");
        return failed;
    }

    private static bool AuditPackages(
        string dir,
        List<string> xmlFiles,
        string? allowLicensesRaw,
        StringBuilder sb)
    {
        HashSet<string>? allowedLicenses = allowLicensesRaw is not null
            ? new HashSet<string>(
                allowLicensesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase)
            : null;

        List<string> packageFiles = [.. xmlFiles
            .Concat(Directory.EnumerateFiles(dir, "Directory.Packages.props", SearchOption.AllDirectories)
                .Where(static p => !CliHelpers.IsBuildArtifactPath(p)))];

        int pkgCount = 0;
        var floating = new List<string>();
        var disallowedLicenses = new List<string>();

        foreach (string file in packageFiles)
        {
            XDocument doc = XDocument.Load(file);
            foreach (XElement elem in doc.Descendants())
            {
                if (elem.Name.LocalName is "PackageReference" or "PackageVersion")
                {
                    string? pkgId = elem.Attribute("Include")?.Value;
                    string? pkgVer = elem.Attribute("Version")?.Value;
                    if (string.IsNullOrEmpty(pkgId))
                    {
                        continue;
                    }

                    pkgCount++;
                    if (pkgVer is not null && pkgVer.Contains('*', StringComparison.Ordinal))
                    {
                        floating.Add($"{pkgId} ({pkgVer})");
                    }
                }
                else if (allowedLicenses is not null && elem.Name.LocalName == "PackageLicenseExpression")
                {
                    string lic = elem.Value.Trim();
                    if (!string.IsNullOrEmpty(lic) && !allowedLicenses.Contains(lic))
                    {
                        disallowedLicenses.Add($"{Path.GetFileName(file)}: {lic}");
                    }
                }
            }
        }

        bool failed = false;
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [PASS] Packages audited ({pkgCount} package references scanned)");
        if (floating.Count > 0)
        {
            failed = true;
            sb.AppendLine(CultureInfo.InvariantCulture, $"  [FAIL] Floating package versions found: {string.Join(", ", floating)}");
        }
        else
        {
            sb.AppendLine("  [PASS] All package versions are pinned (no '*' floating versions)");
        }

        if (allowedLicenses is not null)
        {
            if (disallowedLicenses.Count > 0)
            {
                failed = true;
                sb.AppendLine(CultureInfo.InvariantCulture, $"  [FAIL] Disallowed SPDX license(s): {string.Join(", ", disallowedLicenses)}");
            }
            else
            {
                sb.AppendLine("  [PASS] SPDX license allowlist satisfied");
            }
        }

        return failed;
    }
}
