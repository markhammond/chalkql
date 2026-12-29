namespace Chalk.Tds;

/// <summary>
/// The tables of SQL Server's <c>sys</c> schema this server has. A table is here when ChalkQL knows its rows and may tell
/// the caller of them, or when it has none: it has no triggers, sequences or files. Any other is refused by its name.
/// </summary>
/// <remarks>
/// Each has the columns SQL Server 2022 documents, in its order. A column is given a value only where ChalkQL has one: the
/// rest are NULL, the dates among them. That a policy masks a column is not told, and <c>is_masked</c> is NULL too.
/// </remarks>
internal static class SystemTables
{
    /// <summary>What <c>objects</c> has, which the tables of one kind of object have too.</summary>
    private const string ObjectFlags = "is_published bit, is_schema_published bit";

    private const string Dates = "create_date datetime, modify_date datetime";

    private const string ObjectColumns =
        "name sysname, object_id int, principal_id int, schema_id int, parent_object_id int, type char(2), type_desc nvarchar(60), "
        + Dates + ", is_ms_shipped bit, " + ObjectFlags;

    private const string ColumnColumns =
        "object_id int, name sysname, column_id int, system_type_id tinyint, user_type_id int, max_length smallint, precision tinyint, "
        + "scale tinyint, collation_name sysname, is_nullable bit, is_ansi_padded bit, is_rowguidcol bit, is_identity bit, is_computed bit, "
        + "is_filestream bit, is_replicated bit, is_non_sql_subscribed bit, is_merge_published bit, is_dts_replicated bit, is_xml_document bit, "
        + "xml_collection_id int, default_object_id int, rule_object_id int, is_sparse bit, is_column_set bit, generated_always_type tinyint, "
        + "generated_always_type_desc nvarchar(60)";

    private const string MoreColumnColumns =
        ", encryption_type int, encryption_type_desc nvarchar(64), encryption_algorithm_name sysname, column_encryption_key_id int, "
        + "column_encryption_key_database_name sysname, is_hidden bit, is_masked bit, graph_type int, graph_type_desc nvarchar(60), "
        + "is_data_deletion_filter_column bit, ledger_view_column_type int, ledger_view_column_type_desc nvarchar(60), is_dropped_ledger_column bit";

    private const string ParameterColumns =
        "object_id int, name sysname, parameter_id int, system_type_id tinyint, user_type_id int, max_length smallint, precision tinyint, "
        + "scale tinyint, is_output bit, is_cursor_ref bit, has_default_value bit, is_xml_document bit, default_value sql_variant, "
        + "xml_collection_id int, is_readonly bit, is_nullable bit, encryption_type int, encryption_type_desc nvarchar(64), "
        + "encryption_algorithm_name sysname, column_encryption_key_id int, column_encryption_key_database_name sysname";

    private const string TypeColumns =
        "name sysname, system_type_id tinyint, user_type_id int, schema_id int, principal_id int, max_length smallint, precision tinyint, "
        + "scale tinyint, collation_name sysname, is_nullable bit, is_user_defined bit, is_assembly_type bit, default_object_id int, "
        + "rule_object_id int, is_table_type bit";

    private const string IndexColumns =
        "object_id int, name sysname, index_id int, type tinyint, type_desc nvarchar(60), is_unique bit, data_space_id int, ignore_dup_key bit, "
        + "is_primary_key bit, is_unique_constraint bit, fill_factor tinyint, is_padded bit, is_disabled bit, is_hypothetical bit, "
        + "allow_row_locks bit, allow_page_locks bit, has_filter bit, filter_definition nvarchar(max)";

    private const string ModuleColumns =
        "object_id int, definition nvarchar(max), uses_ansi_nulls bit, uses_quoted_identifier bit, is_schema_bound bit, "
        + "uses_database_collation bit, is_recompiled bit, null_on_null_input bit, execute_as_principal_id int, uses_native_compilation bit";

    private const string EventColumns =
        "object_id int, type int, type_desc nvarchar(60), is_trigger_event bit";

    private const string EventGroupColumns = ", event_group_type int, event_group_type_desc nvarchar(60)";

    private const string DataSpaceColumns = "name sysname, data_space_id int, type char(2), type_desc nvarchar(60), is_default bit, is_system bit";

