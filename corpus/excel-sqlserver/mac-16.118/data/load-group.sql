select [rows].[Symbol] as [Symbol],
    count(1) as [Rows],
    sum([rows].[Qty]) as [Total],
    avg(convert(float, [rows].[Price])) as [Mean]
from [main].[trades] as [rows]
group by [Symbol]