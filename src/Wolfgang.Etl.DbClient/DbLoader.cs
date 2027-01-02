using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wolfgang.Etl.Abstractions;

namespace Wolfgang.Etl.DbClient;

/// <summary>
/// Loads records into a database via INSERT or UPDATE commands.
/// Uses Dapper for parameter mapping from POCO properties.
/// </summary>
/// <typeparam name="TRecord">
/// The POCO type representing a single row. Properties are mapped to command
/// parameters by name or <c>[Column("name")]</c> attribute.
/// </typeparam>
/// <remarks>
/// <para>
/// Two transaction modes are supported:
/// </para>
/// <list type="bullet">
///   <item><b>Caller-managed</b> — pass a <see cref="DbTransaction"/> to the constructor.
///   The loader uses it but never commits or rolls back. The caller is responsible for
///   transaction lifetime.</item>
///   <item><b>Auto-managed</b> — pass <see langword="null"/> for the transaction parameter.
///   The loader creates its own transaction, commits on success, and rolls back on
///   exception.</item>
/// </list>
/// <para>
/// By default the caller owns the <see cref="DbConnection"/> lifetime — the loader does not
/// open, close, or dispose it, and the connection must be open before calling
/// <c>LoadAsync</c>. Set <c>ManageConnection</c> to have the loader open and close a
/// caller-supplied connection, or use the <see cref="DbProviderFactory"/> constructor to have
/// it create, open and dispose its own.
/// </para>
/// <para>
/// <b>Thread safety.</b> A <see cref="DbLoader{TRecord}"/> instance is not safe for
/// concurrent <c>LoadAsync</c> calls. Internal state (stopwatch, progress counters)
/// assumes a single load in flight. Build a separate instance per concurrent load.
/// </para>
/// <para>
/// Command timeout defaults to the ADO.NET provider's default (typically 30 seconds);
/// set <see cref="DbLoaderOptions.CommandTimeout"/> to change it.
/// </para>
/// </remarks>
public class DbLoader<[DynamicallyAccessedMembers(RecordMembers.Mapped)] TRecord> : LoaderBase<TRecord, DbReport>
    where TRecord : notnull
{
    // ------------------------------------------------------------------
    // Fields
    // ------------------------------------------------------------------

    // Compiled property getters for the multi-row INSERT binder, shared by every loader of this
    // TRecord. Keyed by PropertyInfo, so a getter is compiled once per property per process.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<System.Reflection.PropertyInfo, Func<TRecord, object?>> PropertyGetterCache = new();

    // _ownsConnection tracks whether LoadWorkerAsync is responsible for the
    // connection's OpenAsync + Dispose. True for the DbProviderFactory ctor
    // overloads; false when the caller passes a pre-opened DbConnection.
    private DbConnection _connection;
    private readonly bool _ownsConnection;
    private readonly DbProviderFactory? _factory;
    private readonly string? _connectionString;
    private bool _ownedConnectionUsed;
    private readonly string _commandText;
    private readonly DbTransaction? _callerTransaction;
    private readonly bool _ownsTransaction;
    private readonly ILogger _logger;
    private readonly Stopwatch _stopwatch = new();

    // The parameter binder or multi-row INSERT plan for the load in progress. Built by the
    // first ExecuteItemsAsync call of a load and reused by every later commit chunk of the
    // same load; cleared when a load starts, so a later load sees the current settings.
    private ExecutionPlan? _executionPlan;
    private int _batchSize = 1;



    // ------------------------------------------------------------------
    // Constructors
    // ------------------------------------------------------------------

    /// <summary>
    /// Initializes a new <see cref="DbLoader{TRecord}"/> with a custom SQL command.
    /// </summary>
    /// <param name="connection">An open <see cref="DbConnection"/>. The caller owns its lifetime.</param>
    /// <param name="commandText">The SQL INSERT or UPDATE command to execute per record.</param>
    /// <param name="transaction">
    /// An optional <see cref="DbTransaction"/>. If null, the loader creates and manages
    /// its own transaction (commit on success, rollback on failure).
    /// </param>
    /// <param name="logger">An optional logger for diagnostic output.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="connection"/> or <paramref name="commandText"/> is null.
    /// </exception>
    [Obsolete("Use the constructor that takes DbLoaderOptions. This constructor will be removed in a future release.")]
    public DbLoader
    (
        DbConnection connection,
        string commandText,
        DbTransaction? transaction = null,
        ILogger<DbLoader<TRecord>>? logger = null
    )
        : this(connection, commandText, options: null, transaction, logger)
    {
    }



    /// <summary>
    /// Initializes a new <see cref="DbLoader{TRecord}"/> that auto-generates
    /// an INSERT statement from <c>[Table]</c> and <c>[Column]</c> attributes on
    /// <typeparamref name="TRecord"/>.
    /// </summary>
    /// <param name="connection">An open <see cref="DbConnection"/>. The caller owns its lifetime.</param>
    /// <param name="writeMode">Determines whether to generate INSERT or UPDATE commands.</param>
    /// <param name="transaction">
    /// An optional <see cref="DbTransaction"/>. If null, the loader creates and manages
    /// its own transaction.
    /// </param>
    /// <param name="logger">An optional logger for diagnostic output.</param>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TRecord"/> does not have a <c>[Table]</c> attribute, or
    /// <paramref name="writeMode"/> is <see cref="WriteMode.Update"/> and no <c>[Key]</c>
    /// properties exist.
    /// </exception>
    [Obsolete("Use the constructor that takes DbLoaderOptions. This constructor will be removed in a future release.")]
    public DbLoader
    (
        DbConnection connection,
        WriteMode writeMode,
        DbTransaction? transaction = null,
        ILogger<DbLoader<TRecord>>? logger = null
    )
        : this(connection, writeMode, options: null, transaction, logger)
    {
    }



    /// <summary>
    /// Initializes a new <see cref="DbLoader{TRecord}"/> that owns the
    /// connection's lifetime. The connection is created from the supplied
    /// <see cref="DbProviderFactory"/>, opened lazily before loading begins,
    /// and disposed when loading completes (or throws).
    /// </summary>
    /// <param name="factory">
    /// The provider-specific factory (e.g. <c>Microsoft.Data.SqlClient
    /// .SqlClientFactory.Instance</c>, <c>Npgsql.NpgsqlFactory.Instance</c>).
    /// </param>
    /// <param name="connectionString">The provider-specific connection string.</param>
    /// <param name="commandText">The SQL INSERT or UPDATE command to execute per record.</param>
    /// <param name="logger">An optional logger for diagnostic output.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="factory"/>, <paramref name="connectionString"/>, or
    /// <paramref name="commandText"/> is null.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="factory"/> returned a null connection from
    /// <see cref="DbProviderFactory.CreateConnection"/>.
    /// </exception>
    [Obsolete("Use the constructor that takes DbLoaderOptions. This constructor will be removed in a future release.")]
    public DbLoader
    (
        DbProviderFactory factory,
        string connectionString,
        string commandText,
        ILogger<DbLoader<TRecord>>? logger = null
    )
        : this(factory, connectionString, commandText, options: null, logger)
    {
    }




    /// <summary>
    /// Initializes a new instance of the <see cref="DbLoader{TRecord}"/> class configured from an
    /// options record.
    /// </summary>
    /// <param name="connection">The connection to write to.</param>
    /// <param name="commandText">The command to execute.</param>
    /// <param name="transaction">An optional ambient transaction.</param>
    /// <param name="options">The configuration to apply. When <c>null</c>, the documented defaults apply.</param>
    /// <param name="logger">
    /// An optional logger instance for diagnostic output. When <c>null</c> — or omitted —
    /// <see cref="NullLogger.Instance"/> is used and logging is disabled.
    /// </param>
    public DbLoader
    (
        DbConnection connection,
        string commandText,
        DbLoaderOptions? options,
        DbTransaction? transaction = null,
        ILogger<DbLoader<TRecord>>? logger = null
    )
        : this
        (
            connection ?? throw new ArgumentNullException(nameof(connection)),
            commandText ?? throw new ArgumentNullException(nameof(commandText)),
            transaction,
            ownsConnection: false,
            logger,
            options
        )
    {
        ApplyOptions(options);
    }



    /// <summary>
    /// Initializes a new instance of the <see cref="DbLoader{TRecord}"/> class configured from an
    /// options record.
    /// </summary>
    /// <param name="connection">The connection to write to.</param>
    /// <param name="writeMode">Whether to generate an INSERT or an UPDATE.</param>
    /// <param name="transaction">An optional ambient transaction.</param>
    /// <param name="options">The configuration to apply. When <c>null</c>, the documented defaults apply.</param>
    /// <param name="logger">
    /// An optional logger instance for diagnostic output. When <c>null</c> — or omitted —
    /// <see cref="NullLogger.Instance"/> is used and logging is disabled.
    /// </param>
    public DbLoader
    (
        DbConnection connection,
        WriteMode writeMode,
        DbLoaderOptions? options,
        DbTransaction? transaction = null,
        ILogger<DbLoader<TRecord>>? logger = null
    )
        : this
        (
            connection ?? throw new ArgumentNullException(nameof(connection)),
            writeMode == WriteMode.Update
                ? DbCommandBuilder.BuildUpdate<TRecord>()
                : DbCommandBuilder.BuildInsert<TRecord>(),
            transaction,
            ownsConnection: false,
            logger,
            options
        )
    {
        ApplyOptions(options);
    }



    /// <summary>
    /// Initializes a new instance of the <see cref="DbLoader{TRecord}"/> class configured from an
    /// options record.
    /// </summary>
    /// <param name="factory">The provider factory used to create the connection.</param>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="commandText">The command to execute.</param>
    /// <param name="options">The configuration to apply. When <c>null</c>, the documented defaults apply.</param>
    /// <param name="logger">
    /// An optional logger instance for diagnostic output. When <c>null</c> — or omitted —
    /// <see cref="NullLogger.Instance"/> is used and logging is disabled.
    /// </param>
    public DbLoader
    (
        DbProviderFactory factory,
        string connectionString,
        string commandText,
        DbLoaderOptions? options,
        ILogger<DbLoader<TRecord>>? logger = null
    )
        : this
        (
            CreateOwnedConnection(factory, connectionString, commandText),
            commandText,
            transaction: null,
            ownsConnection: true,
            logger,
            options
        )
    {
        _factory = factory;
        _connectionString = connectionString;
        ApplyOptions(options);
    }



    /// <summary>
    /// Validates the provider-factory arguments and produces the connection this loader owns.
    /// </summary>
    /// <remarks>
    /// The validation lives here rather than in the constructor body because a constructor's
    /// <c>this(...)</c> arguments are evaluated before its body runs. Keeping the checks in this
    /// order preserves both the original <c>ParamName</c> for each argument and the guarantee that
    /// no connection is created when any argument is null.
    /// </remarks>
    /// <param name="factory">The provider factory used to create the connection.</param>
    /// <param name="connectionString">The connection string applied to the new connection.</param>
    /// <param name="commandText">The command text, validated here to preserve argument order.</param>
    /// <returns>A new <see cref="DbConnection"/> owned by this loader.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="factory"/>, <paramref name="connectionString"/> or
    /// <paramref name="commandText"/> is <c>null</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="factory"/> produced a <c>null</c> connection.
    /// </exception>
    private static DbConnection CreateOwnedConnection
    (
        DbProviderFactory factory,
        string connectionString,
        // commandText is checked here, before the connection exists, so a null command text throws
        // without leaking the connection the chained ctor would otherwise receive.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        string commandText
    )
    {
        if (factory == null) throw new ArgumentNullException(nameof(factory));
        if (connectionString == null) throw new ArgumentNullException(nameof(connectionString));
        if (commandText == null) throw new ArgumentNullException(nameof(commandText));

        var conn = factory.CreateConnection()
            ?? throw new InvalidOperationException
            (
                $"{factory.GetType().FullName}.CreateConnection() returned null. " +
                "The provider factory does not produce DbConnection instances."
            );
        conn.ConnectionString = connectionString;
        return conn;
    }



    /// <summary>
    /// On the owned-connection path every operation disposes its connection when it ends, and
    /// most providers cannot reopen a disposed connection (SqlConnection clears its connection
    /// string, Npgsql throws ObjectDisposedException). The first operation uses the connection
    /// created in the constructor; each later one gets a fresh connection from the same factory.
    /// </summary>
    private void RenewOwnedConnectionIfUsed()
    {
        // Stryker disable once Statement,Block : a caller-supplied connection has no factory or connection string, so the renewal below never runs and the flag it sets is only read on the owned path
        if (!_ownsConnection)
        {
            return;
        }

        if (_ownedConnectionUsed && _factory is not null && _connectionString is not null)
        {
            _connection = CreateOwnedConnection(_factory, _connectionString, _commandText);
        }

        _ownedConnectionUsed = true;
    }



    /// <summary>
    /// The single initialization path. Every other constructor chains into this one, so the shared
    /// fields are assigned in exactly one place and cannot drift between input shapes.
    /// </summary>
    /// <remarks>
    /// <c>_ownsTransaction</c> is derived here rather than passed in. The two connection-based
    /// constructors set it to <c>transaction == null</c>, and the provider-factory constructor set
    /// it unconditionally to <c>true</c> while supplying no transaction — so the single derivation
    /// below reproduces all three cases exactly.
    /// </remarks>
    private DbLoader
    (
        DbConnection connection,
        string commandText,
        DbTransaction? transaction,
        bool ownsConnection,
        ILogger? logger,
        DbLoaderOptions? options
    )
        : base(options)
    {
        _connection = connection;
        _commandText = commandText;
        _callerTransaction = transaction;
        _ownsTransaction = transaction is null;
        _ownsConnection = ownsConnection;
        _logger = logger ?? NullLogger.Instance;
    }



    // ------------------------------------------------------------------
    // Properties
    // ------------------------------------------------------------------

    /// <summary>
    /// The SQL command text being executed per record.
    /// </summary>
    public string CommandText => _commandText;



    /// <summary>
    /// How long each <c>ExecuteAsync</c> call may run before timing out.
    /// <c>null</c> (the default) means "use the ADO.NET provider's default",
    /// typically 30 seconds.
    /// </summary>
    /// <remarks>
    /// Maps onto Dapper's <c>commandTimeout</c> parameter (an <c>int?</c> count
    /// of seconds). Fractional seconds are rounded up (any positive timeout is at least one second), values beyond <see cref="int.MaxValue"/> seconds are clamped, and <see cref="TimeSpan.Zero"/> is passed through as 0, which providers read as no timeout. Applies to every batch,
    /// not the whole load — so a batched insert of 10 batches each gets the
    /// full timeout independently.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The assigned value is negative.
    /// </exception>
    public TimeSpan? CommandTimeout
    {
        get => _commandTimeout;
        [Obsolete("Configure CommandTimeout through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set
        {
            if (value.HasValue && value.Value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException
                (
                    nameof(value),
                    value,
                    "CommandTimeout cannot be negative. Use null to fall back to the ADO.NET default."
                );
            }
            _commandTimeout = value;
        }
    }



    private TimeSpan? _commandTimeout;

    private int? CommandTimeoutSeconds => CommandTimeoutConverter.ToSeconds(_commandTimeout);



    private CommandType _commandType = CommandType.Text;

    /// <summary>
    /// How <see cref="CommandText"/> is interpreted by the ADO.NET provider.
    /// Defaults to <see cref="CommandType.Text"/> (a SQL INSERT / UPDATE).
    /// Set to <see cref="CommandType.StoredProcedure"/> to invoke a stored
    /// procedure by name per record (or per batch when <see cref="BatchSize"/>
    /// is &gt; 1); <see cref="CommandText"/> then holds the procedure name.
    /// </summary>
    public CommandType CommandType
    {
        get => _commandType;
        [Obsolete("Configure CommandType through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set => _commandType = value;
    }



    private bool _manageConnection;

    /// <summary>
    /// When <see langword="true"/>, the loader opens the connection before the
    /// first command runs and closes it after the load ends. The connection
    /// is NOT disposed — it's returned to the pool for reuse, which plays
    /// better with connection-pool lifetime in web apps and hosted services.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <see langword="false"/> preserves the v0.4.0 behavior: the
    /// caller is responsible for opening the connection before calling
    /// <c>LoadAsync</c>.
    /// </para>
    /// <para>
    /// Ignored on the owned-connection ctor path (the
    /// <c>(DbProviderFactory, connectionString, …)</c> overload). That path
    /// always manages and disposes the connection because it created it.
    /// </para>
    /// <para>
    /// If the connection is already open when <c>LoadAsync</c> starts, it's
    /// left open — the loader only closes connections it itself opened.
    /// </para>
    /// </remarks>
    public bool ManageConnection
    {
        get => _manageConnection;
        [Obsolete("Configure ManageConnection through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set => _manageConnection = value;
    }



    private bool _validateSchemaOnStart;

    /// <summary>
    /// When <see langword="true"/>, the loader calls
    /// <see cref="DbSchemaValidator.ValidateAsync{TRecord}(System.Data.Common.DbConnection, System.Threading.CancellationToken)"/>
    /// before the first row is written. If the mapped
    /// <c>[Table]</c>/<c>[Column]</c> names don't match the database,
    /// the loader throws <see cref="InvalidOperationException"/>
    /// before writing anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default: <see langword="false"/>. Opting in adds a single
    /// zero-row round-trip at the top of each <c>LoadAsync</c>
    /// call. Cheap for batch jobs, avoid on hot per-message
    /// pipelines.
    /// </para>
    /// <para>
    /// Refs <see href="https://github.com/Chris-Wolfgang/Etl-DbClient/issues/20">#20</see>.
    /// </para>
    /// </remarks>
    public bool ValidateSchemaOnStart
    {
        get => _validateSchemaOnStart;
        [Obsolete("Configure ValidateSchemaOnStart through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set => _validateSchemaOnStart = value;
    }



    /// <summary>
    /// When greater than <c>1</c>, the loader replaces N per-row
    /// <c>INSERT</c>s with a single multi-row <c>INSERT … VALUES (…), (…), …</c>
    /// statement. The single biggest single-line perf win available
    /// without provider-specific bulk APIs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Contract on <c>CommandText</c>: it MUST end with the literal token
    /// <c>VALUES</c> followed by a parenthesized parameter template such as
    /// <c>(@FirstName, @LastName, @Age)</c>. The loader extracts that
    /// template, replicates it once per row in the batch with suffixed
    /// parameter names (<c>@FirstName_0</c>, <c>@FirstName_1</c>, …), and
    /// rebinds each row's properties to its slot via reflection. Only <c>@name</c> parameter
    /// markers are recognised (not <c>:name</c> or <c>?</c>); <c>VALUES</c> inside an identifier,
    /// parameter name or quoted identifier is not mistaken for the keyword, and <c>@</c> inside a
    /// string literal or in an <c>@@</c> system variable is not read as a parameter.
    /// </para>
    /// <para>
    /// Database parameter limits apply — SQL Server caps at 2,100 params per
    /// command, SQLite at 999, MySQL much higher. Choose
    /// <c>InsertBatchSize</c> so that <c>InsertBatchSize × columns</c> stays
    /// under your provider's limit.
    /// </para>
    /// <para>
    /// Default <c>1</c> preserves the v0.4.0 behavior (one statement per row,
    /// or N statements bundled via <see cref="BatchSize"/>).
    /// </para>
    /// <para>
    /// Mutually exclusive with <see cref="BatchSize"/> &gt; <c>1</c> — when
    /// both are set, <c>InsertBatchSize</c> wins because it generates a
    /// single statement per chunk instead of N. Mutually exclusive with
    /// stored-procedure <see cref="CommandType"/>. With <c>IsDryRun</c> =
    /// <see langword="true"/> the <c>VALUES</c> template is still parsed (and a
    /// command text without one still throws); only the execute is skipped.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The assigned value is less than <c>1</c>.
    /// </exception>
    public int InsertBatchSize
    {
        get => _insertBatchSize;
        [Obsolete("Configure InsertBatchSize through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException
                (
                    nameof(value),
                    value,
                    "InsertBatchSize must be at least 1."
                );
            }
            _insertBatchSize = value;
        }
    }



    private int _insertBatchSize = 1;



    private bool _isDryRun;

    /// <summary>
    /// When <see langword="true"/>, the loader runs the full pipeline —
    /// enumerates the source, evaluates <c>SkipItemCount</c> /
    /// <c>MaximumItemCount</c>, increments progress counters, fires the
    /// progress-timer callback, and emits all the usual log messages — but
    /// **skips the actual <c>ExecuteAsync</c> call**. The database is not
    /// modified.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Useful for validating an ETL pipeline (source feed, mapping, batching,
    /// throttling) against production without writing anything, or for
    /// estimating how long a write would take.
    /// </para>
    /// <para>
    /// The auto-managed-transaction path still <c>BeginTransaction</c> /
    /// <c>Commit</c>s — those are connection-level operations and are needed
    /// for the open/dispose lifecycle. They have no effect on the database
    /// because no writes happen inside the transaction.
    /// </para>
    /// <para>
    /// Default <see langword="false"/> preserves the prior behavior. Configure it through
    /// <see cref="DbLoaderOptions.IsDryRun"/> on the record passed to the constructor; the setter is
    /// deprecated and will be removed in a later release.
    /// </para>
    /// </remarks>
    public bool IsDryRun
    {
        get => _isDryRun;
        [Obsolete("Configure IsDryRun through DbLoaderOptions passed to the constructor instead. The setter will be removed in a later release.")]
        set => _isDryRun = value;
    }



    private RowErrorHandling _errorHandling = RowErrorHandling.Abort;

    /// <summary>
    /// How the loader reacts when a single row's <c>ExecuteAsync</c> throws.
    /// Defaults to <see cref="RowErrorHandling.Abort"/>, which preserves the
    /// v0.4.0 behavior (first failure rolls back the transaction and
    /// propagates).
    /// </summary>
    /// <remarks>
    /// <see cref="RowErrorHandling.Skip"/> only takes effect on the
    /// per-record path — <see cref="BatchSize"/> == 1 <b>and</b>
    /// <see cref="InsertBatchSize"/> == 1, both the default. A failed
    /// batch cannot be safely attributed to a single row without per-item
    /// retry, so the load still aborts even in Skip mode when either is
    /// greater than <c>1</c>. See <see cref="RowErrorHandling.Skip"/>.
    /// </remarks>
    public RowErrorHandling ErrorHandling
    {
        get => _errorHandling;
        [Obsolete("Configure ErrorHandling through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set => _errorHandling = value;
    }



    /// <summary>
    /// Row-failure count at which the loader aborts the load with an
    /// <see cref="InvalidOperationException"/> whose
    /// <see cref="Exception.InnerException"/> is the last underlying row failure.
    /// The load aborts as soon as this many rows have failed (counting the failure that
    /// reaches it), so <c>1</c> tolerates no failures and <c>N</c> tolerates <c>N - 1</c>. Defaults to <c>0</c>, meaning "unlimited" (every failure
    /// is reported via <see cref="RowFailed"/> and processing continues).
    /// </summary>
    /// <remarks>
    /// Only consulted when <see cref="ErrorHandling"/> is
    /// <see cref="RowErrorHandling.Skip"/>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The assigned value is negative.
    /// </exception>
    public int MaxErrorCount
    {
        get => _maxErrorCount;
        [Obsolete("Configure MaxErrorCount through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException
                (
                    nameof(value),
                    value,
                    "MaxErrorCount cannot be negative. Use 0 for unlimited."
                );
            }
            _maxErrorCount = value;
        }
    }



    private int _maxErrorCount;



    /// <summary>
    /// Number of rows that have failed to load so far (incremented for every
    /// <see cref="RowErrorHandling.Skip"/>-handled exception). Resets to 0
    /// at the start of each <c>LoadAsync</c> call.
    /// </summary>
    public int CurrentErrorCount { get; private set; }



    /// <summary>
    /// Raised once per row that fails when <see cref="ErrorHandling"/> is
    /// <see cref="RowErrorHandling.Skip"/>. The handler receives the failing
    /// record, the underlying exception, and the row's 1-based item index.
    /// </summary>
    /// <remarks>
    /// Typical use: capture the failing record into a dead-letter store. The
    /// handler is invoked synchronously inside the load loop, so a slow
    /// handler will slow the entire load.
    /// </remarks>
    public event EventHandler<RowFailedEventArgs<TRecord>>? RowFailed;



    /// <summary>
    /// Commit the auto-managed transaction every N source items read - items consumed by
    /// <c>SkipItemCount</c> and rows skipped by <see cref="RowErrorHandling.Skip"/> count
    /// toward N, not only successfully-loaded rows.
    /// Defaults to <c>0</c>, meaning "commit only once at the end of the load"
    /// (the v0.4.0 behavior). Larger values let very long loads survive a
    /// mid-flight failure with most of the work persisted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only takes effect when the loader manages the transaction (i.e. the
    /// caller did NOT pass a <c>DbTransaction</c> to the constructor) AND
    /// <see cref="BatchSize"/> is <c>1</c>. With a caller-supplied transaction
    /// the loader never commits, so this knob has no effect; with
    /// <c>BatchSize &gt; 1</c> the per-batch commit boundary is the
    /// <see cref="BatchSize"/>'s own batch, which we currently don't subdivide.
    /// </para>
    /// <para>
    /// Trade-off: a partial-progress failure with <c>BatchCommitSize &gt; 0</c>
    /// leaves earlier committed batches in the destination. You lose all-or-
    /// nothing semantics in exchange for resumability and lower undo-log
    /// pressure on the database.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The assigned value is negative.
    /// </exception>
    public int BatchCommitSize
    {
        get => _batchCommitSize;
        [Obsolete("Configure BatchCommitSize through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException
                (
                    nameof(value),
                    value,
                    "BatchCommitSize cannot be negative. Use 0 for 'commit only at end'."
                );
            }
            _batchCommitSize = value;
        }
    }



    private int _batchCommitSize;



    /// <summary>
    /// Number of records sent per <c>ExecuteAsync</c> call. Defaults to <c>1</c>
    /// (one round-trip per record). Larger values pass an <c>IEnumerable&lt;TRecord&gt;</c>
    /// to Dapper, which amortizes per-call overhead (parameter parsing, command setup)
    /// and lets the ADO.NET provider reuse the prepared command across rows.
    /// </summary>
    /// <remarks>
    /// On networked databases (SQL Server, PostgreSQL, MySQL) this is typically the
    /// largest single performance lever in the loader. Memory cost is one buffered
    /// <see cref="List{T}"/> of up to <c>BatchSize</c> records at a time.
    /// <para>
    /// <c>SkipItemCount</c> and <c>MaximumItemCount</c> are still honored at the
    /// per-record granularity — skipped records never enter the batch buffer,
    /// and buffering stops accepting new items once the cumulative-plus-buffered
    /// count would exceed <c>MaximumItemCount</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the assigned value is less than 1.
    /// </exception>
    public int BatchSize
    {
        get => _batchSize;
        [Obsolete("Configure BatchSize through DbLoaderOptions passed to the constructor instead. This setter will be removed in a future release.")]
        set
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException
                (
                    nameof(value),
                    value,
                    "BatchSize must be at least 1."
                );
            }

            _batchSize = value;
        }
    }



    /// <inheritdoc/>
    protected override DbReport CreateProgressReport()
    {
        return new DbReport
        (
            CurrentItemCount,
            CurrentSkippedItemCount,
            _commandText,
            StartedAt,
            _stopwatch.Elapsed,
            totalItemCount: null
        );
    }



    /// <summary>
    /// Returns a snapshot progress report. Visible to the test assembly via InternalsVisibleTo.
    /// </summary>
    internal DbReport GetProgressReport() => CreateProgressReport();



    /// <inheritdoc/>
    /// <remarks>
    /// Dispatches to one of two paths based on transaction ownership (decided at
    /// construction time). Splitting the two flows keeps each one short and removes
    /// the repeated <c>if (_ownsTransaction &amp;&amp; transaction != null)</c> guard
    /// that the combined version needed.
    /// </remarks>
    protected override async Task LoadWorkerAsync
    (
        IAsyncEnumerable<TRecord> items,
        CancellationToken token
    )
    {
        // Contract: a pre-cancelled token must load zero rows. Without this
        // upfront check, a caller that cancels before invoking LoadAsync would
        // still see the connection opened and (depending on timing) a write
        // attempted before the first internal cancellation check fires.
        token.ThrowIfCancellationRequested();
        RenewOwnedConnectionIfUsed();
        _stopwatch.Restart();
        CurrentErrorCount = 0;
        _executionPlan = null;
        LogLoadingStarted();

        // Owned-connection ctor path: open before the first execute, dispose at
        // the end. ManageConnection=true path: open before, CLOSE (don't dispose)
        // after. Wrapped in try/finally so the connection is released even when
        // LoadWith*Async throws (the caller's exception still propagates).
        var openedHere = false;

        try
        {
            // Opened inside the try so a failed open (bad host, cancelled) still disposes the
            // connection this loader created.
            if ((_ownsConnection || ManageConnection) && _connection.State != ConnectionState.Open)
            {
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
                await _connection.OpenAsync(token).ConfigureAwait(false);
                openedHere = true;
            }

            if (ValidateSchemaOnStart)
            {
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
                await DbSchemaValidator.ValidateAsync<TRecord>(_connection, _callerTransaction, token).ConfigureAwait(false);
            }

            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await LoadItemsAsync(items, token).ConfigureAwait(false);

            LogLoadingCompleted();
        }
        catch (DbException ex) when (token.IsCancellationRequested)
        {
            // Some providers (SqlClient) report a command cancelled in flight as their own exception.
            throw new OperationCanceledException("The load was cancelled.", ex, token);
        }
        finally
        {
            // Freeze the clock so a later report does not count idle time.
            _stopwatch.Stop();

            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await ReleaseConnectionAsync(openedHere).ConfigureAwait(false);
        }
    }



    private Task LoadItemsAsync(IAsyncEnumerable<TRecord> items, CancellationToken token)
    {
        return _ownsTransaction
            ? LoadWithAutoTransactionAsync(items, token)
            : LoadWithCallerTransactionAsync(items, token);
    }



    // Owned connection: dispose it. Caller's connection opened here (ManageConnection): close it,
    // never dispose it. Otherwise leave it alone.
    private async Task ReleaseConnectionAsync(bool openedHere)
    {
        if (_ownsConnection)
        {
#if NET5_0_OR_GREATER
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await _connection.DisposeAsync().ConfigureAwait(false);
#else
            _connection.Dispose();
#endif
        }
        else if (openedHere)
        {
#if NET5_0_OR_GREATER
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await _connection.CloseAsync().ConfigureAwait(false);
#else
            _connection.Close();
            await Task.CompletedTask.ConfigureAwait(false);
#endif
        }
    }



    /// <summary>
    /// Load path when the loader owns the transaction. Begins, executes, and
    /// commits on success; rolls back on exception; always disposes.
    /// </summary>
    private async Task LoadWithAutoTransactionAsync
    (
        IAsyncEnumerable<TRecord> items,
        CancellationToken token
    )
    {
        if (_batchCommitSize == 0 || _batchSize > 1)
        {
            // Single-transaction path: BatchCommitSize == 0 (commit only at
            // end) OR BatchSize > 1 (per-execute batching uses its own
            // commit boundary, not subdivided here).
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await LoadWithAutoTransactionSingleAsync(items, token).ConfigureAwait(false);
            return;
        }

        // Chunked-commit path: BatchCommitSize > 0 AND BatchSize == 1.
        // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
        await LoadWithAutoTransactionChunkedAsync(items, token).ConfigureAwait(false);
    }



    private async Task LoadWithAutoTransactionSingleAsync(IAsyncEnumerable<TRecord> items, CancellationToken token)
    {
        // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
        var transaction = await BeginAutoTransactionAsync(token).ConfigureAwait(false);

        try
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await ExecuteItemsAsync(items, transaction, token).ConfigureAwait(false);
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await CommitAutoTransactionAsync(transaction, token).ConfigureAwait(false);
        }
        catch
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await RollbackAutoTransactionAsync(transaction).ConfigureAwait(false);
            throw;
        }
        finally
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await DisposeTransactionAsync(transaction).ConfigureAwait(false);
        }
    }



    private async Task LoadWithAutoTransactionChunkedAsync(IAsyncEnumerable<TRecord> items, CancellationToken token)
    {
        // Materialize up to BatchCommitSize items at a time, then run each
        // chunk through the single-transaction path. A failure rolls back
        // ONLY the current chunk; previously-committed chunks survive.
        //
        // Stop pulling from the source once MaximumItemCount is reached (#536):
        // the inner per-row path stops writing at the cap, but nothing told this
        // loop, so it used to keep reading the source to exhaustion and commit an
        // empty transaction per chunk. ChunkFillLimit() is 0 once the cap is
        // reached, so the inner loop reads nothing and the empty-chunk check
        // below ends the load; a separate cap check here could not change the
        // outcome (#474: its `<` to `<=` mutant survived for that reason).
        var enumerator = items.GetAsyncEnumerator(token);
        try
        {
            while (true)
            {
                var chunkLimit = ChunkFillLimit();
                var chunk = new List<TRecord>(chunkLimit);
                while (chunk.Count < chunkLimit && await enumerator.MoveNextAsync().ConfigureAwait
                    (
                        // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe. The comment sits on the argument, not the loop, so it hides no other mutant in the loop
                        false
                    ))
                {
                    chunk.Add(enumerator.Current);
                }

                if (chunk.Count == 0)
                {
                    break;
                }

                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
                await LoadWithAutoTransactionSingleAsync(AsAsyncEnumerable(chunk), token).ConfigureAwait(false);
            }
        }
        finally
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }



    /// <summary>
    /// How many source items the next chunk may hold without reading past what
    /// the load can still use: the items still to be skipped plus the items still
    /// allowed under <c>MaximumItemCount</c>, capped at <c>BatchCommitSize</c>.
    /// Computed in <see cref="long"/> because <c>MaximumItemCount</c> defaults to
    /// <see cref="int.MaxValue"/>.
    /// </summary>
    private int ChunkFillLimit()
    {
        var stillToSkip = Math.Max(0L, (long)SkipItemCount - CurrentSkippedItemCount);
        var stillAllowed = (long)MaximumItemCount - CurrentItemCount;

        // Never negative, so the chunk's List capacity is always valid even if
        // CurrentItemCount were somehow past the cap.
        return (int)Math.Min(_batchCommitSize, Math.Max(0L, stillToSkip + stillAllowed));
    }



    // Local IAsyncEnumerable adapter over a materialized List<T>. Used by the
    // chunked-commit path; avoiding the System.Linq.Async extension keeps the
    // src/ project dependency-free of that package.
    //
    // VSTHRD200: the rule wants methods returning "awaitable" types to end with
    // "Async". IAsyncEnumerable<T> is NOT directly awaitable — callers use
    // `await foreach`, not `await`. Renaming to `AsAsyncEnumerableAsync` would
    // be double-"Async" noise and inconsistent with the BCL convention
    // (`Enumerable.ToAsyncEnumerable`, `AsyncEnumerable.Create`, etc.).
#pragma warning disable VSTHRD200
    private static async IAsyncEnumerable<TRecord> AsAsyncEnumerable(List<TRecord> source)
#pragma warning restore VSTHRD200
    {
        foreach (var item in source)
        {
            yield return item;
        }
        // Stryker disable once Statement,Boolean : awaiting a completed task is a no-op that only keeps the iterator async, and ConfigureAwait(true) only changes the context the continuation resumes on
        await Task.CompletedTask.ConfigureAwait(false);
    }



    private async Task ExecuteItemsMultiRowInsertAsync
    (
        IAsyncEnumerable<TRecord> items,
        MultiRowInsertPlan plan,
        DbTransaction? transaction,
        CancellationToken token
    )
    {
        var buffer = new List<TRecord>(_insertBatchSize);
        await foreach (var item in SelectItemsToLoadAsync(items, buffer, token).ConfigureAwait
            (
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe. The comment sits on the argument, not the loop, so it hides no other mutant in the loop
                false
            ))
        {
            buffer.Add(item);

            if (buffer.Count >= _insertBatchSize)
            {
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
                await FlushMultiRowInsertAsync(plan, buffer, transaction, token).ConfigureAwait(false);
                buffer.Clear();
            }
        }

        if (buffer.Count > 0)
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await FlushMultiRowInsertAsync(plan, buffer, transaction, token).ConfigureAwait(false);
        }
    }



    private async Task FlushMultiRowInsertAsync
    (
        MultiRowInsertPlan plan,
        List<TRecord> batch,
        DbTransaction? transaction,
        CancellationToken token
    )
    {
        if (IsDryRun)
        {
            for (var i = 0; i < batch.Count; i++)
            {
                IncrementCurrentItemCount();
                LogDebugRecordLoaded();
            }
            return;
        }

        var prefix = plan.Prefix;
        var template = plan.Template;
        var paramSpans = plan.ParamSpans;
        var parameterKeys = plan.ParameterKeys;
        var bindings = plan.Bindings;

        var sb = new System.Text.StringBuilder(MultiRowInsertCapacity(prefix.Length, template.Length, batch.Count));
        sb.Append(prefix);

        var dp = new DynamicParameters();
        var spanCount = paramSpans.Count;
        for (var i = 0; i < batch.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            // Rebuild the row directly from the pre-scanned parameter spans instead
            // of String.Replace-ing "@name" -> "@name_<i>" against the whole template:
            // Replace does a substring match, so a name that's a textual prefix of
            // another (e.g. "@Order" inside "@OrderId") gets corrupted mid-rewrite.
            // Copying by exact span never touches text outside the matched token.
            var cursor = 0;
            for (var p = 0; p < paramSpans.Count; p++)
            {
                var span = paramSpans[p];
                sb.Append(template, cursor, span.Start - cursor);

                var paramKey = parameterKeys[(i * spanCount) + p];
                sb.Append(paramKey);
                bindings[p].AddTo(dp, paramKey, batch[i]);

                cursor = span.Start + span.Length;
            }
            sb.Append(template, cursor, template.Length - cursor);
        }

        // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
        await _connection.ExecuteAsync
        (
            new CommandDefinition(sb.ToString(), dp, transaction, CommandTimeoutSeconds, CommandType.Text, cancellationToken: token)
        ).ConfigureAwait(false);

        for (var i = 0; i < batch.Count; i++)
        {
            IncrementCurrentItemCount();
            LogDebugRecordLoaded();
        }
    }



    /// <summary>
    /// Index of the last <c>VALUES</c> that is the keyword itself: a whole word, not the tail of an
    /// identifier, a quoted identifier or a parameter name (<c>@AllowedValues</c>, <c>[Values]</c>,
    /// <c>t.Values</c>), and not text inside a string literal, a quoted identifier or a comment.
    /// <c>-1</c> when there is none.
    /// </summary>
    private static int FindValuesKeyword(string commandText)
    {
        const string keyword = "VALUES";
        var found = -1;
        var i = 0;
        while (i < commandText.Length)
        {
            var next = SkipQuotedOrComment(commandText, i);
            if (next > i)
            {
                i = next;
                continue;
            }

            if (string.Compare(commandText, i, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0)
            {
                i++;
                continue;
            }

            var end = i + keyword.Length;
            var before = i == 0 ? ' ' : commandText[i - 1];
            var after = end >= commandText.Length ? ' ' : commandText[end];
            if (!IsIdentifierPart(before) && !IsIdentifierPart(after))
            {
                found = i;
            }

            i = end;
        }

        return found;
    }



    // Index just past the string literal, quoted identifier or comment that starts at `start`, or
    // `start` itself when none does. Comments count because an apostrophe in one ("-- don't") would
    // otherwise open a string literal.
    private static int SkipQuotedOrComment(string text, int start)
    {
        switch (text[start])
        {
            case '\'':
                return SkipStringLiteral(text, start);
            case '"':
                return SkipPast(text, start + 1, "\"");
            case '`':
                return SkipPast(text, start + 1, "`");
            case '[':
                return SkipPast(text, start + 1, "]");
            case '-' when StartsWith(text, start, "--"):
                return SkipPast(text, start + 2, "\n");
            case '/' when StartsWith(text, start, "/*"):
                return SkipPast(text, start + 2, "*/");
            default:
                return start;
        }
    }



    private static bool StartsWith(string text, int start, string value) =>
        string.CompareOrdinal(text, start, value, 0, value.Length) == 0;



    private static int SkipPast(string text, int start, string terminator)
    {
        var close = text.IndexOf(terminator, start, StringComparison.Ordinal);
        return close == -1 ? text.Length : close + terminator.Length;
    }



    // Characters that, next to VALUES, mean it is part of a longer name rather than the keyword:
    // identifier characters, parameter prefixes and member access. A quote character is not one: the
    // scan has already passed over the quoted name it belongs to.
    private static bool IsIdentifierPart(char c)
    {
        return char.IsLetterOrDigit(c) || c is '_' or '@' or ':' or '?' or '$' or '#' or '.';
    }



    private static string ExtractInsertPrefix(string commandText, out string template)
    {
        var idx = FindValuesKeyword(commandText);
        if (idx < 0)
        {
            throw new InvalidOperationException
            (
                "InsertBatchSize > 1 requires CommandText to contain 'VALUES (template)'. " +
                $"CommandText was: {commandText}"
            );
        }

        var afterValues = commandText.Substring(idx + "VALUES".Length).Trim();
        if (afterValues.Length < 2 || afterValues[0] != '(' || afterValues[afterValues.Length - 1] != ')')
        {
            throw new InvalidOperationException
            (
                "InsertBatchSize > 1 requires the VALUES clause to be a single parenthesized " +
                "parameter template such as '(@A, @B, @C)'. Got: " + afterValues
            );
        }

        template = afterValues;
        return commandText.Substring(0, idx + "VALUES".Length) + " ";
    }



    // A sizing hint for the multi-row INSERT builder: each row is the template plus its "_<row>"
    // suffixes and a comma.
    private static int MultiRowInsertCapacity(int prefixLength, int templateLength, int rowCount)
    {
        var rowCapacity = templateLength + 8;
        // Stryker disable once Arithmetic : the product only sizes the builder up front; a smaller capacity just makes it grow, which no caller can observe
        var rowsCapacity = rowCount * rowCapacity;
        return prefixLength + rowsCapacity;
    }



    /// <summary>
    /// A parameter token's <c>@name</c> extent within the row template, including
    /// the leading <c>@</c>. Lets the multi-row flush copy the template by exact
    /// offset instead of substring-matching parameter names against it.
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly struct ParamSpan : IEquatable<ParamSpan>
    {
        internal ParamSpan(int start, int length)
        {
            Start = start;
            Length = length;
        }



        internal int Start { get; }



        internal int Length { get; }



        public bool Equals(ParamSpan other) => Start == other.Start && Length == other.Length;



        public override bool Equals(object? obj) => obj is ParamSpan other && Equals(other);



        public override int GetHashCode()
        {
#if NETCOREAPP2_1_OR_GREATER || NET5_0_OR_GREATER
            return HashCode.Combine(Start, Length);
#else
            unchecked
            {
                return (Start * 397) ^ Length;
            }
#endif
        }
    }



    /// <summary>
    /// The parameter names and their token spans scanned from an INSERT row
    /// template. A class rather than a tuple — net462 doesn't ship
    /// <c>System.ValueTuple</c> in the base targeting pack and we avoid the
    /// extra package reference (same convention as <see cref="DbExtractor{TRecord}"/>'s
    /// paging out-parameters).
    /// </summary>
    private sealed class TemplateParams
    {
        internal TemplateParams(IReadOnlyList<string> names, IReadOnlyList<ParamSpan> spans)
        {
            Names = names;
            Spans = spans;
        }



        internal IReadOnlyList<string> Names { get; }



        internal IReadOnlyList<ParamSpan> Spans { get; }
    }



    // Index just past the string literal starting at `start`; the end of the text when the literal
    // is unterminated. An escaped quote ('') needs no special case: it reads as this literal closing
    // and the next one opening at once, which skips exactly the same text.
    private static int SkipStringLiteral(string text, int start) => SkipPast(text, start + 1, "'");



    private static TemplateParams ExtractTemplateParamNames(string template)
    {
        // `while` rather than `for` — the loop intentionally jumps the cursor past
        // the matched parameter name in one step, which Sonar's S127 flags as
        // "loop counter mutated in body" when the cursor is a for-loop variable.
        //
        // ExtractInsertPrefix only accepts a template that ends with ')', so an '@' always has a
        // character after it and a parameter name always stops before the end: past the loop
        // condition the scan needs no bounds checks.
        var names = new List<string>();
        var spanList = new List<ParamSpan>();
        var i = 0;
        while (i < template.Length)
        {
            var c = template[i];
            if (c == '\'')
            {
                i = SkipStringLiteral(template, i);
                continue;
            }

            if (c != '@')
            {
                i++;
                continue;
            }

            // @@name is a system variable (@@IDENTITY, @@ROWCOUNT), not a parameter. Its name holds
            // no '@' or quote, so the scan passes over it like any other text.
            var start = i + 1;
            if (template[start] == '@')
            {
                i = start + 1;
                continue;
            }

            var end = start;
            while (IsParameterNameChar(template[end]))
            {
                end++;
            }
            if (end > start)
            {
                names.Add(template.Substring(start, end - start));
                spanList.Add(new ParamSpan(i, end - i));
            }
            i = end;
        }
        return new TemplateParams(names, spanList);
    }



    private static bool IsParameterNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';



    /// <summary>
    /// The row-numbered parameter names for one multi-row INSERT chunk, computed once per load
    /// instead of once per cell per flush: entry <c>(row * names.Count) + column</c> is
    /// <c>@name_row</c>.
    /// </summary>
    private static string[] BuildRowParameterKeys(IReadOnlyList<string> paramNames, int rowCount)
    {
        var keys = new string[rowCount * paramNames.Count];
        for (var row = 0; row < rowCount; row++)
        {
            var suffix = "_" + row.ToString(System.Globalization.CultureInfo.InvariantCulture);
            for (var p = 0; p < paramNames.Count; p++)
            {
                keys[(row * paramNames.Count) + p] = "@" + paramNames[p] + suffix;
            }
        }

        return keys;
    }



    /// <summary>
    /// What binding <paramref name="properties"/> needs: a compiled, cached getter for each, so a
    /// binder does not go through <see cref="System.Reflection.PropertyInfo.GetValue(object)"/> for
    /// every cell, and the database type its nulls are sent with.
    /// </summary>
    private static PropertyBinding[] GetPropertyBindings(IReadOnlyList<System.Reflection.PropertyInfo> properties)
    {
        var bindings = new PropertyBinding[properties.Count];
        for (var i = 0; i < properties.Count; i++)
        {
            bindings[i] = new PropertyBinding
            (
                PropertyGetterCache.GetOrAdd(properties[i], CreatePropertyGetter),
                GetNullDbType(properties[i])
            );
        }

        return bindings;
    }



    /// <summary>
    /// The type Dapper's own record binder declares for <paramref name="property"/>, or
    /// <see langword="null"/> when it leaves the type to the provider. A null value carries no type
    /// of its own, and SqlClient then assumes <c>nvarchar</c>, which SQL Server will not convert to
    /// <c>varbinary</c>.
    /// </summary>
    internal static DbType? GetNullDbType(System.Reflection.PropertyInfo property)
    {
#pragma warning disable CS0618 // Dapper marks the lookup as internal plumbing, but it is the only way to see its type map, AddTypeMap calls included.
        var dbType = SqlMapper.LookupDbType(property.PropertyType, property.Name, demand: false, out _);
#pragma warning restore CS0618

        // Object means "no mapping" or a type handler, which sets the type itself. A value below
        // AnsiString (the lowest, 0) is Dapper's marker for a list to expand.
        return dbType is >= DbType.AnsiString and not DbType.Object ? dbType : null;
    }



    /// <summary>Reads one property of a record into a command parameter.</summary>
    internal sealed class PropertyBinding
    {
        private readonly Func<TRecord, object?> _getter;
        private readonly DbType? _nullDbType;



        internal PropertyBinding(Func<TRecord, object?> getter, DbType? nullDbType)
        {
            _getter = getter;
            _nullDbType = nullDbType;
        }



        internal void AddTo(DynamicParameters parameters, string name, TRecord record)
        {
            var value = _getter(record);
            // Stryker disable once Conditional : Dapper looks a non-null value up in the same type map, so passing the type there too changes nothing
            parameters.Add(name, value, value is null ? _nullDbType : null);
        }
    }



    private static Func<TRecord, object?> CreatePropertyGetter(System.Reflection.PropertyInfo property)
    {
        // Stryker disable once String : the parameter name is only a debugging label; the compiled getter behaves the same with any name
        var record = System.Linq.Expressions.Expression.Parameter(typeof(TRecord), "record");
        var body = System.Linq.Expressions.Expression.Convert
        (
            System.Linq.Expressions.Expression.Property(record, property),
            typeof(object)
        );
        return System.Linq.Expressions.Expression
            .Lambda<Func<TRecord, object?>>(body, record)
            .Compile();
    }



    private static IReadOnlyList<System.Reflection.PropertyInfo> GetMappedProperties(IReadOnlyList<string> paramNames)
    {
        var props = typeof(TRecord).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        var byName = new Dictionary<string, System.Reflection.PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in props)
        {
            byName[p.Name] = p;
        }

        var result = new System.Reflection.PropertyInfo[paramNames.Count];
        for (var i = 0; i < paramNames.Count; i++)
        {
            if (!byName.TryGetValue(paramNames[i], out var info))
            {
                throw new InvalidOperationException
                (
                    $"InsertBatchSize > 1: TRecord '{typeof(TRecord).Name}' has no public property matching parameter '@{paramNames[i]}'."
                );
            }
            result[i] = info;
        }
        return result;
    }



    /// <summary>
    /// Test hook: binds command parameters through the reflection binder on the JIT too, so the
    /// Native AOT binding path is exercised by the unit tests.
    /// </summary>
    internal bool ForceReflectionParameterBinder { get; set; }



    /// <summary>
    /// Whether this load binds parameters through <see cref="ReflectionParameterBinder"/> rather than
    /// handing <typeparamref name="TRecord"/> to Dapper. Dapper builds its parameter binder for a
    /// POCO with Reflection.Emit, which throws <see cref="PlatformNotSupportedException"/> under
    /// Native AOT.
    /// </summary>
    /// <remarks>
    /// <c>RuntimeFeature.IsDynamicCodeSupported</c> is a constant <see langword="false"/> to the
    /// Native AOT compiler, so an AOT application always takes the reflection binder.
    /// </remarks>
    private bool UseReflectionParameterBinder
    {
        get
        {
#if NET5_0_OR_GREATER
            return !RuntimeFeature.IsDynamicCodeSupported || ForceReflectionParameterBinder;
#else
            return ForceReflectionParameterBinder;
#endif
        }
    }



    /// <summary>
    /// Builds the reflection binder for the current <see cref="CommandType"/> and command text,
    /// selecting the same properties Dapper would: for <see cref="System.Data.CommandType.Text"/>
    /// only the properties whose name appears in the SQL as <c>@name</c>, <c>:name</c> or
    /// <c>?name</c> (case-insensitive), for any other command type every public readable property.
    /// </summary>
    internal ReflectionParameterBinder CreateReflectionParameterBinder()
    {
        var selected = new List<System.Reflection.PropertyInfo>();
        foreach (var property in typeof(TRecord).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (property.GetGetMethod() == null || property.GetIndexParameters().Length != 0)
            {
                continue;
            }

            if (CommandType == CommandType.Text && !CommandTextReferences(_commandText, property.Name))
            {
                continue;
            }

            selected.Add(property);
        }

        var names = new string[selected.Count];
        for (var i = 0; i < selected.Count; i++)
        {
            names[i] = selected[i].Name;
        }

        return new ReflectionParameterBinder(names, GetPropertyBindings(selected));
    }



    /// <summary>
    /// <see langword="true"/> when <paramref name="commandText"/> holds <paramref name="name"/> as a
    /// parameter token (<c>@</c>, <c>:</c> or <c>?</c> prefix, not followed by a word character),
    /// matching Dapper's own filter for <see cref="System.Data.CommandType.Text"/> commands.
    /// </summary>
    internal static bool CommandTextReferences(string commandText, string name)
    {
        var index = 0;
        while ((index = commandText.IndexOf(name, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var end = index + name.Length;
            var prefixed = index > 0 && commandText[index - 1] is '@' or ':' or '?';
            var bounded = end == commandText.Length || !(char.IsLetterOrDigit(commandText[end]) || commandText[end] == '_');
            if (prefixed && bounded)
            {
                return true;
            }

            index = end;
        }

        return false;
    }



    /// <summary>
    /// Reads a record's bound properties into a <see cref="DynamicParameters"/> through the cached
    /// property getters, so no code is generated at run time.
    /// </summary>
    internal sealed class ReflectionParameterBinder
    {
        private readonly string[] _names;
        private readonly PropertyBinding[] _bindings;



        internal ReflectionParameterBinder(string[] names, PropertyBinding[] bindings)
        {
            _names = names;
            _bindings = bindings;
        }



        /// <summary>The parameter names this binder fills, in property declaration order.</summary>
        internal IReadOnlyList<string> Names => _names;



        internal DynamicParameters Bind(TRecord record)
        {
            var parameters = new DynamicParameters();
            for (var i = 0; i < _names.Length; i++)
            {
                _bindings[i].AddTo(parameters, _names[i], record);
            }

            return parameters;
        }



        internal List<DynamicParameters> Bind(List<TRecord> records)
        {
            var bound = new List<DynamicParameters>(records.Count);
            foreach (var record in records)
            {
                bound.Add(Bind(record));
            }

            return bound;
        }
    }



    /// <summary>
    /// Load path when the caller supplied the transaction. The loader executes
    /// against it but never commits, rolls back, or disposes — those are the
    /// caller's responsibilities.
    /// </summary>
    private Task LoadWithCallerTransactionAsync
    (
        IAsyncEnumerable<TRecord> items,
        CancellationToken token
    )
    {
        return ExecuteItemsAsync(items, _callerTransaction, token);
    }



    private Task ExecuteItemsAsync
    (
        IAsyncEnumerable<TRecord> items,
        DbTransaction? transaction,
        CancellationToken token
    )
    {
        // Stryker disable once Assignment : LoadAsync resets the plan at the start of each load and nothing it reads changes during one, so building it again gives the same plan
        var plan = _executionPlan ??= CreateExecutionPlan();
        if (plan.MultiRowInsert != null)
        {
            return ExecuteItemsMultiRowInsertAsync(items, plan.MultiRowInsert, transaction, token);
        }

        var binder = plan.Binder;

        return _batchSize <= 1
            ? ExecuteItemsPerRowAsync(items, binder, transaction, token)
            : ExecuteItemsBatchedAsync(items, binder, transaction, token);
    }



    /// <summary>
    /// Builds what every execute of the current load shares: the multi-row INSERT plan when
    /// <c>InsertBatchSize</c> is above 1, otherwise the reflection parameter binder when that
    /// binder is in use. Built once per load, not once per commit chunk (#665).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <c>InsertBatchSize</c> is above 1 and the VALUES template has no <c>@name</c> parameters.
    /// </exception>
    private ExecutionPlan CreateExecutionPlan()
    {
        if (_insertBatchSize > 1)
        {
            var prefix = ExtractInsertPrefix(_commandText, out var template);
            var templateParams = ExtractTemplateParamNames(template);
            var paramNames = templateParams.Names;
            if (paramNames.Count == 0)
            {
                throw new InvalidOperationException
                (
                    "InsertBatchSize > 1 found no '@name' parameters in the VALUES template. Only '@' " +
                    "parameter markers are supported for multi-row inserts (not ':name' or '?'). " +
                    $"Template: {template}"
                );
            }

            var multiRowInsert = new MultiRowInsertPlan
            (
                prefix,
                template,
                templateParams.Spans,
                GetPropertyBindings(GetMappedProperties(paramNames)),
                BuildRowParameterKeys(paramNames, _insertBatchSize)
            );

            return new ExecutionPlan(binder: null, multiRowInsert);
        }

        return new ExecutionPlan
        (
            UseReflectionParameterBinder ? CreateReflectionParameterBinder() : null,
            multiRowInsert: null
        );
    }



    /// <summary>The per-load state <see cref="CreateExecutionPlan"/> builds.</summary>
    private sealed class ExecutionPlan
    {
        internal ExecutionPlan(ReflectionParameterBinder? binder, MultiRowInsertPlan? multiRowInsert)
        {
            Binder = binder;
            MultiRowInsert = multiRowInsert;
        }



        internal ReflectionParameterBinder? Binder { get; }



        internal MultiRowInsertPlan? MultiRowInsert { get; }
    }



    /// <summary>
    /// The scanned INSERT template, property getters and row-numbered parameter names a
    /// multi-row INSERT load reuses for every flush.
    /// </summary>
    private sealed class MultiRowInsertPlan
    {
        internal MultiRowInsertPlan
        (
            string prefix,
            string template,
            IReadOnlyList<ParamSpan> paramSpans,
            PropertyBinding[] bindings,
            string[] parameterKeys
        )
        {
            Prefix = prefix;
            Template = template;
            ParamSpans = paramSpans;
            Bindings = bindings;
            ParameterKeys = parameterKeys;
        }



        internal string Prefix { get; }



        internal string Template { get; }



        internal IReadOnlyList<ParamSpan> ParamSpans { get; }



        internal PropertyBinding[] Bindings { get; }



        internal string[] ParameterKeys { get; }
    }



    /// <summary>
    /// The items of <paramref name="items"/> this load writes: counts and drops the ones inside the
    /// <c>SkipItemCount</c> window, and stops before pulling another item once
    /// <c>MaximumItemCount</c> is reached, so the source never hands out an item that is thrown away.
    /// </summary>
    /// <param name="items">The source items.</param>
    /// <param name="pending">
    /// The caller's buffer of accepted items it has not written yet, or <see langword="null"/> when it
    /// writes each item at once. <c>CurrentItemCount</c> only advances when a buffer is flushed, so
    /// the buffered items have to be added to it.
    /// </param>
    /// <param name="token">Cancels the load.</param>
    private async IAsyncEnumerable<TRecord> SelectItemsToLoadAsync
    (
        IAsyncEnumerable<TRecord> items,
        List<TRecord>? pending,
        [EnumeratorCancellation] CancellationToken token
    )
    {
        var enumerator = items.GetAsyncEnumerator(token);
        try
        {
            while (CurrentItemCount + (pending?.Count ?? 0) < MaximumItemCount)
            {
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
                var pulled = await enumerator.MoveNextAsync().ConfigureAwait(false);
                if (!pulled)
                {
                    yield break;
                }

                token.ThrowIfCancellationRequested();

                if (CurrentSkippedItemCount < SkipItemCount)
                {
                    IncrementCurrentSkippedItemCount();
                    LogDebugItemSkipped();
                    continue;
                }

                yield return enumerator.Current;
            }

            LogDebugMaxReached();
        }
        finally
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }



    private async Task ExecuteItemsPerRowAsync
    (
        IAsyncEnumerable<TRecord> items,
        ReflectionParameterBinder? binder,
        DbTransaction? transaction,
        CancellationToken token
    )
    {
        await foreach (var item in SelectItemsToLoadAsync(items, pending: null, token).ConfigureAwait
            (
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe. The comment sits on the argument, not the loop, so it hides no other mutant in the loop
                false
            ))
        {
            if (!IsDryRun && !await TryExecuteItemAsync(item, binder, transaction, token).ConfigureAwait
                (
                    // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe. The comment sits on the argument, not the if, so it hides no other mutant in the condition
                    false
                ))
            {
                continue;
            }

            IncrementCurrentItemCount();
            LogDebugRecordLoaded();
        }
    }



    /// <summary>
    /// Per-row ExecuteAsync wrapper. Returns <see langword="true"/> when the
    /// row succeeded (or threw in <see cref="RowErrorHandling.Abort"/> mode —
    /// then the exception propagates and the return value isn't observed);
    /// <see langword="false"/> when the row failed and was skipped under
    /// <see cref="RowErrorHandling.Skip"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="MaxErrorCount"/> was reached after this row's failure in
    /// <see cref="RowErrorHandling.Skip"/> mode.
    /// </exception>
    private async Task<bool> TryExecuteItemAsync(TRecord item, ReflectionParameterBinder? binder, DbTransaction? transaction, CancellationToken token)
    {
        try
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await _connection.ExecuteAsync
            (
                new CommandDefinition
                (
                    _commandText,
                    binder is null ? item : binder.Bind(item),
                    transaction,
                    CommandTimeoutSeconds,
                    CommandType,
                    cancellationToken: token
                )
            ).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ErrorHandling == RowErrorHandling.Skip && IsRowFailure(ex, token))
        {
            if (IsAbortedTransaction(ex))
            {
                // The provider rejected this row only because an earlier failure aborted the
                // transaction: every later row would fail the same way and nothing would commit.
                throw new InvalidOperationException
                (
                    "DbLoader: the database aborted the transaction after an earlier row failed " +
                    "(SQLSTATE 25P02), so RowErrorHandling.Skip cannot carry on in it and nothing in it " +
                    "will be committed. On PostgreSQL and CockroachDB set DbLoaderOptions.BatchCommitSize " +
                    "to 1 so each row runs in its own transaction; see the inner exception.",
                    ex
                );
            }

            CurrentErrorCount++;
            var itemIndex = CurrentItemCount + CurrentSkippedItemCount + CurrentErrorCount;
            RowFailed?.Invoke(this, new RowFailedEventArgs<TRecord>(item, ex, itemIndex));
            LogRowErrorSkipped(ex, itemIndex);

            if (_maxErrorCount > 0 && CurrentErrorCount >= _maxErrorCount)
            {
                throw new InvalidOperationException
                (
                    $"DbLoader.MaxErrorCount ({_maxErrorCount}) reached. " +
                    $"Last failure on item index {itemIndex}; see inner exception.",
                    ex
                );
            }

            return false;
        }
    }



    /// <summary>
    /// <see langword="true"/> when <paramref name="ex"/> is a failure of the row itself, so the rows
    /// after it can still load.
    /// </summary>
    private bool IsRowFailure(Exception ex, CancellationToken token)
    {
        return ex is not OperationCanceledException
            // A command cancelled in flight can surface as a provider exception. The row did not
            // fail, so let it propagate; LoadWorkerAsync reports it as a cancellation.
            && !token.IsCancellationRequested
            // A failure that took the connection down (dropped connection, fatal error) is not a
            // row failure: carrying on would report every remaining row as failed. Let it abort.
            && _connection.State == ConnectionState.Open;
    }



    /// <summary>
    /// <see langword="true"/> when <paramref name="ex"/> reports SQLSTATE <c>25P02</c>
    /// ("current transaction is aborted"), which PostgreSQL and CockroachDB return for every
    /// statement after a failed one in the same transaction.
    /// </summary>
    private static bool IsAbortedTransaction(Exception ex) =>
        ex is DbException failure && string.Equals(GetSqlState(failure), "25P02", StringComparison.Ordinal);



    private static string? GetSqlState(DbException failure)
    {
#if NET5_0_OR_GREATER
        return failure.SqlState;
#else
        // DbException.SqlState arrived with net5.0. Npgsql's exception has declared a public property
        // of that name on every target framework, so read it by name there; a provider without one
        // has no SQLSTATE to report.
        var property = failure.GetType().GetProperty("SqlState", typeof(string));
        return property?.GetValue(failure) as string;
#endif
    }



    /// <summary>
    /// Batched load path. Buffers up to <see cref="BatchSize"/> records, then sends
    /// the buffer to Dapper as an <see cref="IEnumerable{T}"/> — Dapper executes the
    /// command once per item using the already-prepared parameter map.
    /// </summary>
    private async Task ExecuteItemsBatchedAsync
    (
        IAsyncEnumerable<TRecord> items,
        ReflectionParameterBinder? binder,
        DbTransaction? transaction,
        CancellationToken token
    )
    {
        var batch = new List<TRecord>(_batchSize);

        await foreach (var item in SelectItemsToLoadAsync(items, batch, token).ConfigureAwait
            (
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe. The comment sits on the argument, not the loop, so it hides no other mutant in the loop
                false
            ))
        {
            batch.Add(item);

            if (batch.Count >= _batchSize)
            {
                // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
                await FlushBatchAsync(batch, binder, transaction, token).ConfigureAwait(false);
            }
        }

        if (batch.Count > 0)
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await FlushBatchAsync(batch, binder, transaction, token).ConfigureAwait(false);
        }
    }



    private async Task FlushBatchAsync
    (
        List<TRecord> batch,
        ReflectionParameterBinder? binder,
        DbTransaction? transaction,
        CancellationToken token
    )
    {
        if (!IsDryRun)
        {
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await _connection.ExecuteAsync
            (
                new CommandDefinition
                (
                    _commandText,
                    binder is null ? batch : binder.Bind(batch),
                    transaction,
                    CommandTimeoutSeconds,
                    CommandType,
                    cancellationToken: token
                )
            ).ConfigureAwait(false);
        }

        for (var i = 0; i < batch.Count; i++)
        {
            IncrementCurrentItemCount();
            LogDebugRecordLoaded();
        }

        batch.Clear();
    }



    private static Task DisposeTransactionAsync(DbTransaction transaction)
    {
#if NET5_0_OR_GREATER
        return transaction.DisposeAsync().AsTask();
#else
#pragma warning disable CA1849, VSTHRD103
        transaction.Dispose();
#pragma warning restore CA1849, VSTHRD103
        return Task.CompletedTask;
#endif
    }



    private async Task<DbTransaction> BeginAutoTransactionAsync(CancellationToken token)
    {
#if NET5_0_OR_GREATER
        // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
        var transaction = await _connection.BeginTransactionAsync(token).ConfigureAwait(false);
#else
        _ = token; // Suppress unused parameter warning — token is used in the #if branch above
        var transaction = _connection.BeginTransaction();
        await Task.CompletedTask.ConfigureAwait(false);
#endif
        LogDebugTransactionCreated();
        return transaction;
    }



    private async Task CommitAutoTransactionAsync(DbTransaction transaction, CancellationToken token)
    {
#if NET5_0_OR_GREATER
        // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
        await transaction.CommitAsync(token).ConfigureAwait(false);
#else
        _ = token; // Suppress unused parameter warning — token is used in the #if branch above
        transaction.Commit();
        await Task.CompletedTask.ConfigureAwait(false);
#endif
        LogDebugTransactionCommitted();
    }



    /// <summary>
    /// Attempts to roll back an auto-managed transaction after an error.
    /// If the rollback itself fails, the rollback exception is logged at Error level
    /// and the original exception (which triggered the rollback) is allowed to propagate
    /// unchanged. This avoids masking the root cause while still surfacing the rollback
    /// failure in logs.
    /// </summary>
    /// <remarks>
    /// Takes no cancellation token on purpose: a cancelled load is one of the errors that gets here,
    /// and <c>DbTransaction.RollbackAsync</c> does nothing when its token is already cancelled.
    /// </remarks>
    private async Task RollbackAutoTransactionAsync(DbTransaction transaction)
    {
        try
        {
#if NET5_0_OR_GREATER
            // Stryker disable once Boolean : ConfigureAwait(true) only changes the context the continuation resumes on, which no test or caller can observe
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
#else
            transaction.Rollback();
            await Task.CompletedTask.ConfigureAwait(false);
#endif
            LogDebugTransactionRolledBack();
        }
        catch (Exception rollbackEx)
        {
            _logger.LogError
            (
                rollbackEx,
                "Failed to rollback transaction after error. The original exception will propagate"
            );
        }
    }



    // ------------------------------------------------------------------
    // Logging helpers
    // ------------------------------------------------------------------

    private void LogLoadingStarted()
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation
            (
                "Loading started for {RecordType}. CommandText={CommandText}, " +
                "Transaction={TransactionMode}, SkipItemCount={SkipItemCount}, " +
                "MaximumItemCount={MaximumItemCount}",
                typeof(TRecord).Name,
                _commandText,
                _ownsTransaction ? "auto-managed" : "caller-managed",
                SkipItemCount,
                MaximumItemCount
            );
        }
    }



    private void LogLoadingCompleted()
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation
            (
                "Loading completed for {RecordType}: {ItemCount} items loaded, " +
                "{SkippedCount} skipped in {ElapsedMs}ms",
                typeof(TRecord).Name,
                CurrentItemCount,
                CurrentSkippedItemCount,
                _stopwatch.ElapsedMilliseconds
            );
        }
    }



    private void LogDebugTransactionCreated()
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Auto-managed transaction created");
        }
    }



    private void LogDebugTransactionCommitted()
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Auto-managed transaction committed");
        }
    }



    private void LogDebugTransactionRolledBack()
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Auto-managed transaction rolled back");
        }
    }



    private void LogDebugMaxReached()
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug
            (
                "MaximumItemCount ({MaximumItemCount}) reached, stopping loading",
                MaximumItemCount
            );
        }
    }



    private void LogDebugItemSkipped()
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug
            (
                "Skipping item ({SkippedCount}/{SkipItemCount})",
                CurrentSkippedItemCount,
                SkipItemCount
            );
        }
    }



    private void LogRowErrorSkipped(Exception ex, long itemIndex)
    {
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning
            (
                ex,
                "Row {ItemIndex} failed and was skipped ({ErrorCount} errors so far). " +
                "Configured ErrorHandling=Skip; MaxErrorCount={MaxErrorCount}",
                itemIndex,
                CurrentErrorCount,
                _maxErrorCount
            );
        }
    }



    private void LogDebugRecordLoaded()
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug
            (
                "Loaded record (item #{ItemCount})",
                CurrentItemCount
            );
        }
    }



    /// <summary>
    /// Copies <paramref name="options"/> onto this instance. A <c>null</c> options object leaves
    /// every property at its default.
    /// </summary>
    /// <param name="options">The configuration to apply, or <c>null</c>.</param>
    private void ApplyOptions(DbLoaderOptions? options)
    {
        if (options is null)
        {
            return;
        }

        _commandTimeout = options.CommandTimeout;
        _commandType = options.CommandType;
        _manageConnection = options.ManageConnection;
        _validateSchemaOnStart = options.ValidateSchemaOnStart;
        _insertBatchSize = options.InsertBatchSize;
        _errorHandling = options.ErrorHandling;
        _maxErrorCount = options.MaxErrorCount;
        _batchCommitSize = options.BatchCommitSize;
        _batchSize = options.BatchSize;
        _isDryRun = options.IsDryRun;
    }
}