    private const string FileColumns =
        "file_id int, file_guid uniqueidentifier, type tinyint, type_desc nvarchar(60), data_space_id int, name sysname, physical_name nvarchar(260), "
        + "state tinyint, state_desc nvarchar(60), size int, max_size int, growth int, is_media_read_only bit, is_read_only bit, is_sparse bit, "
        + "is_percent_growth bit, is_name_reserved bit, is_persistent_log_buffer bit, create_lsn numeric(25,0), drop_lsn numeric(25,0), "
        + "read_only_lsn numeric(25,0), read_write_lsn numeric(25,0), differential_base_lsn numeric(25,0), differential_base_guid uniqueidentifier, "
        + "differential_base_time datetime, redo_start_lsn numeric(25,0), redo_start_fork_guid uniqueidentifier, redo_target_lsn numeric(25,0), "
        + "redo_target_fork_guid uniqueidentifier, backup_lsn numeric(25,0)";

    /// <summary>Every table, by name.</summary>
    public static IReadOnlyList<SystemTable> All { get; } = [.. Made().OrderBy(t => t.Name, StringComparer.Ordinal)];

    private static readonly Dictionary<string, SystemTable> ByName = All.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The tables themselves, as <c>all_objects</c> and <c>system_views</c> list them. SQL Server's are views, and it ships them.</summary>
    public static IReadOnlyList<SystemObject> Objects { get; } =
    [
        .. All.Select(t => new SystemObject(t.Name, t.Id, SystemRows.Sys, 0, SystemRows.View, "VIEW", Shipped: true) { Columns = t.Columns.Count }),
    ];

    /// <summary>The tables' own columns, as <c>all_columns</c> and <c>system_columns</c> list them.</summary>
    public static IReadOnlyList<SystemTableColumn> Columns { get; } =
    [
        .. All.Zip(Objects).SelectMany(t => t.First.Columns.Select((c, i) => new SystemTableColumn(t.Second, i + 1, c.Name, c.Type, c.Nullable, Description: null))),
    ];

    /// <summary>The table of this name, in any case; null when it is not one this server has.</summary>
    public static SystemTable? Named(string name) => ByName.GetValueOrDefault(name);

