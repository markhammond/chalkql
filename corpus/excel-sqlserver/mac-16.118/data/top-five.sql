select top 5
    [_].[Id] as [Id],
    [_].[Symbol] as [Symbol],
    [_].[Qty] as [Qty],
    [_].[Price] as [Price],
    [_].[Score] as [Score],
    [_].[Live] as [Live],
    [_].[Day] as [Day],
    [_].[At] as [At],
    [_].[Stamped] as [Stamped],
    [_].[Ref] as [Ref],
    [_].[Note] as [Note],
    [_].[Span] as [Span],
    [_].[Tags] as [Tags],
    [_].[t0_0] as [Blob],
    [_].[Clock] as [Clock],
    [_].[Lots] as [Lots],
    [_].[Ratio] as [Ratio]
from 
(
    select [_].[Id] as [Id],
        [_].[Symbol] as [Symbol],
        [_].[Qty] as [Qty],
        [_].[Price] as [Price],
        [_].[Score] as [Score],
        [_].[Live] as [Live],
        [_].[Day] as [Day],
        [_].[At] as [At],
        [_].[Stamped] as [Stamped],
        [_].[Ref] as [Ref],
        [_].[Note] as [Note],
        [_].[Span] as [Span],
        [_].[Tags] as [Tags],
        [_].[Clock] as [Clock],
        [_].[Lots] as [Lots],
        [_].[Ratio] as [Ratio],
        0xd34d34 as [t0_0]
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
            [_].[Clock],
            [_].[Lots],
            [_].[Ratio]
        from 
        (
            select [Id],
                [Symbol],
                [Qty],
                [Price],
                [Score],
                [Live],
                [Day],
                [At],
                [Stamped],
                [Ref],
                [Note],
                [Span],
                [Tags],
                [Clock],
                [Lots],
                [Ratio]
            from [main].[trades] as [$Table]
        ) as [_]
    ) as [_]
) as [_]
order by [Price] desc