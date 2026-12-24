select top 4096
    [$Ordered].[Id],
    [$Ordered].[Symbol]
from 
(
    select [_].[Id],
        [_].[Symbol]
    from 
    (
        select [Id],
            [Symbol]
        from [main].[trades] as [$Table]
    ) as [_]
    where [_].[Id] > 197
) as [$Ordered]
order by [$Ordered].[Id]