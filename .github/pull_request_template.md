## Summary

<!-- Briefly describe what this PR changes and why. -->

## Related Issues

<!-- e.g., Closes #123 -->

## Checklist

- [ ] `dotnet format --verify-no-changes` passes
- [ ] `dotnet build -c Release` succeeds with 0 warnings across `net10.0` and `net11.0`
- [ ] `dotnet test -c Release` passes and maintains >= 90% per-package line coverage
- [ ] No unnecessary third-party dependencies added to `src/`
- [ ] Public APIs have XML doc comments and `docs/` / `CHANGELOG.md` (`## [Unreleased]`) are updated if applicable
