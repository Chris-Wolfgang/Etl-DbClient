using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Wolfgang.Etl.DbClient.Tests.Integration.Fixtures;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Integration;

/// <summary>
/// Output / InputOutput <see cref="EtlParameter{T}"/> values must reach the caller after
/// <c>ExtractAsync</c>. SQLite rejects output parameters, so only a server provider can prove it.
/// </summary>
[Collection("SqlServer")]
[Trait("Category", "sqlserver")]
public sealed class SqlServerOutputParameterTests
{
    private readonly SqlServerFixture _fixture;

    public SqlServerOutputParameterTests(SqlServerFixture fixture) => _fixture = fixture;



    [SkippableFact]
    public async Task ExtractAsync_writes_Output_and_InputOutput_EtlParameter_values_back()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        using var conn = await _fixture.OpenConnectionAsync();
        await _fixture.ResetSchemaAsync(conn);
        await _fixture.SeedAsync(conn, rowCount: 3);

        using (var create = conn.CreateCommand())
        {
            create.CommandText =
                "CREATE OR ALTER PROCEDURE dbo.usp_items_with_total @total INT OUTPUT, @running INT OUTPUT AS " +
                "BEGIN SET @total = (SELECT COUNT(*) FROM dbo.contract_items); SET @running = @running + 100; " +
                "SELECT name AS Name, value AS Value FROM dbo.contract_items ORDER BY value; END";
            await create.ExecuteNonQueryAsync();
        }

        var total = new EtlParameter<int> { Direction = ParameterDirection.Output, DbType = DbType.Int32 };
        var running = new EtlParameter<int> { Value = 5, Direction = ParameterDirection.InputOutput, DbType = DbType.Int32 };

        var sut = new DbExtractor<ContractItem>
        (
            conn,
            "dbo.usp_items_with_total",
            new Dictionary<string, object> { ["@total"] = total, ["@running"] = running },
            new DbExtractorOptions { CommandType = CommandType.StoredProcedure }
        );

        var rows = await sut.ExtractAsync().ToListAsync();

        Assert.Equal(3, rows.Count);
        Assert.Equal(3, total.Value);
        Assert.Equal(105, running.Value);
    }



    // SqlClient refuses a parameter that still belongs to another command; SQLite does not check, so
    // only a server provider can prove that the extractor lets go of the caller's instance.
    [SkippableFact]
    public async Task A_caller_supplied_SqlParameter_works_for_the_count_and_for_every_run()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        using var conn = await _fixture.OpenConnectionAsync();
        await _fixture.ResetSchemaAsync(conn);
        await _fixture.SeedAsync(conn, rowCount: 3);

        var sut = new DbExtractor<ContractItem>
        (
            conn,
            "SELECT name AS Name, value AS Value FROM dbo.contract_items WHERE value >= @min",
            new Dictionary<string, object> { ["@min"] = new SqlParameter("@min", SqlDbType.Int) { Value = 1 } },
            options: null
        );

        Assert.Equal(3, await sut.CountAsync());
        Assert.Equal(3, (await sut.ExtractAsync().ToListAsync()).Count);
        Assert.Equal(3, (await sut.ExtractAsync().ToListAsync()).Count);
    }



    // An untyped null goes to SQL Server as nvarchar, which it will not convert to varbinary.
    [SkippableTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_null_byte_array_loads_one_row_at_a_time_and_in_a_multi_row_INSERT(int insertBatchSize)
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        using var conn = await _fixture.OpenConnectionAsync();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = "DROP TABLE IF EXISTS dbo.photos; CREATE TABLE dbo.photos (id INT NOT NULL, photo VARBINARY(MAX) NULL)";
            await create.ExecuteNonQueryAsync();
        }

        var sut = new DbLoader<PhotoRecord>
        (
            conn,
            "INSERT INTO dbo.photos (id, photo) VALUES (@Id, @Photo)",
            new DbLoaderOptions { InsertBatchSize = insertBatchSize }
        );

        await sut.LoadAsync(new[] { new PhotoRecord { Id = 1 }, new PhotoRecord { Id = 2, Photo = [1, 2] } }.ToAsyncEnumerable());

        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM dbo.photos WHERE photo IS NULL";
        Assert.Equal(1, await count.ExecuteScalarAsync());
    }



    [ExcludeFromCodeCoverage]
    public sealed class PhotoRecord
    {
        public int Id { get; set; }

        public byte[]? Photo { get; set; }
    }



    // The library does not know the provider's limits, so a statement over them fails as a whole.
    [SkippableFact]
    public async Task A_multi_row_INSERT_over_the_2100_parameter_limit_fails_and_writes_nothing()
    {
        Skip.IfNot(_fixture.Available, _fixture.UnavailableReason);

        using var conn = await _fixture.OpenConnectionAsync();
        await _fixture.ResetSchemaAsync(conn);
        var loader = new DbLoader<ContractItem>(conn, WriteMode.Insert, new DbLoaderOptions { InsertBatchSize = 1100 });

        await Assert.ThrowsAsync<SqlException>
        (
            () => loader.LoadAsync
            (
                Enumerable
                    .Range(1, 1100)
                    .Select(i => new ContractItem { Name = "n", Value = i })
                    .ToAsyncEnumerable()
            )
        );

        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM dbo.contract_items";
        Assert.Equal(0, await count.ExecuteScalarAsync());
    }
}
