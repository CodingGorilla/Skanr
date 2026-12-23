using System;
using Microsoft.Extensions.DependencyInjection;

namespace Skanr.Conventions
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class ScanServicesAttribute(
        ScanConvention convention,
        ServiceLifetime lifetime,
        Type? serviceType = null) : Attribute
    {
        public ScanConvention Convention { get; } = convention;

        public ServiceLifetime Lifetime { get; } = lifetime;

        public Type? ServiceType { get; } = serviceType;

        public string? Namespace { get; set; }

        public Type[] Assemblies { get; set; } = [];

        public bool AllowMultipleRegistrations { get; set; }
    }
}
