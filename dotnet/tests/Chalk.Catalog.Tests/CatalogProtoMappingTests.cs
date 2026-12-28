using Chalk.Ir;
using Google.Protobuf;

namespace Chalk.Catalog.Tests;

public sealed class CatalogProtoMappingTests
{
    /// <summary>
    /// The name a source knows a table by reaches the planner one part each, and a table that goes by its own
    /// name adds nothing to the catalog (F273). A table that moved to another schema is another table to a
    /// refresh.
    /// </summary>
    [Fact]
    public void A_remote_name_is_carried_in_its_parts()
    {
        static CatalogContext Of(string? remoteName) => new()
        {
            ContextId = "demo",
            Epoch = 1,
            Schemas =
            [
                new SchemaDescriptor
                {
                    SourceId = "crm",
                    Name = "crm",
                    Kind = SourceKind.Remote,
                    Tables =
                    [
                        new TableDescriptor
                        {
                            Name = "sold",
                            RemoteName = remoteName,
                            RowCount = -1,
                            Columns = [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }],
                        },
                    ],
                },
            ],
        };

        var sent = Of("sales.deals").ToProto();
        Assert.Equal(["sales", "deals"], sent.Schemas[0].Tables[0].RemoteName);
        Assert.Equal("sales.deals", CatalogProtoMapping.FromProto(sent).Schemas[0].Tables[0].RemoteName);

        var plain = Of(null).ToProto();
        Assert.Empty(plain.Schemas[0].Tables[0].RemoteName);
        Assert.Null(CatalogProtoMapping.FromProto(plain).Schemas[0].Tables[0].RemoteName);

