using Ferrous.Testing;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class V300BorrowInterproceduralTests
{
    [Fact]
    public void BorrowedParameter_PassedToEscapingHelper_ReportsFE0203_ReadOnlyHelperIsClean()
    {
        const string code = """
            using System;
            using Ferrous;

            public sealed class Cache
            {
                private string? _saved;
                private Action? _callback;

                private void SaveToField(string s) => _saved = s;
                private void CaptureInClosure(string s) => _callback = () => _ = s.Length;
                private int ReadLength(string s) => s.Length;

                public int Process([Borrow] string text)
                {
                    SaveToField([|text|]);
                    CaptureInClosure([|text|]);
                    return ReadLength(text);
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.BorrowEscape);
    }
}
