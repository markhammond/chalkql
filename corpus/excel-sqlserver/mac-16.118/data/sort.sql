select top 4096
    [_].[Id],
    [_].[Price]
from 
(
    select [Id],
        [Price]
    from [main].[trades] as [$Table]
) as [_]
order by [_].[Price] desc,
        [_].[Id]