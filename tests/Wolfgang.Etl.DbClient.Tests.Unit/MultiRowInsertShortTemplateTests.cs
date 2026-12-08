using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// Pins the multi-row INSERT path for a template shorter than the per-row separator
/// allowance, so a wrong StringBuilder capacity (one that goes negative) is caught.
/// </summary>
public class MultiRowInsertShortTemplateTests
{
    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    private sealed class Item
    {
        public int Id { get; set; }
    }



    private static IAsyncEnumerable<Item> Items(int count) =>
        Enumerable
            .Range(1, count)
            .Select(i => new Item { Id = i })
            .ToAsyncEnumerable();



    private static SqliteConnection CreateConnection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE U (Id INTEGER)";
        create.ExecuteNonQuery();
        return connection;
    }



    [Fact]
    public async Task LoadAsync_with_InsertBatchSize_when_the_template_is_shorter_than_eight_characters_inserts_every_row()
    {
        using var connection = CreateConnection();

        // "(@Id)" is 5 characters and the prefix "INSERT INTO U VALUES " is 21, so ten rows
        // need a capacity well above zero; the batch fills completely in one statement.
        var loader = new DbLoader<Item>
        (
            connection,
            "INSERT INTO U VALUES (@Id)",
            new DbLoaderOptions { InsertBatchSize = 10 }
        );

        await loader.LoadAsync(Items(10));

        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM U";
        Assert.Equal
        (
            10L,
            Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture)
        );
    }
}
