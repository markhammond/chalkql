using System.Data;
using System.Reflection;
using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Server;
using Apache.Arrow.Flight.Sql;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Arrow.Flight.Protocol.Sql;
using Chalk.Client;
using Chalk.Sources;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using ArrowSchema = Apache.Arrow.Schema;
using Field = Apache.Arrow.Field;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.FlightSql;

/// <summary>
/// ChalkQL as an Arrow Flight SQL server (design 92 §3, §4): statements by both paths, results streamed as
/// Arrow batches, the catalog, and a refusal by name for everything that would change data.
/// </summary>
/// <remarks>
/// It is a Flight server, not arrow-dotnet's <c>FlightSqlServer</c>, whose dispatch has no case for a
/// statement's ticket, answers <c>GetSqlInfo</c> with no value column, and turns every command it does not
/// know into an unhandled exception. Here every call passes the <see cref="Gate"/> first, and every failure
/// leaves as a gRPC status by <see cref="Errors"/>.
/// </remarks>
internal sealed class FlightSqlEndpoint(EndpointState state, CatalogListing listing, IServiceProvider services) : FlightServer
{
    private static readonly string ArrowVersion =
        typeof(RecordBatch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(RecordBatch).Assembly.GetName().Version?.ToString()
        ?? string.Empty;

    private readonly Gate _gate = new(state);
    private readonly Statements _statements = new(state);

    public override Task Handshake(
        IAsyncStreamReader<FlightHandshakeRequest> requestStream,
        IAsyncStreamWriter<FlightHandshakeResponse> responseStream,
        ServerCallContext context) =>
        Guarded(context, async () =>
        {
            // Basic credentials are a connection key, the session handshake's to answer with a bearer. Any
            // other caller a handshake only admits: the host's scheme authenticates each call as it comes.
            if (services.GetService<Sessions.SessionHandshake>() is { } sessions && Sessions.SessionHandshake.IsBasic(context))
            {
                await sessions.AcceptAsync(context, _gate).ConfigureAwait(false);
            }
            else
            {
                await _gate.AdmitAsync(context, nameof(Handshake)).ConfigureAwait(false);
            }

            while (await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false))
            {
            }
        });

    public override Task<FlightInfo> GetFlightInfo(FlightDescriptor request, ServerCallContext context) =>
        Guarded(context, async () =>
        {
            var caller = await _gate.AdmitAsync(context, nameof(GetFlightInfo)).ConfigureAwait(false);
            var command = CommandOf(request);
            var ct = context.CancellationToken;
            switch (command)
            {
                case CommandStatementQuery statement:
                    NoTransaction(statement.HasTransactionId && !statement.TransactionId.IsEmpty);
                    var columns = await _statements.ShapeAsync(caller, statement.Query, ct).ConfigureAwait(false);
                    return Info(request, Wire.SchemaOf(columns, caller.Native), Seal(caller, SealedKind.Statement, statement.Query));

                case CommandPreparedStatementQuery prepared:
                    var entry = await EntryOfAsync(caller, prepared.PreparedStatementHandle, ct).ConfigureAwait(false);
                    var (values, binding) = entry.Bound;
                    if (entry.TakesParameters && values is null)
                    {
                        throw Unbound(entry);
                    }

                    return Info(
                        request,
                        Wire.SchemaOf(entry.Columns, caller.Native),
                        Seal(caller, SealedKind.PreparedResult, entry.Sql, entry.Id, binding, entry.TakesParameters));

                default:
                    return Info(request, MetadataSchema(command), Seal(caller, SealedKind.Metadata, string.Empty, command: Any.Pack(command).ToByteArray()));
            }
        });

    public override Task<ArrowSchema> GetSchema(FlightDescriptor request, ServerCallContext context) =>
        Guarded(context, async () =>
        {
            var caller = await _gate.AdmitAsync(context, nameof(GetSchema)).ConfigureAwait(false);
            var ct = context.CancellationToken;
            return CommandOf(request) switch
            {
                CommandStatementQuery statement => Wire.SchemaOf(
                    await _statements.ShapeAsync(caller, statement.Query, ct).ConfigureAwait(false), caller.Native),
                CommandPreparedStatementQuery prepared => Wire.SchemaOf(
                    (await EntryOfAsync(caller, prepared.PreparedStatementHandle, ct).ConfigureAwait(false)).Columns, caller.Native),
                var metadata => MetadataSchema(metadata),
            };
        });

