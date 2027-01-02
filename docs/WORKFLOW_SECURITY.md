# Workflow Security

## Overview

This document describes the security measures implemented in the GitHub Actions workflows for this repository, particularly focusing on the PR validation workflow (`.github/workflows/pr.yaml`).

## Security Architecture

### 1. PR code runs without privileges

`pr.yaml` runs on `pull_request` (and on pushes to `main`). It builds and tests the PR's own code with the PR's own copies of the workflow and of every analyzer and config file, so a PR is checked as it will merge. That is safe because there is nothing for untrusted code to reach:

- `permissions: contents: read` for the whole workflow. GitHub also gives a fork's `pull_request` run a read-only token and no secrets, and no job uses a secret.
- The only write scope, `security-events: write`, is on `inspectcode-upload`, a job that downloads a SARIF artifact and never checks out PR code.
- Every checkout sets `persist-credentials: false`, so the token is not left in git config. This does not stop a step from using `GITHUB_TOKEN` when the workflow passes it in.

### 2. A PR cannot quietly weaken its own checks

Because the PR's own config is what runs, a PR could loosen a gate and pass it in the same change. `.github/workflows/protected-files.yaml` (check name `Protected Files Guard`) prevents that:

- It runs on `pull_request_target`, so its definition always comes from `main`. It never checks out or executes anything from the PR: it reads the list of changed files through the API.
- No protected file changed: it passes.
- Only protected files changed: it passes with a notice. A maintainer reviews the diff, which is the change that decides what later PRs are checked against.
- Protected files together with anything else: it fails. The PR has to be split.
- Dependabot is exempt: its bumps to protected files such as `Directory.Build.props` are legitimate.

The protected files are listed in the `case` statement of that workflow: the workflows, the analyzer and build config, the coverage and gitleaks config, the tool manifest, the license-audit policy, and the scripts CI runs.

The guard is not a required check yet, so a red guard does not block the merge button ([#796](https://github.com/Chris-Wolfgang/Etl-DbClient/issues/796)).

### 3. Files that are still taken from `main`

`license-audit.yaml` reads its policy files (`.github/license-audit/*.json`) from `main` on pull requests and fails closed if it cannot, so a PR cannot allow a license for its own audit.

## Attack Scenarios

| Attack | What stops it |
|---|---|
| A PR edits `pr.yaml`, `.editorconfig`, `BannedSymbols.txt` or another gate together with code | `Protected Files Guard` fails the PR |
| A PR contains code that looks for credentials | Read-only token, no secrets, `persist-credentials: false` |
| A PR forges or dismisses code-scanning alerts | The jobs that build PR code have no `security-events` scope |

## Maintenance

### Changing a protected file

1. Put the protected files in a PR of their own. The guard passes it as configuration-only, and `pr.yaml` runs with the new configuration.
2. Merge it on review, then bring `main` into the PR that needs it.

Relaxing a rule and adding the code that needs the relaxed rule therefore takes two PRs. That is deliberate.

### Protecting another file

Add its path to the `case` statement in `protected-files.yaml`, and to the list in `.github/copilot-instructions.md`.

## OSSF Scorecard

`.github/workflows/scorecard.yaml` runs the OpenSSF Scorecard on a weekly schedule + on push to `main`. It scores repository *configuration* (branch protection, pinned dependencies, dangerous-workflow patterns, permission scoping, ...) against ~20 best practices and publishes SARIF to the Security tab.

- **Public dashboard**: https://scorecard.dev/viewer/?uri=github.com/Chris-Wolfgang/Etl-DbClient (badge in README.md).
- **Baseline**: not yet recorded. Results have not been reaching scorecard.dev (see [#525](https://github.com/Chris-Wolfgang/Etl-DbClient/issues/525)); record the first published score and any intentionally accepted findings here once they do.
- **Score floor**: **7.5**. If a scheduled or push run drops the score below 7.5:
  1. The maintainer investigates the specific check(s) that regressed.
  2. If the regression is intentional (e.g. a new third-party action we accept without SHA-pin), add it to the accepted-findings list here with a one-line rationale, and note the score-floor drop in the next CHANGELOG entry.
  3. If unintentional, fix and re-run — do not lower the floor.
- **Related**: Complementary to CodeQL (source code SAST) and `zizmor` / `actionlint` (workflow YAML security). Refs [#152](https://github.com/Chris-Wolfgang/Etl-DbClient/issues/152).

## Workflow YAML audit — zizmor + actionlint

`.github/workflows/actions-audit.yaml` runs on every PR (not path-filtered, so its jobs can be required checks), on every push to `main`, and on manual dispatch. Two tools, complementary rule sets:

- **[zizmor](https://github.com/zizmorcore/zizmor)** — security-focused static analysis. Catches untrusted-input injection into `run:` blocks, missing / overly-permissive `permissions:` blocks, secret leaks via expression-context expansion, third-party actions unpinned by SHA. Publishes SARIF to Code Scanning (category: `zizmor`). Gate: high-severity findings (SARIF level `error`) fail the job; medium/low surface in Code Scanning without blocking.
- **[actionlint](https://github.com/rhysd/actionlint)** — syntax + typing + common-mistake linting. Broader coverage; catches issues zizmor doesn't model (shell-checker integration, matrix-expression typos, deprecated Actions syntax). Any finding fails the job (`actionlint` exits non-zero).

**Configuration**:
- Accepted zizmor findings use an inline `# zizmor: ignore[<rule>]` comment next to the flagged key. zizmor reads only `.github/zizmor.yml`, so the root `.zizmor.yml` is not applied.
- `.github/actionlint.yaml` — self-hosted-runner labels + rule config. Currently empty.

**Adding a suppression** (either tool): document *why* the finding is intentional in the config file. Prefer fixing the finding over suppressing it. Refs [#153](https://github.com/Chris-Wolfgang/Etl-DbClient/issues/153).

## References

- [GitHub Actions Security Hardening](https://docs.github.com/en/actions/security-guides/security-hardening-for-github-actions)
- [Keeping your GitHub Actions secure](https://docs.github.com/en/actions/security-guides/security-hardening-for-github-actions#using-third-party-actions)
- [Understanding pull_request_target](https://securitylab.github.com/research/github-actions-preventing-pwn-requests/)
- [OSSF Scorecard checks](https://github.com/ossf/scorecard/blob/main/docs/checks.md)
- [zizmor rule catalog](https://docs.zizmor.sh/audits/)
- [actionlint rule reference](https://github.com/rhysd/actionlint/blob/main/docs/checks.md)
