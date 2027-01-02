using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Threading.Tasks;
using Wolfgang.Etl.DbClient.Tests.Integration.Fixtures;
using Xunit;

// Constructs via the deprecated constructors. Migrating to the options overloads is
// follow-up work; the deprecation exists to warn consumers, and the options constructors
// are covered by DbOptionsDefaultsTests.
#pragma warning disable CS0618

namespace Wolfgang.Etl.DbClient.Tests.Integration;

/// <summary>
/// Reusable loader contract: every concrete RDBMS test class derives from this
/// and supplies its own <see cref="IDbProviderFixture"/>. Tests are skipped (not
/// failed) when the fixture's container could not start.
/// </summary>
public abstract class DbLoaderIntegrationTestsBase
{
    protected abstract IDbProviderFixture Fixture { get; }



    private static IAsyncEnumerable<ContractItem> Source(int count) =>
        Enumerable.Range(1, count)
            .Select(i => new ContractItem { Name = $"Item{i}", Value = i * 10 })
            .ToAsyncEnumerable();



    private static async Task<int> CountRowsAsync(System.Data.Common.DbConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM contract_items";
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }



    [SkippableFact]
    public async Task LoadAsync_inserts_all_rows()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        var loader = new DbLoader<ContractItem>(conn, "INSERT INTO contract_items (name, value) VALUES (@Name, @Value)");

        await loader.LoadAsync(Source(5));

        Assert.Equal(5, await CountRowsAsync(conn));
    }



    [SkippableFact]
    public async Task LoadAsync_when_source_is_empty_inserts_nothing()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        var loader = new DbLoader<ContractItem>(conn, "INSERT INTO contract_items (name, value) VALUES (@Name, @Value)");

        await loader.LoadAsync(Source(0));

        Assert.Equal(0, await CountRowsAsync(conn));
    }



    [SkippableFact]
    public async Task LoadAsync_when_MaximumItemCount_is_set_stops_at_limit()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        var loader = new DbLoader<ContractItem>(conn, "INSERT INTO contract_items (name, value) VALUES (@Name, @Value)")
        {
            MaximumItemCount = 3
        };

        await loader.LoadAsync(Source(10));

        Assert.Equal(3, await CountRowsAsync(conn));
    }



    // ---- Generated SQL and the batching paths --------------------------------
    //
    // These read the rows back: a count alone would also pass if every row were
    // written with the wrong values.

    private static async Task<List<ContractItem>> ReadBackAsync(System.Data.Common.DbConnection conn)
    {
        var items = new List<ContractItem>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name, value FROM contract_items ORDER BY value";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            items.Add
            (
                new ContractItem
                {
                    Name = reader.GetString(0),
                    Value = Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture)
                }
            );
        }

        return items;
    }



    private static List<ContractItem> Expected(int count) =>
        Enumerable.Range(1, count)
            .Select(i => new ContractItem { Name = $"Item{i}", Value = i * 10 })
            .ToList();



    [SkippableTheory]
    [InlineData(1, 1, 0)] // one statement per row
    [InlineData(3, 1, 0)] // BatchSize
    [InlineData(1, 3, 0)] // multi-row INSERT, with a partial last statement
    [InlineData(1, 1, 3)] // commit every 3 rows
    [InlineData(1, 2, 3)] // multi-row INSERT inside each commit chunk
    public async Task LoadAsync_with_a_generated_INSERT_writes_every_value(int batchSize, int insertBatchSize, int batchCommitSize)
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        var loader = new DbLoader<ContractItem>
        (
            conn,
            WriteMode.Insert,
            new DbLoaderOptions
            {
                BatchSize = batchSize,
                InsertBatchSize = insertBatchSize,
                BatchCommitSize = batchCommitSize,
                ValidateSchemaOnStart = true
            }
        );

        await loader.LoadAsync(Source(7));

        Assert.Equal(Expected(7), await ReadBackAsync(conn));
        Assert.Equal(7, loader.CurrentItemCount);
    }



    // 1000 rows of two columns is the largest statement SQL Server takes: 1000 row values,
    // 2000 of its 2100 parameters.
    [SkippableFact]
    public async Task LoadAsync_with_InsertBatchSize_1000_writes_every_value()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        var loader = new DbLoader<ContractItem>(conn, WriteMode.Insert, new DbLoaderOptions { InsertBatchSize = 1000 });

        await loader.LoadAsync(Source(1500));

        Assert.Equal(Expected(1500), await ReadBackAsync(conn));
    }



    [SkippableFact]
    public async Task LoadAsync_with_BatchCommitSize_keeps_the_chunks_before_a_failure()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        // Row 6 violates NOT NULL: the third chunk (rows 5 and 6) is rolled back.
        var rows = Expected(7);
        rows[5] = rows[5] with { Name = null! };
        var loader = new DbLoader<ContractItem>(conn, WriteMode.Insert, new DbLoaderOptions { BatchCommitSize = 2 });

        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => loader.LoadAsync(rows.ToAsyncEnumerable()));

        Assert.Equal(Expected(4), await ReadBackAsync(conn));
    }



    [SkippableFact]
    public async Task LoadAsync_with_a_generated_UPDATE_changes_only_the_matching_rows()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 3);

        var loader = new DbLoader<KeyedItem>(conn, WriteMode.Update, options: null);

        await loader.LoadAsync(new[] { new KeyedItem { Name = "Item3", Value = 99 } }.ToAsyncEnumerable());

        Assert.Equal([10, 20, 99], (await ReadBackAsync(conn)).Select(i => i.Value));
    }



    [Table("contract_items")]
    public sealed record KeyedItem
    {
        [Key]
        [Column("name")]
        public string Name { get; init; } = string.Empty;



        [Column("value")]
        public int Value { get; init; }
    }
}
