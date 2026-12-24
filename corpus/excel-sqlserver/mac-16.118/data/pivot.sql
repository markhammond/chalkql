select top 1000
    [$Table].[Day],
    [$Table].[EUR],
    [$Table].[GBP],
    [$Table].[JPY]
from 
(
    select [Day],
        [Symbol],
        [Qty]
    from [main].[trades] as [$Table]
) [$Pivot] pivot (sum([Qty]) for [Symbol] in ([EUR], [GBP], [JPY])) as [$Table]