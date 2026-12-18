-- V26's residual shape (ADR 0018): a non-COUNT aggregate on the inner side of a CROSS JOIN LATERAL.
-- Calcite's general decorrelator used to widen the measure to nullable over an inner join that could
-- not produce a NULL, and D67 refused the shape by name. Since Calcite's 2026-12-18 snapshot it
-- decorrelates into joins: one row per symbol, MAX or NULL where no bar matches.
-- expect: not(Correlate)
-- expect: has(HashAggregate)
SELECT s.symbol, x.m
FROM symbols s, LATERAL (SELECT MAX(b."close") AS m FROM bars_small b WHERE b.symbol = s.symbol) x
