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
    where ([_].[Qty] > 500 and [_].[Symbol] = 'EUR') and [_].[Day] >= convert(date, '2026-12-10')
) as [$Ordered]
order by [$Ordered].[Id]