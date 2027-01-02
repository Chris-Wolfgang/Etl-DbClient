using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Wolfgang.Etl.ErrorPolicies;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// <c>SkipItemCount</c> and <c>MaximumItemCount</c> bound what a stage touches, not only what it
/// yields or writes: nothing is read or pulled past the limit, and a row inside the skip window is
/// never mapped.
/// </summary>
public class SkipAndMaximumItemCountTests
{
    private const string InsertSql = "INSERT INTO ContractItems (Name, Value) VALUES (@Name, @Value)";

    // Value 'bad' cannot be mapped to ContractRecord.Value (int).
    private const string SelectWithBadRow3 =
        "SELECT 'a' AS Name, 1 AS Value UNION ALL SELECT 'b', 2 UNION ALL SELECT 'c', 'bad' UNION ALL SELECT 'd', 4";

    private const string SelectWithBadRow1 =
        "SELECT 'a' AS Name, 'bad' AS Value UNION ALL SELECT 'b', 2 UNION ALL SELECT 'c', 3 UNION ALL SELECT 'd', 4";



    [Fact]
    public async Task A_bad_row_past_MaximumItemCount_does_not_fail_the_extract()
    {
        using var connection = TestDb.CreateConnection();
        var sut = new DbExtractor<ContractRecord>(connection, SelectWithBadRow3, new DbExtractorOptions { MaximumItemCount = 2 });

        var rows = await sut.ExtractAsync().ToListAsync();

        Assert.Equal(["a", "b"], rows.Select(r => r.Name));
    }



    [Fact]
    public async Task A_bad_row_past_MaximumItemCount_is_not_counted_as_an_error()
    {
        using var connection = TestDb.CreateConnection();
        var sut = new DbExtractor<ContractRecord>
        (
            connection,
            SelectWithBadRow3,
            new DbExtractorOptions { MaximumItemCount = 2, ErrorPolicy = ItemErrorPolicy.Skip }
        );

        await sut.ExtractAsync().ToListAsync();

        Assert.Equal(0, sut.CurrentErrorItemCount);
    }



    [Fact]
    public async Task A_bad_row_inside_the_skip_window_is_skipped_unmapped()
    {
        using var connection = TestDb.CreateConnection();
        var sut = new DbExtractor<ContractRecord>(connection, SelectWithBadRow1, new DbExtractorOptions { SkipItemCount = 1 });

        var rows = await sut.ExtractAsync().ToListAsync();

        Assert.Equal(["b", "c", "d"], rows.Select(r => r.Name));
    }



    [Fact]
    public async Task A_bad_row_inside_the_skip_window_uses_one_slot_and_is_not_an_error()
    {
        using var connection = TestDb.CreateConnection();
        var sut = new DbExtractor<ContractRecord>
        (
            connection,
            SelectWithBadRow1,
            new DbExtractorOptions { SkipItemCount = 2, ErrorPolicy = ItemErrorPolicy.Skip }
        );

        var rows = await sut.ExtractAsync().ToListAsync();

        Assert.Equal(["c", "d"], rows.Select(r => r.Name));
        Assert.Equal(2, sut.CurrentSkippedItemCount);
        Assert.Equal(0, sut.CurrentErrorItemCount);
    }



    [Fact]
    public async Task A_bad_row_after_the_skip_window_does_not_use_a_slot()
    {
        using var connection = TestDb.CreateConnection();
        var sut = new DbExtractor<ContractRecord>
        (
            connection,
            SelectWithBadRow3,
            new DbExtractorOptions { SkipItemCount = 1, ErrorPolicy = ItemErrorPolicy.Skip }
        );

        var rows = await sut.ExtractAsync().ToListAsync();

        Assert.Equal(["b", "d"], rows.Select(r => r.Name));
        Assert.Equal(1, sut.CurrentSkippedItemCount);
        Assert.Equal(1, sut.CurrentErrorItemCount);
    }



    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(4, 1, 0)]
    [InlineData(1, 4, 0)]
    [InlineData(1, 1, 2)]
    [InlineData(4, 1, 2)]
    [InlineData(1, 4, 2)]
    public async Task The_loader_pulls_nothing_past_MaximumItemCount(int batchSize, int insertBatchSize, int skip)
    {
        using var connection = TestDb.CreateContractLoaderConnection();
        var pulled = 0;
        var sut = new DbLoader<ContractRecord>
        (
            connection,
            InsertSql,
            new DbLoaderOptions
            {
                BatchSize = batchSize,
                InsertBatchSize = insertBatchSize,
                SkipItemCount = skip,
                MaximumItemCount = 3
            }
        );

        await sut.LoadAsync(Rows(10, () => pulled++));

        Assert.Equal(skip + 3, pulled);
        Assert.Equal(3, await TestDb.CountRowsAsync(connection, "ContractItems"));
        Assert.Equal(skip, sut.CurrentSkippedItemCount);
    }



    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task The_extractor_logs_the_limit_only_when_it_is_reached(int maximumItemCount, bool expected)
    {
        var logger = new SpyLogger<DbExtractor<ContractRecord>>();
        using var connection = TestDb.CreateContractConnection(2);
        var sut = new DbExtractor<ContractRecord>
        (
            connection,
            "SELECT Name, Value FROM ContractItems",
            new DbExtractorOptions { MaximumItemCount = maximumItemCount },
            logger: logger
        );

        await sut.ExtractAsync().ToListAsync();

        Assert.Equal
        (
            expected,
            logger.Entries.Any(e => e.Level == LogLevel.Debug && e.Message.Contains("reached, stopping extraction", StringComparison.Ordinal))
        );
    }



    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    public async Task The_loader_disposes_its_source_whether_it_stops_at_the_limit_or_reads_to_the_end(int maximumItemCount)
    {
        using var connection = TestDb.CreateContractLoaderConnection();
        var disposed = 0;
        var sut = new DbLoader<ContractRecord>(connection, InsertSql, new DbLoaderOptions { MaximumItemCount = maximumItemCount });

        await sut.LoadAsync(RowsWithCleanup(() => disposed++));

        Assert.Equal(1, disposed);
    }



    private static async IAsyncEnumerable<ContractRecord> RowsWithCleanup(Action onDispose)
    {
        try
        {
            for (var i = 1; i <= 3; i++)
            {
                yield return new ContractRecord { Name = "n" + i, Value = i };
                await Task.Yield();
            }
        }
        finally
        {
            onDispose();
        }
    }



    private static async IAsyncEnumerable<ContractRecord> Rows(int count, Action onPull)
    {
        for (var i = 1; i <= count; i++)
        {
            onPull();
            yield return new ContractRecord { Name = "n" + i, Value = i };
            await Task.Yield();
        }
    }
}
