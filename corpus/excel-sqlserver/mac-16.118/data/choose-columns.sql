select top 4096
    [$Ordered].[Id],
    [$Ordered].[Day],
    [$Ordered].[At]
from 
(
    select [Id],
        [Day],
        [At]
    from [main].[trades] as [$Table]
) as [$Ordered]
order by [$Ordered].[Id]