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
        _semaphore = new SemaphoreSlim(_maxParallelThreads);
    }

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
            RunTestMethodAsync(m.Key, (IReflectionMethodInfo)m.Key.Method, m, constructorArguments)).ToList();

        if (_parallelAlgorithm == "aggressive")
        {
            // Aggressive: Start all tasks, but only allow maxParallelThreads to run at a time
            var running = new List<Task<RunSummary>>();
            var results = new List<RunSummary>();
            foreach (var task in methodTasks)
            {
                await _semaphore!.WaitAsync(CancellationTokenSource.Token).ConfigureAwait(false);
                var runningTask = task.ContinueWith(async t => {
                    try { return await t.ConfigureAwait(false); }
                    finally { _semaphore.Release(); }
                }, CancellationTokenSource.Token).Unwrap();
                running.Add(runningTask);
                if (running.Count >= _maxParallelThreads)
                {
                    var finished = await Task.WhenAny(running).ConfigureAwait(false);
                    results.Add(await finished.ConfigureAwait(false));
                    running.Remove(finished);
                }
            }
            results.AddRange(await Task.WhenAll(running).ConfigureAwait(false));
            foreach (var methodSummary in results)
            {
                summary.Aggregate(methodSummary);
            }
            return summary;
        }
        else if (_parallelAlgorithm == "conservative")
        {
            // Conservative: Only start maxParallelThreads at a time, wait for all to finish before starting next batch
            var results = new List<RunSummary>();
            for (int i = 0; i < methodTasks.Count; i += _maxParallelThreads)
            {
                var batch = methodTasks.Skip(i).Take(_maxParallelThreads).ToList();
                var batchResults = await Task.WhenAll(batch).ConfigureAwait(false);
                results.AddRange(batchResults);
            }
            foreach (var methodSummary in results)
            {
                summary.Aggregate(methodSummary);
            }
            return summary;
        }
        else
        {
            // Fallback to conservative
            var results = new List<RunSummary>();
            for (int i = 0; i < methodTasks.Count; i += _maxParallelThreads)
            {
                var batch = methodTasks.Skip(i).Take(_maxParallelThreads).ToList();
                var batchResults = await Task.WhenAll(batch).ConfigureAwait(false);
                results.AddRange(batchResults);
            }
            foreach (var methodSummary in results)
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
