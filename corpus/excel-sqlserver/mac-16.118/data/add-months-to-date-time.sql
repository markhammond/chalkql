select top 1000
    [_].[Id] as [Id],
    [_].[At] as [At],
    [_].[Stamped] as [Stamped],
    dateadd("m", 2, [_].[At]) as [Later],
    dateadd("m", -1, [_].[Stamped]) as [Zoned]
from 
(
    select [Id],
        [At],
        [Stamped]
    from [main].[trades] as [$Table]
) as [_]