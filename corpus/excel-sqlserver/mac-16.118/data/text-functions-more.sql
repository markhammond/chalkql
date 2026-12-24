select top 1000
    [_].[Id] as [Id],
    [_].[Symbol] as [Symbol],
    [_].[Note] as [Note],
    lower([_].[Symbol]) as [Lower],
    right([_].[Symbol], 2) as [Last],
    substring([_].[Symbol], 1 + 1, 1) as [Middle],
    trim(concat(nchar(32), nchar(160), nchar(5760), nchar(8192), nchar(8193), nchar(8194), nchar(8195), nchar(8196), nchar(8197), nchar(8198), nchar(8199), nchar(8200), nchar(8201), nchar(8202), nchar(8239), nchar(8287), nchar(12288), nchar(9), nchar(10), nchar(11), nchar(12), nchar(13), nchar(133), nchar(8232), nchar(8233)) from [_].[Note]) as [Trimmed],
    replace([_].[Symbol], 'P', 'Q') as [Swapped],
    ([_].[Symbol] + '-') + [_].[Note] as [Joined]
from 
(
    select [Id],
        [Symbol],
        [Note]
    from [main].[trades] as [$Table]
) as [_]