    private static IEnumerable<SystemTable> Made()
    {
        var id = -100;

        // What the host's catalog holds.
        yield return Table<SystemSchema>("schemas", c => c.Rows.Schemas, c => c
            .Of("name sysname", s => s.Name)
            .Of("schema_id int", s => s.Id)
            .Null("principal_id int"));
        yield return Table<SystemObject>("objects", c => c.Rows.Objects, c => c.And(ObjectsOf<SystemObject>(o => o)));
        yield return Table<SystemObject>("all_objects", c => c.Rows.Objects.Concat(Objects), c => c.And(ObjectsOf<SystemObject>(o => o)));
        yield return Table<SystemObject>("system_objects", _ => Objects, c => c.And(ObjectsOf<SystemObject>(o => o)));
        yield return Table<SystemObject>("tables", c => c.Rows.Objects.Where(o => o.Type == SystemRows.UserTable), c => c
            .And(ObjectsOf<SystemObject>(o => o))
            .Always("lob_data_space_id int", 0)
            .Null("filestream_data_space_id int")
            .Of("max_column_id_used int", o => o.Columns)
            .Always("lock_on_bulk_load bit", false)
            .Always("uses_ansi_nulls bit", true)
            .Always("is_replicated bit, has_replication_filter bit, is_merge_published bit, is_sync_tran_subscribed bit, has_unchecked_assembly_data bit", false)
            .Always("text_in_row_limit int", 0)
            .Always("large_value_types_out_of_row bit, is_tracked_by_cdc bit", false)
            .Null("lock_escalation tinyint, lock_escalation_desc nvarchar(60)")
            .Always("is_filetable bit, is_memory_optimized bit", false)
            .Null("durability tinyint, durability_desc nvarchar(60)")
            .Always("temporal_type tinyint", 0)
            .Always("temporal_type_desc nvarchar(60)", "NON_TEMPORAL_TABLE")
            .Null("history_table_id int")
            .Always("is_remote_data_archive_enabled bit, is_external bit", false)
            .Null("history_retention_period int, history_retention_period_unit int, history_retention_period_unit_desc nvarchar(10)")
            .Always("is_node bit, is_edge bit", false)
            .Null("data_retention_period int, data_retention_period_unit int, data_retention_period_unit_desc nvarchar(10)")
            .Always("ledger_type tinyint", 0)
            .Always("ledger_type_desc nvarchar(60)", "NON_LEDGER_TABLE")
            .Null("ledger_view_id int")
            .Always("is_dropped_ledger_table bit", false));
        yield return Table<SystemObject>("views", _ => [], c => c
            .And(Views)
            .Always("ledger_view_type tinyint", 0)
            .Always("ledger_view_type_desc nvarchar(60)", "NON_LEDGER_VIEW")
            .Always("is_dropped_ledger_view bit", false));
        yield return Table<SystemObject>("all_views", _ => Objects, Views);
        yield return Table<SystemObject>("system_views", _ => Objects, Views);
        yield return Table<SystemTableColumn>("columns", c => c.Rows.Columns, c => c.And(ColumnsOf).And(LedgerColumns));
        yield return Table<SystemTableColumn>("all_columns", c => c.Rows.Columns.Concat(Columns), c => c.And(ColumnsOf).And(LedgerColumnsOfAll));
        yield return Table<SystemTableColumn>("system_columns", _ => Columns, c => c.And(ColumnsOf).And(LedgerColumnsOfAll));
        yield return Table<SystemType>("types", _ => SystemType.All, c => c
            .Of("name sysname", t => t.Name)
            .Of("system_type_id tinyint", t => t.SystemId)
            .Of("user_type_id int", t => t.UserId)
            .Always("schema_id int", SystemRows.Sys.Id)
            .Null("principal_id int")
            .Of("max_length smallint", t => t.Length)
            .Of("precision tinyint", t => t.Precision)
            .Of("scale tinyint", t => t.Scale)
            .Null("collation_name sysname")
            .Of("is_nullable bit", t => t.Name != "sysname")
            .Always("is_user_defined bit, is_assembly_type bit", false)
            .Always("default_object_id int, rule_object_id int", 0)
            .Always("is_table_type bit", false));
        yield return Table<SystemIndex>("indexes", c => c.Rows.Indexes, c => c
            .Of("object_id int", i => i.Table.Id)
            .Of("name sysname?", i => i.Name)
            .Of("index_id int", i => i.Number)
            .Of("type tinyint", i => i.Type)
            .Of("type_desc nvarchar(60)", i => i.TypeName)
            .Of("is_unique bit", i => i.Unique)
            .Null("data_space_id int")
            .Always("ignore_dup_key bit", false)
            .Of("is_primary_key bit", i => i.IsPrimaryKey)
            .Of("is_unique_constraint bit", i => i.Key is not null && !i.IsPrimaryKey)
            .Always("fill_factor tinyint", 0)
            .Always("is_padded bit, is_disabled bit, is_hypothetical bit", false)
            .Null("allow_row_locks bit, allow_page_locks bit")
            .Always("has_filter bit", false)
            .Null("filter_definition nvarchar(max), compression_delay int, suppress_dup_key_messages bit")
            .Always("auto_created bit, optimize_for_sequential_key bit", false));
        yield return Table<SystemIndexColumn>("index_columns", c => c.Rows.Indexes.SelectMany(i => i.Columns), c => c
            .Of("object_id int", i => i.Index.TableId)
            .Of("index_id int", i => i.Index.Number)
            .Of("index_column_id int", i => i.Place)
            .Of("column_id int", i => i.Column)
            .Of("key_ordinal tinyint", i => i.Place)
            .Always("partition_ordinal tinyint", 0)
            .Of("is_descending_key bit", i => i.Descending)
            .Always("is_included_column bit", false));
        yield return Table<SystemIndex>("key_constraints", c => c.Rows.Indexes.Where(i => i.Key is not null), c => c
            .And(ObjectsOf<SystemIndex>(i => i.Key!))
            .Of("unique_index_id int", i => i.Number)
            .Always("is_system_named bit", true));
        yield return Table<SystemRelation>("foreign_keys", c => c.Rows.Relations, c => c
            .And(ObjectsOf<SystemRelation>(r => r.Object))
            .Of("referenced_object_id int", r => r.To.Id)
            .Of("key_index_id int?", r => r.KeyIndex)
            .Always("is_disabled bit, is_not_for_replication bit", false)
            .Null("is_not_trusted bit")
            .Always("delete_referential_action tinyint", 0)
            .Always("delete_referential_action_desc nvarchar(60)", "NO_ACTION")
            .Always("update_referential_action tinyint", 0)
            .Always("update_referential_action_desc nvarchar(60)", "NO_ACTION")
            .Of("is_system_named bit", r => r.NamedHere));
        yield return Table<SystemRelationColumn>("foreign_key_columns", c => c.Rows.Relations.SelectMany(r => r.Columns), c => c
            .Of("constraint_object_id int", r => r.RelationId)
            .Of("constraint_column_id int", r => r.Place)
            .Of("parent_object_id int", r => r.FromId)
            .Of("parent_column_id int", r => r.From)
            .Of("referenced_object_id int", r => r.ToId)
            .Of("referenced_column_id int", r => r.To));
        yield return Table<SystemTableColumn>("extended_properties", c => c.Rows.Columns.Where(d => d.Description is not null), c => c
            .Always("class tinyint", 1)
            .Always("class_desc nvarchar(60)", "OBJECT_OR_COLUMN")
            .Of("major_id int", d => d.Table.Id)
            .Of("minor_id int", d => d.Number)
            .Always("name sysname", Description)
            .Of("value sql_variant", d => d.Description));

        // How large it is: rows where the caller may know, and no pages, which ChalkQL does not have.
        yield return Table<SystemIndex>("partitions", c => c.Rows.Indexes, c => c
            .Of("partition_id bigint", i => i.PartitionId)
            .Of("object_id int", i => i.Table.Id)
            .Of("index_id int", i => i.Number)
            .Always("partition_number int", 1)
            .Of("hobt_id bigint", i => i.PartitionId)
            .Of("rows bigint?", i => i.Rows)
            .Always("filestream_filegroup_id smallint", 0)
            .Always("data_compression tinyint", 0)
            .Always("data_compression_desc nvarchar(60)", "NONE")
            .Always("xml_compression bit", false)
            .Always("xml_compression_desc varchar(3)", "OFF"));
        yield return Table<SystemIndex>("allocation_units", c => c.Rows.Indexes, c => c
            .Of("allocation_unit_id bigint", i => i.PartitionId)
            .Always("type tinyint", 1)
            .Always("type_desc nvarchar(60)", "IN_ROW_DATA")
            .Of("container_id bigint", i => i.PartitionId)
            .Null("data_space_id int")
            .Always("total_pages bigint, used_pages bigint, data_pages bigint", 0L));
        yield return Table<SystemIndex>("dm_db_partition_stats", c => c.Rows.Indexes, c => c
            .Of("partition_id bigint", i => i.PartitionId)
            .Of("object_id int", i => i.Table.Id)
            .Of("index_id int", i => i.Number)
            .Always("partition_number int", 1)
            .Always(
                "in_row_data_page_count bigint, in_row_used_page_count bigint, in_row_reserved_page_count bigint, lob_used_page_count bigint, "
                + "lob_reserved_page_count bigint, row_overflow_used_page_count bigint, row_overflow_reserved_page_count bigint, "
                + "used_page_count bigint, reserved_page_count bigint",
                0L)
            .Of("row_count bigint?", i => i.Rows));

        // Who asks, and the database they named: never another person or another database.
        yield return Table<SystemCaller>("databases", c => [c], c => c
            .Of("name sysname", d => d.Database)
            .Always("database_id int", SystemCaller.DatabaseId)
            .Null("source_database_id int, owner_sid varbinary(85), create_date datetime")
            .Of("compatibility_level tinyint", d => 10 * d.Options.ReportedVersion.Major)
            .Null("collation_name sysname")
            .Always("user_access tinyint", 0)
            .Always("user_access_desc nvarchar(60)", "MULTI_USER")
            .Always("is_read_only bit", true)
            .Always("is_auto_close_on bit, is_auto_shrink_on bit", false)
            .Always("state tinyint", 0)
            .Always("state_desc nvarchar(60)", "ONLINE")
            .Always("is_in_standby bit, is_cleanly_shutdown bit, is_supplemental_logging_enabled bit", false)
            .Null(
                "snapshot_isolation_state tinyint, snapshot_isolation_state_desc nvarchar(60), is_read_committed_snapshot_on bit, "
                + "recovery_model tinyint, recovery_model_desc nvarchar(60), page_verify_option tinyint, page_verify_option_desc nvarchar(60), "
                + "is_auto_create_stats_on bit, is_auto_create_stats_incremental_on bit, is_auto_update_stats_on bit, is_auto_update_stats_async_on bit, "
                + "is_ansi_null_default_on bit, is_ansi_nulls_on bit, is_ansi_padding_on bit, is_ansi_warnings_on bit, is_arithabort_on bit, "
                + "is_concat_null_yields_null_on bit, is_numeric_roundabort_on bit, is_quoted_identifier_on bit, is_recursive_triggers_on bit, "
                + "is_cursor_close_on_commit_on bit, is_local_cursor_default bit")
            .Always("is_fulltext_enabled bit, is_trustworthy_on bit, is_db_chaining_on bit", false)
            .Null("is_parameterization_forced bit, is_master_key_encrypted_by_server bit")
            .Always(
                "is_query_store_on bit, is_published bit, is_subscribed bit, is_merge_published bit, is_distributor bit, is_sync_with_backup bit", false)
            .Null("service_broker_guid uniqueidentifier")
            .Always("is_broker_enabled bit", false)
            .Null("log_reuse_wait tinyint, log_reuse_wait_desc nvarchar(60)")
            .Always("is_date_correlation_on bit, is_cdc_enabled bit", false)
            .Null("is_encrypted bit")
            .Always("is_honor_broker_priority_on bit", false)
            .Null(
                "replica_id uniqueidentifier, group_database_id uniqueidentifier, resource_pool_id int, default_language_lcid smallint, "
                + "default_language_name nvarchar(128), default_fulltext_language_lcid int, default_fulltext_language_name nvarchar(128), "
                + "is_nested_triggers_on bit, is_transform_noise_words_on bit, two_digit_year_cutoff smallint")
            .Always("containment tinyint", 0)
            .Always("containment_desc nvarchar(60)", "NONE")
            .Null("target_recovery_time_in_seconds int, delayed_durability int, delayed_durability_desc nvarchar(60)")
            .Always("is_memory_optimized_elevate_to_snapshot_on bit, is_remote_data_archive_enabled bit", false)
            .Null("is_mixed_page_allocation_on bit")
            .Always("is_temporal_history_retention_enabled bit", false)
            .Null("catalog_collation_type int, catalog_collation_type_desc nvarchar(60), physical_database_name nvarchar(128)")
            .Always(
                "is_accelerated_database_recovery_on bit, is_memory_optimized_enabled bit, is_ledger_on bit, is_change_feed_enabled bit", false));
        yield return Table<SystemCaller>("server_principals", c => [c], c => c
            .Of("name sysname", p => p.Login)
            .Null("principal_id int, sid varbinary(85)")
            .Of("type char(1)", PrincipalType)
            .Of("type_desc nvarchar(60)", p => p.Windows ? "WINDOWS_LOGIN" : "SQL_LOGIN")
            .Always("is_disabled int", 0)
            .Null(Dates)
            .Of("default_database_name sysname", p => p.Database)
            .Null("default_language_name sysname, credential_id int, owning_principal_id int")
            .Always("is_fixed_role bit", false));
        yield return Table<SystemCaller>("database_principals", c => [c], c => c
            .Of("name sysname", p => p.Login)
            .Null("principal_id int")
            .Of("type char(1)", PrincipalType)
            .Of("type_desc nvarchar(60)", p => p.Windows ? "WINDOWS_USER" : "SQL_USER")
            .Of("default_schema_name sysname?", p => p.Rows.DefaultSchema)
            .Null(Dates)
            .Null("owning_principal_id int, sid varbinary(85)")
            .Always("is_fixed_role bit", false)
            .Of("authentication_type int", p => p.Windows ? 3 : 1)
            .Of("authentication_type_desc nvarchar(60)", p => p.Windows ? "WINDOWS" : "INSTANCE")
            .Null("default_language_name sysname, default_language_lcid int")
            .Always("allow_encrypted_value_modifications bit", false));

        // What ChalkQL does not have.
        yield return Empty("all_parameters", ParameterColumns);
        yield return Empty("parameters", ParameterColumns);
        yield return Empty("procedures", ObjectColumns
            + ", is_auto_executed bit, is_execution_replicated bit, is_repl_serializable_only bit, skips_repl_constraints bit");
        yield return Empty("numbered_procedures", "object_id int, procedure_number smallint, definition nvarchar(max)");
        yield return Empty("sql_modules", ModuleColumns + ", is_inlineable bit, inline_type bit, inline_eligibility_mask tinyint");
        yield return Empty("all_sql_modules", ModuleColumns);
        yield return Empty("check_constraints", ObjectColumns
            + ", is_disabled bit, is_not_for_replication bit, is_not_trusted bit, parent_column_id int, definition nvarchar(max), "
            + "uses_database_collation bit, is_system_named bit");
        yield return Empty("default_constraints", ObjectColumns + ", parent_column_id int, definition nvarchar(max), is_system_named bit");
        yield return Empty("edge_constraints", ObjectColumns
            + ", is_disabled bit, is_not_trusted bit, delete_referential_action tinyint, delete_referential_action_desc nvarchar(60), is_system_named bit");
        yield return Empty("computed_columns", ColumnColumns + MoreColumnColumns
            + ", definition nvarchar(max), uses_database_collation bit, is_persisted bit");
        yield return Empty("identity_columns", ColumnColumns + MoreColumnColumns
            + ", seed_value sql_variant, increment_value sql_variant, last_value sql_variant, is_not_for_replication bit");
        yield return Empty("periods",
            "name sysname, period_type tinyint, period_type_desc nvarchar(60), object_id int, start_column_id int, end_column_id int");
        yield return Empty("sequences", ObjectColumns
            + ", start_value sql_variant, increment sql_variant, minimum_value sql_variant, maximum_value sql_variant, is_cycling bit, is_cached bit, "
            + "cache_size int, system_type_id tinyint, user_type_id int, precision tinyint, scale tinyint, current_value sql_variant, is_exhausted bit, "
            + "last_used_value sql_variant");
        yield return Empty("synonyms", ObjectColumns + ", base_object_name nvarchar(1035)");
        yield return Empty("external_tables", ObjectColumns
            + ", max_column_id_used int, uses_ansi_nulls bit, data_source_id int, file_format_id int, location nvarchar(4000), reject_type tinyint, "
            + "reject_value float, reject_sample_value int, distribution_type int, distribution_desc nvarchar(120), sharding_column_id int, "
            + "remote_schema_name sysname, remote_object_name sysname");
        yield return Empty("triggers",
            "name sysname, object_id int, parent_class tinyint, parent_class_desc nvarchar(60), parent_id int, type char(2), type_desc nvarchar(60), "
            + Dates + ", is_ms_shipped bit, is_disabled bit, is_not_for_replication bit, is_instead_of_trigger bit");
        yield return Empty("server_triggers",
            "name sysname, object_id int, parent_class tinyint, parent_class_desc nvarchar(60), parent_id int, type char(2), type_desc nvarchar(60), "
            + Dates + ", is_ms_shipped bit, is_disabled bit");
        yield return Empty("events", EventColumns + EventGroupColumns);
        yield return Empty("trigger_events", EventColumns + ", is_first bit, is_last bit" + EventGroupColumns);
        yield return Empty("table_types", TypeColumns + ", type_table_object_id int, is_memory_optimized bit");
        yield return Empty("assembly_types", TypeColumns
            + ", assembly_id int, assembly_class sysname, is_binary_ordered bit, is_fixed_length bit, prog_id nvarchar(40), "
            + "assembly_qualified_name nvarchar(4000)");
        yield return Empty("xml_indexes", IndexColumns
            + ", using_xml_index_id int, secondary_type char(1), secondary_type_desc nvarchar(60), xml_index_type tinyint, "
            + "xml_index_type_description nvarchar(60), path_id int");
        yield return Empty("fulltext_indexes",
            "object_id int, unique_index_id int, fulltext_catalog_id int, is_enabled bit, change_tracking_state char(1), "
            + "change_tracking_state_desc nvarchar(60), has_crawl_completed bit, crawl_type char(1), crawl_type_desc nvarchar(60), "
            + "crawl_start_date datetime, crawl_end_date datetime, incremental_timestamp binary(8), stoplist_id int, property_list_id int, data_space_id int");
        yield return Empty("change_tracking_tables",
            "object_id int, is_track_columns_updated_on bit, begin_version bigint, cleanup_version bigint, min_valid_version bigint");
        yield return Empty("data_spaces", DataSpaceColumns);
        yield return Empty("filegroups", DataSpaceColumns
            + ", filegroup_guid uniqueidentifier, log_filegroup_id int, is_read_only bit, is_autogrow_all_files bit");
        yield return Empty("partition_schemes", DataSpaceColumns + ", function_id int");
        yield return Empty("partition_functions",
            "name sysname, function_id int, type char(2), type_desc nvarchar(60), fanout int, boundary_value_on_right bit, is_system bit, " + Dates);
        yield return Empty("database_files", FileColumns);
        yield return Empty("master_files", "database_id int, " + FileColumns + ", credential_id int");

        // The names SQL Server had before 2005, which older programs still read.
        yield return Table<SystemObject>("sysobjects", c => c.Rows.Objects.Concat(Objects), c => c
            .Of("name sysname", o => o.Name)
            .Of("id int", o => o.Id)
            .Of("xtype char(2)", o => o.Type)
            .Of("uid smallint", o => o.Schema.Id)
            .Null("info smallint, status int, base_schema_ver int, replinfo int")
            .Of("parent_obj int", o => o.ParentId)
            .Null("crdate datetime, ftcatid smallint, schema_ver int, stats_schema_ver int")
            .Of("type char(2)", o => o.Type is SystemRows.PrimaryKey or SystemRows.UniqueKey ? "K" : o.Type)
            .Null("userstat smallint, sysstat smallint, indexdel smallint, refdate datetime, version int")
            .Always("deltrig int, instrig int, updtrig int, seltrig int", 0)
            .Null("category int, cache smallint"));
        yield return Table<SystemTableColumn>("syscolumns", c => c.Rows.Columns.Concat(Columns), c => c
            .Of("name sysname", d => d.Name)
            .Of("id int", d => d.Table.Id)
            .Of("xtype tinyint", d => d.Type.SystemId)
            .Null("typestat tinyint")
            .Of("xusertype smallint", d => d.Type.UserId)
            .Of("length smallint", d => d.Type.Length)
            .Null("xprec tinyint, xscale tinyint")
            .Of("colid smallint", d => d.Number)
            .Null("xoffset smallint, bitpos tinyint, reserved tinyint, colstat smallint")
            .Always("cdefault int, domain int", 0)
            .Always("number smallint", 0)
            .Null("colorder smallint, autoval varbinary(8000), offset smallint, collationid int, status tinyint, type tinyint, usertype smallint, printfmt varchar(255)")
            .Of("prec smallint?", d => d.Type.Precision == 0 ? null : (int)d.Type.Precision)
            .Of("scale int?", d => d.Type.Precision == 0 ? null : (int)d.Type.Scale)
            .Always("iscomputed int, isoutparam int", 0)
            .Of("isnullable int", d => d.Nullable ? 1 : 0)
            .Null("collation sysname"));
        yield return Table<SystemType>("systypes", _ => SystemType.All, c => c
            .Of("name sysname", t => t.Name)
            .Of("xtype tinyint", t => t.SystemId)
            .Null("status tinyint")
            .Of("xusertype smallint", t => t.UserId)
            .Of("length smallint", t => t.Length)
            .Null("xprec tinyint, xscale tinyint")
            .Always("tdefault int, domain int", 0)
            .Always("uid smallint", SystemRows.Sys.Id)
            .Null("reserved smallint, collationid int, usertype smallint")
            .Of("variable bit", t => t.Name is "varchar" or "nvarchar" or "varbinary" or "sysname")
            .Of("allownulls bit", t => t.Name != "sysname")
            .Null("type tinyint, printfmt varchar(255)")
            .Of("prec smallint?", t => t.Precision == 0 ? null : (int)t.Precision)
            .Of("scale tinyint?", t => t.Precision == 0 ? null : (int)t.Scale)
            .Null("collation sysname"));
        yield return Table<SystemIndex>("sysindexes", c => c.Rows.Indexes, c => c
            .Of("id int", i => i.Table.Id)
            .Null("status int, first binary(6)")
            .Of("indid smallint", i => i.Number)
            .Null("root binary(6), minlen smallint")
            .Of("keycnt smallint", i => i.Columns.Count)
            .Null("groupid smallint")
            .Always("dpages int, reserved int, used int", 0)
            .Of("rowcnt bigint?", i => i.Rows)
            .Null("rowmodctr int, reserved3 int, reserved4 int, xmaxlen smallint, maxirow smallint")
            .Always("OrigFillFactor tinyint", 0)
            .Null("StatVersion tinyint, reserved2 int, FirstIAM binary(6), impid smallint, lockflags smallint, pgmodctr int, keys varbinary(816)")
            .Of("name sysname?", i => i.Name)
            .Null("statblob image, maxlen int")
            .Of("rows int?", i => i.Rows is { } rows ? (int)Math.Min(rows, int.MaxValue) : null));
        yield return Table<SystemIndexColumn>("sysindexkeys", c => c.Rows.Indexes.SelectMany(i => i.Columns), c => c
            .Of("id int", i => i.Index.TableId)
            .Of("indid smallint", i => i.Index.Number)
            .Of("colid smallint", i => i.Column)
            .Of("keyno smallint", i => i.Place));
        yield return Table<SystemRelationColumn>("sysforeignkeys", c => c.Rows.Relations.SelectMany(r => r.Columns), c => c
            .Of("constid int", r => r.RelationId)
            .Of("fkeyid int", r => r.FromId)
            .Of("rkeyid int", r => r.ToId)
            .Of("fkey smallint", r => r.From)
            .Of("rkey smallint", r => r.To)
            .Of("keyno smallint", r => r.Place));
        yield return Table<SystemCaller>("sysdatabases", c => [c], c => c
            .Of("name sysname", d => d.Database)
            .Always("dbid smallint", SystemCaller.DatabaseId)
            .Null("sid varbinary(85), mode smallint, status int, status2 int, crdate datetime, reserved datetime, category int")
            .Of("cmptlevel tinyint", d => 10 * d.Options.ReportedVersion.Major)
            .Null("filename nvarchar(260), version smallint"));
        yield return Table<SystemCaller>("sysusers", c => [c], c => c
            .Null("uid smallint, status smallint")
            .Of("name sysname", p => p.Login)
            .Null(
                "sid varbinary(85), roles varbinary(2048), createdate datetime, updatedate datetime, altuid smallint, password varbinary(256), "
                + "gid smallint, environ varchar(255)")
            .Always("hasdbaccess int, islogin int", 1)
            .Of("isntname int", p => p.Windows ? 1 : 0)
            .Always("isntgroup int", 0)
            .Of("isntuser int", p => p.Windows ? 1 : 0)
            .Of("issqluser int", p => p.Windows ? 0 : 1)
            .Always("isaliased int, issqlrole int, isapprole int", 0));
        yield return Empty("syscomments",
            "id int, number smallint, colid smallint, status smallint, ctext varbinary(8000), texttype smallint, language smallint, encrypted bit, "
            + "compressed bit, text nvarchar(4000)");

        SystemTable Table<TRow>(string name, Func<SystemCaller, IEnumerable<TRow>> rows, Func<SystemColumns<TRow>, SystemColumns<TRow>> columns)
            where TRow : class =>
            new(name, id--, columns(new SystemColumns<TRow>()).All, rows);

        SystemTable Empty(string name, string columns) => Table<object>(name, _ => [], c => c.Null(columns));
    }

