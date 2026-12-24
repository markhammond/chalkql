select top 1000
    [_].[Id] as [Id],
    [_].[Qty] as [Qty],
    [_].[Price] as [Price],
    [_].[Score] as [Score],
    [_].[Qty] * [_].[Price] as [Value],
    convert(decimal(38,6), [_].[Price]) / convert(decimal(38,6), [_].[Qty]) as [Ratio2],
    floor([_].[Price]) as [Down],
    ceiling([_].[Price]) as [Up],
    [_].[Qty] % 7 as [Rest]
from 
(
    select [Id],
        [Qty],
        [Price],
        [Score]
    from [main].[trades] as [$Table]
) as [_]