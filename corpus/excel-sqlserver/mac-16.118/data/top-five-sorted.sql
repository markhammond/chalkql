select top 4096
    [_].[Id],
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
order by [_].[Price] desc