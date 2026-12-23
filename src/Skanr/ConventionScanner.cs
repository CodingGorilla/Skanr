using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Skanr
{
    public partial class ServiceRegistrationGenerator
    {
        private enum ConventionKind
        {
            MatchingInterface,
            AllInterfaces,
            Self,
            AllTypesOf,
            ImplementationsClosing
        }

        private sealed class ScanRule(
            ConventionKind convention,
            string lifetime,
            INamedTypeSymbol? serviceType,
            string? targetNamespace,
            bool allowMultipleRegistrations,
            ImmutableArray<IAssemblySymbol> assemblies,
            Location location)
        {
            public ConventionKind Convention { get; } = convention;
            public string Lifetime { get; } = lifetime;
            public INamedTypeSymbol? ServiceType { get; } = serviceType;
            public string? Namespace { get; } = targetNamespace;
            public bool AllowMultipleRegistrations { get; } = allowMultipleRegistrations;
            public ImmutableArray<IAssemblySymbol> Assemblies { get; } = assemblies;
            public Location Location { get; } = location;
        }

        private static void AddConventionRegistrations(
            Compilation compilation,
            SourceProductionContext context,
            List<PendingRegistration> registrations)
        {
            var scanAttribute = compilation.GetTypeByMetadataName("Skanr.Conventions.ScanServicesAttribute");
            if(scanAttribute == null)
            {
                return;
            }

            var attributes = compilation.Assembly.GetAttributes()
                .Where(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, scanAttribute))
                .ToArray();
            if(attributes.Length == 0)
            {
                return;
            }

            var sharedAssemblies = GetSharedScanAssemblies(compilation, context);
            var ignoredInterfaces = GetIgnoredConventionInterfaces(compilation);
            var explicitRegistrations = registrations.ToArray();
            var scannedRegistrations = new Dictionary<INamedTypeSymbol, List<(PendingRegistration Registration, ScanRule Rule)>>(SymbolEqualityComparer.Default);
            var typesByAssembly = new Dictionary<IAssemblySymbol, ImmutableArray<INamedTypeSymbol>>(SymbolEqualityComparer.Default);

            foreach(var attribute in attributes)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if(!TryParseScanRule(compilation, context, attribute, sharedAssemblies, out var rule))
                {
                    continue;
                }

                foreach(var assembly in rule.Assemblies)
                {
                    if(!typesByAssembly.TryGetValue(assembly, out var types))
                    {
                        var builder = ImmutableArray.CreateBuilder<INamedTypeSymbol>();
                        CollectTypes(assembly.GlobalNamespace, builder, context);
                        types = builder.ToImmutable();
                        typesByAssembly.Add(assembly, types);
                    }

                    foreach(var implementation in types)
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        if(implementation.IsAbstract || implementation.IsStatic ||
                           IsFileLocalOrNestedInFileLocalType(implementation) ||
                           !compilation.IsSymbolAccessibleWithin(implementation, compilation.Assembly) ||
                           !IsInScanNamespace(implementation, rule.Namespace))
                        {
                            continue;
                        }

                        foreach(var service in GetConventionServices(implementation, rule, ignoredInterfaces))
                        {
                            if(!compilation.IsSymbolAccessibleWithin(service, compilation.Assembly) || ContainsFileLocalType(service))
                            {
                                ReportScanDiagnostic(context, "SG008", "Inaccessible interface",
                                    "Cannot register interface '{0}' for implementation '{1}' because it is not accessible to generated code.",
                                    rule.Location, service.ToDisplayString(), implementation.ToDisplayString());
                                continue;
                            }

                            if(!TryGetOpenGenericRegistration(service, implementation, out var isOpenGeneric))
                            {
                                ReportScanDiagnostic(context, "SG007", "Unsupported generic registration",
                                    "Cannot register service '{0}' with implementation '{1}': unsupported open generic mapping. Generic parameters must match in order, and neither type may be nested in a generic type.",
                                    rule.Location, service.ToDisplayString(), implementation.ToDisplayString());
                                continue;
                            }

                            var serviceKey = isOpenGeneric ? service.OriginalDefinition : service;
                            if(explicitRegistrations.Any(existing => SymbolEqualityComparer.Default.Equals(
                                existing.IsOpenGeneric ? existing.ServiceType.OriginalDefinition : existing.ServiceType, serviceKey)))
                            {
                                ReportScanConflict(context, rule, service, implementation, "it conflicts with an explicit registration");
                                continue;
                            }

                            if(scannedRegistrations.TryGetValue(serviceKey, out var existingRegistrations))
                            {
                                if(existingRegistrations.Any(existing => SymbolEqualityComparer.Default.Equals(existing.Registration.ImplementationType, implementation)))
                                {
                                    ReportScanConflict(context, rule, service, implementation, "the same service and implementation have already been registered");
                                    continue;
                                }

                                if(!rule.AllowMultipleRegistrations || existingRegistrations.Any(existing => !existing.Rule.AllowMultipleRegistrations))
                                {
                                    ReportScanConflict(context, rule, service, implementation, "all matching rules must allow multiple registrations");
                                    continue;
                                }
                            }
                            else
                            {
                                existingRegistrations = new();
                                scannedRegistrations.Add(serviceKey, existingRegistrations);
                            }

                            var registration = new PendingRegistration(implementation.Name, null, service, implementation, rule.Lifetime, isOpenGeneric);
                            registrations.Add(registration);
                            existingRegistrations.Add((registration, rule));
                        }
                    }
                }
            }
        }

        private static HashSet<INamedTypeSymbol> GetIgnoredConventionInterfaces(Compilation compilation)
        {
            string[] names =
            [
                "System.IDisposable",
                "System.IAsyncDisposable",
                "System.Collections.IEnumerable",
                "System.Collections.IEnumerator",
                "System.Collections.Generic.IEnumerable`1",
                "System.Collections.Generic.IEnumerator`1",
                "System.Collections.Generic.IAsyncEnumerable`1",
                "System.Collections.Generic.IAsyncEnumerator`1",
                "System.IComparable",
                "System.IComparable`1",
                "System.IEquatable`1"
            ];
            var interfaces = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach(var name in names)
            {
                if(compilation.GetTypeByMetadataName(name) is { } symbol)
                {
                    interfaces.Add(symbol);
                }
            }

            return interfaces;
        }

        private static ImmutableArray<IAssemblySymbol> GetSharedScanAssemblies(Compilation compilation, SourceProductionContext context)
        {
            var scanAssemblyAttribute = compilation.GetTypeByMetadataName("Skanr.Conventions.ScanAssemblyAttribute");
            if(scanAssemblyAttribute == null)
            {
                return ImmutableArray<IAssemblySymbol>.Empty;
            }

            var assemblies = ImmutableArray.CreateBuilder<IAssemblySymbol>();
            var seenAssemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
            foreach(var attribute in compilation.Assembly.GetAttributes())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if(!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, scanAssemblyAttribute))
                {
                    continue;
                }

                if(attribute.ConstructorArguments.Length != 1 ||
                   attribute.ConstructorArguments[0].Value is not INamedTypeSymbol markerType ||
                   markerType.ContainingAssembly == null)
                {
                    var location = attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? Location.None;
                    ReportInvalidScanRule(context, location, "ScanAssembly must contain a valid marker type");
                    continue;
                }

                if(seenAssemblies.Add(markerType.ContainingAssembly))
                {
                    assemblies.Add(markerType.ContainingAssembly);
                }
            }

            return assemblies.ToImmutable();
        }

        private static bool TryParseScanRule(
            Compilation compilation,
            SourceProductionContext context,
            AttributeData attribute,
            ImmutableArray<IAssemblySymbol> sharedAssemblies,
            out ScanRule rule)
        {
            rule = null!;
            var location = attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? Location.None;
            var arguments = attribute.ConstructorArguments;
            if(arguments.Length < 2 || arguments[0].Value is not int conventionValue ||
               !Enum.IsDefined(typeof(ConventionKind), conventionValue))
            {
                ReportInvalidScanRule(context, location, "the convention is invalid");
                return false;
            }

            var lifetime = arguments[1].Value switch
            {
                0 => "Singleton",
                1 => "Scoped",
                2 => "Transient",
                _ => null
            };
            if(lifetime == null)
            {
                ReportInvalidScanRule(context, location, "the service lifetime is invalid");
                return false;
            }

            var convention = (ConventionKind)conventionValue;
            if(arguments.Length > 2 && !arguments[2].IsNull && arguments[2].Value is not INamedTypeSymbol)
            {
                ReportInvalidScanRule(context, location, "the service type must be a named type");
                return false;
            }
            var serviceType = arguments.Length > 2 ? arguments[2].Value as INamedTypeSymbol : null;
            if(convention == ConventionKind.AllTypesOf)
            {
                if(serviceType == null || serviceType.IsUnboundGenericType ||
                   serviceType.TypeKind is not (TypeKind.Class or TypeKind.Interface))
                {
                    ReportInvalidScanRule(context, location, "AllTypesOf requires a closed class or interface type");
                    return false;
                }
            }
            else if(convention == ConventionKind.ImplementationsClosing)
            {
                if(serviceType == null || serviceType.TypeKind != TypeKind.Interface || !serviceType.IsUnboundGenericType)
                {
                    ReportInvalidScanRule(context, location, "ImplementationsClosing requires an open generic interface type");
                    return false;
                }
            }
            else if(serviceType != null)
            {
                ReportInvalidScanRule(context, location, "this convention does not accept a service type");
                return false;
            }

            string? targetNamespace = null;
            var allowMultiple = false;
            var assemblies = ImmutableArray.CreateBuilder<IAssemblySymbol>();
            var seenAssemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
            var hasAssemblyOverride = false;
            assemblies.Add(compilation.Assembly);
            seenAssemblies.Add(compilation.Assembly);

            foreach(var argument in attribute.NamedArguments)
            {
                switch(argument.Key)
                {
                    case "Namespace":
                        targetNamespace = argument.Value.Value as string;
                        if(targetNamespace != null && string.IsNullOrWhiteSpace(targetNamespace))
                        {
                            ReportInvalidScanRule(context, location, "the namespace filter cannot be empty or whitespace");
                            return false;
                        }
                        break;

                    case "AllowMultipleRegistrations":
                        if(argument.Value.Value is not bool allow)
                        {
                            ReportInvalidScanRule(context, location, "AllowMultipleRegistrations must be a Boolean");
                            return false;
                        }
                        allowMultiple = allow;
                        break;

                    case "Assemblies":
                        if(argument.Value.IsNull || argument.Value.Kind != TypedConstantKind.Array)
                        {
                            ReportInvalidScanRule(context, location, "Assemblies must contain valid marker types");
                            return false;
                        }
                        hasAssemblyOverride = argument.Value.Values.Length > 0;
                        foreach(var marker in argument.Value.Values)
                        {
                            if(marker.Value is not INamedTypeSymbol markerType || markerType.ContainingAssembly == null)
                            {
                                ReportInvalidScanRule(context, location, "Assemblies must contain valid marker types");
                                return false;
                            }
                            if(seenAssemblies.Add(markerType.ContainingAssembly))
                            {
                                assemblies.Add(markerType.ContainingAssembly);
                            }
                        }
                        break;
                }
            }

            if(!hasAssemblyOverride)
            {
                foreach(var assembly in sharedAssemblies)
                {
                    if(seenAssemblies.Add(assembly))
                    {
                        assemblies.Add(assembly);
                    }
                }
            }

            rule = new ScanRule(convention, lifetime, serviceType, targetNamespace, allowMultiple, assemblies.ToImmutable(), location);
            return true;
        }

        private static void CollectTypes(INamespaceSymbol namespaceSymbol, ImmutableArray<INamedTypeSymbol>.Builder types, SourceProductionContext context)
        {
            foreach(var member in namespaceSymbol.GetMembers())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if(member is INamespaceSymbol nestedNamespace)
                {
                    CollectTypes(nestedNamespace, types, context);
                }
                else if(member is INamedTypeSymbol type)
                {
                    CollectTypes(type, types, context);
                }
            }
        }

        private static void CollectTypes(INamedTypeSymbol type, ImmutableArray<INamedTypeSymbol>.Builder types, SourceProductionContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if(type.TypeKind == TypeKind.Class && !type.IsImplicitlyDeclared)
            {
                types.Add(type);
            }

            foreach(var nested in type.GetTypeMembers())
            {
                CollectTypes(nested, types, context);
            }
        }

        private static bool IsInScanNamespace(INamedTypeSymbol type, string? targetNamespace)
        {
            if(targetNamespace == null)
            {
                return true;
            }

            var actualNamespace = type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString();
            return actualNamespace.Equals(targetNamespace, StringComparison.Ordinal) ||
                   actualNamespace.StartsWith(targetNamespace + ".", StringComparison.Ordinal);
        }

        private static IEnumerable<INamedTypeSymbol> GetConventionServices(
            INamedTypeSymbol implementation, ScanRule rule, HashSet<INamedTypeSymbol> ignoredInterfaces)
        {
            switch(rule.Convention)
            {
                case ConventionKind.Self:
                    yield return implementation;
                    break;

                case ConventionKind.MatchingInterface:
                case ConventionKind.AllInterfaces:
                    foreach(var service in implementation.AllInterfaces)
                    {
                        if(!ignoredInterfaces.Contains(service.OriginalDefinition) &&
                           (rule.Convention == ConventionKind.AllInterfaces ||
                            service.Name == "I" + implementation.Name))
                        {
                            yield return service;
                        }
                    }
                    break;

                case ConventionKind.AllTypesOf:
                    if(rule.ServiceType!.TypeKind == TypeKind.Interface)
                    {
                        if(implementation.AllInterfaces.Any(service => SymbolEqualityComparer.Default.Equals(service, rule.ServiceType)))
                        {
                            yield return rule.ServiceType;
                        }
                    }
                    else
                    {
                        for(var current = implementation; current != null; current = current.BaseType)
                        {
                            if(SymbolEqualityComparer.Default.Equals(current, rule.ServiceType))
                            {
                                yield return implementation;
                                break;
                            }
                        }
                    }
                    break;

                case ConventionKind.ImplementationsClosing:
                    foreach(var service in implementation.AllInterfaces)
                    {
                        if(SymbolEqualityComparer.Default.Equals(service.OriginalDefinition, rule.ServiceType!.OriginalDefinition) &&
                           !ContainsTypeParameter(service))
                        {
                            yield return service;
                        }
                    }
                    break;
            }
        }

        private static bool ContainsTypeParameter(ITypeSymbol type)
        {
            return type switch
            {
                ITypeParameterSymbol => true,
                IArrayTypeSymbol array => ContainsTypeParameter(array.ElementType),
                IPointerTypeSymbol pointer => ContainsTypeParameter(pointer.PointedAtType),
                INamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameter) ||
                                           named.ContainingType != null && ContainsTypeParameter(named.ContainingType),
                _ => false
            };
        }

        private static bool ContainsFileLocalType(ITypeSymbol type)
        {
            return type switch
            {
                IArrayTypeSymbol array => ContainsFileLocalType(array.ElementType),
                IPointerTypeSymbol pointer => ContainsFileLocalType(pointer.PointedAtType),
                INamedTypeSymbol named => IsFileLocalOrNestedInFileLocalType(named) ||
                                           named.TypeArguments.Any(ContainsFileLocalType),
                _ => false
            };
        }

        private static void ReportInvalidScanRule(SourceProductionContext context, Location location, string reason)
        {
            ReportScanDiagnostic(context, "SG010", "Invalid scan rule", "Invalid scan rule: {0}.", location, reason);
        }

        private static void ReportScanConflict(SourceProductionContext context, ScanRule rule, INamedTypeSymbol service, INamedTypeSymbol implementation, string reason)
        {
            ReportScanDiagnostic(context, "SG011", "Conflicting scan registration",
                "Cannot register service '{0}' with implementation '{1}': {2}.",
                rule.Location, service.ToDisplayString(), implementation.ToDisplayString(), reason);
        }

        private static void ReportScanDiagnostic(SourceProductionContext context, string id, string title, string message, Location location, params object[] arguments)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor(id, title, message, "Skanr", DiagnosticSeverity.Error, true),
                location, arguments));
        }
    }
}
