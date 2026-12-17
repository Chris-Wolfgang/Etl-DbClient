// CS8765: the BCL DbConnection/DbCommand setters carry [AllowNull], which an override cannot mirror here.
#pragma warning disable CS8765
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Unit;

/// <summary>
/// Pins <see cref="DbLoader{TRecord}"/> behaviour that the Stryker run on DbLoader.cs showed no
/// test observing (#474): a batched load that ends on a full batch sends no extra, empty batch,
/// and the transaction the loader begins itself is disposed once the load ends.
/// </summary>
public class DbLoaderBatchAndDisposalSurvivorTests
{
    [ExcludeFromCodeCoverage]
    public sealed record Row
    {
        public long Id { get; init; }

        public string Name { get; init; } = string.Empty;
    }



    private const string InsertRowSql = "INSERT INTO row (id, name) VALUES (@Id, @Name)";



    [Fact]
    public async Task A_batched_load_that_ends_on_a_full_batch_sends_no_empty_batch_after_it()
    {
        using var connection = new CapturingSqliteConnection();
        await connection.OpenAsync();
        await CreateRowTableAsync(connection);
        var loader = new DbLoader<Row>(connection, InsertRowSql, new DbLoaderOptions { BatchSize = 2 });

        await loader.LoadAsync(ToAsyncEnumerable(Rows(4)));

        // Two full batches, one command each. Flushing the empty remainder would create a third.
        Assert.Equal
        (
            2,
            connection.Commands.Count(command => string.Equals(command.CommandText, InsertRowSql, StringComparison.Ordinal))
        );
        Assert.Equal(4, loader.CurrentItemCount);
    }



    [Fact]
    public async Task The_transaction_the_loader_begins_is_disposed_when_the_load_ends()
    {
        using var connection = new TransactionTrackingSqliteConnection();
        await connection.OpenAsync();
        await CreateRowTableAsync(connection);
        var loader = new DbLoader<Row>(connection, InsertRowSql, new DbLoaderOptions());

        await loader.LoadAsync(ToAsyncEnumerable(Rows(2)));

        var transaction = Assert.Single(connection.Transactions);
        Assert.True(transaction.WasDisposed, "the loader's transaction was not disposed");
    }



    private static IEnumerable<Row> Rows(int count) => Enumerable
        .Range(1, count)
        .Select(i => new Row { Id = i, Name = "n" + i });



    private static async Task CreateRowTableAsync(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE row (id INTEGER PRIMARY KEY, name TEXT NOT NULL)";
        await command.ExecuteNonQueryAsync();
    }



    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> source)
    {
        foreach (var item in source)
        {
            yield return item;
            await Task.Yield();
        }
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



    /// <summary>
    /// An in-memory SQLite connection that hands out <see cref="TrackedTransaction"/> wrappers, so a
    /// test can see whether each transaction was disposed. SQLite's own transaction cannot be
    /// subclassed, and disposing one that already committed has no visible effect.
    /// </summary>
    [ExcludeFromCodeCoverage]
    private sealed class TransactionTrackingSqliteConnection : DbConnection
    {
        private readonly SqliteConnection _inner = new("Data Source=:memory:");



        internal List<TrackedTransaction> Transactions { get; } = [];



        public override string ConnectionString
        {
            get => _inner.ConnectionString;
            set => _inner.ConnectionString = value;
        }



        public override string Database => _inner.Database;



        public override string DataSource => _inner.DataSource;



        public override string ServerVersion => _inner.ServerVersion;



        public override ConnectionState State => _inner.State;



        public override void ChangeDatabase(string databaseName) => _inner.ChangeDatabase(databaseName);



        public override void Close() => _inner.Close();



        public override void Open() => _inner.Open();



        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            var transaction = new TrackedTransaction(this, _inner.BeginTransaction(isolationLevel));
            Transactions.Add(transaction);
            return transaction;
        }



        protected override DbCommand CreateDbCommand() => new UnwrappingCommand(this, _inner.CreateCommand());



        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }



    /// <summary>A transaction wrapper that records whether it was disposed.</summary>
    [ExcludeFromCodeCoverage]
    private sealed class TrackedTransaction : DbTransaction
    {
        private readonly DbConnection _owner;



        internal TrackedTransaction(DbConnection owner, SqliteTransaction inner)
        {
            _owner = owner;
            Inner = inner;
        }



        internal SqliteTransaction Inner { get; }



        internal bool WasDisposed { get; private set; }



        public override IsolationLevel IsolationLevel => Inner.IsolationLevel;



        protected override DbConnection DbConnection => _owner;



        public override void Commit() => Inner.Commit();



        public override void Rollback() => Inner.Rollback();



        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                WasDisposed = true;
                Inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }



    /// <summary>A SQLite command that accepts a <see cref="TrackedTransaction"/> and runs in its inner transaction.</summary>
    [ExcludeFromCodeCoverage]
    private sealed class UnwrappingCommand : DbCommand
    {
        private readonly DbConnection _owner;
        private readonly SqliteCommand _inner;
        private DbTransaction? _transaction;



        internal UnwrappingCommand(DbConnection owner, SqliteCommand inner)
        {
            _owner = owner;
            _inner = inner;
        }



        public override string CommandText
        {
            get => _inner.CommandText;
            set => _inner.CommandText = value;
        }



        public override int CommandTimeout
        {
            get => _inner.CommandTimeout;
            set => _inner.CommandTimeout = value;
        }



        public override CommandType CommandType
        {
            get => _inner.CommandType;
            set => _inner.CommandType = value;
        }



        public override bool DesignTimeVisible
        {
            get => _inner.DesignTimeVisible;
            set => _inner.DesignTimeVisible = value;
        }



        public override UpdateRowSource UpdatedRowSource
        {
            get => _inner.UpdatedRowSource;
            set => _inner.UpdatedRowSource = value;
        }



        protected override DbConnection? DbConnection
        {
            get => _owner;
            set
            {
                if (!ReferenceEquals(value, _owner))
                {
                    throw new NotSupportedException("An UnwrappingCommand only runs on the connection that created it.");
                }
            }
        }



        protected override DbParameterCollection DbParameterCollection => _inner.Parameters;



        protected override DbTransaction? DbTransaction
        {
            get => _transaction;
            set
            {
                _transaction = value;
                _inner.Transaction = value is TrackedTransaction tracked ? tracked.Inner : (SqliteTransaction?)value;
            }
        }



        public override void Cancel() => _inner.Cancel();



        public override int ExecuteNonQuery() => _inner.ExecuteNonQuery();



        public override object? ExecuteScalar() => _inner.ExecuteScalar();



        public override void Prepare() => _inner.Prepare();



        protected override DbParameter CreateDbParameter() => _inner.CreateParameter();



        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => _inner.ExecuteReader(behavior);



        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
