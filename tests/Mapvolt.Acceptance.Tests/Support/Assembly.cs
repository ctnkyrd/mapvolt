using Mapvolt.Acceptance.Tests.Support;
using Xunit.Sdk;
using Xunit.v3;

// One database and one memory budget per process: tests that lock a table, cut a connection or count
// queries must not meet other tests.
[assembly: Parallelization(Mode = ParallelMode.None)]
[assembly: AssemblyFixture(typeof(TestDatabase))]
