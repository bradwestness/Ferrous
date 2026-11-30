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
        sb.AppendLine(CultureInfo.InvariantCulture, $"Ferrous Audit ({xmlFiles.Count} project/props files scanned):");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasNullable ? "PASS" : "FAIL")}] Nullable reference types enabled (<Nullable>enable</Nullable>)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasTreatWarnings ? "PASS" : "FAIL")}] Warnings treated as errors (<TreatWarningsAsErrors>true</TreatWarningsAsErrors>)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasAnalysisLevel ? "PASS" : "WARN")}] Roslyn AnalysisLevel configured");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasFerrous ? "PASS" : "WARN")}] Ferrous package referenced");

        bool failed = !hasNullable || !hasTreatWarnings;
        failed |= RunOptionalAudits(args, dir, xmlFiles, combined, sb);

        return failed
            ? Result.Err<string, string>(sb.ToString().TrimEnd())
            : Result.Ok<string, string>(sb.ToString().TrimEnd());
    }

    private static bool RunOptionalAudits(
        string[] args,
        string dir,
        List<string> xmlFiles,
        string combined,
        StringBuilder sb)
    {
        bool failed = false;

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
