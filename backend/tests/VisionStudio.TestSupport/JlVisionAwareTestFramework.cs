using Xunit.Abstractions;
using Xunit.Sdk;

namespace VisionStudio.TestSupport;

/// <summary>
/// xUnit discovery hook that removes tests requiring the Windows-only JLVision native runtime
/// on platforms where that runtime is unavailable. Tests stay in the assembly and continue to
/// run in full on Windows; only the Linux discovery pass consults the exclusion manifest.
/// </summary>
public sealed class JlVisionAwareTestFramework : XunitTestFramework
{
    public JlVisionAwareTestFramework(IMessageSink messageSink) : base(messageSink)
    {
    }

    protected override ITestFrameworkDiscoverer CreateDiscoverer(IAssemblyInfo assemblyInfo)
    {
        var baseline = (XunitTestFrameworkDiscoverer)base.CreateDiscoverer(assemblyInfo);
        return new JlVisionAwareDiscoverer(
            assemblyInfo,
            SourceInformationProvider,
            DiagnosticMessageSink,
            baseline.TestCollectionFactory);
    }

    private sealed class JlVisionAwareDiscoverer(
        IAssemblyInfo assemblyInfo,
        ISourceInformationProvider sourceProvider,
        IMessageSink diagnosticMessageSink,
        IXunitTestCollectionFactory collectionFactory)
        : XunitTestFrameworkDiscoverer(assemblyInfo, sourceProvider, diagnosticMessageSink, collectionFactory)
    {
        protected override bool FindTestsForMethod(
            ITestMethod testMethod,
            bool includeSourceInformation,
            IMessageBus messageBus,
            ITestFrameworkDiscoveryOptions discoveryOptions)
        {
            if (LinuxJlVisionExclusions.IsExcluded(testMethod))
                return true;
            var targetBus = LinuxJlVisionExclusions.HasActiveCaseExclusions
                ? new CaseFilteringMessageBus(messageBus)
                : messageBus;
            return base.FindTestsForMethod(testMethod, includeSourceInformation, targetBus, discoveryOptions);
        }

        private sealed class CaseFilteringMessageBus(IMessageBus inner) : IMessageBus
        {
            public bool QueueMessage(IMessageSinkMessage message)
            {
                if (message is ITestCaseDiscoveryMessage discovery &&
                    LinuxJlVisionExclusions.IsCaseExcluded(discovery.TestCase.DisplayName))
                    return true;
                return inner.QueueMessage(message);
            }

            public void Dispose()
            {
            }
        }
    }
}
