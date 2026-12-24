select top 1000
    [_].[Id] as [Id],
    [_].[Qty] as [Qty],
    [_].[Live] as [Live],
    case
        when [_].[Qty] >= 10000
        then 'Large'
        when [_].[Live] = 1
        then 'Small live'
        else 'Small'
    end as [Size]
from 
(
    select [Id],
        [Qty],
        [Live]
    from [main].[trades] as [$Table]
) as [_]