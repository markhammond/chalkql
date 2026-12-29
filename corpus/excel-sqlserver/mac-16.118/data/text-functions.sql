select top 1000
    [_].[Id] as [Id],
    [_].[Symbol] as [Symbol],
    upper([_].[Symbol]) as [Upper],
    left([_].[Symbol], 1) as [First],
    len(replace([_].[Symbol], ' ', '*')) as [Length]
from 
(
    select [Id],
        [Symbol]
    from [main].[trades] as [$Table]
) as [_]