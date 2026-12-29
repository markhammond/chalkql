select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    dateadd("m", 1, [_].[Day]) as [Next month],
    dateadd("qq", 1, [_].[Day]) as [Next quarter],
    dateadd("yyyy", -1, [_].[Day]) as [Last year]
from 
(
    select [Id],
        [Day]
    from [main].[trades] as [$Table]
) as [_]