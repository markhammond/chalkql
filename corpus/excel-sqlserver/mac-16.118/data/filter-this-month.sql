select top 4096
    [$Ordered].[Id],
    [$Ordered].[Day]
from 
(
    select [_].[Id],
        [_].[Day]
    from 
    (
        select [Id],
            [Day]
        from [main].[trades] as [$Table]
    ) as [_]
    where [_].[Day] >= convert(date, '2026-12-01') and [_].[Day] < convert(date, '2027-01-01')
) as [$Ordered]
order by [$Ordered].[Id]