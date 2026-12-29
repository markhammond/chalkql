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
from [main].[trades] as [$Ordered]
order by [$Ordered].[Id]