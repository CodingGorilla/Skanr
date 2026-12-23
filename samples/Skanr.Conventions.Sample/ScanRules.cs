using Microsoft.Extensions.DependencyInjection;
using Skanr.Conventions;
using Skanr.Conventions.Sample.Handlers;
using Skanr.Conventions.Sample.Plugins;
using Skanr.Conventions.Sample.Processors;

// Include this referenced assembly in every rule by default. The current assembly
// is always scanned, even when a rule supplies its own assembly list.
[assembly: ScanAssembly(typeof(Skanr.Conventions.Sample.External.AssemblyMarker))]

// Register classes against interfaces named "I" plus the class name.
// The namespace filter includes this namespace and its descendants.
[assembly: ScanServices(ScanConvention.MatchingInterface, ServiceLifetime.Scoped,
    Namespace = "Skanr.Conventions.Sample.Matching")]

// Register each class against all eligible interfaces it implements.
[assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped,
    Namespace = "Skanr.Conventions.Sample.AllInterfaces")]

// Register concrete classes as themselves. This rule's assembly list replaces
// the shared list, so only the current assembly is scanned for this rule.
[assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Singleton,
    Namespace = "Skanr.Conventions.Sample.Self",
    Assemblies = new[] { typeof(Skanr.Conventions.Sample.AssemblyMarker) })]

// Allow both plugin classes to be registered for IPlugin. When multiple rules
// target the same service, every participating rule must allow multiple registrations.
[assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Transient, typeof(IPlugin),
    Namespace = "Skanr.Conventions.Sample.Plugins", AllowMultipleRegistrations = true)]

// A class target registers matching descendants as their concrete types,
// rather than registering them against the base class.
[assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Transient, typeof(Processor),
    Namespace = "Skanr.Conventions.Sample.Processors")]

// Find implementations of closed forms of IHandler<T>, such as IHandler<Order>.
[assembly: ScanServices(ScanConvention.ImplementationsClosing, ServiceLifetime.Transient, typeof(IHandler<>),
    Namespace = "Skanr.Conventions.Sample.Handlers")]

namespace Skanr.Conventions.Sample
{
    /// <summary>
    /// Identifies the current assembly when a scan rule overrides the shared assembly list.
    /// </summary>
    public static class AssemblyMarker
    {
    }
}
