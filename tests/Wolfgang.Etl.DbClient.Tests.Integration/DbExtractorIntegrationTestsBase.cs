using System;
using System.Collections.Generic;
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
/// Reusable extractor contract: every concrete RDBMS test class derives from this
/// and supplies its own <see cref="IDbProviderFixture"/>. Tests are skipped (not
/// failed) when the fixture's container could not start.
/// </summary>
public abstract class DbExtractorIntegrationTestsBase
{
    protected abstract IDbProviderFixture Fixture { get; }



    // The CI integration matrix selects each provider with --filter "Category=<rdbms>",
    // and ProviderName names the provider in the Docker-unavailable skip reason. Pin
    // that the two agree, so a renamed trait or fixture cannot drift apart unnoticed.
    // Needs no database, so it runs (rather than skips) even without Docker.
    [Fact]
    public void Fixture_ProviderName_matches_the_Category_trait_of_the_test_class()
    {
        var category = GetType()
            .CustomAttributes
            .Single(a => a.AttributeType == typeof(TraitAttribute) && Equals(a.ConstructorArguments[0].Value, "Category"))
            .ConstructorArguments[1]
            .Value;

        Assert.Equal(category, Fixture.ProviderName);
    }



    [SkippableFact]
    public async Task ExtractAsync_yields_all_seeded_rows()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        var extractor = new DbExtractor<ContractItem>(conn, "SELECT name AS Name, value AS Value FROM contract_items ORDER BY value");

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Equal(5, results.Count);
        Assert.Equal("Item1", results[0].Name);
        Assert.Equal(10, results[0].Value);
        Assert.Equal("Item5", results[4].Name);
        Assert.Equal(50, results[4].Value);
    }



    [SkippableFact]
    public async Task ExtractAsync_when_table_is_empty_yields_nothing()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        var extractor = new DbExtractor<ContractItem>(conn, "SELECT name AS Name, value AS Value FROM contract_items");

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Empty(results);
    }



    [SkippableFact]
    public async Task ExtractAsync_when_SkipItemCount_is_set_skips_initial_rows()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        var extractor = new DbExtractor<ContractItem>(conn, "SELECT name AS Name, value AS Value FROM contract_items ORDER BY value")
        {
            SkipItemCount = 2
        };

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Equal(3, results.Count);
        Assert.Equal("Item3", results[0].Name);
    }



    [SkippableFact]
    public async Task ExtractAsync_when_MaximumItemCount_is_set_stops_early()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        var extractor = new DbExtractor<ContractItem>(conn, "SELECT name AS Name, value AS Value FROM contract_items ORDER BY value")
        {
            MaximumItemCount = 2
        };

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Equal(2, results.Count);
        Assert.Equal("Item1", results[0].Name);
        Assert.Equal("Item2", results[1].Name);
    }


    // ---- Server-side paging -------------------------------------------------
    //
    // These run the fixture's own PagingClauseTemplate against its own engine, so a
    // preset that is syntactically wrong for an RDBMS fails here instead of in a
    // consumer's query. Every query orders by value: the OFFSET/FETCH form requires
    // an ORDER BY, and paging without a total order is not deterministic anyway.

    private const string OrderedSelect =
        "SELECT name AS Name, value AS Value FROM contract_items ORDER BY value";



    [SkippableFact]
    public async Task ExtractAsync_when_server_paging_is_configured_returns_the_expected_window()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        var extractor = new DbExtractor<ContractItem>(conn, OrderedSelect)
        {
            PagingClauseTemplate = Fixture.PagingClauseTemplate,
            ServerOffset = 1,
            ServerLimit = 2
        };

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Equal(2, results.Count);
        Assert.Equal("Item2", results[0].Name);
        Assert.Equal("Item3", results[1].Name);
    }



    [SkippableFact]
    public async Task ExtractAsync_when_paging_through_the_whole_table_yields_every_row_exactly_once()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 7);

        // 7 rows in pages of 3 deliberately leaves a partial final page.
        const int pageSize = 3;
        var seen = new List<int>();

        var offset = 0;
        while (true)
        {
            var extractor = new DbExtractor<ContractItem>(conn, OrderedSelect)
            {
                PagingClauseTemplate = Fixture.PagingClauseTemplate,
                ServerOffset = offset,
                ServerLimit = pageSize
            };

            var page = await extractor.ExtractAsync().ToListAsync();

            if (page.Count == 0)
            {
                break;
            }

            Assert.True(page.Count <= pageSize, $"page at offset {offset} returned {page.Count} rows");
            seen.AddRange(page.Select(item => item.Value));
            offset += pageSize;
        }

        // No gaps, no duplicates, and in order — the three ways paging goes wrong.
        Assert.Equal(Enumerable.Range(1, 7).Select(i => i * 10), seen);
    }



    [SkippableFact]
    public async Task ExtractAsync_when_ServerLimit_exceeds_the_rows_remaining_returns_only_what_is_left()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        var extractor = new DbExtractor<ContractItem>(conn, OrderedSelect)
        {
            PagingClauseTemplate = Fixture.PagingClauseTemplate,
            ServerOffset = 3,
            ServerLimit = 100
        };

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Equal(2, results.Count);
        Assert.Equal("Item4", results[0].Name);
        Assert.Equal("Item5", results[1].Name);
    }



    [SkippableFact]
    public async Task ExtractAsync_when_ServerOffset_is_past_the_last_row_yields_nothing()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        var extractor = new DbExtractor<ContractItem>(conn, OrderedSelect)
        {
            PagingClauseTemplate = Fixture.PagingClauseTemplate,
            ServerOffset = 50,
            ServerLimit = 10
        };

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Empty(results);
    }



    [SkippableFact]
    public async Task ExtractAsync_when_only_ServerLimit_is_set_pages_from_the_top()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        // Reversed deliberately. This previously asserted that a limit with no offset was a
        // silent no-op returning all 5 rows — the caller asking for 2 and getting everything.
        // ServerLimit now switches paging on and an unset offset means 0.
        var extractor = new DbExtractor<ContractItem>(conn, OrderedSelect)
        {
            PagingClauseTemplate = Fixture.PagingClauseTemplate,
            ServerLimit = 2
        };

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Equal(2, results.Count);
        Assert.Equal("Item1", results[0].Name);
        Assert.Equal("Item2", results[1].Name);
    }



    // ---- Generated SQL, counting and schema validation -----------------------

    [SkippableFact]
    public async Task ExtractAsync_with_a_generated_SELECT_maps_every_column()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 3);

        var extractor = new DbExtractor<ContractItem>(conn, new DbExtractorOptions { ValidateSchemaOnStart = true });

        var results = await extractor.ExtractAsync().ToListAsync();

        Assert.Equal
        (
            new[] { ("Item1", 10), ("Item2", 20), ("Item3", 30) },
            results.OrderBy(r => r.Value).Select(r => (r.Name, r.Value))
        );
    }



    [SkippableFact]
    public async Task CountAsync_with_the_default_query_counts_the_filtered_rows()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);
        await Fixture.SeedAsync(conn, rowCount: 5);

        var extractor = new DbExtractor<ContractItem>
        (
            conn,
            "SELECT name AS Name, value AS Value FROM contract_items WHERE value > @min;",
            new Dictionary<string, object> { ["min"] = 20 },
            options: null
        );

        Assert.Equal(3, await extractor.CountAsync());
    }



    [SkippableFact]
    public async Task ExtractAsync_with_ValidateSchemaOnStart_names_the_column_the_table_lacks()
    {
        Skip.IfNot(Fixture.Available, Fixture.UnavailableReason);

        using var conn = await Fixture.OpenConnectionAsync();
        await Fixture.ResetSchemaAsync(conn);

        var extractor = new DbExtractor<ItemWithMissingColumn>(conn, new DbExtractorOptions { ValidateSchemaOnStart = true });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await extractor.ExtractAsync().ToListAsync());

        Assert.Contains("'no_such_column'", ex.Message, StringComparison.Ordinal);
    }



    // Abstract: validation fails before a record is ever created.
    [Table("contract_items")]
    public abstract record ItemWithMissingColumn
    {
        [Column("no_such_column")]
        public abstract int Value { get; init; }
    }
}
