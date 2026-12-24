select top 1000
    [_].[Symbol],
    [_].[Total]
from 
(
    select [rows].[Symbol] as [Symbol],
        sum([rows].[Qty]) as [Total]
    from [main].[trades] as [rows]
    group by [Symbol]
) as [_]
where [_].[Total] > 665000