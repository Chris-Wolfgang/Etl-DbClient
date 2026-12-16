# Wolfgang.Etl.DbClient

Extractors and Loaders for working with SQL databases using ADO.NET

[![NuGet](https://img.shields.io/nuget/v/Wolfgang.Etl.DbClient.svg?logo=nuget&label=NuGet)](https://www.nuget.org/packages/Wolfgang.Etl.DbClient/)
[![Downloads](https://img.shields.io/nuget/dt/Wolfgang.Etl.DbClient.svg?logo=nuget&label=downloads)](https://www.nuget.org/packages/Wolfgang.Etl.DbClient/)
[![PR build](https://img.shields.io/github/actions/workflow/status/Chris-Wolfgang/Etl-DbClient/pr.yaml?event=pull_request_target&label=PR%20build&logo=github)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/pr.yaml)
[![release](https://img.shields.io/github/actions/workflow/status/Chris-Wolfgang/Etl-DbClient/release.yaml?event=release&label=release&logo=github)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/release.yaml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-Multi--Targeted-purple.svg)](https://dotnet.microsoft.com/)
[![GitHub](https://img.shields.io/badge/GitHub-Repository-181717?logo=github)](https://github.com/Chris-Wolfgang/Etl-DbClient)
[![OpenSSF Scorecard](https://api.securityscorecards.dev/projects/github.com/Chris-Wolfgang/Etl-DbClient/badge)](https://scorecard.dev/viewer/?uri=github.com/Chris-Wolfgang/Etl-DbClient)

---

## 📦 Installation

```bash
dotnet add package Wolfgang.Etl.DbClient
```

**NuGet Package:** [Wolfgang.Etl.DbClient on nuget.org](https://www.nuget.org/packages/Wolfgang.Etl.DbClient/)

---

## 📄 License

This project is licensed under the **MIT License**. See the [LICENSE](LICENSE) file for details.

---

## 📚 Documentation

- **GitHub Repository:** [https://github.com/Chris-Wolfgang/Etl-DbClient](https://github.com/Chris-Wolfgang/Etl-DbClient)
- **API Documentation:** https://Chris-Wolfgang.github.io/Etl-DbClient/
- **Formatting Guide:** [README-FORMATTING.md](docs/README-FORMATTING.md)
- **Contributing Guide:** [CONTRIBUTING.md](CONTRIBUTING.md)

---

## 🔎 Verify the build

Every release of `Wolfgang.Etl.DbClient` ships a signed [SLSA build-provenance attestation](https://slsa.dev/spec/v1.0/provenance)
plus a `reproducible-build-manifest.json` recording the sha256 of every
`.nupkg` / `.snupkg` in that release, so you can confirm a published
package actually came from this repo's release pipeline at the tagged
commit. The library's `.dll` / `.pdb` and package entries reproduce
byte-for-byte when the same commit is built twice, and CI fails if they stop
doing so; Linux-versus-Windows identity is reported on every pull request
([#255](https://github.com/Chris-Wolfgang/Etl-DbClient/issues/255),
[docs/REPRODUCIBLE-BUILD.md](docs/REPRODUCIBLE-BUILD.md)).

Third-party consumers can independently verify a published package —
full recipe (rebuild from source, cross-check manifest, publish an
attestation) in
**[docs/REPRODUCIBLE-BUILD.md](docs/REPRODUCIBLE-BUILD.md)**.

TL;DR:

```bash
gh attestation verify path/to/Wolfgang.Etl.DbClient.<version>.nupkg --owner Chris-Wolfgang --repo Etl-DbClient
```

---

## 🚀 Quick Start

```csharp
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.Data.Sqlite;
using Wolfgang.Etl.DbClient;

// Open a connection (caller owns the lifetime)
using var connection = new SqliteConnection("Data Source=mydb.db");
await connection.OpenAsync();

// EXTRACT: stream rows from a query
var extractor = new DbExtractor<EmployeeRecord>
(
    connection,
    "SELECT id, first_name, last_name, salary FROM Employees WHERE salary > @Min",
    new Dictionary<string, object> { { "Min", 50000 } },
    new DbExtractorOptions { CommandTimeout = TimeSpan.FromSeconds(30) }
);

await foreach (var employee in extractor.ExtractAsync())
{
    Console.WriteLine($"{employee.FirstName} {employee.LastName}: ${employee.Salary:N0}");
}

// LOAD: insert records from an async stream
var loader = new DbLoader<EmployeeRecord>
(
    connection,
    WriteMode.Insert,
    new DbLoaderOptions { InsertBatchSize = 100 }
);

await loader.LoadAsync(GetNewHiresAsync());

// Example async stream of records to load
async IAsyncEnumerable<EmployeeRecord> GetNewHiresAsync()
{
    yield return new EmployeeRecord { FirstName = "Jane", LastName = "Doe", Salary = 75000 };
    await Task.CompletedTask;
}

// Record type with attribute-based mapping
[Table("Employees")]
public class EmployeeRecord
{
    [Column("id")]   public int Id { get; set; }
    [Column("first_name")] public string FirstName { get; set; } = "";
    [Column("last_name")]  public string LastName { get; set; } = "";
    [Column("salary")]     public double Salary { get; set; }
}
```

---

## 🔗 Fluent EtlPipeline chain (v0.7.0+)

For end-to-end pipelines that read from a database and write somewhere else (another
DB, a JSON file, a CSV, etc.), the class-named factories over
[`EtlPipeline`](https://chris-wolfgang.github.io/Etl-DbClient/docs/etl-pipeline.html)
compose cleanly with the sibling packages in the ETL family:

```csharp
using Dapper;                       // DynamicParameters
using Wolfgang.Etl.Abstractions;
using Wolfgang.Etl.DbClient;

// Same-database ETL: filter with server-side paging, then reload
await EtlPipeline
    .Create()
    .DbExtractor<Invoice>(sourceConn, "SELECT * FROM Invoices WHERE Status = @Status")
    .Parameters(new DynamicParameters(new { Status = "paid" }))
    .PagingClauseTemplate(PagingClauseTemplates.SqlServer)  // required: paging syntax is dialect-specific
    .MaximumItemCount(1000)                                 // total rows; SkipItemCount(n) skips
    .DbLoader<Invoice>(destConn, "INSERT INTO PaidInvoices (Id, Total) VALUES (@Id, @Total)")
    .RunAsync();

// Cross-package: SQL query → JSONL file (needs Wolfgang.Etl.Json)
await EtlPipeline
    .Create()
    .DbExtractor<Person>(conn, "SELECT * FROM People WHERE Active = 1")
    .JsonLineLoader<Person>("people.jsonl")
    .RunAsync();
```

The `DbExtractor<T>` / `DbLoader<T>` factories return builder types with fluent
setters for the common knobs: on the extractor, paging, `CommandType`,
`ManageConnection`, `Parameters` and `TotalCountQuery` (not `CommandTimeout` or
`ValidateSchemaOnStart`); on the loader, `CommandType`, `ManageConnection` and
`ErrorHandling`. Configure anything else on the extractor or loader itself and pass
the instance in. The chain transitions into the plain `IEtlPipeline<T>` on the
first operator or terminator call. See
[docs/etl-pipeline.md](docfx_project/docs/etl-pipeline.md) for the full surface
and the [Example.EtlPipeline](examples/Wolfgang.Etl.DbClient.Example.EtlPipeline/)
runnable project.

---

## ✨ Features

| Feature | Description |
|---------|-------------|
| Async Streaming | `IAsyncEnumerable<T>` over a `DbDataReader` loop with Dapper's row parser, one row in memory at a time |
| Auto-generated SQL | Builds SELECT, INSERT, and UPDATE from `[Table]`, `[Column]`, and `[Key]` attributes |
| Parameterized Queries | Pass named parameters via `Dictionary<string, object>` |
| Output Parameters | `EtlParameter<T>` with `Direction = Output` / `InputOutput`; read `.Value` after the extract |
| Server-side Paging | `ServerLimit` / `ServerOffset` with dialect presets in `PagingClauseTemplates` |
| Total Count | `TotalCountQuery` populates `DbReport.TotalItemCount` during an extract; `CountAsync` returns the count without touching the report |
| Column Mapping | Dapper integration with `[Column]` attribute support via `ColumnAttributeTypeMapper` |
| Transaction Support | Caller-managed or auto-managed (commit on success, rollback on failure) |
| Progress Reporting | `DbReport` includes item count, skipped count, command text, and elapsed time |
| Skip & Limit | `SkipItemCount` and `MaximumItemCount` for pagination |
| Batched Loading | `BatchSize` (N executes per round trip), `InsertBatchSize` (one multi-row `INSERT … VALUES`), `BatchCommitSize` (commit every N rows) |
| Row Error Handling | `RowErrorHandling.Skip` with the `RowFailed` event and a `MaxErrorCount` threshold, or abort (default). On PostgreSQL/CockroachDB a failed statement aborts the transaction: on net5.0+ the load then stops with an `InvalidOperationException` (SQLSTATE 25P02) instead of reporting every later row as failed, so also set `BatchCommitSize = 1` (one transaction per row) |
| Dry Run | `IsDryRun` runs the pipeline without executing writes |
| Schema Validation | `DbSchemaValidator` and `ValidateSchemaOnStart` check the mapped table and columns up front |
| Source Generator | `[DbTable]` / `[DbColumn]` / `[DbKey]` emit `Insert`, `Select`, `Update`, `Delete` SQL and a reflection-free binder at compile time |
| Options Records | `DbExtractorOptions` / `DbLoaderOptions` passed to the constructor (the property setters are obsolete) |
| Structured Logging | Optional `ILogger` integration |
| Multi-TFM | Targets .NET Framework 4.6.2+, .NET Standard 2.0, and .NET 5.0–10.0 |

---

## 🗄️ Tested Databases

`Wolfgang.Etl.DbClient` is provider-agnostic over ADO.NET (`DbConnection` / `DbCommand`),
so any compliant provider should work. The matrix below lists the RDBMSes that are
verified by CI on every PR. Every row has both unit-test coverage (xUnit, on the
full .NET TFM matrix) **and** a real-container integration run via
[Testcontainers .NET](https://dotnet.testcontainers.org/) in the
`Integration / <rdbms>` job of [pr.yaml](.github/workflows/pr.yaml). SQLite uses
an in-memory connection instead of a container.

| Database | Version Tested | Driver | CI Status | Benchmarks |
|---|---|---|---|---|
| **SQLite** | in-memory | `Microsoft.Data.Sqlite` | [![SQLite](https://img.shields.io/endpoint?url=https%3A%2F%2Fchris-wolfgang.github.io%2FEtl-DbClient%2Fdev%2Fstatus%2Fsqlite.json)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/integration-status.yaml) | [📊 chart](https://chris-wolfgang.github.io/Etl-DbClient/dev/bench/sqlite/) |
| **SQL Server** | 2022 | `Microsoft.Data.SqlClient` | [![SQL Server](https://img.shields.io/endpoint?url=https%3A%2F%2Fchris-wolfgang.github.io%2FEtl-DbClient%2Fdev%2Fstatus%2Fsqlserver.json)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/integration-status.yaml) | [📊 chart](https://chris-wolfgang.github.io/Etl-DbClient/dev/bench/sqlserver/) |
| **PostgreSQL** | 16 | `Npgsql` | [![PostgreSQL](https://img.shields.io/endpoint?url=https%3A%2F%2Fchris-wolfgang.github.io%2FEtl-DbClient%2Fdev%2Fstatus%2Fpostgres.json)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/integration-status.yaml) | [📊 chart](https://chris-wolfgang.github.io/Etl-DbClient/dev/bench/postgres/) |
| **MySQL** | 8.0 | `MySqlConnector` | [![MySQL](https://img.shields.io/endpoint?url=https%3A%2F%2Fchris-wolfgang.github.io%2FEtl-DbClient%2Fdev%2Fstatus%2Fmysql.json)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/integration-status.yaml) | [📊 chart](https://chris-wolfgang.github.io/Etl-DbClient/dev/bench/mysql/) |
| **MariaDB** | 11.4 | `MySqlConnector` | [![MariaDB](https://img.shields.io/endpoint?url=https%3A%2F%2Fchris-wolfgang.github.io%2FEtl-DbClient%2Fdev%2Fstatus%2Fmariadb.json)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/integration-status.yaml) | [📊 chart](https://chris-wolfgang.github.io/Etl-DbClient/dev/bench/mariadb/) |
| **CockroachDB** | v24.3 | `Npgsql` (Postgres-wire-compatible) | [![CockroachDB](https://img.shields.io/endpoint?url=https%3A%2F%2Fchris-wolfgang.github.io%2FEtl-DbClient%2Fdev%2Fstatus%2Fcockroachdb.json)](https://github.com/Chris-Wolfgang/Etl-DbClient/actions/workflows/integration-status.yaml) | [📊 chart](https://chris-wolfgang.github.io/Etl-DbClient/dev/bench/cockroachdb/) |

> **About these badges.** Each row's CI Status badge reflects *that specific
> RDBMS's* most-recent integration result on `main`, aggregated across both
> .NET 8 and .NET 10 TFMs. Powered by the
> [`integration-status.yaml`](.github/workflows/integration-status.yaml) workflow,
> which runs the matrix on every push to `main` and writes one shields.io
> endpoint-format JSON per RDBMS to `gh-pages/dev/status/<rdbms>.json`.
> Click any badge to open the workflow page.

> **About the charts.** Benchmark charts are published by
> [`benchmarks.yaml`](.github/workflows/benchmarks.yaml) on every release tag and on
> manual `workflow_dispatch`. They land on the `gh-pages` branch under
> `dev/bench/<rdbms>/` and won't render until the first run has completed.

Want to see your favourite RDBMS supported? Open an issue — adding a provider is
typically a single fixture class plus a matrix entry in `pr.yaml` and `benchmarks.yaml`.

---

## 🎯 Supported Frameworks

This library targets:

- **.NET Framework:** 4.6.2, 4.7.2, 4.8, 4.8.1
- **.NET Standard:** 2.0
- **.NET:** 5.0, 6.0, 7.0, 8.0, 9.0, 10.0

See the [NuGet package page](https://www.nuget.org/packages/Wolfgang.Etl.DbClient/) for the authoritative per-TFM compatibility matrix.

## 🔍 Code Quality & Static Analysis

This project enforces **strict code quality standards** through **8 specialized analyzers** and custom async-first rules:

### Analyzers in Use

1. **Microsoft.CodeAnalysis.NetAnalyzers** - Built-in .NET analyzers for correctness and performance
2. **Roslynator.Analyzers** - Advanced refactoring and code quality rules
3. **AsyncFixer** - Async/await best practices and anti-pattern detection
4. **Microsoft.VisualStudio.Threading.Analyzers** - Thread safety and async patterns
5. **Microsoft.CodeAnalysis.BannedApiAnalyzers** - Prevents usage of banned synchronous APIs
6. **Meziantou.Analyzer** - Comprehensive code quality rules
7. **SonarAnalyzer.CSharp** - Industry-standard code analysis
8. **Microsoft.CodeAnalysis.PublicApiAnalyzers** - Tracks the shipped public surface (RS0016/RS0017)

### Async-First Enforcement

This library uses **`BannedSymbols.txt`** to prohibit synchronous APIs and enforce async-first patterns:

**Blocked APIs Include:**
- ❌ `Task.Wait()`, `Task.Result` - Use `await` instead
- ❌ `Thread.Sleep()` - Use `await Task.Delay()` instead
- ❌ Synchronous file I/O (`File.ReadAllText`) - Use async versions
- ❌ Synchronous stream operations - Use `ReadAsync()`, `WriteAsync()`
- ❌ `Parallel.For/ForEach` - Use `Task.WhenAll()` or `Parallel.ForEachAsync()`
- ❌ Obsolete APIs (`WebClient`, `BinaryFormatter`)

**Why?** To ensure all code is **truly async** and **non-blocking** for optimal performance in async contexts.

---

## 🛠️ Building from Source

### Prerequisites
- [.NET 11.0 SDK](https://dotnet.microsoft.com/download) to build this repository (`global.json`
  pins SDK 11.0.100). That is a build-tool requirement only: the package ships for `net462`,
  `net472`, `net48`, `net481`, `netstandard2.0` and `net5.0` through `net11.0`, and your own
  project can target any of them
- To run the full test matrix locally you also need to execute the down-level targets. CI
  installs the .NET Core 3.1, 5.0, 6.0, 7.0, 8.0, 9.0 and 10.0 **SDKs** via `actions/setup-dotnet`
  (each brings its own runtime); locally the matching runtimes are enough. Building alone
  needs neither.
- CI test matrix: five legs. Stage 1 linux-x64 (.NET 5.0-10.0), Stage 2 windows-x64
  (.NET 5.0-10.0 and .NET Framework 4.6.2-4.8.1), Stage 3 macos-arm64, Stage 4 linux-arm64
  (`ubuntu-24.04-arm`) and Stage 5 windows-arm64 (`windows-11-arm`); the last three run
  net6.0 and later. The Testcontainers integration suites run on Linux x64 only.
- Optional: [PowerShell Core](https://github.com/PowerShell/PowerShell) for formatting scripts

### Build Steps

```bash
# Clone the repository
git clone https://github.com/Chris-Wolfgang/Etl-DbClient.git
cd Etl-DbClient

# Restore dependencies
dotnet restore

# Build the solution
dotnet build --configuration Release

# Run tests
dotnet test --configuration Release

# Run code formatting (PowerShell Core)
pwsh ./scripts/format.ps1
```

### Code Formatting

This project uses `.editorconfig` and `dotnet format`:

```bash
# Format code
dotnet format

# Verify formatting
dotnet format --verify-no-changes
```

See [docs/README-FORMATTING.md](docs/README-FORMATTING.md) for detailed formatting guidelines.

### Building Documentation

This project uses [DocFX](https://dotnet.github.io/docfx/) to generate API documentation:

```bash
# Install DocFX (one-time setup)
dotnet tool install -g docfx

# Generate API metadata and build documentation
cd docfx_project
docfx metadata  # Extract API metadata from source code
docfx build     # Build HTML documentation

# Documentation is generated in docfx_project/_site
```

The documentation is automatically built and deployed to GitHub Pages when changes are pushed to the `main` branch.

**Local Preview:**
```bash
# Serve documentation locally (with live reload)
cd docfx_project
docfx build --serve

# Open http://localhost:8080 in your browser
```

**Documentation Structure:**
- `docfx_project/` - DocFX configuration and source files
- `docfx_project/_site/` - Generated HTML documentation (published to GitHub Pages; not committed)
- `docs/` - Hand-written policy and design docs (ADRs, workflow security, release setup)
- `docfx_project/index.md` - Main landing page content
- `docfx_project/docs/` - Additional documentation articles
- `docfx_project/api/` - Auto-generated API reference YAML files

---

## 🤝 Contributing

Contributions are welcome! Please see [CONTRIBUTING.md](CONTRIBUTING.md) for:
- Code quality standards
- Build and test instructions
- Pull request guidelines
- Analyzer configuration details

---

## 🙏 Acknowledgments

- [Dapper](https://github.com/DapperLib/Dapper) - High-performance micro-ORM for ADO.NET
- [Wolfgang.Etl.Abstractions](https://github.com/Chris-Wolfgang/ETL-Abstractions) - Base classes for the ETL framework
- Static analysis powered by Roslyn, Roslynator, Meziantou, and SonarAnalyzer
- Documentation generated with [DocFX](https://dotnet.github.io/docfx/)
