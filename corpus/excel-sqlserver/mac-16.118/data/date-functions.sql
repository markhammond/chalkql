select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    datepart("yyyy", [_].[Day]) as [Year],
    datepart("m", [_].[Day]) as [Month],
    dateadd("d", 7, [_].[Day]) as [Next week]
from 
(
    select [Id],
        [Day]
    from [main].[trades] as [$Table]
) as [_]