select top 1000
    [rows].[Symbol] as [Symbol],
    count(1) as [Rows],
    sum([rows].[Qty]) as [Total],
    max([rows].[Price]) as [Best],
    min([rows].[Price]) as [Worst],
    avg(convert(float, [rows].[Price])) as [Mean]
from [main].[trades] as [rows]
group by [Symbol]