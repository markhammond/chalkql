select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    datefromparts(datepart("yyyy", [_].[Day]), 1, 1) as [Year start],
    datefromparts(datepart("yyyy", [_].[Day]), 12, 31) as [Year end]
from 
(
    select [Id],
        [Day]
    from [main].[trades] as [$Table]
) as [_]