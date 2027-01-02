using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// A value reaches the command the same way whichever binder carries it: next to an
/// <see cref="EtlParameter"/> or <see cref="DbParameter"/> or not, one row at a time or several, and
/// through Dapper's emitted binder or the reflection binder Native AOT uses.
/// </summary>
public class ParameterBindingParityTests
{
    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed class NullableRecord
    {
        public byte[]? Photo { get; set; }

        public int? Age { get; set; }

        public DayOfWeek? Day { get; set; }

        public string? Name { get; set; }
    }



    /// <summary>An in-memory SQLite connection that records the commands created on it.</summary>
    [ExcludeFromCodeCoverage]
    private sealed class CapturingConnection : SqliteConnection
    {
        internal CapturingConnection()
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



    private static async Task<List<string>> NamesAsync(SqliteConnection connection, string where, IDictionary<string, object> parameters)
    {
        var sut = new DbExtractor<PersonRecord>
        (
            connection,
            "SELECT id, first_name, last_name, age FROM People WHERE " + where + " ORDER BY id",
            parameters,
            options: null
        );

        var rows = await sut.ExtractAsync().ToListAsync();
        return rows.Select(r => r.FirstName).ToList();
    }



    [Fact]
    public async Task A_list_value_is_expanded_next_to_a_DbParameter()
    {
        using var connection = await TestDb.CreateConnectionWithDataAsync();

        var names = await NamesAsync
        (
            connection,
            "id IN @ids OR first_name = @name",
            new Dictionary<string, object>
            {
                ["ids"] = new[] { 1, 2 },
                ["name"] = new SqliteParameter("@name", "First5")
            }
        );

        Assert.Equal(["First1", "First2", "First5"], names);
    }



    [Fact]
    public async Task A_DbString_value_is_bound_next_to_an_EtlParameter()
    {
        using var connection = await TestDb.CreateConnectionWithDataAsync();

        var names = await NamesAsync
        (
            connection,
            "first_name = @name AND id = @id",
            new Dictionary<string, object>
            {
                ["@name"] = new DbString { Value = "First3", IsAnsi = true, Length = 20 },
                ["@id"] = new EtlParameter<int> { Value = 3 }
            }
        );

        Assert.Equal(["First3"], names);
    }



    [Fact]
    public void Plain_and_described_values_are_each_bound_once()
    {
        var supplied = new SqliteParameter("@b", 2);
        var sut = new EtlParameterSet
        (
            new Dictionary<string, object> { ["@b"] = supplied, ["@c"] = new EtlParameter<int> { Value = 3 } }
        );
        using var command = new SqliteCommand();

        ((SqlMapper.IDynamicParameters)sut).AddParameters(command, null!);

        Assert.Equal(["@b", "@c"], command.Parameters.Cast<SqliteParameter>().Select(p => p.ParameterName));
        Assert.Same(supplied, command.Parameters[0]);
    }



    [Fact]
    public void A_DbParameter_is_taken_out_of_the_previous_command_when_the_set_is_bound_again()
    {
        // A failed command never raises OnCompleted, so the next binding has to release the instance:
        // SqlClient and Npgsql reject one that is still in another command's collection.
        var supplied = new SqliteParameter("@b", 2);
        var sut = new EtlParameterSet(new Dictionary<string, object> { ["@b"] = supplied });
        using var first = new SqliteCommand();
        using var second = new SqliteCommand();

        sut.AddParameters(first, null!);
        sut.AddParameters(second, null!);

        Assert.Empty(first.Parameters);
        Assert.Same(supplied, Assert.Single(second.Parameters.Cast<SqliteParameter>()));
    }



    [Fact]
    public void A_DbParameter_is_released_when_the_command_completes()
    {
        var supplied = new SqliteParameter("@b", 2);
        var sut = new EtlParameterSet(new Dictionary<string, object> { ["@b"] = supplied });
        using var command = new SqliteCommand();

        sut.AddParameters(command, null!);
        sut.OnCompleted();

        Assert.Empty(command.Parameters);
    }



    [Fact]
    public void Releasing_a_DbParameter_the_provider_already_removed_does_nothing()
    {
        var supplied = new SqliteParameter("@b", 2);
        var sut = new EtlParameterSet(new Dictionary<string, object> { ["@b"] = supplied });
        using var command = new SqliteCommand();

        sut.AddParameters(command, null!);
        command.Parameters.Clear();
        sut.OnCompleted();

        Assert.Empty(command.Parameters);
    }



    // Mapped for this test only: Dapper's type map is process-wide.
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public enum AnsiCode
    {
        None,
    }



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed class TypedRecord
    {
        public byte[]? Binary { get; set; }

        public AnsiCode? Ansi { get; set; }

        public object? Untyped { get; set; }

        public List<int>? List { get; set; }
    }



    [Theory]
    [InlineData(nameof(TypedRecord.Binary), DbType.Binary)]
    [InlineData(nameof(TypedRecord.Ansi), DbType.AnsiString)]
    [InlineData(nameof(TypedRecord.Untyped), null)]
    [InlineData(nameof(TypedRecord.List), null)]
    public void The_type_of_a_null_comes_from_Dappers_type_map(string property, DbType? expected)
    {
        SqlMapper.AddTypeMap(typeof(AnsiCode), DbType.AnsiString);

        Assert.Equal(expected, DbLoader<TypedRecord>.GetNullDbType(typeof(TypedRecord).GetProperty(property)!));
    }



    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task A_null_is_sent_with_the_type_of_its_property_on_every_binder(int insertBatchSize, bool forceReflection)
    {
        using var connection = new CapturingConnection();
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE n (photo BLOB, age INTEGER, day INTEGER, name TEXT)";
            await create.ExecuteNonQueryAsync();
        }

        connection.Commands.Clear();
        var sut = new DbLoader<NullableRecord>
        (
            connection,
            "INSERT INTO n (photo, age, day, name) VALUES (@Photo, @Age, @Day, @Name)",
            new DbLoaderOptions { InsertBatchSize = insertBatchSize }
        )
        {
            ForceReflectionParameterBinder = forceReflection,
        };

        await sut.LoadAsync(new[] { new NullableRecord() }.ToAsyncEnumerable());

        var types = Assert.Single(connection.Commands)
            .Parameters
            .Cast<DbParameter>()
            .ToDictionary(p => p.ParameterName.TrimStart('@').Split('_')[0], p => p.DbType, StringComparer.Ordinal);
        Assert.Equal(DbType.Binary, types["Photo"]);
        Assert.Equal(DbType.Int32, types["Age"]);
        Assert.Equal(DbType.Int32, types["Day"]);
        Assert.Equal(DbType.String, types["Name"]);
    }
}
