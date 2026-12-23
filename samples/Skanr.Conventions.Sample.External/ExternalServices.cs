namespace Skanr.Conventions.Sample.External
{
    /// <summary>
    /// Identifies this referenced assembly for the sample's shared scan list.
    /// The marker itself is static and is not registered as a service.
    /// </summary>
    public static class AssemblyMarker
    {
    }
}

namespace Skanr.Conventions.Sample.Matching
{
    /// <summary>A greeting contract declared in the referenced assembly.</summary>
    public interface IExternalGreeting
    {
        /// <summary>Creates a greeting from the referenced assembly.</summary>
        /// <returns>The greeting text.</returns>
        string Greet();
    }

    /// <summary>
    /// Demonstrates that matching-interface scanning discovers services in a shared assembly.
    /// </summary>
    public sealed class ExternalGreeting : IExternalGreeting
    {
        /// <inheritdoc />
        public string Greet()
        {
            return "Hello from the referenced assembly";
        }
    }
}

namespace Skanr.Conventions.Sample.Self
{
    /// <summary>
    /// A service that would match the self rule's namespace, but is excluded because
    /// that rule overrides the shared assembly list with the current assembly only.
    /// </summary>
    public sealed class ExternalOnlyService
    {
    }
}
