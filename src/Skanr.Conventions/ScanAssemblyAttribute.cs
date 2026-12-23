using System;

namespace Skanr.Conventions
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class ScanAssemblyAttribute(Type markerType) : Attribute
    {
        public Type MarkerType { get; } = markerType;
    }
}
