using System.Text;

namespace Ferrous.Tool.Commands;

internal static class CheckBaselineMatcher
{
    public static BaselineComparison Compare(
        string baselinePath,
        IReadOnlyList<CheckDiagnostic> baselineDiagnostics,
        IReadOnlyList<CheckDiagnostic> currentDiagnostics,
        int runCount)
    {
        var exactBuckets = new Dictionary<ExactKey, Queue<int>>();
        var relaxedBuckets = new Dictionary<RelaxedKey, Queue<int>>();
        var foreignBuckets = new Dictionary<ForeignKey, List<int>>();

        for (int i = 0; i < baselineDiagnostics.Count; i++)
        {
            CheckDiagnostic item = baselineDiagnostics[i];
            string normalizedMsg = NormalizeFingerprintMessage(item.Message);
            string normPath = item.FilePath.ToUpperInvariant();
            string normRule = item.RuleId.ToUpperInvariant();
            string normTfm = item.TargetFramework.ToUpperInvariant();

            EnqueueBucket(exactBuckets, new ExactKey(normRule, normTfm, normPath, normalizedMsg, item.Line), i);
            EnqueueBucket(relaxedBuckets, new RelaxedKey(normRule, normTfm, normPath, normalizedMsg), i);

            string fallbackPath = !string.IsNullOrEmpty(item.RawAbsolutePath) ? item.RawAbsolutePath : item.FilePath;
            if (!string.IsNullOrEmpty(fallbackPath))
            {
                string fileName = CheckPathNormalizer.ExtractFileName(CheckPathNormalizer.NormalizeSlashes(fallbackPath)).ToUpperInvariant();
                var foreignKey = new ForeignKey(normRule, fileName, normalizedMsg);
                if (!foreignBuckets.TryGetValue(foreignKey, out List<int>? list))
                {
                    list = [];
                    foreignBuckets[foreignKey] = list;
                }

                list.Add(i);
            }
        }

        bool[] baselineMatched = new bool[baselineDiagnostics.Count];
        bool[] currentMatched = new bool[currentDiagnostics.Count];

        // Pass 1a: exact (rule, tfm, path, msg, line) match for all current diagnostics.
        RunExactBucketPass(currentDiagnostics, exactBuckets, baselineMatched, currentMatched);

        // Pass 1b: foreign/cross-directory exact-line suffix match, most-specific current paths first.
        RunForeignPass(currentDiagnostics, baselineDiagnostics, foreignBuckets, baselineMatched, currentMatched, matchLine: true);

        // Pass 2a: line-shift-tolerant (rule, tfm, path, msg) match for remaining current diagnostics.
        RunRelaxedBucketPass(currentDiagnostics, relaxedBuckets, baselineMatched, currentMatched);

        // Pass 2b: foreign/cross-directory line-shift-tolerant suffix match, most-specific current paths first.
        RunForeignPass(currentDiagnostics, baselineDiagnostics, foreignBuckets, baselineMatched, currentMatched, matchLine: false);

        var newDiagnostics = new List<CheckDiagnostic>();
        for (int i = 0; i < currentDiagnostics.Count; i++)
        {
            if (!currentMatched[i])
            {
                newDiagnostics.Add(currentDiagnostics[i]);
            }
        }

        int baselinedCount = currentDiagnostics.Count - newDiagnostics.Count;
        int resolvedCount = baselineDiagnostics.Count - baselinedCount;
        CheckSummary newSummary = CheckReportFormatter.BuildSummary(newDiagnostics, runCount);

        return new BaselineComparison(
            BaselinePath: baselinePath,
            BaselineTotal: baselineDiagnostics.Count,
            BaselinedCount: baselinedCount,
            ResolvedCount: resolvedCount,
            NewDiagnostics: newDiagnostics,
            NewSummary: newSummary);
    }

    internal static string NormalizeFingerprintMessage(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(message.Length);
        int i = 0;
        while (i < message.Length)
        {
            if (IsLineTokenAt(message, i, out int digitsEnd))
            {
                sb.Append("line <N>");
                i = digitsEnd;
                continue;
            }

            sb.Append(message[i]);
            i++;
        }

        return sb.ToString().Trim();
    }

