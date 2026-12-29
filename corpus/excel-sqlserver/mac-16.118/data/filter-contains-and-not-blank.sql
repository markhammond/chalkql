select top 4096
    [$Ordered].[Id],
    [$Ordered].[Symbol],
    [$Ordered].[Note]
from 
(
    select [_].[Id],
        [_].[Symbol],
        [_].[Note]
    from 
    (
        select [Id],
            [Symbol],
            [Note]
        from [main].[trades] as [$Table]
    ) as [_]
    where ([_].[Symbol] like '%P%') and [_].[Note] is not null
) as [$Ordered]
order by [$Ordered].[Id]