using Xunit;

// xunit's default limits parallel tests to one per CPU by running everything on that many threads
// through a synchronization context. The API runs in the test process and its awaits capture
// that context, so on a small machine (CI has 4 CPUs) the API's own continuations queue behind
// test code. A request holding the admin-membership lock inside a transaction then stalls between
// statements for as long as the queue is busy and every other request times out on the lock
// (503s). -1 turns the limit, and with it the context, off.
//
// Without any limit every collection starts at once, and their hosts and password hashing starve
// the thread pool, which stalls lock holders the same way (503s and database command timeouts).
// LimitedTestFramework limits how many run at once without a synchronization context. No test may
// therefore depend on another collection running at the same time.
[assembly: CollectionBehavior(MaxParallelThreads = -1)]
[assembly: Xunit.TestFramework(Backend.Test.LimitedTestFramework.TypeName, "Backend.Test")]
