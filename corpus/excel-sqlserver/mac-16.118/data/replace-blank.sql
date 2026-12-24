select top 1000
    [_].[Id] as [Id],
    [_].[Note] as [Note],
    case
        when [_].[Note] is null
        then 'none'
        else [_].[Note]
    end as [t0_0]
from 
(
    select [Id],
        [Note]
    from [main].[trades] as [$Table]
) as [_]