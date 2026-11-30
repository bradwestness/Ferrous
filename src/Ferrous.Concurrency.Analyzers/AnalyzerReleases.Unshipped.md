; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
FE0500 | Concurrency | Warning | ConcurrencyAnalyzer
FE0501 | Concurrency | Warning | ConcurrencyAnalyzer
FE0502 | Concurrency | Warning | LockAcrossAwaitAnalyzer
FE0503 | Concurrency | Warning | DetachedTaskAnalyzer
FE0504 | Concurrency | Warning | DisposedBeforeAwaitAnalyzer
FE0505 | Concurrency | Warning | LockOrderDeadlockAnalyzer
FE0506 | Concurrency | Warning | CancellationPropagationAnalyzer
FE0507 | Concurrency | Warning | ValueTaskSafetyAnalyzer
FE0508 | Concurrency | Warning | UncancellableAsyncLoopAnalyzer
