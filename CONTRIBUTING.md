# Contributing

Thanks for your interest in improving sql-login-syncer.

## Prerequisites

- .NET 8.0 SDK
- A SQL Server instance (any edition, 2016 or later) for manual testing

## Branch model

- `main` is the release branch.
- `dev` is the integration branch.  Base feature work on `dev` using `feature/xxx` or `fix/xxx` branches, and target pull requests at `dev`.

## Coding standards

- C# with nullable reference types enabled; keep the single-file structure unless a change genuinely needs new files.
- No new dependencies without prior discussion - the dependency footprint is deliberately minimal.
- Build must be clean: `dotnet build -c Release` with 0 warnings, 0 errors.  NuGetAudit runs on restore and fails the build on any known-vulnerable package.

## Pull request expectations

- One logical change per PR.
- Describe how the change was tested (instance versions, scenario).
- Update `README.md` if user-visible behavior changes, and `THIRD-PARTY-NOTICES.md` if dependencies change.
