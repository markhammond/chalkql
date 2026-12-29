select top 1000
    [$Outer].[Code],
    [$Outer].[Name]
from [main].[currencies] as [$Outer]
where not exists 
(
    select 1
    from 
    (
        select [Symbol]
        from [main].[trades] as [$Table]
    ) as [$Inner]
    where [$Outer].[Code] = [$Inner].[Symbol]
)