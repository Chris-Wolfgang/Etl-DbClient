using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// The places that rewrite the caller's SQL text read it the way the database does: string literals,
/// quoted identifiers and comments are not code.
/// </summary>
public class SqlTextScanningTests
{
    private static async Task<SqliteConnection> CreateTableAsync(string columns)
    {
        var connection = TestDb.CreateConnection();
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE t (Name TEXT, Value INTEGER" + columns + ")";
        await create.ExecuteNonQueryAsync();
        return connection;
    }



    private static async Task LoadThreeRowsAsync(SqliteConnection connection, string commandText)
    {
        var sut = new DbLoader<ContractRecord>(connection, commandText, new DbLoaderOptions { InsertBatchSize = 2 });
        await sut.LoadAsync
        (
            Enumerable
                .Range(1, 3)
                .Select(i => new ContractRecord { Name = "n" + i, Value = i })
                .ToAsyncEnumerable()
        );
    }



    [Theory]
    [InlineData("INSERT INTO t (Name, Value, note) VALUES (@Name, @Value, 'default values')")]
    [InlineData("INSERT INTO t (Name, Value, note) VALUES (@Name, @Value, 'it''s the values')")]
    [InlineData("INSERT INTO t (Name, Value, note) VALUES (@Name, @Value, ' values (1)')")]
    [InlineData("INSERT INTO t (Name, Value, note) -- don't drop the values\n VALUES (@Name, @Value, 'x')")]
    [InlineData("INSERT INTO t (Name, Value, note) /* don't use these values */ VALUES (@Name, @Value, 'x')")]
    [InlineData("INSERT INTO t (Name, Value, note) VALUES (@Name, @Value, /* not the values */ 'x')")]
    [InlineData("INSERT INTO t (Name, Value, note) VALUES (@Name, @Value, -- not the values\n 'x')")]
    public async Task A_multi_row_INSERT_finds_the_VALUES_keyword_outside_literals_and_comments(string commandText)
    {
        using var connection = await CreateTableAsync(", note TEXT");

        await LoadThreeRowsAsync(connection, commandText);

        Assert.Equal(3, await TestDb.CountRowsAsync(connection, "t"));
    }



    [Theory]
    [InlineData("\"the ' values\"")]
    [InlineData("`the ' values`")]
    [InlineData("[the ' values]")]
    public async Task A_multi_row_INSERT_reads_past_an_apostrophe_in_a_quoted_identifier(string column)
    {
        using var connection = await CreateTableAsync(", " + column + " TEXT");

        await LoadThreeRowsAsync(connection, $"INSERT INTO t (Name, {column}, Value) VALUES (@Name, 'x', @Value)");

        Assert.Equal(3, await TestDb.CountRowsAsync(connection, "t"));
    }



    [Theory]
    [InlineData("INSERT INTO t /* VALUES (@Name, @Value)")]
    [InlineData("INSERT INTO t -- VALUES (@Name, @Value)")]
    [InlineData("INSERT INTO t ' VALUES (@Name, @Value)")]
    public async Task A_VALUES_clause_that_is_only_comment_or_literal_text_is_reported_as_missing(string commandText)
    {
        using var connection = await CreateTableAsync(string.Empty);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadThreeRowsAsync(connection, commandText));

        Assert.Contains("to contain 'VALUES (template)'", ex.Message, StringComparison.Ordinal);
    }



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    private sealed class ValuesRecord
    {
        public string Name { get; set; } = string.Empty;

        public string Values { get; set; } = string.Empty;
    }



    // A dry run parses the statement and executes nothing, so the text only has to be readable, not
    // valid for SQLite. Misreading it raises the missing-VALUES or the template error.
    [Theory]
    [InlineData("INSERT INTO a-b VALUES (@Name)")]
    [InlineData("INSERT INTO a/b VALUES (@Name)")]
    [InlineData("INSERT INTO t (Name)\n-- don't\nVALUES (@Name)")]
    [InlineData("INSERT INTO t /* a *//* don't */ VALUES (@Name)")]
    [InlineData("INSERT INTO [a][don't] VALUES (@Name)")]
    [InlineData("INSERT INTO \"t\"VALUES (@Name)")]
    [InlineData("INSERT INTO [t]VALUES (@Name)")]
    [InlineData("INSERT INTO `t`VALUES (@Name)")]
    [InlineData("INSERT INTO t VALUES (@Name, _VALUES(1))")]
    [InlineData("INSERT INTO t VALUES (@Name, @VALUES, (1))")]
    [InlineData("INSERT INTO t VALUES (@Name, :VALUES(1))")]
    [InlineData("INSERT INTO t VALUES (@Name, ?VALUES(1))")]
    [InlineData("INSERT INTO t VALUES (@Name, $VALUES(1))")]
    [InlineData("INSERT INTO t VALUES (@Name, #VALUES(1))")]
    [InlineData("INSERT INTO t VALUES (@Name, x.VALUES(1))")]
    public async Task A_multi_row_INSERT_reads_its_VALUES_clause_past_this_text(string commandText)
    {
        using var connection = TestDb.CreateConnection();
        var sut = new DbLoader<ValuesRecord>(connection, commandText, new DbLoaderOptions { InsertBatchSize = 2, IsDryRun = true });

        await sut.LoadAsync(new[] { new ValuesRecord() }.ToAsyncEnumerable());

        Assert.Equal(1, sut.CurrentItemCount);
    }



    [Fact]
    public async Task The_default_count_survives_a_trailing_line_comment()
    {
        using var connection = TestDb.CreateContractConnection(4);
        var sut = new DbExtractor<ContractRecord>(connection, "SELECT Name, Value FROM ContractItems -- all of them", options: null);

        Assert.Equal(4, await sut.CountAsync());
    }



    [Fact]
    public async Task Server_paging_survives_a_trailing_line_comment()
    {
        using var connection = TestDb.CreateContractConnection(4);
        var sut = new DbExtractor<ContractRecord>
        (
            connection,
            "SELECT Name, Value FROM ContractItems ORDER BY Value -- oldest first",
            new DbExtractorOptions { ServerLimit = 2, PagingClauseTemplate = PagingClauseTemplates.Sqlite }
        );

        List<ContractRecord> rows = await sut.ExtractAsync().ToListAsync();

        Assert.Equal(2, rows.Count);
    }
}