    internal static bool IsPathSuffixMatch(string rawAbsolutePath, string currentRelativePath)
        => CheckPathNormalizer.IsPathSuffixMatch(rawAbsolutePath, currentRelativePath);

    private static void RunExactBucketPass(
        IReadOnlyList<CheckDiagnostic> currentDiagnostics,
        Dictionary<ExactKey, Queue<int>> exactBuckets,
        bool[] baselineMatched,
        bool[] currentMatched)
    {
        for (int i = 0; i < currentDiagnostics.Count; i++)
        {
            CheckDiagnostic cur = currentDiagnostics[i];
            string normalizedMsg = NormalizeFingerprintMessage(cur.Message);
            string normPath = cur.FilePath.ToUpperInvariant();
            string normRule = cur.RuleId.ToUpperInvariant();
            string normTfm = cur.TargetFramework.ToUpperInvariant();

            if (TryClaimFromQueue(exactBuckets, new ExactKey(normRule, normTfm, normPath, normalizedMsg, cur.Line), baselineMatched) ||
                (!string.IsNullOrEmpty(normTfm) &&
                 TryClaimFromQueue(exactBuckets, new ExactKey(normRule, string.Empty, normPath, normalizedMsg, cur.Line), baselineMatched)))
            {
                currentMatched[i] = true;
            }
        }
    }

    private static void RunRelaxedBucketPass(
        IReadOnlyList<CheckDiagnostic> currentDiagnostics,
        Dictionary<RelaxedKey, Queue<int>> relaxedBuckets,
        bool[] baselineMatched,
        bool[] currentMatched)
    {
        for (int i = 0; i < currentDiagnostics.Count; i++)
        {
            if (currentMatched[i])
            {
                continue;
            }

            CheckDiagnostic cur = currentDiagnostics[i];
            string normalizedMsg = NormalizeFingerprintMessage(cur.Message);
            string normPath = cur.FilePath.ToUpperInvariant();
            string normRule = cur.RuleId.ToUpperInvariant();
            string normTfm = cur.TargetFramework.ToUpperInvariant();

            if (TryClaimFromQueue(relaxedBuckets, new RelaxedKey(normRule, normTfm, normPath, normalizedMsg), baselineMatched) ||
                (!string.IsNullOrEmpty(normTfm) &&
                 TryClaimFromQueue(relaxedBuckets, new RelaxedKey(normRule, string.Empty, normPath, normalizedMsg), baselineMatched)))
            {
                currentMatched[i] = true;
            }
        }
    }

    private static void RunForeignPass(
        IReadOnlyList<CheckDiagnostic> currentDiagnostics,
        IReadOnlyList<CheckDiagnostic> baselineDiagnostics,
        Dictionary<ForeignKey, List<int>> foreignBuckets,
        bool[] baselineMatched,
        bool[] currentMatched,
        bool matchLine)
    {
        List<int> unmatchedOrder = [.. Enumerable.Range(0, currentDiagnostics.Count)
            .Where(i => !currentMatched[i])
            .OrderByDescending(i => CheckPathNormalizer.CountPathSegments(CheckPathNormalizer.StripRelativeLeadingSegments(currentDiagnostics[i].FilePath)))];

        foreach (int i in unmatchedOrder)
        {
            CheckDiagnostic cur = currentDiagnostics[i];
            string normalizedMsg = NormalizeFingerprintMessage(cur.Message);
            string normRule = cur.RuleId.ToUpperInvariant();

            if (TryClaimBestForeign(
                    foreignBuckets,
                    baselineDiagnostics,
                    baselineMatched,
                    normRule,
                    normalizedMsg,
                    cur,
                    matchLine ? cur.Line : null))
            {
                currentMatched[i] = true;
            }
        }
    }

