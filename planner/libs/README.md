# Vendored Calcite (the 1.43 trial's pin)

These are the four artefacts `planner/build.gradle.kts` pins — `calcite-core
1.43.0-20261218.054827-449`, `calcite-linq4j 1.43.0-20261218.054827-463`, `calcite-babel
1.43.0-20261218.054827-463` and `calcite-annotations 1.43.0-20261218.054827-78` — with their POMs, in
Maven's repository layout (a unique snapshot lives in its `1.43.0-SNAPSHOT` directory under its
timestamped file name) so `settings.gradle.kts` can serve them as the `vendoredCalcite` repository,
first, and the pin resolves from the tree on a cold cache and in CI.

## Why this build, and why vendored

Apache's snapshot repository keeps only the **last sixteen deploys** of a module. It pruned the
trial's build (`…-20260909.084119-222`/`-231`) on 2026-09-15, five days after the pin;
`docs/design/calcite-143-trial.md` §7 named that as the failure mode to want and §8 records its
arrival. Those two artefacts were vendored the same day from this machine's Gradle cache, the only
surviving copies.

**`calcite-babel` never existed at the trial's timestamp**, which forced the first re-pin, to
`20260915.055006`, on 2026-09-15 (`calcite-143-trial.md` §9).

**The second re-pin, to `20261218.054827`, on 2026-12-18**, is for CALCITE-7943: Calcite's rewrite of
`x <> SOME (…)` and `x = ALL (…)` read its own count `d` by name, and so read an outer column of that
name, or an earlier sub-query's, in its place, which gave wrong answers. Upstream fixed it on
2026-11-18. That deploy, the newest the repository served on the day, also brings CALCITE-7608
(`UNNEST` as an uncorrelated `Uncollect` with pass-through fields), CALCITE-7834 (`LAG` and `LEAD`
typed nullable where an operand is), CALCITE-7904 (`SingleValuesOptimizationRules` hold off semi and
ASOF joins) and a general decorrelator that now decorrelates every `LATERAL` shape the planner's
tests hold. `calcite-143-trial.md` §10 records what it moved.

Its core and linq4j depend on a new module, **`calcite-annotations`**, deployed with them, which is
the fourth artefact here. The deploy also moved Calcite's own annotations from the Checker Framework
to JSpecify, so `checker-qual 3.10.0`, which the planner's code annotates with and which Calcite no
longer brings, is declared directly in `build.gradle.kts`, at the version it brought. Calcite's POMs
now ask Maven Central for `avatica-core 1.30.0` (was 1.28.0) and `jspecify 1.0.1`.

Provenance: downloaded on **2026-12-18** from
`https://repository.apache.org/content/groups/snapshots/org/apache/calcite/`, each file at the exact
path its coordinate names, after a `HEAD` on all eight returned `200` with the sizes the files have,
and each checked against the SHA-1 the repository publishes beside it. All four jars differ from
the ones they replace, and so do all three earlier POMs.

`shasum -a 256 -c` over this list checks the directory:

```
f5e79093c9ad9aae258dde6bbe7bd43bd683b9322af1fa89944662a8de616778  ./org/apache/calcite/calcite-annotations/1.43.0-SNAPSHOT/calcite-annotations-1.43.0-20261218.054827-78.jar
d3484736b3398b6433c932589ebcdc4ad49e1ad062208a28a25b9508bd34326c  ./org/apache/calcite/calcite-annotations/1.43.0-SNAPSHOT/calcite-annotations-1.43.0-20261218.054827-78.pom
a53f6e60e2468ede43892af0f355e15ca3bbb61d496beff77c698d041510ff5f  ./org/apache/calcite/calcite-babel/1.43.0-SNAPSHOT/calcite-babel-1.43.0-20261218.054827-463.jar
7119e56f359cc2ee5e2a4d26b0f77884245873dcdfb2028afc206a6b5dde7727  ./org/apache/calcite/calcite-babel/1.43.0-SNAPSHOT/calcite-babel-1.43.0-20261218.054827-463.pom
578c9377b524b2b8eaf4c33a69936c3000fc4f6baa2740572047183a3f86ad20  ./org/apache/calcite/calcite-core/1.43.0-SNAPSHOT/calcite-core-1.43.0-20261218.054827-449.jar
e6bbc390501591ca38a0ad9782418bd02d51a02e67bc3e9ef9f4a85542269616  ./org/apache/calcite/calcite-core/1.43.0-SNAPSHOT/calcite-core-1.43.0-20261218.054827-449.pom
c479a3f2c1699f9095da023124742252884f10971b64913b95cc58245151b9b0  ./org/apache/calcite/calcite-linq4j/1.43.0-SNAPSHOT/calcite-linq4j-1.43.0-20261218.054827-463.jar
1acc3a006a3916ecf934164952d78912dd07903883b286d5937bb6231359e209  ./org/apache/calcite/calcite-linq4j/1.43.0-SNAPSHOT/calcite-linq4j-1.43.0-20261218.054827-463.pom
```

## Rules

- Delete this directory with the `vendoredCalcite` block in `settings.gradle.kts` when the trial ends
  — `1.43.0` released to Central (F37) — and never add another artefact here without its own line
  above.
- Every future pin is vendored **the same day it is pinned**. A timestamped coordinate against this
  repository has a retention half-life of roughly a week, so a pin that is not vendored is a build
  that will stop resolving without anyone touching it.
- The POMs of all four ask for moving `1.43.0-SNAPSHOT` versions of one another (`calcite-core` for
  `calcite-linq4j` and `calcite-annotations`, `calcite-linq4j` for `calcite-annotations`,
  `calcite-babel` for `calcite-core`), so `build.gradle.kts` forces all four pinned builds. Vendoring
  does not remove that need: a forced version is what keeps a resolution from drifting onto whatever
  the repository serves next.
