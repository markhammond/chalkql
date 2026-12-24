select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    [_].[At] as [At],
    convert(datetime2, [_].[Day]) as [t0_0],
    convert(date, [_].[At]) as [t1_0]
from 
(
    select [Id],
        [Day],
        [At]
    from [main].[trades] as [$Table]
) as [_]