    public override Task DoGet(FlightTicket ticket, FlightServerRecordBatchStreamWriter responseStream, ServerCallContext context) =>
        Guarded(context, async () =>
        {
            var caller = await _gate.AdmitAsync(context, nameof(DoGet)).ConfigureAwait(false);
            var item = state.Handles.Open(
                ticket.Ticket.Span, caller, "ticket", allowExpired: false, SealedKind.Statement, SealedKind.PreparedResult, SealedKind.Metadata);
            var ct = context.CancellationToken;
            switch (item.Kind)
            {
                case SealedKind.Metadata:
                    await WriteMetadataAsync(caller, CommandOf(item.Command), responseStream, ct).ConfigureAwait(false);
                    return;

                case SealedKind.Statement:
                    using (state.Results.Take(caller.Connection))
                    {
                        await _statements.RunAsync(caller, item.Sql, [], ParameterStyle.None, null, responseStream, ct).ConfigureAwait(false);
                    }

                    return;

                default:
                    var entry = state.Prepared.Find(item.Id);
                    object?[]? values = null;
                    if (item.TakesParameters)
                    {
                        var bound = entry?.Bound;
                        if (entry is null || bound!.Value.Values is null || bound.Value.Binding != item.Binding)
                        {
                            throw Errors.Refuse(
                                StatusCode.FailedPrecondition,
                                "The parameters this result was asked for with are no longer bound: they were bound "
                                + "again, or the server restarted. Bind them, then ask for the result again.");
                        }

                        values = bound.Value.Values;
                    }

                    using (state.Results.Take(caller.Connection))
                    {
                        await _statements.RunAsync(
                            caller,
                            item.Sql,
                            entry?.Parameters ?? [],
                            entry?.Style ?? ParameterStyle.None,
                            values,
                            responseStream,
                            ct).ConfigureAwait(false);
                    }

                    return;
            }
        });

    public override Task DoPut(
        FlightServerRecordBatchStreamReader requestStream,
        IAsyncStreamWriter<FlightPutResult> responseStream,
        ServerCallContext context) =>
        Guarded(context, async () =>
        {
            var caller = await _gate.AdmitAsync(context, nameof(DoPut)).ConfigureAwait(false);
            FlightDescriptor? descriptor;
            try
            {
                descriptor = await requestStream.FlightDescriptor.ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException and not RpcException)
            {
                // A stream that ended, or opened with something other than a descriptor.
                descriptor = null;
            }

            var command = CommandOf(descriptor ?? throw Errors.Refuse(
                StatusCode.InvalidArgument, "DoPut sent no descriptor: its first message names the command it is for."));
            if (command is not CommandPreparedStatementQuery prepared)
            {
                throw Errors.Refuse(StatusCode.InvalidArgument, $"DoPut takes a prepared statement's parameters, and this is a {command.Descriptor.Name}.");
            }

            var ct = context.CancellationToken;
            var entry = await EntryOfAsync(caller, prepared.PreparedStatementHandle, ct).ConfigureAwait(false);
            RecordBatch? row = null;
            var rows = 0;
            while (await requestStream.MoveNext(ct).ConfigureAwait(false))
            {
                var batch = requestStream.Current;
                rows += batch.Length;
                if (batch.Length > 0)
                {
                    row = batch;
                }
            }

            if (rows != 1 || row is null)
            {
                throw Errors.Refuse(
                    StatusCode.InvalidArgument,
                    $"A prepared statement binds one row of parameter values, and this call sent {rows}. Send one row; run the statement once per row.");
            }

            if (row.ColumnCount != entry.Parameters.Count)
            {
                throw Errors.Refuse(
                    StatusCode.InvalidArgument,
                    $"The statement takes {entry.Parameters.Count} parameters, and {row.ColumnCount} were bound.");
            }

            entry.Bind(ParameterValues.Of(row));
            await responseStream.WriteAsync(new FlightPutResult(
                new DoPutPreparedStatementResult { PreparedStatementHandle = prepared.PreparedStatementHandle }.ToByteString()))
                .ConfigureAwait(false);
        });

