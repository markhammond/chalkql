select top 1000
    [$Outer].[Id],
    [$Outer].[Symbol],
    [$Outer].[Qty],
    [$Outer].[Price],
    [$Outer].[Score],
    [$Outer].[Live],
    [$Outer].[Day],
    [$Outer].[At],
    [$Outer].[Stamped],
    [$Outer].[Ref],
    [$Outer].[Note],
    [$Outer].[Span],
    [$Outer].[Tags],
    [$Outer].[Blob],
    [$Outer].[Clock],
    [$Outer].[Lots],
    [$Outer].[Ratio],
    [$Inner].[Name]
from [main].[trades] as [$Outer]
right outer join [main].[currencies] as [$Inner] on ([$Outer].[Symbol] = [$Inner].[Code])