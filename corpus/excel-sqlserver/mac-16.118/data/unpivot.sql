select top 4096
    [$Ordered].[Id],
    [$Ordered].[Measure],
    [$Ordered].[Amount]
from 
(
    select [$Table].[Id],
        [$Table].[Measure],
        [$Table].[Amount]
    from 
    (
        select [Id],
            cast([Price] as float) as [Price],
            cast([Score] as float) as [Score]
        from 
        (
            select [Id],
                [Price],
                [Score]
            from [main].[trades] as [$Table]
        ) as [$Table]
    ) [$Pivot] unpivot ([Amount] for [Measure] in ([Price], [Score])) as [$Table]
) as [$Ordered]
order by [$Ordered].[Id],
        [$Ordered].[Measure]