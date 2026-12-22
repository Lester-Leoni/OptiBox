using Xunit;

// P1-8: Loc is process-wide state (the app picks one language per run), and several suites assert
// exact Russian wording. Running collections in parallel let one test read the language another
// test had just switched - the suite passed by luck. Serializing the collections removes the race
// instead of hiding it.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