    public override Task DoAction(FlightAction request, IAsyncStreamWriter<FlightResult> responseStream, ServerCallContext context) =>
        Guarded(context, async () =>
        {
            var caller = await _gate.AdmitAsync(context, nameof(DoAction)).ConfigureAwait(false);
            var ct = context.CancellationToken;
            switch (request.Type)
            {
                case SqlAction.CreateRequest:
                    var create = Any.Parser.ParseFrom(request.Body).Unpack<ActionCreatePreparedStatementRequest>();
                    NoTransaction(create.HasTransactionId && !create.TransactionId.IsEmpty);
                    var entry = await PrepareEntryAsync(caller, create.Query, Handles.NewId(), ct).ConfigureAwait(false);
                    state.Prepared.Add(entry);
                    var handle = Seal(caller, SealedKind.Prepared, entry.Sql, entry.Id, takesParameters: entry.TakesParameters);
                    var result = new ActionCreatePreparedStatementResult
                    {
                        PreparedStatementHandle = ByteString.CopyFrom(handle),
                        DatasetSchema = ByteString.CopyFrom(ArrowSerializationHelpers.SerializeSchema(Wire.SchemaOf(entry.Columns, caller.Native))),
                        ParameterSchema = ByteString.CopyFrom(ArrowSerializationHelpers.SerializeSchema(entry.ParameterSchema)),
                    };
                    await responseStream.WriteAsync(new FlightResult(Any.Pack(result).ToByteString())).ConfigureAwait(false);
                    return;

                case SqlAction.CloseRequest:
                    var close = Any.Parser.ParseFrom(request.Body).Unpack<ActionClosePreparedStatementRequest>();
                    var item = state.Handles.Open(close.PreparedStatementHandle.Span, caller, "prepared statement handle", allowExpired: true, SealedKind.Prepared);
                    state.Prepared.Remove(item.Id);
                    return;

                case SqlAction.BeginTransactionRequest or SqlAction.CommitRequest or SqlAction.RollbackRequest
                    or "EndTransaction" or "BeginSavepoint" or "EndSavepoint":
                    throw NoTransactions(request.Type);

                case "CreatePreparedSubstraitPlan":
                    throw NoSubstrait(request.Type);

                case SqlAction.CancelFlightInfoRequest or "CancelQuery":
                    throw Errors.Refuse(
                        StatusCode.Unimplemented,
                        $"{request.Type} is not supported: cancel a result by cancelling the call that reads it, or by its deadline.");

                default:
                    throw Errors.Refuse(StatusCode.Unimplemented, $"{request.Type} is not an action this server takes.");
            }
        });

    public override Task ListActions(IAsyncStreamWriter<FlightActionType> responseStream, ServerCallContext context) =>
        Guarded(context, async () =>
        {
            await _gate.AdmitAsync(context, nameof(ListActions)).ConfigureAwait(false);
            await responseStream.WriteAsync(FlightSqlUtils.FlightSqlCreatePreparedStatement).ConfigureAwait(false);
            await responseStream.WriteAsync(FlightSqlUtils.FlightSqlClosePreparedStatement).ConfigureAwait(false);
        });

    public override Task ListFlights(FlightCriteria request, IAsyncStreamWriter<FlightInfo> responseStream, ServerCallContext context) =>
        Guarded(context, async () =>
        {
            await _gate.AdmitAsync(context, nameof(ListFlights)).ConfigureAwait(false);
            throw Errors.Refuse(StatusCode.Unimplemented, "This server lists no flights: ask for a statement's result with a Flight SQL command.");
        });

    public override Task DoExchange(
        FlightServerRecordBatchStreamReader requestStream,
        FlightServerRecordBatchStreamWriter responseStream,
        ServerCallContext context) =>
        Guarded(context, async () =>
        {
            await _gate.AdmitAsync(context, nameof(DoExchange)).ConfigureAwait(false);
            throw Errors.Refuse(StatusCode.Unimplemented, "This server takes no DoExchange: ask for a statement's result with DoGet.");
        });

    /// <summary>A prepared statement's entry, prepared again from its handle when the server no longer holds it.</summary>
    private async Task<PreparedEntry> EntryOfAsync(Caller caller, ByteString handle, CancellationToken ct)
    {
        var item = state.Handles.Open(handle.Span, caller, "prepared statement handle", allowExpired: false, SealedKind.Prepared);
        if (state.Prepared.Find(item.Id) is { } held)
        {
            return held;
        }

        var entry = await PrepareEntryAsync(caller, item.Sql, item.Id, ct).ConfigureAwait(false);
        state.Prepared.Add(entry);
        return state.Prepared.Find(item.Id) ?? entry;
    }

