using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// A cancelled operation is reported as a cancellation, also when the provider surfaces it as its own
/// <see cref="DbException"/> (SqlClient does), and a cancelled load rolls its transaction back.
/// </summary>
public class CancellationReportingTests
{
    private const string InsertSql = "INSERT INTO ContractItems (Name, Value) VALUES (@Name, @Value)";

    // The SQL function cancels the token and then fails, so the command that was already running ends
    // in a SqliteException: the shape SqlClient gives a command cancelled in flight.
    private const string CancelledInFlightSql = "INSERT INTO ContractItems (Name, Value) VALUES (@Name, cancel_and_fail(@Value))";



    [ExcludeFromCodeCoverage]
    [Table("no_such_table")]
    [UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
    private sealed class UnmappedTableRecord
    {
        public int Id { get; set; }
    }



    /// <summary>A SQLite connection that runs a callback each time one of its readers is executed.</summary>
    [ExcludeFromCodeCoverage]
    private sealed class CallbackConnection : SqliteConnection
    {
        private readonly Action _onExecuteReader;



        internal CallbackConnection(Action onExecuteReader)
            : base("Data Source=:memory:")
        {
            _onExecuteReader = onExecuteReader;
        }



        protected override DbCommand CreateDbCommand() => new CallbackCommand(_onExecuteReader) { Connection = this };
    }



    [ExcludeFromCodeCoverage]
    private sealed class CallbackCommand : SqliteCommand
    {
        private readonly Action _onExecuteReader;



        internal CallbackCommand(Action onExecuteReader)
        {
            _onExecuteReader = onExecuteReader;
        }



        // Runs the query synchronously after the callback: SqliteCommand's own async override would
        // see the cancelled token first and never reach the provider failure under test.
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            _onExecuteReader();
            return Task.FromResult(ExecuteDbDataReader(behavior));
        }
    }



    private static async IAsyncEnumerable<ContractRecord> Rows(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            yield return new ContractRecord { Name = "n" + i, Value = i };
            await Task.Yield();
        }
    }



    private static SqliteConnection CreateCancellingConnection(CancellationTokenSource cts)
    {
        var connection = TestDb.CreateContractLoaderConnection();
        connection.CreateFunction<long, long>
        (
            "cancel_and_fail",
            _ =>
            {
                cts.Cancel();
                throw new InvalidOperationException("cancelled by user");
            }
        );
        return connection;
    }



    [Fact]
    public async Task A_cancelled_load_rolls_back_its_transaction_and_logs_no_error()
    {
        using var cts = new CancellationTokenSource();
        using var connection = TestDb.CreateContractLoaderConnection();
        var logger = new SpyLogger<DbLoader<ContractRecord>>();
        var sut = new DbLoader<ContractRecord>(connection, InsertSql, new DbLoaderOptions(), logger: logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>
        (
            () => sut.LoadAsync
            (
                CancelBeforeSecondRow(cts),
                cts.Token
            )
        );

        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(logger.Entries, e => string.Equals(e.Message, "Auto-managed transaction rolled back", StringComparison.Ordinal));
        Assert.Equal(0, await TestDb.CountRowsAsync(connection, "ContractItems"));
    }



    private static async IAsyncEnumerable<ContractRecord> CancelBeforeSecondRow(CancellationTokenSource cts)
    {
        yield return new ContractRecord { Name = "n1", Value = 1 };
        await Task.Yield();
        cts.Cancel();
        yield return new ContractRecord { Name = "n2", Value = 2 };
    }



    [Fact]
    public async Task A_row_whose_command_is_cancelled_in_flight_is_not_counted_as_a_failed_row()
    {
        using var cts = new CancellationTokenSource();
        using var connection = CreateCancellingConnection(cts);
        var sut = new DbLoader<ContractRecord>
        (
            connection,
            CancelledInFlightSql,
            new DbLoaderOptions { ErrorHandling = RowErrorHandling.Skip, MaxErrorCount = 1 }
        );

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => sut.LoadAsync(Rows(3), cts.Token));

        Assert.IsType<SqliteException>(ex.InnerException);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal("The load was cancelled.", ex.Message);
        Assert.Equal(0, sut.CurrentErrorCount);
    }



    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public async Task A_load_cancelled_in_flight_throws_OperationCanceledException_on_every_write_path(int batchSize, int insertBatchSize)
    {
        using var cts = new CancellationTokenSource();
        using var connection = CreateCancellingConnection(cts);
        var sut = new DbLoader<ContractRecord>
        (
            connection,
            CancelledInFlightSql,
            new DbLoaderOptions { BatchSize = batchSize, InsertBatchSize = insertBatchSize }
        );

        await Assert.ThrowsAsync<OperationCanceledException>(() => sut.LoadAsync(Rows(3), cts.Token));
    }



    [Fact]
    public async Task A_provider_failure_without_a_cancellation_still_reaches_the_caller_unchanged()
    {
        using var cts = new CancellationTokenSource();
        using var connection = TestDb.CreateContractLoaderConnection();
        var sut = new DbLoader<ContractRecord>(connection, "INSERT INTO no_such_table (Name) VALUES (@Name)", new DbLoaderOptions());

        await Assert.ThrowsAsync<SqliteException>(() => sut.LoadAsync(Rows(1), cts.Token));
    }



    [Fact]
    public async Task Schema_validation_cancelled_in_flight_does_not_report_a_missing_table()
    {
        using var cts = new CancellationTokenSource();
        using var connection = new CallbackConnection(cts.Cancel);
        connection.Open();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>
        (
            () => DbSchemaValidator.ValidateAsync<UnmappedTableRecord>(connection, cts.Token)
        );

        Assert.IsType<SqliteException>(ex.InnerException);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal("The schema validation was cancelled.", ex.Message);
    }
}
