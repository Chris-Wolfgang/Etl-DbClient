# Mutation testing policy

Stryker.NET mutation-tests `src/Wolfgang.Etl.DbClient/` against the unit test suite. The runner mutates every line of production code (swap `<` → `<=`, drop `return`, replace `true` with `false`, etc.) and reports how many of those mutants the test suite catches. A mutant that runs and returns wrong output but no test fails is a **survived mutant** — a coverage gap the line-coverage number can't see.

## What runs

`.github/workflows/stryker.yaml` triggers on `workflow_dispatch` + weekly Sunday 06:00 UTC. It also runs on pull requests that touch the library or its unit tests. Config lives at `tests/Wolfgang.Etl.DbClient.Tests.Unit/stryker-config.json` — target `net10.0`, unit-test project as the test source, `Standard` mutation level (adds arithmetic + boolean-logic mutants beyond the default `Basic` set). Excluded: source-generator polyfill (`IsExternalInit.cs`), assembly attributes, global usings.

## Thresholds

Set in `stryker-config.json`:

- `high` — score at or above this is "good". Reporter shows green.
- `low`  — score at or above this but below `high` is "warning". Reporter shows amber.
- `break` — Stryker exits non-zero if the score falls below this, which fails the run.

`break` sits just under the score of the last run on `main` (99.59 % on 2026-12-27, see [#474](https://github.com/Chris-Wolfgang/Etl-DbClient/issues/474)), so the kills already made cannot be given back unnoticed.

## Ratcheting the floor

1. When the score on `main` rises, raise `break` to just under it.
2. `break` is a ratchet: it goes up, never down. A PR that lowers it has to say why.

## Investigating survived mutants

The workflow produces `mutation-report.html` under `StrykerOutput/`. It lists every survived mutant with:

- File + line
- Original code
- Mutated code
- The tests that ran through it (all still passed)

For each survivor, decide one of:

- **Add a test** that would catch this mutation — the ideal outcome.
- **Ignore-mutant** in `stryker-config.json`'s `ignore-methods` / `ignore-mutations` — record a one-line rationale (e.g. "defensive-only branch; can't be exercised without mocking the framework").
- **Refactor** to remove the mutable surface if the code is defensive-only and can be deleted.

Do **not** just accept the score dropping. That's what the ratchet is for.

Refs [#135](https://github.com/Chris-Wolfgang/Etl-DbClient/issues/135).
