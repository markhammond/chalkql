select top 4096
    [$Ordered].[Id],
    [$Ordered].[Symbol],
    [$Ordered].[Qty],
    [$Ordered].[Price],
    [$Ordered].[Score],
    [$Ordered].[Live],
    [$Ordered].[Day],
    [$Ordered].[At],
    [$Ordered].[Stamped],
    [$Ordered].[Ref],
    [$Ordered].[Note],
    [$Ordered].[Span],
    [$Ordered].[Tags],
    [$Ordered].[Blob],
    [$Ordered].[Clock],
    [$Ordered].[Lots],
    [$Ordered].[Ratio]
from 
(
    select [_].[Id],
        [_].[Symbol],
        [_].[Qty],
        [_].[Price],
        [_].[Score],
        [_].[Live],
        [_].[Day],
        [_].[At],
        [_].[Stamped],
        [_].[Ref],
        [_].[Note],
        [_].[Span],
        [_].[Tags],
        [_].[Blob],
        [_].[Clock],
        [_].[Lots],
        [_].[Ratio]
    from [main].[trades] as [_]
    where ((([_].[Symbol] in ('EUR', 'JPY')) and [_].[At] >= convert(datetime2, '2026-12-08 10:00:00')) and ([_].[At] < convert(datetime2, '2026-12-08 11:30:00') and ([_].[Note] like 'n%'))) and (not right([_].[Symbol], len(replace('X', ' ', '*'))) = 'X' and [_].[Live] = 1)
) as [$Ordered]
order by [$Ordered].[Id]