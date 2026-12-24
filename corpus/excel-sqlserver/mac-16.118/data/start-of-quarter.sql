select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    datefromparts(datepart("yyyy", [_].[Day]), 3 * datepart("qq", [_].[Day]) - 2, 1) as [Quarter start]
from 
(
    select [Id],
        [Day]
    from [main].[trades] as [$Table]
) as [_]