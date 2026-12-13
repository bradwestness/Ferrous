namespace Ferrous.Tool.Commands;

internal static class CheckPathNormalizer
{
    public static (string FilePath, string? RawAbsolutePath) ResolveDiagnosticPath(
        string? stampedRelativePath,
        string? uri,
        string normalizedBaseDir,
        bool isBaseline)
    {
        if (!string.IsNullOrWhiteSpace(stampedRelativePath))
        {
            string normalizedStamped = StripLeadingCurrentDir(NormalizeSlashes(stampedRelativePath));
            string? fallbackPath = !string.IsNullOrWhiteSpace(uri) && TryExtractAbsolutePath(uri) is { } abs
                ? NormalizeSlashes(abs)
                : normalizedStamped;
            return (normalizedStamped, fallbackPath);
        }

        if (string.IsNullOrWhiteSpace(uri))
        {
            return (string.Empty, null);
        }

        string? localAbsPath = TryExtractAbsolutePath(uri);
        if (localAbsPath is null)
        {
            string normalizedRelative = StripLeadingCurrentDir(NormalizeSlashes(SafeUnescapeUri(uri)));
            return (normalizedRelative, isBaseline ? normalizedRelative : null);
        }

        string normalizedAbs = NormalizeSlashes(localAbsPath);
        if (!isBaseline)
        {
            string relative = NormalizeSlashes(Path.GetRelativePath(normalizedBaseDir, normalizedAbs));
            return (relative, normalizedAbs);
        }

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string basePrefix = normalizedBaseDir.EndsWith('/') ? normalizedBaseDir : normalizedBaseDir + "/";
        if (normalizedAbs.StartsWith(basePrefix, pathComparison))
        {
            return (normalizedAbs[basePrefix.Length..], normalizedAbs);
        }

        return (normalizedAbs, normalizedAbs);
    }

    public static string NormalizeBaseDir(string baseDir)
        => NormalizeSlashes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir)));

    public static string NormalizeSlashes(string path)
        => path.Replace('\\', '/');

    public static string StripRelativeLeadingSegments(string path)
    {
        string normalized = NormalizeSlashes(path);
        while (normalized.StartsWith("./", StringComparison.Ordinal) ||
               normalized.StartsWith("../", StringComparison.Ordinal))
        {
            normalized = normalized.StartsWith("./", StringComparison.Ordinal)
                ? normalized[2..]
                : normalized[3..];
        }

        return normalized.TrimStart('/');
    }

    public static string ExtractFileName(string normalizedPath)
    {
        int slash = normalizedPath.LastIndexOf('/');
        return slash >= 0 ? normalizedPath[(slash + 1)..] : normalizedPath;
    }

    public static bool IsPathSuffixMatch(string rawAbsolutePath, string currentRelativePath)
    {
        if (string.IsNullOrEmpty(rawAbsolutePath) || string.IsNullOrEmpty(currentRelativePath))
        {
            return false;
        }

        string normRaw = NormalizeSlashes(rawAbsolutePath);
        string suffix = StripRelativeLeadingSegments(currentRelativePath);
        if (string.IsNullOrEmpty(suffix))
        {
            return false;
        }

        return IsSegmentBoundarySuffix(normRaw, suffix) ||
               IsSegmentBoundarySuffix(suffix, StripRelativeLeadingSegments(normRaw));
    }

    public static int CountCommonTrailingSegments(string pathA, string pathB)
    {
        string[] segsA = StripRelativeLeadingSegments(pathA).Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] segsB = StripRelativeLeadingSegments(pathB).Split('/', StringSplitOptions.RemoveEmptyEntries);
        int matches = 0;
        int ia = segsA.Length - 1;
        int ib = segsB.Length - 1;
        while (ia >= 0 && ib >= 0 && segsA[ia].Equals(segsB[ib], StringComparison.OrdinalIgnoreCase))
        {
            matches++;
            ia--;
            ib--;
        }

        return matches;
    }

    public static int CountPathSegments(string normalizedPath)
        => normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;

    private static bool IsSegmentBoundarySuffix(string fullPath, string suffix)
    {
        if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(suffix))
        {
            return false;
        }

        if (fullPath.Equals(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return fullPath.Length > suffix.Length &&
               fullPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
               fullPath[fullPath.Length - suffix.Length - 1] == '/';
    }

    private static string? TryExtractAbsolutePath(string uri)
    {
        if (uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) &&
            parsed.IsFile)
        {
            return parsed.LocalPath;
        }

        if (Path.IsPathRooted(uri) || IsWindowsDriveOrUncPath(uri))
        {
            return uri;
        }

        return null;
    }

    private static bool IsWindowsDriveOrUncPath(string path)
        => (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/')) ||
           path.StartsWith(@"\\", StringComparison.Ordinal);

    private static string SafeUnescapeUri(string value)
        => value.Contains('%', StringComparison.Ordinal) ? Uri.UnescapeDataString(value) : value;

    private static string StripLeadingCurrentDir(string path)
    {
        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        return path;
    }
}
