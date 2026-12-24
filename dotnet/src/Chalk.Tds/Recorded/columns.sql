select
    s.name [TABLE_SCHEMA],
    o.name [TABLE_NAME],
    c.name [COLUMN_NAME],
    cast(c.column_id as bigint) [ORDINAL_POSITION],
    c.is_nullable [IS_NULLABLE],
    case when (t.is_user_defined = 0 and t.name is not null) then t.name when (c.system_type_id = 240 or t.name is null) then 'udt' else t_system.name end [DATA_TYPE],
    case when (c.system_type_id in (59, 62)) then 2 when (c.system_type_id in (48, 52, 56, 60, 104, 106, 108, 122, 127)) then 10 else null end [NUMERIC_PRECISION_RADIX],
    c.precision [NUMERIC_PRECISION],
    case when (c.system_type_id in (59, 62)) then null else c.scale end [NUMERIC_SCALE],
    case when (c.system_type_id in (40, 41, 42, 43, 58, 61)) then c.scale else null end [DATETIME_PRECISION],
    case when (c.system_type_id in (231, 239)) then floor(c.max_length / 2) when (c.system_type_id in (165, 167, 173, 175)) then c.max_length else null end [CHARACTER_MAXIMUM_LENGTH],
    cast(e.value as nvarchar(max)) [DESCRIPTION],
    d.definition [COLUMN_DEFAULT],
    cc.definition [COLUMN_EXPRESSION],
    case when c.is_identity = 1 or c.is_computed = 1 or t.system_type_id = 189 or c.generated_always_type > 0 then 0 else 1 end [IS_WRITABLE],
    null FIELD_CAPTION
from sys.objects o
join sys.schemas s on s.schema_id = o.schema_id
join sys.columns c on o.object_id = c.object_id
left join sys.types t on c.user_type_id = t.user_type_id
left join sys.types t_system on t.system_type_id = t_system.user_type_id
left join sys.default_constraints d on d.object_id = c.default_object_id
left join sys.computed_columns cc on c.object_id = cc.object_id and c.column_id = cc.column_id
left join sys.extended_properties e on o.object_id = e.major_id and c.column_id = e.minor_id and e.class = 1 and e.name = 'MS_Description'
where 1=1;