    private async Task<PreparedEntry> PrepareEntryAsync(Caller caller, string sql, string id, CancellationToken ct)
    {
        var prepared = await _statements.PrepareAsync(caller, sql, ct).ConfigureAwait(false);
        var parameters = prepared.Parameters;
        return new PreparedEntry
        {
            Id = id,
            Sql = sql,
            Subject = caller.Subject,
            Connection = caller.Connection,
            Expires = state.Clock.GetUtcNow() + state.Options.HandleLifetime,
            Style = prepared.ParameterStyle,
            Parameters = parameters,
            Columns = [.. prepared.OutputSchema.FieldsList.Select(f => new WireColumn(
                f.Name,
                ArrowTypeMapping.FromArrow(f.DataType, f.IsNullable),
                f.Metadata is { } metadata && metadata.TryGetValue(Wire.DisclosureKey, out var disclosure) ? disclosure : null))],
            ParameterSchema = new ArrowSchema(
                [.. parameters.Select(p => new Field(
                    p.Name ?? p.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ParameterType(p),
                    nullable: true))],
                metadata: null),
        };
    }

    /// <summary>The Arrow type a client binds a parameter as: ChalkQL's own, a list for a list parameter.</summary>
    private static IArrowType ParameterType(ParameterDescriptor parameter)
    {
        if (parameter.Type.Kind == default(TypeKind))
        {
            return NullType.Default;
        }

        var type = Wire.TypeOf(parameter.Type, native: true);
        return parameter.AcceptsList ? new ListType(new Field(ArrowTypeMapping.ListElementName, type, true)) : type;
    }

    private static RpcException Unbound(PreparedEntry entry) =>
        Errors.Refuse(
            StatusCode.FailedPrecondition,
            $"This prepared statement takes {entry.Parameters.Count} parameters, and none are bound: bind them with "
            + "DoPut, then ask for its result. Bound values do not outlive a restart of the server.");

    private byte[] Seal(
        Caller caller,
        SealedKind kind,
        string sql,
        string? id = null,
        long binding = 0,
        bool takesParameters = false,
        byte[]? command = null) =>
        state.Handles.Seal(new SealedItem
        {
            Kind = kind,
            Id = id ?? Handles.NewId(),
            Subject = caller.Subject,
            Connection = caller.Connection,
            Expires = state.Clock.GetUtcNow() + state.Options.HandleLifetime,
            Sql = sql,
            Command = command ?? [],
            Binding = binding,
            TakesParameters = takesParameters,
        });

    private static FlightInfo Info(FlightDescriptor descriptor, ArrowSchema schema, byte[] ticket) =>
        new(schema, descriptor, [new FlightEndpoint(new FlightTicket(ByteString.CopyFrom(ticket)), [])], -1, -1);

    // ------------------------------------------------------------------ metadata

    private static ArrowSchema MetadataSchema(IMessage command) => command switch
    {
        CommandGetCatalogs => FlightSqlServer.CatalogSchema,
        CommandGetDbSchemas => FlightSqlServer.DbSchemaFlightSchema,
        CommandGetTables tables => FlightSqlServer.GetTableSchema(tables.IncludeSchema),
        CommandGetTableTypes => FlightSqlServer.TableTypesSchema,
        CommandGetSqlInfo => SqlInfoClaims.Schema,
        CommandGetPrimaryKeys => FlightSqlServer.PrimaryKeysSchema,
        CommandGetImportedKeys or CommandGetExportedKeys or CommandGetCrossReference => FlightSqlServer.KeyImportExportSchema,
        CommandGetXdbcTypeInfo => FlightSqlServer.TypeInfoSchema,
        _ => throw Refused(command),
    };

