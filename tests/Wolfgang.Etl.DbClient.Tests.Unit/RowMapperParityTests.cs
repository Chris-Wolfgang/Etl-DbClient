using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Wolfgang.Etl.ErrorPolicies;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// Extracts the same query through Dapper's emitted row parser and through
/// <see cref="ReflectionRowMapper{TRecord}"/> (the Native AOT path) and requires the same outcome,
/// failures included.
/// </summary>
[Collection(StrictColumnMappingCollection.Name)]
public class RowMapperParityTests
{
    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed class ThrowingSetterRecord
    {
        private long _price;



        public long Price
        {
            get => _price;
            set => _price = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "negative price");
        }
    }



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed record ThrowingConstructorRecord
    {
        public ThrowingConstructorRecord(long price)
        {
            Price = price >= 0 ? price : throw new ArgumentOutOfRangeException(nameof(price), "negative price");
        }



        public long Price { get; }
    }



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed class ThrowingParameterlessRecord
    {
        public ThrowingParameterlessRecord()
        {
            throw new NotSupportedException("not today");
        }



        public long Price { get; set; }
    }



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed record PositionalColumnRecord([property: Column("first_name")] string FirstName, long Id);



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed class PlainRecord
    {
        public long Id { get; set; }
    }



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed class AnnotatedRecord
    {
        [Column("the_id")]
        public long Id { get; set; }
    }



    private const string PricesWithNegativeRow2 = "SELECT 5 AS Price UNION ALL SELECT -1 UNION ALL SELECT 7";



    private static async Task<List<T>> ExtractAsync<T>(string sql, bool forceReflection, DbExtractorOptions? options = null)
        where T : notnull
    {
        using var connection = TestDb.CreateConnection();
        var sut = new DbExtractor<T>(connection, sql, options)
        {
            ForceReflectionRowMapper = forceReflection,
        };
        return await sut.ExtractAsync().ToListAsync();
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_whose_setter_throws_is_skipped_by_the_error_policy(bool forceReflection)
    {
        var rows = await ExtractAsync<ThrowingSetterRecord>
        (
            PricesWithNegativeRow2,
            forceReflection,
            new DbExtractorOptions { ErrorPolicy = ItemErrorPolicy.Skip }
        );

        Assert.Equal([5L, 7L], rows.Select(r => r.Price));
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_whose_constructor_throws_is_skipped_by_the_error_policy(bool forceReflection)
    {
        var rows = await ExtractAsync<ThrowingConstructorRecord>
        (
            PricesWithNegativeRow2,
            forceReflection,
            new DbExtractorOptions { ErrorPolicy = ItemErrorPolicy.Skip }
        );

        Assert.Equal([5L, 7L], rows.Select(r => r.Price));
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_setter_failure_surfaces_as_a_DataException_holding_the_original(bool forceReflection)
    {
        var ex = await Assert.ThrowsAsync<DataException>(() => ExtractAsync<ThrowingSetterRecord>("SELECT -1 AS Price", forceReflection));

        Assert.IsType<ArgumentOutOfRangeException>(ex.InnerException);
        Assert.StartsWith("Error parsing column 0 (Price=-1 - ", ex.Message, StringComparison.Ordinal);
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_constructor_failure_surfaces_as_a_DataException_holding_the_original(bool forceReflection)
    {
        var ex = await Assert.ThrowsAsync<DataException>(() => ExtractAsync<ThrowingConstructorRecord>("SELECT -1 AS Price", forceReflection));

        Assert.IsType<ArgumentOutOfRangeException>(ex.InnerException);
    }



    [Fact]
    public async Task A_constructor_failure_on_the_reflection_path_names_the_type_and_the_cause()
    {
        var ex = await Assert.ThrowsAsync<DataException>(() => ExtractAsync<ThrowingConstructorRecord>("SELECT -1 AS Price", forceReflection: true));

        Assert.StartsWith
        (
            "Error constructing " + typeof(ThrowingConstructorRecord).FullName + ": negative price",
            ex.Message,
            StringComparison.Ordinal
        );
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_parameterless_constructor_failure_reaches_the_caller_unwrapped(bool forceReflection)
    {
        await Assert.ThrowsAsync<NotSupportedException>(() => ExtractAsync<ThrowingParameterlessRecord>("SELECT 1 AS Price", forceReflection));
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_positional_record_with_a_Column_attribute_is_built_from_the_named_column(bool forceReflection)
    {
        var rows = await ExtractAsync<PositionalColumnRecord>("SELECT 'Ada' AS first_name, 7 AS Id", forceReflection);

        Assert.Equal([new PositionalColumnRecord("Ada", 7)], rows);
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_positional_record_with_a_Column_attribute_still_accepts_the_property_name(bool forceReflection)
    {
        var rows = await ExtractAsync<PositionalColumnRecord>("SELECT 'Ada' AS FirstName, 7 AS Id", forceReflection);

        Assert.Equal([new PositionalColumnRecord("Ada", 7)], rows);
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_positional_record_whose_column_is_missing_is_reported(bool forceReflection)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExtractAsync<PositionalColumnRecord>("SELECT 7 AS Id", forceReflection));
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Strict_mapping_ignores_an_extra_column_on_a_type_without_Column_attributes(bool forceReflection)
    {
        var rows = await WithStrictMappingAsync(() => ExtractAsync<PlainRecord>("SELECT 7 AS Id, 1 AS Extra", forceReflection));

        Assert.Equal([7L], rows.Select(r => r.Id));
    }



    [ExcludeFromCodeCoverage]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    public sealed record PlainPositionalRecord(long Id);



    // Reflection path only: Dapper needs a constructor parameter for every column.
    [Fact]
    public async Task Strict_mapping_ignores_an_extra_column_on_a_positional_record_without_Column_attributes()
    {
        var rows = await WithStrictMappingAsync(() => ExtractAsync<PlainPositionalRecord>("SELECT 7 AS Id, 1 AS Extra", forceReflection: true));

        Assert.Equal([new PlainPositionalRecord(7)], rows);
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Strict_mapping_rejects_an_extra_column_on_a_type_with_a_Column_attribute(bool forceReflection)
    {
        await Assert.ThrowsAsync<InvalidOperationException>
        (
            () => WithStrictMappingAsync(() => ExtractAsync<AnnotatedRecord>("SELECT 7 AS the_id, 1 AS Extra", forceReflection))
        );
    }



    private static async Task<T> WithStrictMappingAsync<T>(Func<Task<T>> body)
    {
        var previous = DbClientOptions.StrictColumnMapping;
        DbClientOptions.StrictColumnMapping = true;
        try
        {
            return await body();
        }
        finally
        {
            DbClientOptions.StrictColumnMapping = previous;
        }
    }
}
