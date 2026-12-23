namespace Skanr.Conventions.Sample.Matching
{
    /// <summary>
    /// Represents a greeting resolved through the matching-interface convention.
    /// </summary>
    public interface IGreeting
    {
        /// <summary>Creates a greeting from the current assembly.</summary>
        /// <returns>The greeting text.</returns>
        string Greet();
    }

    /// <summary>
    /// Matches <see cref="IGreeting"/> because its interface name is "I" plus the class name.
    /// The scan rule registers it with a scoped lifetime.
    /// </summary>
    public sealed class Greeting : IGreeting
    {
        /// <inheritdoc />
        public string Greet()
        {
            return "Hello from the current assembly";
        }
    }
}

namespace Skanr.Conventions.Sample.AllInterfaces
{
    /// <summary>Provides a report through one of the interfaces on a scanned service.</summary>
    public interface IReportSource
    {
        /// <summary>Gets the current report.</summary>
        /// <returns>A short report message.</returns>
        string GetReport();
    }

    /// <summary>Provides health status through a second interface on the same implementation.</summary>
    public interface IHealthStatus
    {
        /// <summary>Gets the current health status.</summary>
        /// <returns>A short status message.</returns>
        string GetStatus();
    }

    /// <summary>
    /// Demonstrates registration against both <see cref="IReportSource"/> and
    /// <see cref="IHealthStatus"/> by the all-interfaces convention.
    /// </summary>
    public sealed class ReportSource : IReportSource, IHealthStatus
    {
        /// <inheritdoc />
        public string GetReport()
        {
            return "report ready";
        }

        /// <inheritdoc />
        public string GetStatus()
        {
            return "healthy";
        }
    }
}

namespace Skanr.Conventions.Sample.Self
{
    /// <summary>
    /// A concrete service registered as itself with a singleton lifetime.
    /// It does not need an interface to be discovered by the self convention.
    /// </summary>
    public sealed class Clock
    {
    }
}

namespace Skanr.Conventions.Sample.Plugins
{
    /// <summary>A service implemented by multiple plugins discovered by the same rule.</summary>
    public interface IPlugin
    {
        /// <summary>Gets the name displayed when the plugin is resolved.</summary>
        string Name { get; }
    }

    /// <summary>A plugin registered as <see cref="IPlugin"/> with a transient lifetime.</summary>
    public sealed class LoggingPlugin : IPlugin
    {
        /// <inheritdoc />
        public string Name => "logging";
    }

    /// <summary>A second <see cref="IPlugin"/> registration enabled by the scan rule.</summary>
    public sealed class MetricsPlugin : IPlugin
    {
        /// <inheritdoc />
        public string Name => "metrics";
    }
}

namespace Skanr.Conventions.Sample.Processors
{
    /// <summary>
    /// The base-class target for an all-types-of rule. The abstract base is not
    /// registered; its concrete descendants are registered as themselves.
    /// </summary>
    public abstract class Processor
    {
        /// <summary>Processes the sample input.</summary>
        /// <returns>A message identifying the processor.</returns>
        public abstract string Process();
    }

    /// <summary>A concrete descendant resolved directly as <see cref="JsonProcessor"/>.</summary>
    public sealed class JsonProcessor : Processor
    {
        /// <inheritdoc />
        public override string Process()
        {
            return "JSON processor resolved by its concrete type";
        }
    }
}

namespace Skanr.Conventions.Sample.Handlers
{
    /// <summary>A generic service contract used to discover closed implementations.</summary>
    /// <typeparam name="T">The type of message handled.</typeparam>
    public interface IHandler<T>
    {
        /// <summary>Handles a message.</summary>
        /// <param name="message">The message to handle.</param>
        /// <returns>A description of the result.</returns>
        string Handle(T message);
    }

    /// <summary>A message handled by the sample order handler.</summary>
    /// <param name="Number">The order identifier.</param>
    public sealed record Order(string Number);

    /// <summary>
    /// Closes <see cref="IHandler{T}"/> over <see cref="Order"/>, so the rule
    /// registers it as <see cref="IHandler{T}"/> of <see cref="Order"/>.
    /// </summary>
    public sealed class OrderHandler : IHandler<Order>
    {
        /// <inheritdoc />
        public string Handle(Order message)
        {
            return $"handled order {message.Number}";
        }
    }
}
