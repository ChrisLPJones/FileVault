using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Backend.Test
{
    // Runs only so many test collections at once (see TestParallelism.cs). xunit's own limit can't be
    // used for that, as it brings in the synchronization context; here a collection just waits its
    // turn before it starts. Collections that disable parallelization still run alone at the end.
    public sealed class LimitedTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
    {
        public const string TypeName = "Backend.Test.LimitedTestFramework";

        // Measured with 4 CPUs: unlimited (44 collections) delayed thread-pool work by up to 5 s and 16
        // by up to 3 s, 8 by about 0.5 s at no cost in run time.
        private static readonly int Limit = Environment.ProcessorCount * 2;

        protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
            new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

        private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sources, IMessageSink diagnostics)
            : XunitTestFrameworkExecutor(assemblyName, sources, diagnostics)
        {
            protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases,
                IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
            {
                using var runner = new Runner(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
                await runner.RunAsync();
            }
        }

        private sealed class Runner(ITestAssembly assembly, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics,
            IMessageSink execution, ITestFrameworkExecutionOptions options)
            : XunitTestAssemblyRunner(assembly, testCases, diagnostics, execution, options)
        {
            private readonly SemaphoreSlim _turns = new(Limit);

            protected override async Task<RunSummary> RunTestCollectionAsync(IMessageBus messageBus, ITestCollection testCollection,
                IEnumerable<IXunitTestCase> cases, CancellationTokenSource cancellationTokenSource)
            {
                await _turns.WaitAsync(cancellationTokenSource.Token);
                try
                {
                    return await base.RunTestCollectionAsync(messageBus, testCollection, cases, cancellationTokenSource);
                }
                finally
                {
                    _turns.Release();
                }
            }
        }
    }
}
