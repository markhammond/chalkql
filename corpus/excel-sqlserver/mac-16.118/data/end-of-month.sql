select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    datefromparts(datepart("yyyy", [_].[Day]), datepart("m", [_].[Day]), day(eomonth([_].[Day]))) as [Month end]
from 
(
    select [Id],
        [Day]
    from [main].[trades] as [$Table]
) as [_]