    private async Task WriteMetadataAsync(Caller caller, IMessage command, FlightServerRecordBatchStreamWriter stream, CancellationToken ct)
    {
        var schema = MetadataSchema(command);
        await stream.SetupStream(schema).ConfigureAwait(false);
        var batch = command switch
        {
            CommandGetDbSchemas schemas => await SchemasBatchAsync(caller, schemas, ct).ConfigureAwait(false),
            CommandGetTables tables => await TablesBatchAsync(caller, tables, ct).ConfigureAwait(false),
            CommandGetTableTypes => new RecordBatch(schema, [Strings(["TABLE"])], 1),
            CommandGetSqlInfo info => SqlInfoClaims.Batch([.. info.Info], ServerVersion(), ArrowVersion, Keywords()),
            CommandGetPrimaryKeys keys => await PrimaryKeysBatchAsync(caller, keys, ct).ConfigureAwait(false),
            CommandGetXdbcTypeInfo types => XdbcTypes.Batch(types.HasDataType ? types.DataType : null),
            _ => null,
        };

        if (batch is { Length: > 0 })
        {
            await stream.WriteAsync(batch).ConfigureAwait(false);
        }
    }

    private async Task<RecordBatch?> SchemasBatchAsync(Caller caller, CommandGetDbSchemas command, CancellationToken ct)
    {
        if (command.HasCatalog && command.Catalog.Length > 0)
        {
            return null;
        }

        var schemas = await listing.SchemasAsync(
            caller, command.HasDbSchemaFilterPattern ? command.DbSchemaFilterPattern : null, ct).ConfigureAwait(false);
        return new RecordBatch(
            FlightSqlServer.DbSchemaFlightSchema,
            [Strings(schemas.Select(_ => (string?)null)), Strings(schemas)],
            schemas.Count);
    }

