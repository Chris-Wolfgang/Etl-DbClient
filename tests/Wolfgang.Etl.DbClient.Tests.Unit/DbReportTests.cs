using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

public class DbReportTests
{
    [Fact]
    public void Constructor_sets_all_properties()
    {
        var report = new DbReport(10, 2, "SELECT 1", 500);

        Assert.Equal(10, report.CurrentItemCount);
        Assert.Equal(2, report.CurrentSkippedItemCount);
        Assert.Equal("SELECT 1", report.CommandText);
        Assert.Equal(500, report.ElapsedMilliseconds);
        Assert.Null(report.TotalItemCount);
    }



    [Fact]
    public void Constructor_with_totalItemCount_sets_TotalItemCount()
    {
        var report = new DbReport(10, 2, "SELECT 1", 500, 100);

        Assert.Equal(100, report.TotalItemCount);
    }



    [Fact]
    public void Constructor_derives_Elapsed_from_elapsedMilliseconds()
    {
        var report = new DbReport(10, 2, "SELECT 1", 500, 100);

        Assert.Equal(TimeSpan.FromMilliseconds(500), report.Elapsed);
        Assert.Equal(20, report.ItemsPerSecond, precision: 6);
        Assert.Equal(TimeSpan.FromSeconds(4.5), report.EstimatedRemaining);
    }



    [Fact]
    public async Task An_extractor_report_carries_the_timing_while_rows_are_read()
    {
        using var connection = TestDb.CreateContractConnection(4);
        var sut = new DbExtractor<ContractRecord>
        (
            connection,
            "SELECT Name, Value FROM ContractItems",
            new DbExtractorOptions { TotalCountQuery = _ => Task.FromResult(4) }
        );
        DbReport? midRun = null;

        await foreach (var _ in sut.ExtractAsync())
        {
            await Task.Delay(20);
            midRun ??= sut.GetProgressReport();
        }

        AssertHasTiming(midRun);
        Assert.NotNull(midRun!.EstimatedRemaining);
    }



    [Fact]
    public async Task A_loader_report_carries_the_timing_after_the_load()
    {
        using var connection = TestDb.CreateContractLoaderConnection();
        var sut = new DbLoader<ContractRecord>
        (
            connection,
            "INSERT INTO ContractItems (Name, Value) VALUES (@Name, @Value)",
            options: null
        );

        await sut.LoadAsync(new[] { new ContractRecord { Name = "a", Value = 1 } }.ToAsyncEnumerable());

        AssertHasTiming(sut.GetProgressReport());
    }



    private static void AssertHasTiming(DbReport? report)
    {
        Assert.NotNull(report);
        Assert.NotNull(report!.StartedAt);
        Assert.True(report.ItemsPerSecond > 0);
        Assert.Equal(report.ElapsedMilliseconds, (long)report.Elapsed.TotalMilliseconds);
    }



    [Fact]
    public void Equals_with_same_values_returns_true()
    {
        var a = new DbReport(10, 2, "SELECT 1", 500);
        var b = new DbReport(10, 2, "SELECT 1", 500);

        Assert.Equal(a, b);
    }



    [Fact]
    public void Equals_with_different_values_returns_false()
    {
        var a = new DbReport(10, 2, "SELECT 1", 500);
        var b = new DbReport(10, 2, "SELECT 1", 999);

        Assert.NotEqual(a, b);
    }



    [Fact]
    public void GetHashCode_with_same_values_returns_same_hash()
    {
        var a = new DbReport(10, 2, "SELECT 1", 500);
        var b = new DbReport(10, 2, "SELECT 1", 500);

        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }



    [Fact]
    public void ToString_contains_property_values()
    {
        var report = new DbReport(10, 2, "SELECT 1", 500);
        var str = report.ToString();

        Assert.Contains("SELECT 1", str, StringComparison.Ordinal);
    }
}
