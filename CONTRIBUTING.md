# Contributing

KanbanFlow is a single-developer project. Issues use the templates under
[`.github/ISSUE_TEMPLATE/`](.github/ISSUE_TEMPLATE). Pull requests follow
[`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md).

## Local gate

Run the local gate before pushing:

```powershell
pwsh -NoProfile -File ./scripts/verify.ps1
```

That script restores, builds with warnings as errors, runs the xUnit suite, and
treats `dotnet format` as advisory. On Linux the four cases listed below still
fail in a full local run; CI excludes only those four.

## GitHub Actions

[`.github/workflows/ci.yml`](.github/workflows/ci.yml) runs on every pull request
and on every push to `master`.

| Check | What it does |
|---|---|
| **`build-and-test`** | `ubuntu-latest`, .NET 10 SDK (`10.0.x`; both projects target `net10.0`, and the repo has no `global.json`), NuGet cache keyed on `**/*.csproj`, `dotnet restore`, Release build with `-warnaserror`, then `dotnet test` with the Linux filter below. Job timeout 30 minutes. |
| **`gitleaks`** | Secret scan with `gitleaks/gitleaks-action@v3`, then a checksum-verified gitleaks CLI 8.30.1 scan of the full event range (`base.sha..head.sha` on PRs). The action lists PR commits without pagination, so the CLI step is the completeness gate for PRs with more than 30 commits. The CLI is invoked as `/usr/local/bin/gitleaks` because the action prepends its own binary directory to `PATH`. This repository is owned by a personal account, so the action needs only the automatic `GITHUB_TOKEN`. No `GITLEAKS_LICENSE` secret is configured. Job timeout 10 minutes. |

Concurrency cancels in-progress runs for the same workflow and pull request (or
ref). Workflow permissions are `contents: read` (gitleaks also has
`pull-requests: read`).

### Branch protection

Ask the owner to require the **`build-and-test`** check on `master`. This change
does not edit repository settings. `gitleaks` is useful as an additional check
and is not a substitute for `build-and-test`.

If `build-and-test` never appears on a pull request, enable GitHub Actions for
this repository (Settings → Actions → General). This repository has never run a
`pull_request` workflow; only GitHub's dynamic Copilot and Dependabot workflows
are currently registered.

## Linux-only known failures

These four tests fail on Linux (including GitHub-hosted `ubuntu-latest`) for
host filesystem reasons. They pass on Windows. Each is tagged
`[Trait("Category", "LinuxKnownFailure")]`. CI runs:

```bash
dotnet test KanbanFlow.slnx --no-build -c Release --filter "Category!=LinuxKnownFailure"
```

| Test | Why it fails on Linux |
|---|---|
| `DbPathResolverTests.Probe_CaseSensitiveComparer_KeepsCandidatesDifferingOnlyByCase` | The helper uppercases `Path.GetTempPath()`. When temp lives under `/tmp`, the sibling path becomes `/TMP/...`, and `Directory.CreateDirectory` fails with `Access to the path '/TMP' is denied.` |
| `DbPathResolverTests.Probe_CaseInsensitiveComparer_CollapsesCandidatesDifferingOnlyByCase` | Same helper and the same `/TMP` failure. |
| `DbPathResolverTests.Resolution_CarriesTheCopySignature_WhenTheBoardWasRestoredFromASeed` | This Linux filesystem reports no creation time independent of last-write. Backdating last-write also moves creation, so the copy signature cannot be observed. The test asserts that precondition and goes red on purpose. |
| `AdminHealthEndpointTests.Health_ReportsDegraded_WhenTheBoardWasLastWrittenBeforeItWasCreated` | Same creation-time precondition, at `/api/admin/health`. |

Do not add other tests to this trait. Repairing these four is follow-up work:
create case-variant directories under a writable mixed-case parent, and decide
how the copy-signature cases should behave on filesystems without an independent
birth time.

A fifth failure on 2027-01-01, `MailEndpointsTests.AiReadingEndpoints_ReadStoreAndVersionThePrompt`,
was a fixture date (`SampleMail.BaseDate` = 2026-12-01) falling outside the
30-day AI reread window. That case now imports a message dated now; it is not
excluded.

## Other conventions

Schema changes are additive `Ensure*` startup patchers, not EF migrations. Board
mutations go through domain services or `SaveChangesWithAuditAsync`. Open access
is intentional. Preserve full authored text. See [`AGENTS.md`](AGENTS.md).