        Assert.True(CatalogChange.Between(Of("sales.deals"), Of("risk.deals")).Structural);
    }

    /// <summary>
    /// A native query's text reaches the planner as written, and another text is another table to a refresh:
    /// a plan made over the old one would send it. One that can't be sent as a table is refused.
    /// </summary>
    [Fact]
    public void A_native_query_is_carried_as_written()
    {
        static CatalogContext Of(string text, string? remoteName = null, SourceKind kind = SourceKind.Remote, Chalk.Entitlements.TableEntitlementDescriptor? onOther = null, bool isPublic = false) => new()
        {
            ContextId = "demo",
            Epoch = 1,
            Schemas =
            [
                new SchemaDescriptor
                {
                    SourceId = "crm",
                    Name = "crm",
                    Kind = kind,
                    Dialect = "ansi",
                    Tables =
                    [
                        new TableDescriptor
                        {
                            Name = "latest",
                            NativeQuery = new NativeQueryDescriptor { Text = [text] },
                            RemoteName = remoteName,
                            IsPublic = isPublic,
                            RowCount = -1,
                            Columns = [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }],
                        },
                        new TableDescriptor
                        {
                            Name = "trades",
                            Entitlement = onOther,
                            RowCount = -1,
                            Columns = [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }],
                        },
                    ],
                },
            ],
        };

        const string Text = "SELECT id -- isn't it?\nFROM trades";
        var sent = Of(Text).ToProto();
        Assert.Equal(Text, Assert.Single(sent.Schemas[0].Tables[0].NativeQuery.Text));
        Assert.Equal(Text, Assert.Single(CatalogProtoMapping.FromProto(sent).Schemas[0].Tables[0].NativeQuery!.Text));
        Assert.Null(CatalogProtoMapping.FromProto(sent).Schemas[0].Tables[1].NativeQuery);
        CatalogValidator.Validate(Of(Text));

        Assert.True(CatalogChange.Between(Of(Text), Of(Text + " t")).Structural);
        Assert.False(CatalogChange.Between(Of(Text), Of(Text)).Structural);

        foreach (var (wrong, because) in ((CatalogContext, string)[])
            [
                (Of(Text, remoteName: "sales.latest"), "no name at its source"),
                (Of(Text, kind: SourceKind.Local), "not one SQL is sent to"),
                (Of("  "), "is empty"),
                (Of("SELECT '\u0001' AS id"), "control character"),
                (Of("SELECT id FROM trades WHERE id = ?"), "read as a parameter"),
            ])
        {
            var refused = Assert.Throws<CatalogValidationException>(() => CatalogValidator.Validate(wrong));
            Assert.Equal(ChalkErrorCodes.InvalidNativeQuery, refused.Code);
            Assert.Contains(because, refused.Message, StringComparison.Ordinal);
        }

        var policy = new Chalk.Entitlements.TableEntitlementDescriptor { RowPredicate = "id > 1" };
        Assert.Equal(
            ChalkErrorCodes.MissingEntitlement,
            Assert.Throws<CatalogValidationException>(void () => CatalogValidator.Validate(Of(Text, onOther: policy))).Code);
        CatalogValidator.Validate(Of(Text, onOther: policy, isPublic: true));
    }

    /// <summary>
    /// The values a native query's text takes are carried by kind, name and type, a parameter by its place
    /// among those a call passes; and each way they can disagree with the text or the source is refused.
    /// </summary>
    [Fact]
    public void The_values_a_native_query_takes_are_carried_and_checked()
    {
        static NativeQueryValueDescriptor Value(NativeQueryValueKind kind, string name, ChalkType? type = null) =>
            new() { Kind = kind, Name = name, Type = type ?? ChalkType.String(nullable: true) };

        static ParameterDescriptor Passed(string name, bool optional = false) =>
            new() { Name = name, Type = ChalkType.String(nullable: true), Optional = optional };

        var takes = new SourceCapabilities { SupportsParameters = true };
        CatalogContext Of(NativeQueryDescriptor query, bool takesParameters = true, string? function = null) => new()
        {
            ContextId = "demo",
            Epoch = 1,
            Schemas =
            [
                new SchemaDescriptor
                {
                    SourceId = "crm",
                    Name = "crm",
                    Kind = SourceKind.Remote,
                    Dialect = "ansi",
                    Capabilities = takesParameters ? takes : new SourceCapabilities(),
                    Functions = function is null
                        ? []
                        :
                        [
                            new FunctionDescriptor
                            {
                                Name = function, Kind = FunctionKind.Scalar, ReturnType = ChalkType.Int32(),
                                Body = new ClientFunctionBody(),
                            },
                        ],
                    Tables =
                    [
                        new TableDescriptor
                        {
                            Name = "latest", NativeQuery = query, RowCount = -1,
                            Columns = [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }],
                        },
                    ],
                },
            ],
        };

        static NativeQueryDescriptor Query(int pieces, NativeQueryValueDescriptor[] values, params ParameterDescriptor[] parameters) =>
            new() { Text = [.. Enumerable.Repeat("SELECT 1", pieces)], Values = values, Parameters = parameters };

        var query = Query(
            5,
            [
                Value(NativeQueryValueKind.Parameter, "until"), Value(NativeQueryValueKind.Context, "region", ChalkType.Int64(nullable: true)),
                Value(NativeQueryValueKind.ContextList, "desks"), Value(NativeQueryValueKind.Parameter, "since"),
            ],
            Passed("since"),
            Passed("until"));
        CatalogValidator.Validate(Of(query));
        var sent = Of(query).ToProto();
        Assert.Equal([1u, 0u], sent.Schemas[0].Tables[0].NativeQuery.Values
            .Where(v => v.KindCase == Chalk.Ir.NativeQueryValue.KindOneofCase.Parameter).Select(v => v.Parameter));
        var read = CatalogProtoMapping.FromProto(sent).Schemas[0].Tables[0].NativeQuery!;
        Assert.Equal(query.Values.Select(v => (v.Kind, v.Name, v.Type)), read.Values.Select(v => (v.Kind, v.Name, v.Type)));
        Assert.Equal(["since", "until"], read.Parameters.Select(v => v.Name));
        Assert.False(CatalogChange.Between(Of(query), Of(read)).Structural);
        Assert.True(CatalogChange.Between(
            Of(query),
            Of(new NativeQueryDescriptor { Text = query.Text, Values = [.. query.Values.Reverse()], Parameters = query.Parameters })).Structural);

        var day = Value(NativeQueryValueKind.Parameter, "day");
        foreach (var (wrong, because) in ((CatalogContext, string)[])
            [
                (Of(Query(1, [day], Passed("day"))), "in 1 pieces for 1 values"),
                (Of(Query(2, [day], Passed("day")), takesParameters: false), "SupportsParameters"),
                (Of(Query(2, [day])), "'day', which is not one of its parameters"),
                (Of(Query(2, [day], Passed("day"), Passed("Day"))), "two parameters called 'Day'"),
                (Of(Query(2, [day], Passed("day"), Passed("other"))), "doesn't use its parameter 'other'"),
                (Of(Query(2, [day], Passed("day", optional: true))), "is optional"),
                (Of(Query(2, [Value(NativeQueryValueKind.Context, " ")])), "a value with no name"),
                (Of(Query(2, [Value(NativeQueryValueKind.Context, "k", ChalkType.List(ChalkType.Int32()))])), "each value is a single one"),
                (Of(Query(2, [day], Passed("day")), function: "Latest"), "has a function of its name"),
            ])
        {
            var refused = Assert.Throws<CatalogValidationException>(() => CatalogValidator.Validate(wrong));
            Assert.Equal(ChalkErrorCodes.InvalidNativeQuery, refused.Code);
            Assert.Contains(because, refused.Message, StringComparison.Ordinal);
        }

        // Which rows a call has depends on its arguments, so no key can point at them. The caller's own
        // values are the same for a whole statement, so a key may point at a query that takes only those.
        CatalogContext Referring(NativeQueryDescriptor parent)
        {
            var schema = Of(parent).Schemas[0];
            var child = new TableDescriptor
            {
                Name = "child", RowCount = -1, Columns = schema.Tables[0].Columns,
                ForeignKeys = [new ForeignKeyDescriptor { Columns = [0], ParentTable = "latest", ParentColumns = [0] }],
            };
            return new CatalogContext
            {
                ContextId = "demo", Epoch = 1,
                Schemas =
                [
                    new SchemaDescriptor
                    {
                        SourceId = "crm", Name = "crm", Kind = SourceKind.Remote, Dialect = "ansi",
                        Capabilities = takes, Tables = [.. schema.Tables, child],
                    },
                ],
            };
        }

        CatalogValidator.Validate(Referring(Query(2, [Value(NativeQueryValueKind.Context, "region")])));
        var key = Assert.Throws<CatalogValidationException>(() => CatalogValidator.Validate(Referring(query)));
        Assert.Equal(ChalkErrorCodes.InvalidForeignKey, key.Code);
        Assert.Contains("depends on the call", key.Message, StringComparison.Ordinal);
    }

    private static CatalogContext Sample() => new()
    {
        ContextId = "demo",
        Epoch = 7,
        Schemas =
        [
            new SchemaDescriptor
            {
                SourceId = "mem",
                Name = "main",
                Kind = SourceKind.Local,
                Tables =
                [
                    new TableDescriptor
                    {
                        Name = "bars",
                        RowCount = 100_800,
                        Columns =
                        [
                            new ColumnDescriptor { Name = "symbol", Type = ChalkType.String() },
                            new ColumnDescriptor { Name = "ts", Type = ChalkType.Timestamp(9) },
                            new ColumnDescriptor { Name = "vwap", Type = ChalkType.Decimal(28, 10, nullable: true) },
                        ],
                        UniqueKeys = [new UniqueKeyDescriptor { Columns = [1, 0] }],
                        Collations =
                        [
                            new CollationDescriptor
                            {
                                Keys =
                                [
                                    new KeyOrder(1, SortDirection.AscNullsLast),
                                    new KeyOrder(0, SortDirection.DescNullsFirst),
                                ],
                            },
                        ],
                        Indexes =
                        [
                            new IndexDescriptor
                            {
                                Name = "ix_symbol_ts",
                                Kind = IndexKind.Ordered,
                                Columns = [0, 1],
                                Unique = true,
                            },

                            // D257: the clustered kind and the covering set, both additive.
                            new IndexDescriptor
                            {
                                Name = "cx_symbol_ts",
                                Kind = IndexKind.Clustered,
                                Columns = [0, 1],
                                Unique = true,
                                Covering = [0, 1, 2],
                                // D393: searched from a whole key, so sent lexicographic ranges.
                                LexicographicRanges = true,
                            },
                        ],
                    },
                ],
            },
            new SchemaDescriptor
            {
                SourceId = "sql",
                Name = "warehouse",
                Kind = SourceKind.Remote,
                Dialect = "postgresql",
                Capabilities = new SourceCapabilities
                {
                    PushablePredicates = [PredicateShape.Eq, PredicateShape.Range],
                    PushableAggregates = [AggregateFunctionId.Sum, AggregateFunctionId.Count],
                    SupportsProject = true,
                    SupportsLimit = true,
                    MaxPushdownRows = 1_000_000,
                    UnsupportedFunctions = [FunctionId.FloorTemporal],
                },
                Tables =
                [
                    new TableDescriptor
                    {
                        Name = "dim",
                        RowCount = -1,
                        Columns = [new ColumnDescriptor { Name = "id", Type = ChalkType.Int64() }],
                    },
                ],
            },
        ],
    };

    [Fact]
    public void A_catalog_round_trips_through_the_wire_format()
    {
        var original = Sample();

        var message = original.ToProto();
        var reparsed = Ir.CatalogContext.Parser.ParseFrom(message.ToByteArray());
        var back = CatalogProtoMapping.FromProto(reparsed);

        Assert.Equal(original.ContextId, back.ContextId);
        Assert.Equal(original.Epoch, back.Epoch);
        Assert.Equal(message, back.ToProto());
    }

    [Fact]
    public void The_proto_carries_statistics_the_planner_needs()
    {
        var message = Sample().ToProto();
        var bars = message.Schemas[0].Tables[0];

        Assert.Equal(100_800, bars.RowCount);
        Assert.Equal([1u, 0u], bars.UniqueKeys[0].Columns);
        Assert.Equal(SortDirection.AscNullsLast, bars.Collations[0].Keys[0].Direction);
        Assert.Equal(SortDirection.DescNullsFirst, bars.Collations[0].Keys[1].Direction);
        Assert.Equal(28u, bars.Columns[2].Type.Precision);
        Assert.Equal(10u, bars.Columns[2].Type.Scale);
        Assert.True(bars.Columns[2].Type.Nullable);
    }

    /// <summary>D393: the capability travels both ways, and an index that says nothing reads as false.</summary>
    [Fact]
    public void Lexicographic_ranges_travel_on_the_wire()
    {
        var message = Sample().ToProto();
        var bars = message.Schemas[0].Tables[0];

        Assert.False(bars.Indexes[0].LexicographicRanges);
        Assert.True(bars.Indexes[1].LexicographicRanges);

        var back = CatalogProtoMapping.FromProto(
            Ir.CatalogContext.Parser.ParseFrom(message.ToByteArray()));

        Assert.False(back.Schemas[0].Tables[0].Indexes[0].LexicographicRanges);
        Assert.True(back.Schemas[0].Tables[0].Indexes[1].LexicographicRanges);
    }

    /// <summary>D257: the kind and the covering ordinals travel, and the ordered index carries none.</summary>
    [Fact]
    public void The_clustered_kind_and_its_covering_set_travel_on_the_wire()
    {
        var message = Sample().ToProto();
        var bars = message.Schemas[0].Tables[0];

        Assert.Equal(IndexKind.Ordered, bars.Indexes[0].Kind);
        Assert.Empty(bars.Indexes[0].Covering);
        Assert.Equal(IndexKind.Clustered, bars.Indexes[1].Kind);
        Assert.Equal([0, 1, 2], bars.Indexes[1].Covering);

        var back = CatalogProtoMapping.FromProto(
            Ir.CatalogContext.Parser.ParseFrom(message.ToByteArray()));
        var index = back.Schemas[0].Tables[0].Indexes[1];

        Assert.Equal(IndexKind.Clustered, index.Kind);
        Assert.Equal([0, 1, 2], index.Covering);
        Assert.True(index.Covers([2, 0]));
        Assert.False(back.Schemas[0].Tables[0].Indexes[0].Covering.Count > 0);
    }

    [Fact]
    public void A_local_schema_sends_an_empty_dialect_and_reads_back_as_null()
    {
        var message = Sample().ToProto();

        Assert.Equal(string.Empty, message.Schemas[0].Dialect);
        Assert.Null(CatalogProtoMapping.FromProto(message).Schemas[0].Dialect);
        Assert.Equal("postgresql", CatalogProtoMapping.FromProto(message).Schemas[1].Dialect);
    }

    [Fact]
    public void Capabilities_survive_the_round_trip()
    {
        var back = CatalogProtoMapping.FromProto(Sample().ToProto()).Schemas[1].Capabilities;

        Assert.Equal([PredicateShape.Eq, PredicateShape.Range], back.PushablePredicates);
        Assert.True(back.SupportsProject);
        Assert.False(back.SupportsSort);
        Assert.Equal(1_000_000, back.MaxPushdownRows);
        Assert.Equal([FunctionId.FloorTemporal], back.UnsupportedFunctions);
    }

    [Fact]
    public void The_default_capabilities_push_nothing()
    {
        var none = SourceCapabilities.None;

        Assert.Empty(none.PushablePredicates);
        Assert.Empty(none.PushableAggregates);
        Assert.False(none.SupportsProject || none.SupportsSort || none.SupportsLimit
            || none.SupportsInnerJoin || none.SupportsOuterJoin);
        Assert.Equal(0, none.MaxPushdownRows);

        // D273 is the exception to "everything not declared is not pushed", and it is not an
        // exception to it in practice: a conditional needs a projection or a predicate to live in,
        // and this descriptor declares neither, so nothing is pushed here either.
        Assert.True(none.SupportsCase);
    }

    /// <summary>
    /// D273: the conditional carries explicit presence on the wire and <b>absent means true</b>, so
    /// a catalog recorded before the field existed — which is every one of them — reads as a source
    /// that takes a <c>CASE</c>. That is the owner's decision of 2026-09-17 and the reason the field
    /// is spelled <c>optional</c> rather than as a plain proto3 bool, whose default would have been
    /// the opposite answer.
    /// </summary>
    [Fact]
    public void A_capability_message_that_says_nothing_about_a_conditional_reads_as_true()
    {
        // A catalog as an older client would have written it: the field is cleared, so the bytes
        // carry nothing for it at all.
        var message = Catalog(new SourceCapabilities
        {
            QueryLanguage = QueryLanguage.Sql,
            SupportsProject = true,
            SupportsCase = false,
        }).ToProto();
        message.Schemas[0].Capabilities.ClearSupportsCase();
        Assert.False(message.Schemas[0].Capabilities.HasSupportsCase);

        var read = CatalogProtoMapping.FromProto(
            Ir.CatalogContext.Parser.ParseFrom(message.ToByteArray()));

        Assert.True(read.Schemas[0].Capabilities.SupportsCase);
    }

    /// <summary>And a source that cannot take one says so, which survives the round trip.</summary>
    [Fact]
    public void A_source_that_cannot_take_a_conditional_says_so_on_the_wire()
    {
        var descriptor = new SourceCapabilities
        {
            QueryLanguage = QueryLanguage.Sql,
            SupportsProject = true,
            SupportsCase = false,
        };

        var message = Catalog(descriptor).ToProto().Schemas[0].Capabilities;
        Assert.True(message.HasSupportsCase);
        Assert.False(message.SupportsCase);

        var back = CatalogProtoMapping.FromProto(
            Ir.CatalogContext.Parser.ParseFrom(Catalog(descriptor).ToProto().ToByteArray()));
        Assert.False(back.Schemas[0].Capabilities.SupportsCase);
    }

    /// <summary>One remote schema carrying exactly the capabilities under test.</summary>
    private static CatalogContext Catalog(SourceCapabilities capabilities) => new()
    {
        ContextId = "demo",
        Epoch = 1,
        Schemas =
        [
            new SchemaDescriptor
            {
                SourceId = "crm",
                Name = "public",
                Kind = SourceKind.Remote,
                Dialect = "sqlite",
                Capabilities = capabilities,
                DialectProfile = DialectProfiles.Sqlite,
                Tables =
                [
                    new TableDescriptor
                    {
                        Name = "people",
                        RowCount = 10,
                        Columns = [new ColumnDescriptor { Name = "name", Type = ChalkType.String() }],
                    },
                ],
            },
        ],
    };

    /// <summary>D315: the LIKE flag travels to the planner and back, which is what its pushdown gate reads.</summary>
    [Fact]
    public void The_like_flag_round_trips_through_the_profile()
    {
        var catalog = Catalog(new SourceCapabilities { QueryLanguage = QueryLanguage.Sql });
        var postgres = new CatalogContext
        {
            ContextId = catalog.ContextId,
            Epoch = catalog.Epoch,
            Schemas =
            [
                new SchemaDescriptor
                {
                    SourceId = "crm",
                    Name = "public",
                    Kind = SourceKind.Remote,
                    Dialect = "postgresql",
                    Capabilities = catalog.Schemas[0].Capabilities,
                    DialectProfile = DialectProfiles.PostgreSql,
                    Tables = catalog.Schemas[0].Tables,
                },
            ],
        };

        var message = postgres.ToProto();
        Assert.True(message.Schemas[0].DialectProfile.LikeMatchesCodePoints);
        Assert.True(CatalogProtoMapping.FromProto(message).Schemas[0].DialectProfile!.LikeMatchesCodePoints);
        Assert.False(catalog.ToProto().Schemas[0].DialectProfile.LikeMatchesCodePoints);
    }

    [Fact]
    public void Chalk_type_round_trips_through_its_proto()
    {
        foreach (var type in new[]
                 {
                     ChalkType.Bool(), ChalkType.Int64(nullable: true), ChalkType.Decimal(38, 0),
                     ChalkType.Timestamp(3), ChalkType.TimestampTz(6, nullable: true), ChalkType.Uuid(),
                 })
        {
            Assert.Equal(type, ChalkType.FromProto(type.ToProto()));
        }
    }

    [Fact]
    public void Chalk_type_prints_like_the_ir_printer()
    {
        Assert.Equal("DECIMAL(28,10)?", ChalkType.Decimal(28, 10, nullable: true).ToString());
        Assert.Equal("TIMESTAMP(9)", ChalkType.Timestamp(9).ToString());
        Assert.Equal("I64", ChalkType.Int64().ToString());
    }
}
