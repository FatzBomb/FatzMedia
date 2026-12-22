using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace FatzMedia.Audio.Tests;

/// <summary>Thrown by a <see cref="RealTimeFactAttribute"/> test that finds the machine cannot run it.</summary>
public sealed class CannotRunHereException(string reason) : Exception(reason);

/// <summary>
/// A fact that is reported as skipped, not passed or failed, when it throws <see cref="CannotRunHereException"/>: xunit 2
/// itself can only skip before a test runs.
/// </summary>
[XunitTestCaseDiscoverer("FatzMedia.Audio.Tests.RealTimeFactDiscoverer", "FatzMedia.Audio.Tests")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class RealTimeFactAttribute : FactAttribute;

/// <summary>Finds the <see cref="RealTimeFactAttribute"/> tests.</summary>
public sealed class RealTimeFactDiscoverer(IMessageSink diagnostics) : IXunitTestCaseDiscoverer
{
    public IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute) =>
        [new RealTimeTestCase(diagnostics, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod)];
}

/// <summary>Runs the test and turns that one exception into a skip.</summary>
public sealed class RealTimeTestCase : XunitTestCase
{
    [Obsolete("For xunit's deserializer only.", error: true)]
    public RealTimeTestCase() { }

    public RealTimeTestCase(IMessageSink diagnostics, TestMethodDisplay display, TestMethodDisplayOptions options, ITestMethod method)
        : base(diagnostics, display, options, method) { }

    public override async Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource)
    {
        using var bus = new SkippingBus(messageBus);
        var summary = await base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource);
        summary.Failed -= bus.Skipped;
        summary.Skipped += bus.Skipped;
        return summary;
    }

    sealed class SkippingBus(IMessageBus inner) : IMessageBus
    {
        public int Skipped { get; private set; }

        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is not ITestFailed failed || failed.ExceptionTypes.FirstOrDefault() != typeof(CannotRunHereException).FullName)
                return inner.QueueMessage(message);
            Skipped++;
            return inner.QueueMessage(new TestSkipped(failed.Test, failed.Messages[0]));
        }

        public void Dispose() { }   // the inner bus belongs to the caller
    }
}
