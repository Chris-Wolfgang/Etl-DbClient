using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// Pins <see cref="DbLoader{TRecord}"/> behaviour that the local Stryker run on main 1d7f686
/// showed no test observing (#474): the load clock starting, the single-transaction path not
/// falling through to the chunked path, and the multi-row INSERT <c>VALUES</c> keyword search
/// at the start and the end of the command text.
/// </summary>
public class DbLoaderTransactionAndKeywordSurvivorTests
{
    [ExcludeFromCodeCoverage]
    public sealed record Row
    {
        public long Id { get; init; }

        public string Name { get; init; } = string.Empty;
    }



    private const string InsertRowSql = "INSERT INTO row (id, name) VALUES (@Id, @Name)";



    [Fact]
    public async Task GetProgressReport_after_a_load_that_took_time_reports_the_elapsed_time()
    {
        using var connection = TestDb.CreateConnection();
        await CreateRowTableAsync(connection);
        var loader = new DbLoader<Row>(connection, InsertRowSql, options: null);

        await loader.LoadAsync(SlowRowsAsync(2, delayMilliseconds: 40));

        Assert.InRange
        (
            loader.GetProgressReport().ElapsedMilliseconds,
            50L,
            long.MaxValue
        );
    }



    [Fact]
    public async Task LoadAsync_when_BatchSize_is_above_1_and_BatchCommitSize_is_set_loads_each_row_once()
    {
        using var connection = TestDb.CreateConnection();
        await CreateRowTableAsync(connection);

        var loader = new DbLoader<Row>
        (
            connection,
            InsertRowSql,
            new DbLoaderOptions { BatchSize = 3, BatchCommitSize = 2 }
        );

        // id is the primary key, so a second pass over the source would fail on the first row.
        await loader.LoadAsync(Rows(5).ToAsyncEnumerable());

        Assert.Equal(5L, await CountRowsAsync(connection));
        Assert.Equal(5, loader.GetProgressReport().CurrentItemCount);
    }



    [Fact]
    public async Task LoadAsync_with_InsertBatchSize_when_the_only_VALUES_is_the_start_of_an_identifier_throws_a_clear_error()
    {
        using var connection = TestDb.CreateConnection();
        await CreateRowTableAsync(connection);

        var loader = new DbLoader<Row>
        (
            connection,
            "ValuesTable (@Id, @Name)",
            new DbLoaderOptions { InsertBatchSize = 2 }
        );

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => loader.LoadAsync(Rows(2).ToAsyncEnumerable()));

        Assert.StartsWith
        (
            "InsertBatchSize > 1 requires CommandText to contain 'VALUES (template)'.",
            ex.Message,
            StringComparison.Ordinal
        );
    }



    [Fact]
    public async Task LoadAsync_with_InsertBatchSize_when_a_literal_ends_in_a_word_starting_with_values_finds_the_real_VALUES_keyword()
    {
        using var connection = TestDb.CreateConnection();
        await ExecuteAsync(connection, "CREATE TABLE row (id INTEGER PRIMARY KEY, name TEXT NOT NULL, note TEXT NOT NULL)");

        var loader = new DbLoader<Row>
        (
            connection,
            "INSERT INTO row (id, name, note) VALUES (@Id, @Name, 'valuesx')",
            new DbLoaderOptions { InsertBatchSize = 2 }
        );

        await loader.LoadAsync(Rows(3).ToAsyncEnumerable());

        Assert.Equal
        (
            new[] { "1|Name1|valuesx", "2|Name2|valuesx", "3|Name3|valuesx" },
            await ReadAsync(connection, "SELECT id, name, note FROM row ORDER BY id")
        );
    }



    [Fact]
    public async Task LoadAsync_when_BatchCommitSize_is_set_and_MaximumItemCount_stops_early_disposes_the_source()
    {
        using var connection = TestDb.CreateConnection();
        await CreateRowTableAsync(connection);

        var loader = new DbLoader<Row>
        (
            connection,
            InsertRowSql,
            new DbLoaderOptions { BatchCommitSize = 2, MaximumItemCount = 2 }
        );
        var source = new DisposalTrackingSource(Rows(5));

        await loader.LoadAsync(source);

        Assert.Equal(2L, await CountRowsAsync(connection));
        Assert.True(source.Disposed);
    }



    /// <summary>
    /// A source whose enumerator records when it is disposed. The loader stops at
    /// <c>MaximumItemCount</c> before the source ends, so only an explicit
    /// <see cref="IAsyncDisposable.DisposeAsync"/> call sets <see cref="Disposed"/>.
    /// </summary>
    private sealed class DisposalTrackingSource(IEnumerable<Row> rows) : IAsyncEnumerable<Row>, IAsyncEnumerator<Row>
    {
        // An array index, not IEnumerator<Row>.Current: InspectCode flagged Current both with and
        // without a null-forgiving '!', so avoid the enumerator's annotation altogether.
        private readonly Row[] _rows = rows.ToArray();



        private int _index = -1;



        public bool Disposed { get; private set; }



        public Row Current => _rows[_index];



        public IAsyncEnumerator<Row> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;



        public ValueTask<bool> MoveNextAsync() => new(++_index < _rows.Length);



        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }
    }



    private static IEnumerable<Row> Rows(int count) => Enumerable
        .Range(1, count)
        .Select(i => new Row { Id = i, Name = "Name" + i.ToString(CultureInfo.InvariantCulture) });



    private static async IAsyncEnumerable<Row> SlowRowsAsync(int count, int delayMilliseconds)
    {
        foreach (var row in Rows(count))
        {
            await Task.Delay(delayMilliseconds);
            yield return row;
        }
    }



    private static async Task CreateRowTableAsync(DbConnection connection)
        => await ExecuteAsync(connection, "CREATE TABLE row (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");



    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }



    private static async Task<long> CountRowsAsync(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM row";
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }



    private static async Task<List<string>> ReadAsync(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            var cells = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                cells[i] = Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? string.Empty;
            }

            rows.Add(string.Join("|", cells));
        }

        return rows;
    }
}
