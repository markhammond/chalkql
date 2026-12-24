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
    where dateadd("m", [_].[Id], [_].[Day]) < convert(date, '2027-03-04')
) as [$Ordered]
order by [$Ordered].[Id]