    private static bool TryClaimBestForeign(
        Dictionary<ForeignKey, List<int>> foreignBuckets,
        IReadOnlyList<CheckDiagnostic> baselineDiagnostics,
        bool[] baselineMatched,
        string normRule,
        string normalizedMsg,
        CheckDiagnostic cur,
        int? requiredLine)
    {
        string currentFullPath = CheckPathNormalizer.NormalizeSlashes(!string.IsNullOrEmpty(cur.RawAbsolutePath) ? cur.RawAbsolutePath : cur.FilePath);
        string fileName = CheckPathNormalizer.ExtractFileName(currentFullPath).ToUpperInvariant();
        if (!foreignBuckets.TryGetValue(new ForeignKey(normRule, fileName, normalizedMsg), out List<int>? candidates))
        {
            return false;
        }

        int bestIdx = -1;
        int bestScore = -1;

        foreach (int idx in candidates)
        {
            if (baselineMatched[idx])
            {
                continue;
            }

            CheckDiagnostic candidate = baselineDiagnostics[idx];
            if (requiredLine.HasValue && candidate.Line != requiredLine.Value)
            {
                continue;
            }

            if (!IsCompatibleTargetFramework(candidate.TargetFramework, cur.TargetFramework))
            {
                continue;
            }

            string candidatePath = CheckPathNormalizer.NormalizeSlashes(!string.IsNullOrEmpty(candidate.RawAbsolutePath) ? candidate.RawAbsolutePath : candidate.FilePath);
            if (!CheckPathNormalizer.IsPathSuffixMatch(candidatePath, cur.FilePath) &&
                !CheckPathNormalizer.IsPathSuffixMatch(currentFullPath, candidate.FilePath))
            {
                continue;
            }

            int score = CheckPathNormalizer.CountCommonTrailingSegments(candidatePath, currentFullPath) * 4;
            if (!string.IsNullOrEmpty(candidate.TargetFramework) &&
                candidate.TargetFramework.Equals(cur.TargetFramework, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }

            if (!string.IsNullOrEmpty(candidate.Project) &&
                !candidate.Project.Equals("unknown", StringComparison.OrdinalIgnoreCase) &&
                candidate.Project.Equals(cur.Project, StringComparison.OrdinalIgnoreCase))
            {
                score += 1;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = idx;
            }
        }

        if (bestIdx >= 0)
        {
            baselineMatched[bestIdx] = true;
            return true;
        }

        return false;
    }

    private static bool IsCompatibleTargetFramework(string baselineTfm, string currentTfm)
        => string.IsNullOrEmpty(baselineTfm) ||
           string.IsNullOrEmpty(currentTfm) ||
           baselineTfm.Equals(currentTfm, StringComparison.OrdinalIgnoreCase);

    private static bool IsLineTokenAt(string text, int index, out int digitsEnd)
    {
        digitsEnd = index;
        if (index + 5 > text.Length || (index > 0 && char.IsLetterOrDigit(text[index - 1])))
        {
            return false;
        }

        if (!text.AsSpan(index, 4).Equals("line", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int pos = index + 4;
        if (pos >= text.Length || !char.IsWhiteSpace(text[pos]))
        {
            return false;
        }

        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
        {
            pos++;
        }

        int digitStart = pos;
        while (pos < text.Length && char.IsAsciiDigit(text[pos]))
        {
            pos++;
        }

        if (pos == digitStart || (pos < text.Length && char.IsLetterOrDigit(text[pos])))
        {
            return false;
        }

        digitsEnd = pos;
        return true;
    }

    private static void EnqueueBucket<TKey>(Dictionary<TKey, Queue<int>> buckets, TKey key, int index)
        where TKey : notnull
    {
        if (!buckets.TryGetValue(key, out Queue<int>? queue))
        {
            queue = new Queue<int>();
            buckets[key] = queue;
        }

        queue.Enqueue(index);
    }

    private static bool TryClaimFromQueue<TKey>(
        Dictionary<TKey, Queue<int>> buckets,
        TKey key,
        bool[] baselineMatched)
        where TKey : notnull
    {
        if (!buckets.TryGetValue(key, out Queue<int>? queue))
        {
            return false;
        }

        while (queue.Count > 0)
        {
            int idx = queue.Dequeue();
            if (!baselineMatched[idx])
            {
                baselineMatched[idx] = true;
                return true;
            }
        }

        return false;
    }

    private readonly record struct ExactKey(string RuleId, string TargetFramework, string Path, string Message, int Line);

    private readonly record struct RelaxedKey(string RuleId, string TargetFramework, string Path, string Message);

    private readonly record struct ForeignKey(string RuleId, string FileName, string Message);
}
