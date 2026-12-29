select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    datefromparts(datepart("yyyy", [_].[Day]), datepart("m", [_].[Day]), 1) as [MonthStart]
from 
(
    select [Id],
        [Day]
    from [main].[trades] as [$Table]
) as [_]