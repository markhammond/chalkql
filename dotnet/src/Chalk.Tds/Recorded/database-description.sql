select cast(e.value as nvarchar(max)) [DESCRIPTION]
from sys.extended_properties e
where e.major_id = 0 and e.minor_id = 0 and e.class = 0 and e.name = 'MS_Description'