    /// <summary>The one property a column can have: what a client reads as its description.</summary>
    public const string Description = "MS_Description";

    private static object PrincipalType(SystemCaller caller) => caller.Windows ? "U" : "S";

    /// <summary>What <c>objects</c> says of the object a row is, or has.</summary>
    private static Func<SystemColumns<TRow>, SystemColumns<TRow>> ObjectsOf<TRow>(Func<TRow, SystemObject> of)
        where TRow : class => c => c
        .Of("name sysname", r => of(r).Name)
        .Of("object_id int", r => of(r).Id)
        .Null("principal_id int")
        .Of("schema_id int", r => of(r).Schema.Id)
        .Of("parent_object_id int", r => of(r).ParentId)
        .Of("type char(2)", r => of(r).Type)
        .Of("type_desc nvarchar(60)", r => of(r).TypeName)
        .Null(Dates)
        .Of("is_ms_shipped bit", r => of(r).Shipped)
        .Always(ObjectFlags, false);

    private static SystemColumns<SystemObject> Views(SystemColumns<SystemObject> c) => c
        .And(ObjectsOf<SystemObject>(o => o))
        .Always("is_replicated bit, has_replication_filter bit", false)
        .Null("has_opaque_metadata bit")
        .Always("has_unchecked_assembly_data bit", false)
        .Null("with_check_option bit")
        .Always("is_date_correlation_view bit", false);

