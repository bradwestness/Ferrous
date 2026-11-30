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

        bool checkPackages = args.Any(static a => a.Equals("--packages", StringComparison.OrdinalIgnoreCase));
        string? allowLicensesRaw = CliHelpers.GetOptionValue(args, "--allow-licenses");
        bool packageAuditFailed = (checkPackages || allowLicensesRaw is not null)
            && AuditPackages(dir, xmlFiles, allowLicensesRaw, sb);

        if (!hasNullable || !hasTreatWarnings || packageAuditFailed)
        {
            return Result.Err<string, string>(sb.ToString().TrimEnd());
        }

        return Result.Ok<string, string>(sb.ToString().TrimEnd());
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