    private async Task<RecordBatch?> TablesBatchAsync(Caller caller, CommandGetTables command, CancellationToken ct)
    {
        if (command.HasCatalog && command.Catalog.Length > 0)
        {
            return null;
        }

        if (command.TableTypes.Count > 0 && !command.TableTypes.Any(t => string.Equals(t, "TABLE", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var tables = await listing.TablesAsync(
            caller,
            command.HasDbSchemaFilterPattern ? command.DbSchemaFilterPattern : null,
            command.HasTableNameFilterPattern ? command.TableNameFilterPattern : null,
            ct).ConfigureAwait(false);
        List<IArrowArray> columns =
        [
            Strings(tables.Select(_ => (string?)null)),
            Strings(tables.Select(t => t.Schema)),
            Strings(tables.Select(t => t.Table)),
            Strings(tables.Select(_ => "TABLE")),
        ];
        if (command.IncludeSchema)
        {
            var schemas = new BinaryArray.Builder();
            foreach (var table in tables)
            {
                schemas.Append(ArrowSerializationHelpers.SerializeSchema(
                    Wire.SchemaOf(table.Columns, caller.Native, table.Schema, table.Table)).AsSpan());
            }

            columns.Add(schemas.Build());
        }

        return new RecordBatch(FlightSqlServer.GetTableSchema(command.IncludeSchema), columns, tables.Count);
    }

    private async Task<RecordBatch?> PrimaryKeysBatchAsync(Caller caller, CommandGetPrimaryKeys command, CancellationToken ct)
    {
        if (command.HasCatalog && command.Catalog.Length > 0)
        {
            return null;
        }

        var tables = await listing.TablesAsync(
            caller,
            command.HasDbSchema ? SqlPattern.Exact(command.DbSchema) : null,
            SqlPattern.Exact(command.Table),
            ct).ConfigureAwait(false);
        var rows = tables
            .SelectMany(t => t.PrimaryKey.Select((column, i) => (Table: t, Column: column, Sequence: i + 1)))
            .ToList();
        var sequence = new Int32Array.Builder();
        foreach (var row in rows)
        {
            sequence.Append(row.Sequence);
        }

        return new RecordBatch(
            FlightSqlServer.PrimaryKeysSchema,
            [
                Strings(rows.Select(_ => (string?)null)),
                Strings(rows.Select(r => r.Table.Schema)),
                Strings(rows.Select(r => r.Table.Table)),
                Strings(rows.Select(r => r.Column)),
                sequence.Build(),
                Strings(rows.Select(r => $"{r.Table.Table}_unique_key_1")),
            ],
            rows.Count);
    }

    private static StringArray Strings(IEnumerable<string?> values)
    {
        var builder = new StringArray.Builder();
        foreach (var value in values)
        {
            if (value is null)
            {
                builder.AppendNull();
            }
            else
            {
                builder.Append(value);
            }
        }

        return builder.Build();
    }

    private string ServerVersion()
    {
        using var connection = state.DataSource.CreateConnection();
        return connection.ServerVersion;
    }

    private IReadOnlyList<string> Keywords() => _keywords ??= LoadKeywords();

    private IReadOnlyList<string>? _keywords;

    private List<string> LoadKeywords()
    {
        using var connection = state.DataSource.OpenConnection();
        using var table = connection.GetSchema(System.Data.Common.DbMetaDataCollectionNames.ReservedWords);
        return [.. table.Rows.Cast<DataRow>().Select(r => (string)r[0])];
    }

    // ------------------------------------------------------------------ commands

    private static IMessage CommandOf(FlightDescriptor descriptor)
    {
        if (descriptor.Type != FlightDescriptorType.Command)
        {
            throw Errors.Refuse(StatusCode.InvalidArgument, "This server takes Flight SQL commands, and the descriptor names a path.");
        }

        return CommandOf(descriptor.Command.ToByteArray());
    }

    private static IMessage CommandOf(byte[] packed)
    {
        Any any;
        try
        {
            any = Any.Parser.ParseFrom(packed);
        }
        catch (InvalidProtocolBufferException)
        {
            throw Errors.Refuse(StatusCode.InvalidArgument, "The command is not a Flight SQL command.");
        }

        var command =
            Unpack<CommandStatementQuery>(any)
            ?? Unpack<CommandPreparedStatementQuery>(any)
            ?? Unpack<CommandGetCatalogs>(any)
            ?? Unpack<CommandGetDbSchemas>(any)
            ?? Unpack<CommandGetTables>(any)
            ?? Unpack<CommandGetTableTypes>(any)
            ?? Unpack<CommandGetSqlInfo>(any)
            ?? Unpack<CommandGetPrimaryKeys>(any)
            ?? Unpack<CommandGetImportedKeys>(any)
            ?? Unpack<CommandGetExportedKeys>(any)
            ?? Unpack<CommandGetCrossReference>(any)
            ?? Unpack<CommandGetXdbcTypeInfo>(any)
            ?? Unpack<CommandStatementUpdate>(any)
            ?? Unpack<CommandPreparedStatementUpdate>(any)
            ?? Unpack<CommandStatementIngest>(any)
            ?? Unpack<CommandStatementSubstraitPlan>(any);
        if (command is null)
        {
            throw Errors.Refuse(StatusCode.InvalidArgument, $"{any.TypeUrl} is not a Flight SQL command this server knows.");
        }

        return command is CommandStatementUpdate or CommandPreparedStatementUpdate or CommandStatementIngest or CommandStatementSubstraitPlan
            ? throw Refused(command)
            : command;
    }

    private static IMessage? Unpack<T>(Any any)
        where T : class, IMessage, new() =>
        any.TryUnpack<T>(out var message) ? message : null;

    /// <summary>The commands ChalkQL has nothing to run for, refused by name.</summary>
    private static RpcException Refused(IMessage command) => command switch
    {
        CommandStatementUpdate or CommandPreparedStatementUpdate => Errors.Refuse(
            StatusCode.Unimplemented,
            $"ChalkQL has no statements that change data, so {command.Descriptor.Name} has nothing to run. Change data through its source."),
        CommandStatementIngest => Errors.Refuse(
            StatusCode.Unimplemented,
            "ChalkQL has no statements that change data, so a bulk ingest has nowhere to write. Load data through its source."),
        CommandStatementSubstraitPlan => NoSubstrait(command.Descriptor.Name),
        _ => Errors.Refuse(StatusCode.InvalidArgument, $"{command.Descriptor.Name} is not a command this call takes."),
    };

    private static void NoTransaction(bool named)
    {
        if (named)
        {
            throw NoTransactions("A statement in a transaction");
        }
    }

    private static RpcException NoTransactions(string what) =>
        Errors.Refuse(
            StatusCode.Unimplemented,
            $"{what} is not supported: ChalkQL has no transactions. Each statement reads the tables as they stand when it starts.");

    private static RpcException NoSubstrait(string what) =>
        Errors.Refuse(StatusCode.Unimplemented, $"{what} is not supported: ChalkQL plans SQL text, not Substrait plans.");

    // ------------------------------------------------------------------ failures

    private async Task Guarded(ServerCallContext context, Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            throw Errors.ToRpc(failure, context, state.Clock, state.Log);
        }
    }

    private async Task<T> Guarded<T>(ServerCallContext context, Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            throw Errors.ToRpc(failure, context, state.Clock, state.Log);
        }
    }
}
