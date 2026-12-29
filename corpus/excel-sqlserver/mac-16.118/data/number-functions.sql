select top 1000
    [_].[Id] as [Id],
    [_].[Price] as [Price],
    round([_].[Price], 1) as [Rounded],
    abs(-[_].[Price]) as [Absolute]
from 
(
    select [Id],
        [Price]
    from [main].[trades] as [$Table]
) as [_]