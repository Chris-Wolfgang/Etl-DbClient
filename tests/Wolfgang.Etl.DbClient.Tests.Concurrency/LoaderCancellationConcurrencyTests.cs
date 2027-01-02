// Loader cancellation-race property — mirror of ExtractorCancellation-
// ConcurrencyTests, applied to the loader side of the library.
//
// DbLoader consumes an IAsyncEnumerable<TRecord> and writes each item to
// the database via ExecuteAsync. The cancellation invariants:
//
//   1. Under any interleaving of source-enumeration progress + cancel
//      token fire, LoadAsync terminates. Either the whole batch loads
//      OR OperationCanceledException propagates.
//   2. The load is all or nothing. The loader owns the transaction here,
//      so a completed load leaves every row in the table and a cancelled
//      one is rolled back and leaves none.
//   3. CurrentItemCount counts the rows that were executed. After a
//      completed load that equals the rows in the table; after a rolled
//      back one it still says how far the load got.
//
// Refs #137 (Coyote follow-up scope on #265 / #268).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Microsoft.Coyote;
using Microsoft.Coyote.SystematicTesting;
using Microsoft.Data.Sqlite;
using Xunit;

// Constructs via the deprecated constructors. Migrating to the options overloads is
// follow-up work; the deprecation exists to warn consumers, and the options constructors
// are covered by DbOptionsDefaultsTests.
#pragma warning disable CS0618

// VSTHRD002: `Task.WaitAll` inside a `RunUnderCoyote(Action)` body is
// intentional — the Coyote scheduler drives the exploration in a
// synchronous body delegate. Rewriting these joins as `await` would
// pull them out of the Coyote-controlled scheduler. Same pattern in
// all *ConcurrencyTests.cs files in this project.
#pragma warning disable VSTHRD002

// AccessToDisposedClosure: the CancellationTokenSource is captured by
// Task.Run closures and disposed via `using var`. The `Task.WaitAll`
// call below the closures guarantees both tasks complete BEFORE the
// `using` scope exits — so the token source stays alive for every
// access. InspectCode can't see through the WaitAll join, so it flags
// every capture. Silenced file-wide because this whole file follows
// the same Coyote-driven cancel-race pattern.
// ReSharper disable AccessToDisposedClosure

namespace Wolfgang.Etl.DbClient.Tests.Concurrency;

[UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
internal sealed class LoadProbe
{
    public string Value { get; set; } = "";
}

public class LoaderCancellationConcurrencyTests
{
    private const int RowCount = 5;



    private static int Iterations =>
        int.TryParse(Environment.GetEnvironmentVariable("COYOTE_ITERATIONS"), out var n) && n > 0
            ? n
            : 50;

    /// <summary>
    /// LoadAsync terminates cleanly under any interleaving of source
    /// enumeration + cancel-token fire, and leaves either every row in the
    /// destination table or none.
    /// </summary>
    [Fact]
    [Trait("Category", "Concurrency")]
    public void LoadAsync_terminates_and_counts_match_under_cancellation_race()
    {
        RunUnderCoyote(() =>
        {
            using var conn = new SqliteConnection("Data Source=:memory:");
            conn.Open();
            using (var create = conn.CreateCommand())
            {
                create.CommandText = "CREATE TABLE load_probe (value TEXT NOT NULL);";
                create.ExecuteNonQuery();
            }

            var loader = new DbLoader<LoadProbe>(
                conn,
                "INSERT INTO load_probe (value) VALUES (@Value)");

            using var cts = new CancellationTokenSource();

            var cancelTask = Task.Run(() =>
            {
                cts.Cancel();
            });

            var loadTask = Task.Run(() => Outcome.FaultOfAsync(() => loader.LoadAsync(GenerateAsync(RowCount, cts.Token), cts.Token)));

            Task.WaitAll(cancelTask, loadTask);

            // Cancellation is a valid termination path; any other fault is a bug.
            Microsoft.Coyote.Specifications.Specification.Assert(
                loadTask.Result is null or OperationCanceledException,
                "Load ended with an unexpected exception: {0}",
                loadTask.Result);

            // Count what actually landed in the destination.
            int actualRows;
            using (var count = conn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM load_probe;";
                actualRows = Convert.ToInt32(count.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }

            // Invariant: a completed load is persisted and counted in full, a
            // cancelled one is rolled back in full.
            var expectedRows = loadTask.Result is null ? RowCount : 0;
            Microsoft.Coyote.Specifications.Specification.Assert(
                actualRows == expectedRows,
                "Destination holds {0} rows, expected {1} (fault: {2}).",
                actualRows, expectedRows, loadTask.Result);
            Microsoft.Coyote.Specifications.Specification.Assert(
                loader.CurrentItemCount >= actualRows && loader.CurrentItemCount <= RowCount,
                "Loader CurrentItemCount ({0}) is out of range for {1} persisted rows.",
                loader.CurrentItemCount, actualRows);
        });
    }

    /// <summary>
    /// The race's two extremes, pinned deterministically: with no cancellation
    /// every generated row is written and counted.
    /// </summary>
    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task LoadAsync_when_never_cancelled_writes_and_counts_every_row()
    {
        await using var conn = await CreateTableAsync();
        var loader = new DbLoader<LoadProbe>(
            conn,
            "INSERT INTO load_probe (value) VALUES (@Value)");

        var fault = await Outcome.FaultOfAsync(() => loader.LoadAsync(GenerateAsync(5, CancellationToken.None), CancellationToken.None));

        Assert.Null(fault);
        Assert.Equal(5, loader.CurrentItemCount);
        Assert.Equal
        (
            new[] { "item-0", "item-1", "item-2", "item-3", "item-4" },
            await ReadValuesAsync(conn)
        );
    }



    /// <summary>
    /// The other extreme: a token cancelled before the load starts ends it with
    /// <see cref="OperationCanceledException"/> and writes nothing.
    /// </summary>
    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task LoadAsync_when_cancelled_before_start_throws_OperationCanceledException_and_writes_nothing()
    {
        await using var conn = await CreateTableAsync();
        var loader = new DbLoader<LoadProbe>(
            conn,
            "INSERT INTO load_probe (value) VALUES (@Value)");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var fault = await Outcome.FaultOfAsync(() => loader.LoadAsync(GenerateAsync(5, cts.Token), cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(fault);
        Assert.Equal(0, loader.CurrentItemCount);
        Assert.Empty(await ReadValuesAsync(conn));
    }



    /// <summary>
    /// The interleaving the race only hits by chance: the cancel lands after the first row was
    /// executed. The row is counted, and the rollback removes it.
    /// </summary>
    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task LoadAsync_when_cancelled_after_the_first_row_rolls_back_and_keeps_the_count_of_executed_rows()
    {
        await using var conn = await CreateTableAsync();
        var loader = new DbLoader<LoadProbe>(
            conn,
            "INSERT INTO load_probe (value) VALUES (@Value)");
        using var cts = new CancellationTokenSource();

        var fault = await Outcome.FaultOfAsync(() => loader.LoadAsync(CancelAfterFirstAsync(cts), cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(fault);
        Assert.Equal(1, loader.CurrentItemCount);
        Assert.Empty(await ReadValuesAsync(conn));
    }



    // The second pull happens once the first row has been executed.
    private static async IAsyncEnumerable<LoadProbe> CancelAfterFirstAsync(CancellationTokenSource cts)
    {
        yield return new LoadProbe { Value = "item-0" };
        await cts.CancelAsync();
        yield return new LoadProbe { Value = "item-1" };
    }



    private static async Task<SqliteConnection> CreateTableAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var create = conn.CreateCommand();
        create.CommandText = "CREATE TABLE load_probe (value TEXT NOT NULL);";
        await create.ExecuteNonQueryAsync();
        return conn;
    }



    private static async Task<List<string>> ReadValuesAsync(SqliteConnection conn)
    {
        var values = new List<string>();
        await using var select = conn.CreateCommand();
        select.CommandText = "SELECT value FROM load_probe ORDER BY rowid;";
        await using var reader = await select.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }



    private static async IAsyncEnumerable<LoadProbe> GenerateAsync(
        int count,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            yield return new LoadProbe { Value = $"item-{i}" };
            await Task.Yield();
        }
    }

    // ------------------------------------------------------------------

    private static void RunUnderCoyote(Action body)
    {
        var config = Configuration.Create()
            .WithTestingIterations((uint)Iterations)
            .WithMaxSchedulingSteps(1000)
            .WithVerbosityEnabled(Microsoft.Coyote.Logging.VerbosityLevel.Info);

        using var engine = TestingEngine.Create(config, body);
        engine.Run();

        var report = engine.TestReport;
        Assert.True(
            report.NumOfFoundBugs == 0,
            $"Coyote found {report.NumOfFoundBugs} bug(s). " +
            $"First: {(report.BugReports.Count > 0 ? report.BugReports.First() : "(no repro)")}");
    }
}
