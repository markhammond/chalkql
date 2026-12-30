# Numbers

ChalkQL gives scalar numeric expressions the same answer whether it computes them itself,
sends them to a database, or folds literal-only expressions while planning a statement.

This page defines how numbers are typed, rounded and cast, and which computations ChalkQL
sends to each database. For everything else, see the [guide](guide.md).

- [Types](#types)
- [Literals](#literals)
- [Rounding](#rounding)
- [Casts](#casts)
- [Decimal arithmetic](#decimal-arithmetic)
- [Computations over literal numbers](#computations-over-literal-numbers)
- [What each database is sent](#what-each-database-is-sent)
- [Division by zero](#division-by-zero)
- [Floating-point aggregates](#floating-point-aggregates)
- [EF Core and .NET](#ef-core-and-net)
- [Databases without a preset](#databases-without-a-preset)

## Types

ChalkQL has two kinds of number with a fraction. A `DECIMAL(p, s)` holds decimal digits
exactly, up to 38 of them. A `DOUBLE` or `REAL` holds a binary fraction, the one nearest the
digits it was given. They round differently, and which one a number is starts with how it is
written. The integers, `TINYINT`, `SMALLINT`, `INTEGER` and `BIGINT`, are 1, 2, 4 and 8 bytes
wide.

> [!NOTE]
> A .NET `decimal` holds 28 or 29 significant digits, fewer than a `DECIMAL`'s 38. A value
> with more can't be read as a `decimal`, either from a database or out of ChalkQL: the read
> fails, rather than giving a different value. See
> [Decimals wider than .NET's](#decimals-wider-than-nets).

**Floating-point widths.** Within ChalkQL's own SQL there is no ambiguity: `REAL` is always a
4-byte float, and `DOUBLE`, `DOUBLE PRECISION` and `FLOAT` are always 8-byte doubles. SQL
itself leaves their widths to each database, and the databases differ:

| Spelling | ChalkQL | PostgreSQL | SQL Server | DuckDB | SQLite | MySQL |
|---|---|---|---|---|---|---|
| `REAL` | 4 bytes | 4 bytes | 4 bytes | 4 bytes | 8 bytes | 8 bytes |
| `FLOAT` | 8 bytes | 8 bytes | 8 bytes | 4 bytes | 8 bytes | 4 bytes |
| `DOUBLE PRECISION` | 8 bytes | 8 bytes | 8 bytes | 8 bytes | 8 bytes | 8 bytes |

Widths as each database documents them; DuckDB's and SQLite's are confirmed by ChalkQL's
tests.

Only `DOUBLE PRECISION` means 8 bytes everywhere. Nothing means 4 bytes everywhere: SQLite has
no 4-byte float and stores every floating-point value as a double, whatever its column
declares. So a column SQLite declares `REAL` is a `DOUBLE` to ChalkQL, and keeps all its
digits: the SQLite preset says its floats are all doubles (`FloatsAreDoubles`). A profile of
your own can say so too. A MySQL source, which has no preset yet, may want to: its `REAL` is a
double unless its `sql_mode` includes `REAL_AS_FLOAT`.

## Literals

A number written with an exponent is a `DOUBLE`, as standard SQL makes it an approximate
number: `1e5`, `6.023E-23` and `1.23e-4` are doubles. A number written without one is exact:
`0.000123` is a `DECIMAL(7, 6)`, `123.45` a `DECIMAL(5, 2)`, and a whole number an `INTEGER`,
or a `BIGINT` where it needs one. Calcite's
[SQL reference](https://calcite.apache.org/docs/reference.html#scalar-types) gives the same
examples. So `0.3` is exactly three tenths, while `0.3E0` is really `0.29999999999999998…`. A number's
digits are written together: `1_000` is refused.

To have a DECIMAL where you would write an exponent, use one of:

- the digits without the exponent: `0.000123`;
- a typed literal, which is never a double: `DECIMAL '1.23e-4'` is the `DECIMAL(7, 6)`
  `0.000123`;
- a cast from text: `CAST('1.23e-4' AS DECIMAL(10, 6))`.

## Rounding

Three rules hold everywhere a number is rounded:

- **DECIMAL** rounds a midpoint away from zero, including in a DECIMAL result, a cast to
  DECIMAL, a cast to an integer, and `ROUND`. `CAST(2.5 AS INTEGER)` is `3`,
  `CAST(-2.5 AS INTEGER)` is `-3`, and `ROUND(0.125, 2)` is `0.13`, as PostgreSQL and MySQL
  do.
- **DOUBLE and REAL** round a midpoint to even, IEEE 754's own rule, in a cast to an integer
  and in `ROUND`. `CAST(2.5E0 AS INTEGER)` and `ROUND(2.5E0)` are both `2`, and
  `CAST(1.5E0 AS INTEGER)` is `2` too, as PostgreSQL and MySQL do. Rounding uses the exact
  binary value, not a decimal approximation or a scaled copy. So `ROUND(655.925E0, 2)` is
  `655.92`, because that double is really `655.92499999999995…`, where the same digits as a
  DECIMAL round to `655.93`.
- **`TRUNCATE(x, n)`** discards the digits past `n` towards zero, operating on the exact value
  for DECIMAL and floating-point numbers alike. `TRUNCATE(-1.57, 1)` is `-1.5`, and
  `TRUNCATE(0.3E0, 1)` is `0.2`, because that double is really `0.29999999999999998…`. `n`
  defaults to 0 and may be negative. Use it to drop a fraction; a cast to an integer rounds
  instead.
- **A whole number** is already rounded, so `FLOOR`, `CEIL`, `ROUND` and `TRUNCATE` give it back
  in its own type. Digits below zero round it to tens, hundreds and so on, half away from zero as
  a DECIMAL: `ROUND(1250, -2)` is `1300`, and `TRUNCATE(1250, -2)` is `1200`.

The same digits as a DECIMAL and as a double:

| As a DECIMAL | Answer | As a double | Answer |
|---|---|---|---|
| `CAST(2.5 AS INTEGER)` | `3` | `CAST(2.5E0 AS INTEGER)` | `2` |
| `ROUND(2.5)` | `3.0` | `ROUND(2.5E0)` | `2` |
| `ROUND(0.125, 2)` | `0.130` | `ROUND(0.125E0, 2)` | `0.12` |
| `ROUND(655.925, 2)` | `655.930` | `ROUND(655.925E0, 2)` | `655.92` |
| `TRUNCATE(0.3, 1)` | `0.3` | `TRUNCATE(0.3E0, 1)` | `0.2` |

## Casts

- **To an integer**, a number with a fraction rounds by the rules above: a DECIMAL away from
  zero, a double to even. To drop the fraction instead, use `TRUNCATE`.
- **To a DECIMAL**, a number rounds into the DECIMAL's scale half away from zero. A double is
  rounded from its exact value, so `CAST(1.23e-4 AS DECIMAL(10, 6))` is `0.000123`, but a
  `DOUBLE` column holding `0.3`, cast to `DECIMAL(20, 18)`, is `0.299999999999999989`. Values
  that exceed the target precision are refused.
- **From a DECIMAL to a double** is the double nearest its value, and from a double to a
  `REAL` the float nearest it.
- **From text**, a number is read as a number literal is written: spaces either side, a sign,
  digits with an optional point, and an optional exponent. A thousands separator or a trailing
  sign is refused, as standard SQL and PostgreSQL refuse them, so `'1,000.5'` is not a number.

## Decimal arithmetic

DECIMAL arithmetic follows SQL Server's precision and scale rules, with a maximum precision of
38 digits.

A product of `DECIMAL(p1, s1)` and `DECIMAL(p2, s2)` has a nominal scale of `s1 + s2`, while a
quotient retains at least six fractional digits. When a result would exceed 38 digits, its
scale is reduced to preserve the integer digits, keeping at least six fractional places where
possible. For example, `qty * usd_price / usd_rate` over three `DECIMAL(28,8)` columns is a
`DECIMAL(38,6)`.

An integer beside a DECIMAL counts as the DECIMAL that holds every value of its type: a
`TINYINT` as a `DECIMAL(3,0)`, a `SMALLINT` as a `DECIMAL(5,0)`, an `INTEGER` as a
`DECIMAL(10,0)` and a `BIGINT` as a `DECIMAL(19,0)`. So `qty * 1.5` over an `INTEGER` column is
a `DECIMAL(13,1)`. A remainder, `MOD(a, b)` or `a % b`, has the larger scale of the two and the
sign of `a`: `MOD(-7, 2.5)` is `-2.0`.

Arithmetic is performed exactly and rounded half away from zero to the result's scale. A
result whose integer part still does not fit is refused.

**Sums.** A sum of `TINYINT`, `SMALLINT` or `INTEGER` values is a `BIGINT`, so it has room for more than
its column holds, as PostgreSQL's does. Your host reads it as a `long`. A sum of `BIGINT` values is a
`BIGINT`, and one past its range fails. A sum of a double or a float keeps its type. In SQL Server's
SQL, which Excel and EF Core send to [the endpoint](guide.md#where-answers-follow-sql-server), a sum
of `INT` or less is an `INT`, as it is there.

**Averages.** An average of an integer or a `DECIMAL(p, s)` is a `DECIMAL(38, max(s, 6))`, as
SQL Server types a DECIMAL's average, so it keeps a fraction: `AVG` over 1 and 2 is
`1.500000`, and over 1, 2 and 4 `2.333333`. It is computed exactly and rounded half away from
zero to that scale, in a window as in a `GROUP BY`. PostgreSQL, MySQL, DuckDB and SQLite keep
the fraction too, each in a type of its own; SQL Server averages integers as an integer, and
drops it. An average of a double or a float is a double.

**Percentiles.** `PERCENTILE_CONT` lies between two values, so over any number it is a `DOUBLE`, as in
PostgreSQL and SQL Server: `PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY x)` over 2 and 3 is 2.5, whatever
`x`'s type. Over no rows it is NULL.

### Comparing decimals, and choosing between them

Two DECIMALs are compared exactly, whatever their precisions and scales. 0.6 in a
`DECIMAL(38, 18)` is less than 1 in a `DECIMAL(38, 0)`, in a `WHERE`, a join, an `IN` or a row
comparison. So is a constant with more places than the values it is compared with:
`SUM(price) > 100.005` over a `DECIMAL(10, 2)` keeps a sum of 100.01 and not one of 100.00. Two
exceptions are errors, and never a wrong row. An as-of join's `MATCH_CONDITION` is refused where
no DECIMAL of 38 digits holds every value of both sides. And DuckDB, where it does the comparing,
needs both values to fit one DECIMAL: beside 18 places, a whole number of more than 20 digits
does not.

`COALESCE`, `CASE`, `GREATEST`, `LEAST`, `UNION`, `INTERSECT` and `EXCEPT` give one type to
values of several. It has the most whole digits and the most places among them, where 38 digits
are enough for both. Where they aren't, **the places are kept**, and no value is rounded. A sum
is a DECIMAL of 38 digits, so this is common: `COALESCE(SUM(rate), SUM(price))` over a
`DECIMAL(10, 4)` and a `DECIMAL(10, 2)` is a `DECIMAL(38, 4)`, and a rate of 0.1234 stays 0.1234.

A value with more whole digits than are left beside the places is an error when the statement
runs. The one above has room for 34. To make more, cast the value that has the places to fewer:
`COALESCE(CAST(SUM(rate) AS DECIMAL(38, 2)), SUM(price))` has room for 36. ChalkQL's own sums are
.NET `decimal`s, which hold 28 digits. Beside 18 places, a value past about 79 billion is an
error in one, and a total past it loses its last places.

### Precision, and .NET's `decimal`

A type's precision bounds every value its operands allow; the values themselves are usually
far smaller. A .NET `decimal` places its decimal point per value, so a value of up to 28
significant digits converts exactly, whatever its type's precision. ChalkQL types up to 38
digits, the most common ceiling, so it never rounds an ordinary value; a value wider than .NET
holds fails when read (see [Decimals wider than .NET's](#decimals-wider-than-nets)).

- **Give a column the scale of its smallest unit.** `DECIMAL(38,8)` holds any currency's minor
  unit with room to spare. A digital asset may need `DECIMAL(38,18)` to hold its smallest unit,
  such as 1 wei, 10^-18 ether.
- **Read a `DECIMAL(38,18)` value as a `decimal` only up to about 79 billion units.** Past
  that, at full precision, it needs more than 28 digits: read it from the Arrow batch, or hold
  base units as integers.
- **Keep the smallest unit through arithmetic.** A sum or difference keeps its scale. A product
  or quotient whose operands' precisions add to 38 or more rounds to fewer places, as few as 6.
  Cast each operand down to the precision its values need before you multiply, as in
  `CAST(amount AS DECIMAL(28,18)) * CAST(n AS DECIMAL(9,0))`, which stays exact; a cast of the
  result comes too late. Or compute in base units, as `DECIMAL(38,0)` wei.

## Computations over literal numbers

A computation over literal numbers alone, such as `ROUND(2.5E0)` or
`CAST(0.125 AS DECIMAL(10, 2))`, is done while the statement is planned, by the same rules, so
it answers as a column holding the same value would: those are `2` and `0.13`, and
`CAST(0.3E0 AS DECIMAL(20, 18))` is `0.299999999999999989`.

One that reads a column, such as `price * 1.5`, is computed for each row, by ChalkQL or by the
database it is sent to.

## What each database is sent

ChalkQL sends a computation to a database only where the database has been measured to give
ChalkQL's answer. Otherwise, the database is sent the column, and ChalkQL computes the rest.
The answer is the same either way; only where the work is done differs.

There is one exception, which a host can change: by default, a database computes DECIMALs its
own way inside an aggregate, so the last digits of `SUM(price / 3)` can differ. See
[Pushing DECIMAL arithmetic down](#pushing-decimal-arithmetic-down).

In the table, **sent** means ChalkQL delegates the computation to the database; **kept** means
ChalkQL evaluates it itself.

Measured against PostgreSQL 16.13, DuckDB 1.5 and SQLite:

| Computation | PostgreSQL | DuckDB | SQLite | Other databases |
|---|---|---|---|---|
| A DECIMAL or a double cast to an integer | sent | sent | kept: SQLite truncates | kept |
| `TRUNCATE` of a DECIMAL, to any digits | sent, as `trunc` | sent, as `trunc` | kept: no `trunc` | kept |
| `TRUNCATE` of a double, to no digits | sent, as `trunc` | sent, as `trunc` | kept | kept |
| `TRUNCATE` of a double, to some digits | kept: no such `trunc` | kept: scales first | kept | kept |
| A double cast to a DECIMAL | kept: casts the digits | kept: casts the digits | kept | kept |
| A DECIMAL or text cast to a DECIMAL that drops digits | sent | sent | kept: does not round | kept |
| A cast to `REAL`, or a comparison of one | sent | sent | kept: a double there | sent, unless its profile says its floats are doubles |
| Integer division | sent, as `/` | sent, as `//` | sent, as `/` | sent: as `DIV` to MySQL, as `/` elsewhere |
| A division or `MOD` whose divisor may be zero | sent for an integer or a DECIMAL; kept for a double | sent for a double; kept for an integer or a DECIMAL | kept | kept |
| `MOD` of a DECIMAL, by a constant other than zero or by `NULLIF(x, 0)` | sent | sent | kept: cuts both to whole numbers | sent |
| A division of integers or doubles by a constant other than zero, or by `NULLIF(x, 0)` | sent | sent | sent | sent |
| A DECIMAL sum, difference or product that is rounded | sent, rounded there | a product: sent, rounded there; a sum: kept | kept | kept*; sent to MySQL, rounded there |
| A DECIMAL division by a constant such as `4` or `0.8` | sent, as a product | sent, as a product | kept | kept*; sent to MySQL, as a product |
| Any other DECIMAL division | sent, as `DIV` | kept* | kept | kept* |
| DECIMAL arithmetic of more than 15 digits | sent | sent | kept: computed as a double | sent |
| `ROUND`, `FLOOR`, `CEIL` | kept | kept | kept | kept |

\* Sent inside an aggregate, unless the host is strict: see
[Pushing DECIMAL arithmetic down](#pushing-decimal-arithmetic-down).

Why each is sent or kept:

- **A cast to an integer.** PostgreSQL and DuckDB round a DECIMAL half away from zero and a
  double half to even, as ChalkQL does. SQLite truncates, so `CAST(1.5 AS INTEGER)` is `1`
  there.
- **Integer division.** ChalkQL divides two integers to an integer, dropping the fraction
  towards zero: `-7 / 3` is `-2`. PostgreSQL's and SQLite's `/` do the same. DuckDB's `/`
  divides as decimals, so it is sent `//`, and so does MySQL's, which is sent `DIV`. Each
  answers a division by zero its own way: see [Division by zero](#division-by-zero).
- **A divisor that may be zero.** A column or a parameter may be zero, and the databases
  answer a zero divisor their own way. ChalkQL sends such a division only where a zero divisor
  is answered as ChalkQL answers it: PostgreSQL raises an error for an integer or a DECIMAL,
  as ChalkQL does, and DuckDB gives an infinity or NaN for a double. A constant other than
  zero cannot be zero, nor can `NULLIF(x, 0)`, so a division of integers or doubles by either is
  sent anywhere. See
  [Division by zero](#division-by-zero).
- **`MOD` of a DECIMAL.** SQLite's `%` cuts both of its operands to whole numbers first, so
  `7 % 2.5` is `1` there, where ChalkQL's answer is `2.0`. It is sent a `MOD` of integers only.
- **`TRUNCATE` of a double to some digits.** PostgreSQL has no `trunc` for a double with a
  digit count, and DuckDB multiplies by a power of ten first. So `trunc(0.3, 1)` is `0.3` in
  DuckDB, where ChalkQL truncates the exact value to `0.2`.
- **A double cast to a DECIMAL.** PostgreSQL and DuckDB convert the double's decimal
  representation rather than its exact binary value. Consequently, `655.925E0` cast to
  `DECIMAL(10, 2)` gives `655.93`, rather than ChalkQL's `655.92`.
- **A cast that drops digits into a DECIMAL.** PostgreSQL and DuckDB round it half away from
  zero, as ChalkQL does: `0.125` to two places is `0.13`, and `0.4999` is `0.50`. SQLite does
  not round at all, and gives back `0.4999`.
- **A cast to `REAL`.** SQLite computes it as a double, keeping digits a 4-byte float drops.
- **`ROUND`, `FLOOR` and `CEIL`.** No preset declares them yet, so ChalkQL computes them for
  every database, which is sent the column. `FLOOR` and `CEIL` have no midpoint and are likely
  to answer alike everywhere, so they are candidates to send once measured. A comparison of
  either with a constant is sent all the same, as the range it stands for: see
  [Sending FLOOR and CEIL](#sending-floor-and-ceil).

**DECIMAL results that are rounded.** A sum, a difference or a product past 38 digits is
rounded to fewer places (see [Decimal arithmetic](#decimal-arithmetic)): `a * 2` over a
`DECIMAL(28,10)` column is a `DECIMAL(38,9)`. A database keeps the tenth place, so it is sent
`CAST(a * 2 AS DECIMAL(38, 9))`, wherever the product is and at each step of a longer one.
DuckDB refuses a product of more than 38 places for any values, so ChalkQL computes that one. A
value past the DECIMAL raises an error in each. MySQL's cast would answer the largest DECIMAL
there is instead, so it is sent a further term, which is zero for a value that fits and raises
an error for one that does not.

**DECIMAL division by a constant.** Dividing by 4 is multiplying by 0.25, which a database
computes exactly where its own division would round. So a division by a constant whose
reciprocal ends, such as `2`, `4`, `5`, `8`, `10`, `100` or `0.8`, is sent as
`CAST(a * 0.25 AS DECIMAL(p, s))`. The reciprocal of `3` never ends, so that one stays a
division.

**DECIMAL division in PostgreSQL.** PostgreSQL's `/` over DECIMALs keeps a number of places
of its own choosing, enough for at least 16 significant digits, and rounds there. That is
seldom the scale ChalkQL gives the quotient (see [Decimal arithmetic](#decimal-arithmetic)),
so PostgreSQL is sent a form that answers as ChalkQL does:
`CAST(DIV(a * 10^(s+1), b) * 10^-(s+1) AS DECIMAL(p, s))`, with the powers of ten written out
as numbers. `DIV` divides exactly and drops the rest, so this is the quotient cut off one place
past the scale `s`. The cast then rounds it to `s` places, half away from zero. A division gets
this form wherever it is: in a select list, a `WHERE`, a `GROUP BY`, a join condition, an
aggregate's argument, and the sum over a count an average is sent as. `DIV` raises an error on
a zero divisor, as `/` does. DuckDB and SQLite divide as doubles, and MySQL keeps four places
more than the dividend has. So outside an aggregate ChalkQL divides for them, over the columns
they send.

### Pushing DECIMAL arithmetic down

Computing a DECIMAL exactly as ChalkQL does can mean fetching every row. `SUM(price / 3)` over
ten million rows is ten million rows to a host that wants ChalkQL's digits from a database that
divides otherwise, and one row for each group to a host that doesn't mind the last few. The
host chooses how much is pushed down, for each source, on its profile:

```csharp
DialectProfiles.DuckDb.With(decimalPushdown: DecimalPushdown.Strict)
```

| `DecimalPushdown` | Whose digits inside an aggregate | Whose digits in a filter, a grouping, a join or a select list |
|---|---|---|
| `Strict` | ChalkQL's | ChalkQL's |
| `Aggregates`, the default | the database's | ChalkQL's |
| `All` | the database's | the database's |

The setting decides only what is pushed down although the digits differ. Where the table above
says a computation is sent, the database answers as ChalkQL does and is sent it at every
setting. So `Strict` still pushes down a plain `SUM`, an `AVG`, and anything over PostgreSQL's
DECIMALs, and they have ChalkQL's digits whichever is chosen.

**What can differ by default.** The last digits of an aggregate over a division, or over a
product that is rounded, and whatever is decided by them: a `HAVING` on that aggregate, or an
`ORDER BY … LIMIT` by it. Which rows it reads, and which group each is in, are still ChalkQL's
to decide. So is a condition inside it: `SUM(CASE WHEN a / 3 > 1 THEN b END)` is ChalkQL's, as
is `COUNT(DISTINCT a / 3)`.

**How far.** Each value is rounded to the type ChalkQL gives it, but may have been computed to
fewer digits, and a sum adds the differences up. DuckDB divides as doubles, good to about
fifteen digits. MySQL 9.7 keeps four places more than the column has: over a million rows of
`10.0000`, `SUM(price / 3)` is `3333333.33` there, about 0.0033 less than the exact answer.
MySQL 8.4 keeps one more, and is about 0.00033 less. For amounts that must reconcile to the
last place, choose `Strict`, or give the column more places before dividing:
`CAST(price AS DECIMAL(28, 12)) / 3`.

**With `All`,** a filter or a join over such a value can keep a row ChalkQL would not, or
drop one it would, and so can a policy's filter, which decides who sees the row. A third of
`12345.6789012345` is `4115.2263004115`, but DuckDB's double is not quite that, so
`WHERE a / 3 = 4115.2263004115` finds no row there.

**What `All` still keeps back.** A division whose divisor may be zero, or a value too large for
its type, is still answered as ChalkQL answers it. A product DuckDB would refuse for having more
than 38 places is still ChalkQL's. SQLite computes in doubles of fifteen digits, fewer than
nearly every quotient is declared with, so it is sent one only under `All`; and a filter,
a `MIN` or a `MAX` over a DECIMAL of more than fifteen digits stays with ChalkQL even then.

### Comparing a column with a constant

SQL compares two numbers in a type both fit, so an INTEGER column compared with `2.5` would be
cast to a DECIMAL, and a `DECIMAL(10, 4)` column compared with `0.12345` to a DECIMAL with
five places. A database cannot use an index for a cast column: PostgreSQL and SQLite read
every row, and DuckDB casts each one. Where the cast loses nothing, ChalkQL moves the constant
to the column's type instead, rounding it the way the comparison points, and sends the column
as it is:

| Written | Sent |
|---|---|
| `id >= 2.5`, or `id > 2.5` | `id >= 3` |
| `id <= 2.5`, or `id < 2.5` | `id <= 2` |
| `id IN (2.5, 3, 4.0)` | `id IN (3, 4)` |
| `id BETWEEN 2.5 AND 7.5` | `id >= 3 AND id <= 7` |
| `id = 2.5` | nothing: no INTEGER is 2.5, so no row matches |
| `d >= 0.12345`, over a `DECIMAL(10, 4)` | `d >= 0.1235` |

The answer is the same, NULLs included. A cast that may lose something stays: a BIGINT
compared with a double, which cannot hold its largest values, or a DECIMAL with a fraction
compared with a double. So does a comparison with a parameter, whose value is not known until
the statement runs.

### Sending FLOOR and CEIL

A comparison of `FLOOR` or `CEIL` with a constant is sent to every database as the range of
its argument it stands for, so an index can answer it. For a whole number `k`:

| Written | Sent |
|---|---|
| `FLOOR(x) = k` | `x >= k AND x < k + 1` |
| `CEIL(x) = k` | `x > k - 1 AND x <= k` |
| `FLOOR(x) < k` | `x < k` |
| `FLOOR(x) >= k` | `x >= k` |
| `CEIL(x) > k` | `x > k` |
| `CEIL(x) <= k` | `x <= k` |
| `FLOOR(x) IN (1, 5)` | `x >= 1 AND x < 2 OR x >= 5 AND x < 6` |

A constant with a fraction is rounded the way the comparison points: `FLOOR(x) >= 2.5` is
`x >= 3`. Over a double, `FLOOR(x) <> k` stays in ChalkQL: a NaN's `FLOOR` is not `k`, but no
range of `x` holds a NaN.

In a select list, where the value itself is wanted, write them with `TRUNCATE`, which
PostgreSQL and DuckDB are sent for a DECIMAL and for a double:

```sql
-- FLOOR(x)
CASE WHEN x < TRUNCATE(x) THEN TRUNCATE(x) - 1 ELSE TRUNCATE(x) END

-- CEIL(x)
CASE WHEN x > TRUNCATE(x) THEN TRUNCATE(x) + 1 ELSE TRUNCATE(x) END
```

Each gives the value `FLOOR` or `CEIL` gives, in `TRUNCATE`'s type, so a DECIMAL keeps its
scale: over a `DECIMAL(10, 4)`, `-2.0000` where `FLOOR` gives `-2`. `CEIL(x)` is also
`-FLOOR(-x)`, but written that way it still holds a `FLOOR`, which no database is sent. SQLite
has no `trunc`, so ChalkQL computes either form there, as it computes `FLOOR` and `CEIL`.

## Division by zero

A division or `MOD` by zero raises an error in ChalkQL for an integer or a DECIMAL, as
standard SQL asks, and gives an infinity or NaN for a double, as IEEE 754 does. The databases
answer it otherwise, so ChalkQL sends a division or `MOD` whose divisor may be zero only to a
database that answers a zero divisor as ChalkQL does, and computes it itself for the others. A
zero divisor then gets ChalkQL's answer wherever the column lives: see
[What each database is sent](#what-each-database-is-sent). On a table whose row predicate must
be enforced at the database (`PushdownRequired`), a row predicate that divides by a column
which may be zero, on a database that answers a zero divisor otherwise, cannot be sent there,
and is refused when the statement is prepared.

### Poisoned aggregates

An aggregate over a division by zero shows how far apart the answers fall. An error stops the
statement. An infinity or a NaN poisons a sum, an average and a maximum, and the result says
so. A NULL drops out of them, so they answer over fewer rows without saying so: the hardest of
the three to notice.

Measured over two rows, `a / b` of 7 / 1 and 7 / 0 (and, for NaN, 7 / 1 and 0 / 0), on
PostgreSQL 16.13, DuckDB 1.5.1, SQLite 3.51 and MySQL 8.4.13, each run on the database itself:

| Computation | ChalkQL | PostgreSQL | DuckDB | SQLite | MySQL |
|---|---|---|---|---|---|
| An integer `a / b` | error | error | NULL | NULL | NULL |
| `SUM`, `AVG`, `COUNT` of an integer `a / b` | error | error | 7, 7.0, 1 | 7, 7.0, 1 | 7, 7.0, 1 |
| `SUM`, `AVG`, `MAX`, `COUNT` of a double `x / y` | inf, inf, inf, 2 | error | inf, inf, inf, 2 | 7, 7, 7, 1 | 7, 7, 7, 1 |
| `SUM`, `MAX`, `COUNT` of a double `x / y` with 0 / 0 | NaN, NaN, 2 | error | NaN, NaN, 2 | 7, 7, 1 | 7, 7, 1 |
| `SUM`, `AVG`, `COUNT` of `a / NULLIF(b, 0)` | 7, 7.000000, 1 | 7, 7.0, 1 | 7, 7.0, 1 | 7, 7.0, 1 | 7, 7.0, 1 |

In ChalkQL a DECIMAL divided by zero raises an error, as an integer does, and so does `MOD` by
zero; PostgreSQL raises for both, and DuckDB and SQLite answer `MOD` by zero NULL. Through
ChalkQL, every one of these answers as the ChalkQL column says, whichever database holds the
rows.

### Asking for NULL

Where consistency comes first, write `a / NULLIF(b, 0)`. It divides by NULL where `b` is zero,
so it answers NULL alike in ChalkQL and in every database, whether ChalkQL runs it or the
database runs it alone, and an aggregate over it agrees everywhere, as the table's last row
shows. Since its divisor cannot be zero, ChalkQL sends it to every database, so the division
also runs where the data is. A DECIMAL's goes to PostgreSQL, which divides one as ChalkQL does,
and elsewhere only [inside an aggregate](#pushing-decimal-arithmetic-down).

ChalkQL does not rewrite a division so itself: a NULL in place of an error would drop rows
from a sum, an average or a count without saying so.

## Floating-point aggregates

Adding doubles in a different order can change the last bits of the sum. So a standing view
refuses a `SUM` or `AVG` over `DOUBLE` or `REAL` with `InexactAccumulation`, unless it is cast
to a DECIMAL or the view asks for `Exactness = EqualUpToRounding`: see
[What a view refuses](guide.md#what-a-view-refuses) in the guide.

A view that takes one keeps the sum exactly and rounds it once when it is read, so it never
drifts: see [Incremental maintenance](guide.md#incremental-maintenance). Integer and DECIMAL
sums are exact either way.

## EF Core and .NET

### Conversions and rounding

C# conversions to integers truncate; ChalkQL casts round. Consequently, `(int)x` and `(long)x`
of a decimal, a double or a float are written as `CAST(TRUNCATE(x) AS …)`.

`Math.Round` rounds a midpoint to even by default, as ChalkQL rounds a double. So a double's
`Math.Round` is translated as `ROUND`. For a C# `decimal`, `Math.Round` is translated only
when explicitly given `MidpointRounding.AwayFromZero`, matching ChalkQL's DECIMAL semantics.
The default midpoint-to-even overloads, such as `Math.Round(price)` and
`Math.Round(price, 2)`, are not translated: they are refused in a filter and evaluated in C#
in a projection, rather than answered differently.

`MidpointRounding.ToZero` is `TRUNCATE`, as are `Math.Truncate` and `decimal.Truncate`.

### Exact floating-point rounding

.NET 10 and earlier round a double or a float to a number of digits by multiplying by a power
of ten and rounding the product. This can give the wrong answer for a value just off a decimal
boundary.

On .NET 10, `Math.Round(655.925, 2, MidpointRounding.AwayFromZero)` is `655.93`, though the
double is really `655.92499999999995…`, and `Math.Round(0.15, 1)` is `0.2`.

.NET 11 rounds the exact value, as ChalkQL's `ROUND` and `TRUNCATE` do. So, by default, the EF
Core provider answers such a rounding as .NET 11 does on any runtime:

```csharp
options.UseChalk(dataSource);                              // exact rounding is on
options.UseChalk(dataSource).UseChalkExactRounding(false); // the runtime's own Math.Round
```

With exact rounding on, `Math.Round`, `MathF.Round`, `double.Round` and `float.Round` to a
number of digits read a column as `ROUND` (to even) or `TRUNCATE` (`ToZero`). Another mode
over a column runs in C# in a projection, and is refused in a filter with a message saying
why.

A rounding with no column in it, of a captured variable say, is computed in C# as each command
runs, in any mode.

With exact rounding off, on .NET 10, a double's rounding to digits isn't translated, and C#
computes it with the runtime's `Math.Round`. On .NET 11 and later the option does nothing,
since `Math.Round` already rounds the exact value, and is translated as it stands.

### ChalkMath

The same exact rounding is yours to call, in LINQ or in a function you register:
`ChalkMath.Round(value, digits[, mode])` for a double or a float gives .NET 11's answer on any
runtime, and `ChalkMath.RuntimeRoundsExactly` says whether the runtime's own `Math.Round`
already does.

Your own LINQ over a list in memory still uses the runtime's `Math.Round`, so on .NET 10 it
can differ from the same query through ChalkQL.

### Decimals wider than .NET's

ChalkQL computes a `DECIMAL` with all of its 38 digits. A .NET `decimal` holds a whole number
of at most 2^96 − 1, about 7.9 × 10^28, with the decimal point placed in it: 28 or 29
significant digits. So a wider value can't be read as a `decimal`, and asking for one fails.
It never gives a different value.

A wide type isn't enough: only a value with more digits fails. The usual way to get one is a
product of large values. `qty * usd_price` over two `DECIMAL(28,8)` columns is a
`DECIMAL(38,6)`, with room for 32 whole digits.

- **Reading from a database.** ChalkQL reads a `DECIMAL` column from an ADO.NET source with
  `GetDecimal`, so a wider value fails the statement. Npgsql raises `OverflowException`, and
  MySqlConnector raises `FormatException`. Each driver has a wider type of its own, such as
  MySqlConnector's `MySqlDecimal`, but ChalkQL doesn't read through them.
- **Reading a result.** `ChalkDataReader`'s `GetDecimal`, `GetValue` and
  `GetFieldValue<decimal>` fail the same way, and so does EF Core, which maps a `DECIMAL` to a
  `decimal` property. The Arrow batches in `execution.Batches` hold the value exactly:
  `Decimal128Array.GetString` and `GetSqlDecimal` read all of its digits.

This is a limit of .NET, not of ChalkQL or a driver: ADO.NET reads a decimal only as a
`decimal`. .NET 11 doesn't change it. Its new `System.Numerics.Decimal128` holds 34
significant digits, still fewer than 38, and ADO.NET has no getter for it.

## Excel and Power Query

Through the [SQL Server endpoint](guide.md#excel-chalkql-as-a-sql-server), a `DECIMAL(p, s)` arrives as SQL
Server's, with its precision and scale. Power Query holds it in .NET's `decimal` at most, which keeps 28 or 29
significant digits, fewer than a `DECIMAL`'s 38 (see [Decimals wider than .NET's](#decimals-wider-than-nets)).
An Excel cell holds every number as a double, and keeps 15. So a value with more digits than that is rounded
when it is loaded into a sheet, even where Power Query's own steps kept it exactly. A figure that must stay
exact past 15 digits belongs in the sheet as text, or in a total ChalkQL computes.

A number cast to a whole number loses its fraction there, as it does in SQL Server: `CAST(2.7 AS int)` is 2, where
ChalkQL's own SQL gives 3 (see [Where answers follow SQL Server](guide.md#where-answers-follow-sql-server)).

SQL Server's times stop at 100 nanoseconds. A `TIME` or `TIMESTAMP` with finer digits is cut there.

## Databases without a preset

A database without a ChalkQL preset, such as MySQL or SQL Server, is not sent a cast that
rounds, a `TRUNCATE`, a cast into a DECIMAL that drops digits, or a division or `MOD` whose
divisor may be zero: ChalkQL computes those for it, so those answers are ChalkQL's, though
more rows may come back to be computed. Nor is it sent a DECIMAL division, or a DECIMAL result
that is rounded, unless it is MySQL and the table above says so, or it is
[inside an aggregate](#pushing-decimal-arithmetic-down) and the host is not strict. Each is sent once
that database has been measured to answer as ChalkQL does.

Two things can still differ until such a database has a preset. A cast to `REAL` is sent to it
unless its profile says its floats are doubles, which a MySQL profile should. And integer
division is sent as `/`, or as `DIV` to MySQL, whose `/` divides two integers as decimals:
another database whose `/` does the same would answer otherwise.

A column such a database declares `REAL` is read as a 4-byte float unless its profile says its
floats are doubles.
