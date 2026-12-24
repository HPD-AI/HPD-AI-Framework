# HPD-ML-Transforms

HPD ML Transforms package for HPD applications.

## Install

```bash
dotnet add package HPD-ML-Transforms
```

## Speed

A step computes only its own new columns. All others are shared with its input and not copied. If the data is in memory,
which it is while a pipeline learns and after `Materialize()`, whole columns are computed at once on all cores. A cursor
computes one row at a time, so it also works on files that do not fit in memory.

## Use When

Use this package when you need this HPD ML capability.
