select top 1000
    [_].[Id] as [Id],
    [_].[Day] as [Day],
    [_].[At] as [At],
    datepart("d", [_].[Day]) as [DayNo],
    datepart("hh", [_].[At]) as [Hour]
from 
(
    select [Id],
        [Day],
        [At]
    from [main].[trades] as [$Table]
) as [_]