    private static SystemColumns<SystemTableColumn> ColumnsOf(SystemColumns<SystemTableColumn> c) => c
        .Of("object_id int", d => d.Table.Id)
        .Of("name sysname", d => d.Name)
        .Of("column_id int", d => d.Number)
        .Of("system_type_id tinyint", d => d.Type.SystemId)
        .Of("user_type_id int", d => d.Type.UserId)
        .Of("max_length smallint", d => d.Type.Length)
        .Of("precision tinyint", d => d.Type.Precision)
        .Of("scale tinyint", d => d.Type.Scale)
        .Null("collation_name sysname")
        .Of("is_nullable bit", d => d.Nullable)
        .Of("is_ansi_padded bit", d => d.Type.IsText || d.Type.IsBinary)
        .Always(
            "is_rowguidcol bit, is_identity bit, is_computed bit, is_filestream bit, is_replicated bit, is_non_sql_subscribed bit, "
            + "is_merge_published bit, is_dts_replicated bit, is_xml_document bit",
            false)
        .Always("xml_collection_id int, default_object_id int, rule_object_id int", 0)
        .Always("is_sparse bit, is_column_set bit", false)
        .Always("generated_always_type tinyint", 0)
        .Always("generated_always_type_desc nvarchar(60)", "NOT_APPLICABLE");

    private static SystemColumns<SystemTableColumn> LedgerColumns(SystemColumns<SystemTableColumn> c) => c
        .Null(
            "encryption_type int, encryption_type_desc nvarchar(64), encryption_algorithm_name sysname, column_encryption_key_id int, "
            + "column_encryption_key_database_name sysname")
        .Always("is_hidden bit", false)
        .Null("is_masked bit, graph_type int, graph_type_desc nvarchar(60)")
        .Always("is_data_deletion_filter_column bit", false)
        .Null("ledger_view_column_type int, ledger_view_column_type_desc nvarchar(60)")
        .Always("is_dropped_ledger_column bit", false);

    private static SystemColumns<SystemTableColumn> LedgerColumnsOfAll(SystemColumns<SystemTableColumn> c) => c
        .Null("ledger_view_column_type tinyint, ledger_view_column_type_desc nvarchar(60)")
        .Always("is_dropped_ledger_column bit", false);
}
