select top 1000
    [_].[Id] as [Id],
    [_].[Qty] as [Qty],
    [_].[Price] as [Price],
    convert(nvarchar(max), [_].[Id]) as [t0_0],
    [_].[Qty] as [t1_0],
    convert(nvarchar(max), [_].[Price]) as [t2_0]
from 
(
    select [Id],
        [Qty],
        [Price]
    from [main].[trades] as [$Table]
) as [_]