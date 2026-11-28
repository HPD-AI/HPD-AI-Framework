// Pacing, drift, and allocation tests measure wall-clock timing and process-wide allocation, so no
// test runs beside another.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
