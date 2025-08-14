using System.Reflection;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Meziantou.Xunit;

public class ParallelTestClassRunner : XunitTestClassRunner
{
    private static SemaphoreSlim? _semaphore;
    private static int _maxParallelThreads;
    private static string _parallelAlgorithm = "conservative";

    public ParallelTestClassRunner(ITestClass testClass, IReflectionTypeInfo @class,
        IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        ITestCaseOrderer testCaseOrderer, ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource, IDictionary<Type, object> collectionFixtureMappings,
        ITestFrameworkExecutionOptions executionOptions)
        : base(testClass, @class, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator,
            cancellationTokenSource, collectionFixtureMappings)
    {
        _maxParallelThreads = executionOptions.MaxParallelThreadsOrDefault();
        var algorithmObj = executionOptions.GetValue<string>("parallelAlgorithm");
        if (!string.IsNullOrEmpty(algorithmObj))
        {
            var alg = algorithmObj.ToLowerInvariant();
            if (alg == "aggressive" || alg == "conservative")
                _parallelAlgorithm = alg;
            else
                _parallelAlgorithm = "conservative";
        }
        else
        {
            _parallelAlgorithm = "conservative";
        }
        if (_parallelAlgorithm == "conservative")
        {
            _semaphore = new SemaphoreSlim(_maxParallelThreads);
        }
        // For 'aggressive', no semaphore is needed
    }

    // This method has been slightly modified from the original implementation to run tests in parallel
    // https://github.com/xunit/xunit/blob/2.4.2/src/xunit.execution/Sdk/Frameworks/Runners/TestClassRunner.cs#L194-L219
    protected override async Task<RunSummary> RunTestMethodsAsync()
    {
        var disableParallelizationAttribute =
            TestClass.Class.GetCustomAttributes(typeof(DisableParallelizationAttribute)).Any();

        var disableParallelizationOnCustomCollection =
            TestClass.Class.GetCustomAttributes(typeof(CollectionAttribute)).Any()
            && !TestClass.Class.GetCustomAttributes(typeof(EnableParallelizationAttribute)).Any();

        var disableParallelization = disableParallelizationAttribute || disableParallelizationOnCustomCollection;

        if (disableParallelization)
            return await base.RunTestMethodsAsync().ConfigureAwait(false);

        var summary = new RunSummary();
        IEnumerable<IXunitTestCase> orderedTestCases;
        try
        {
            orderedTestCases = TestCaseOrderer.OrderTestCases(TestCases);
        }
        catch (Exception ex)
        {
            var innerEx = Unwrap(ex);
            DiagnosticMessageSink.OnMessage(new DiagnosticMessage(
                $"Test case orderer '{TestCaseOrderer.GetType().FullName}' threw '{innerEx.GetType().FullName}' during ordering: {innerEx.Message}{Environment.NewLine}{innerEx.StackTrace}"));
            orderedTestCases = TestCases.ToList();
        }

        var constructorArguments = CreateTestClassConstructorArguments();
        var methodGroups = orderedTestCases.GroupBy(tc => tc.TestMethod, TestMethodComparer.Instance);

        var methodTasks = methodGroups.Select(m =>
            RunTestMethodAsync(m.Key, (IReflectionMethodInfo)m.Key.Method, m, constructorArguments));

        Task<RunSummary>[] runningTasks;
        if (_parallelAlgorithm == "conservative")
        {
            runningTasks = methodTasks.Select(async t => {
                await _semaphore!.WaitAsync(CancellationTokenSource.Token).ConfigureAwait(false);
                try { return await t.ConfigureAwait(false); }
                finally { _semaphore.Release(); }
            }).ToArray();
            var methodSummaries = await Task.WhenAll(runningTasks).ConfigureAwait(false);
            foreach (var methodSummary in methodSummaries)
            {
                summary.Aggregate(methodSummary);
            }
            return summary;
        }
        else if (_parallelAlgorithm == "aggressive")
        {
            // Aggressive: start all tasks immediately, let the framework's SynchronizationContext or thread pool handle concurrency
            var methodSummaries = await Task.WhenAll(methodTasks).ConfigureAwait(false);
            foreach (var methodSummary in methodSummaries)
            {
                summary.Aggregate(methodSummary);
            }
            return summary;
        }
        else
        {
            // Fallback to conservative
            runningTasks = methodTasks.Select(async t => {
                await _semaphore!.WaitAsync(CancellationTokenSource.Token).ConfigureAwait(false);
                try { return await t.ConfigureAwait(false); }
                finally { _semaphore.Release(); }
            }).ToArray();
            var methodSummaries = await Task.WhenAll(runningTasks).ConfigureAwait(false);
            foreach (var methodSummary in methodSummaries)
            {
                summary.Aggregate(methodSummary);
            }
            return summary;
        }
    }

    protected override async Task<RunSummary> RunTestMethodAsync(ITestMethod testMethod, IReflectionMethodInfo method,
        IEnumerable<IXunitTestCase> testCases, object[] constructorArguments)
    {
        var summary = await new ParallelTestMethodRunner(
            testMethod,
            Class,
            method,
            testCases,
            DiagnosticMessageSink,
            MessageBus,
            new ExceptionAggregator(Aggregator),
            CancellationTokenSource,
            constructorArguments).RunAsync();

        return summary;
    }

    private static Exception Unwrap(Exception ex)
    {
        while (true)
        {
            if (ex is not TargetInvocationException tiex || tiex.InnerException == null)
                return ex;

            ex = tiex.InnerException;
        }
    }
}
