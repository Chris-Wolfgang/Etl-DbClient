using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// Pins the command text the multi-row INSERT path (<c>InsertBatchSize &gt; 1</c>) builds from the
/// VALUES template, for the template-scanner cases the Stryker run on DbLoader.cs showed no test
/// observing (#474): the space after VALUES, string literals that end in an escaped quote or never
/// end, <c>@@</c> system variables and a lone <c>@</c>.
/// </summary>
public class MultiRowInsertCommandTextSurvivorTests
{
    [ExcludeFromCodeCoverage]
    public sealed record Thing
    {
        public long Id { get; init; }

        public string Name { get; init; } = string.Empty;
    }



    [Fact]
    public async Task A_multi_row_insert_writes_one_numbered_row_template_per_record_after_VALUES_and_a_space()
    {
        using var connection = await CreateConnectionAsync();

        await Loader(connection, "INSERT INTO T (Id, Name) VALUES (@Id, @Name)").LoadAsync(Things(2));

        Assert.Equal
        (
            "INSERT INTO T (Id, Name) VALUES (@Id_0, @Name_0),(@Id_1, @Name_1)",
            Assert.Single(InsertCommands(connection)).CommandText
        );
    }



    [Fact]
    public async Task A_multi_row_insert_with_an_unterminated_string_literal_sends_it_to_the_provider_to_reject()
    {
        using var connection = await CreateConnectionAsync();

        var ex = await Record.ExceptionAsync
        (
            () => Loader(connection, "INSERT INTO T (Id, Note) VALUES (@Id, 'never closed)").LoadAsync(Things(2))
        );

        // The scan stops at the end of the template; SQLite is the one that reports the bad SQL.
        Assert.IsType<SqliteException>(ex);
    }



    [Fact]
    public async Task A_multi_row_insert_binds_a_parameter_that_follows_a_literal_ending_in_an_escaped_quote()
    {
        using var connection = await CreateConnectionAsync();

        await Loader(connection, "INSERT INTO T (Id, Note, Name) VALUES (@Id, 'a''', @Name)").LoadAsync(Things(2));

        Assert.Equal(new[] { "a'|n1", "a'|n2" }, await ReadAsync(connection, "SELECT Note || '|' || Name FROM T ORDER BY Id"));
    }



    [Fact]
    public async Task A_multi_row_insert_leaves_a_system_variable_as_written_and_numbers_the_parameters_after_it()
    {
        using var connection = await CreateConnectionAsync();
        var sut = Loader(connection, "INSERT INTO T (Id, Note, Name) VALUES (@Id, @@ROWCOUNT+1, @Name)");

        // SQLite has no @@ variables and rejects the SQL; the command text it was sent is what matters.
        var ex = await Record.ExceptionAsync(() => sut.LoadAsync(Things(2)));

        Assert.IsType<SqliteException>(ex);
        Assert.Equal
        (
            "INSERT INTO T (Id, Note, Name) VALUES (@Id_0, @@ROWCOUNT+1, @Name_0),(@Id_1, @@ROWCOUNT+1, @Name_1)",
            Assert.Single(InsertCommands(connection)).CommandText
        );
    }



    [Fact]
    public async Task A_multi_row_insert_leaves_an_at_sign_that_starts_no_name_as_written()
    {
        using var connection = await CreateConnectionAsync();
        var sut = Loader(connection, "INSERT INTO T (Id, Note, Name) VALUES (@Id, @ , @Name)");

        var ex = await Record.ExceptionAsync(() => sut.LoadAsync(Things(2)));

        Assert.IsType<SqliteException>(ex);
        Assert.Equal
        (
            "INSERT INTO T (Id, Note, Name) VALUES (@Id_0, @ , @Name_0),(@Id_1, @ , @Name_1)",
            Assert.Single(InsertCommands(connection)).CommandText
        );
    }



    private static DbLoader<Thing> Loader(DbConnection connection, string sql) =>
        new(connection, sql, new DbLoaderOptions { InsertBatchSize = 2 });



    private static IAsyncEnumerable<Thing> Things(int count) => Enumerable
        .Range(1, count)
        .Select(i => new Thing { Id = i, Name = "n" + i })
        .ToAsyncEnumerable();



    private static IEnumerable<DbCommand> InsertCommands(CapturingSqliteConnection connection) => connection
        .Commands
        .Where(command => command.CommandText.StartsWith("INSERT", StringComparison.Ordinal));



    private static async Task<CapturingSqliteConnection> CreateConnectionAsync()
    {
        var connection = new CapturingSqliteConnection();
        await connection.OpenAsync();
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE T (Id INTEGER, Name TEXT, Note TEXT)";
        await create.ExecuteNonQueryAsync();
        return connection;
    }



    private static async Task<List<string>> ReadAsync(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var values = new List<string>();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }



    /// <summary>An in-memory SQLite connection that records every command created on it.</summary>
    [ExcludeFromCodeCoverage]
    private sealed class CapturingSqliteConnection : SqliteConnection
    {
        internal CapturingSqliteConnection()
            : base("Data Source=:memory:")
        {
        }



        internal List<DbCommand> Commands { get; } = [];



        protected override DbCommand CreateDbCommand()
        {
            var command = base.CreateDbCommand();
            Commands.Add(command);
            return command;
        }
    }
}
