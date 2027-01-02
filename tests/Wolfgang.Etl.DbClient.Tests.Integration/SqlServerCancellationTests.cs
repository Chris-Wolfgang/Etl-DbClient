using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Wolfgang.Etl.DbClient.Tests.Integration.Fixtures;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Integration;

/// <summary>
/// SqlClient reports a command cancelled in flight as a <see cref="SqlException"/>. The loader must
/// not mistake that for a failed row.
/// </summary>
[Collection("SqlServer")]
[Trait("Category", "sqlserver")]
public sealed class SqlServerCancellationTests
{
    private readonly SqlServerFixture _fixture;

    public SqlServerCancellationTests(SqlServerFixture fixture) => _fixture = fixture;



    [SkippableTheory]
    [InlineData(RowErrorHandling.Skip)]
    [InlineData(RowErrorHandling.Abort)]
    public async Task LoadAsync_cancelled_while_a_command_runs_throws_OperationCanceledException(RowErrorHandling errorHandling)
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        using var conn = await _fixture.OpenConnectionAsync();
        await _fixture.ResetSchemaAsync(conn);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = new DbLoader<ContractItem>
        (
            conn,
            "WAITFOR DELAY '00:01:00'; INSERT INTO dbo.contract_items (name, value) VALUES (@Name, @Value)",
            new DbLoaderOptions { ErrorHandling = errorHandling, CommandTimeout = TimeSpan.FromMinutes(5) }
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>
        (
            () => sut.LoadAsync(new[] { new ContractItem { Name = "a", Value = 1 } }.ToAsyncEnumerable(), cts.Token)
        );

        Assert.Equal(0, sut.CurrentErrorCount);
    }
}
