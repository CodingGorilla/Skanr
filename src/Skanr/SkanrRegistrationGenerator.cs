using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Immutable;
using Skanr.Attributes;

namespace Skanr
{
    [Generator]
    public partial class ServiceRegistrationGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var classDeclarations = context.SyntaxProvider
                                           .CreateSyntaxProvider(
                                               predicate:static (s, _) => s is TypeDeclarationSyntax { AttributeLists.Count: > 0 } type &&
                                                   (type is ClassDeclarationSyntax ||
                                                    type is RecordDeclarationSyntax record && !record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword)),
                                               transform:static (ctx, _) => (TypeDeclarationSyntax)ctx.Node)
                                           .WithTrackingName("AttributedTypeDeclarations");

            var compilationAndClasses = context.CompilationProvider.Combine(classDeclarations.Collect());

            context.RegisterSourceOutput(compilationAndClasses, (spc, source) => Execute(source.Left, source.Right, spc));
        }

        private static void Execute(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> classDeclarations, SourceProductionContext context)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "SG001", "Generator Started", "Starting ServiceRegistrationGenerator",
                    "Debug", DiagnosticSeverity.Info, true),
                Location.None));

            var registrations = new List<PendingRegistration>();

            // Get the InjectableAttribute symbol for inheritance checking
            var injectableAttributeSymbol = compilation.GetTypeByMetadataName("Skanr.Attributes.InjectableAttribute");
            if(injectableAttributeSymbol == null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "SG005", "InjectableAttribute not found", "InjectableAttribute not found",
                        "Debug", DiagnosticSeverity.Error, true),
                    Location.None));
                return; // Exit if base attribute not found
            }

            var processedSymbols = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach(var classDecl in classDeclarations)
            {
                var semanticModel = compilation.GetSemanticModel(classDecl.SyntaxTree);
                if(semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol || !processedSymbols.Add(symbol))
                    continue;

                // Find any attribute that inherits from InjectableAttribute
                var attributes = symbol.GetAttributes();

                context.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "SG100", "Found symbol", $"Found: {string.Join(",", attributes)} on {symbol.Name}",
                        "Debug", DiagnosticSeverity.Info, true),
                    Location.None));
                var injectableAttrs = attributes.Where(a => IsSameOrDerivedFrom(a.AttributeClass, injectableAttributeSymbol));

                foreach(var injectableAttr in injectableAttrs)
                {
                    if(injectableAttr?.AttributeClass != null)
                    {
                        if(!IsSupportedAttribute(compilation, injectableAttr.AttributeClass))
                        {
                            var location = injectableAttr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                                           ?? classDecl.GetLocation();
                            context.ReportDiagnostic(Diagnostic.Create(
                                new DiagnosticDescriptor(
                                    "SG006", "Unsupported injectable attribute",
                                    "Attribute '{0}' is not supported. Use InjectableAttribute, SingletonServiceAttribute, ScopedServiceAttribute, or TransientServiceAttribute instead.",
                                    "Skanr", DiagnosticSeverity.Error, true),
                                location, injectableAttr.AttributeClass.ToDisplayString()));
                            continue;
                        }

                        var implementationIssue = symbol.IsStatic
                            ? "it is static"
                            : symbol.IsAbstract
                                ? "it is abstract"
                                : !compilation.IsSymbolAccessibleWithin(symbol, compilation.Assembly) || IsFileLocalOrNestedInFileLocalType(symbol)
                                    ? "it is not accessible to generated code"
                                    : null;
                        if(implementationIssue != null)
                        {
                            var location = injectableAttr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                                           ?? classDecl.GetLocation();
                            context.ReportDiagnostic(Diagnostic.Create(
                                new DiagnosticDescriptor(
                                    "SG009", "Invalid service implementation",
                                    "Cannot register implementation '{0}': {1}.",
                                    "Skanr", DiagnosticSeverity.Error, true),
                                location, symbol.ToDisplayString(), implementationIssue));
                            continue;
                        }

                        context.ReportDiagnostic(Diagnostic.Create(
                            new DiagnosticDescriptor(
                                "SG002", "Found injectable service", $"Found {injectableAttr.AttributeClass.Name} on {symbol.Name}",
                                "Debug", DiagnosticSeverity.Info, true),
                            Location.None));

                        var (lifetime, mode, specifiedInterfaces, ppLabel) = GetMetadataFromAttribute(injectableAttr);

                        var groupName = symbol.Name;

                        void addRegistration(INamedTypeSymbol serviceType)
                        {
                            if(mode == "AllInterfaces" && !compilation.IsSymbolAccessibleWithin(serviceType, compilation.Assembly))
                            {
                                var location = injectableAttr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                                               ?? classDecl.GetLocation();
                                context.ReportDiagnostic(Diagnostic.Create(
                                    new DiagnosticDescriptor(
                                        "SG008", "Inaccessible interface",
                                        "Cannot register interface '{0}' for implementation '{1}' because it is not accessible to generated code.",
                                        "Skanr", DiagnosticSeverity.Error, true),
                                    location, serviceType.ToDisplayString(), symbol.ToDisplayString()));
                                return;
                            }

                            if(!TryGetOpenGenericRegistration(serviceType, symbol, out var isOpenGeneric))
                            {
                                var location = injectableAttr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                                               ?? classDecl.GetLocation();
                                context.ReportDiagnostic(Diagnostic.Create(
                                    new DiagnosticDescriptor(
                                        "SG007", "Unsupported generic registration",
                                        "Cannot register service '{0}' with implementation '{1}': unsupported open generic mapping. Generic parameters must match in order, and neither type may be nested in a generic type.",
                                        "Skanr", DiagnosticSeverity.Error, true),
                                    location, serviceType.ToDisplayString(), symbol.ToDisplayString()));
                                return;
                            }

                            registrations.Add(new(groupName, ppLabel, serviceType, symbol, lifetime, isOpenGeneric));
                        }

                        // Handle registration based on mode
                        switch(mode)
                        {
                            case "Instance":
                                addRegistration(symbol);
                                break;

                            case "AllInterfaces":
                                var hasInterfaces = false;
                                foreach(var iface in symbol.AllInterfaces)
                                {
                                    if(IsImplicitRecordEquatable(compilation, symbol, iface))
                                    {
                                        continue;
                                    }

                                    hasInterfaces = true;
                                    addRegistration(iface);
                                }

                                if(!hasInterfaces)
                                {
                                    addRegistration(symbol);
                                }

                                break;

                            case "FirstInterface":
                            case "Auto":
                                var firstInterface = symbol.Interfaces.FirstOrDefault(iface => !IsImplicitRecordEquatable(compilation, symbol, iface));
                                addRegistration(firstInterface ?? symbol);
                                break;

                            case "Manual" when specifiedInterfaces.Length > 0:
                                foreach(var iface in specifiedInterfaces)
                                {
                                    addRegistration(iface);
                                }

                                break;

                            case "Manual": // If no interfaces specified, fall back to instance
                            default:
                                addRegistration(symbol);
                                break;
                        }
                    }
                }
            }

            AddConventionRegistrations(compilation, context, registrations);

            if(!registrations.Any())
            {
                // Create a diagnostic message if no registrations were found and stop
                context.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "SG300", "No registrations found", "No registrations found",
                        "Debug", DiagnosticSeverity.Warning, true),
                    Location.None));
                return;
            }

            // Generate the source code
            var cg = new CodeGenerator(compilation.AssemblyName ?? "Skanr.Registrations");
            cg.AddPendingRegistrations(registrations);
            var code = cg.ToString();

            context.AddSource("SkanrRegistrations.g.cs", SourceText.From(code, Encoding.UTF8));
        }

        private static bool IsFileLocalOrNestedInFileLocalType(INamedTypeSymbol symbol)
        {
            for(var current = symbol; current != null; current = current.ContainingType)
            {
                if(current.IsFileLocal)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetOpenGenericRegistration(INamedTypeSymbol serviceType, INamedTypeSymbol implementationType, out bool isOpenGeneric)
        {
            isOpenGeneric = false;

            if(implementationType.ContainingType?.IsGenericType == true)
            {
                return false;
            }

            if(implementationType.Arity == 0)
            {
                return !serviceType.IsUnboundGenericType;
            }

            if(SymbolEqualityComparer.Default.Equals(serviceType, implementationType))
            {
                isOpenGeneric = true;
                return true;
            }

            if(serviceType.TypeKind != TypeKind.Interface ||
               serviceType.Arity != implementationType.Arity ||
               serviceType.ContainingType?.IsGenericType == true)
            {
                return false;
            }

            var implementedInterface = serviceType.IsUnboundGenericType
                ? implementationType.AllInterfaces.FirstOrDefault(iface =>
                    SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, serviceType.OriginalDefinition) &&
                    HasMatchingTypeParameters(iface, implementationType))
                : serviceType;

            if(implementedInterface == null || !HasMatchingTypeParameters(implementedInterface, implementationType))
            {
                return false;
            }

            isOpenGeneric = true;
            return true;
        }

        private static bool HasMatchingTypeParameters(INamedTypeSymbol serviceType, INamedTypeSymbol implementationType)
        {
            return serviceType.TypeArguments.Length == implementationType.TypeParameters.Length &&
                   serviceType.TypeArguments.Zip(implementationType.TypeParameters,
                       (argument, parameter) => SymbolEqualityComparer.Default.Equals(argument, parameter)).All(match => match);
        }

        private static bool IsSupportedAttribute(Compilation compilation, INamedTypeSymbol attributeClass)
        {
            return attributeClass.Name is nameof(InjectableAttribute) or nameof(SingletonServiceAttribute) or
                       nameof(ScopedServiceAttribute) or nameof(TransientServiceAttribute) &&
                   SymbolEqualityComparer.Default.Equals(
                       attributeClass, compilation.GetTypeByMetadataName($"Skanr.Attributes.{attributeClass.Name}"));
        }

        private static bool IsImplicitRecordEquatable(Compilation compilation, INamedTypeSymbol symbol, INamedTypeSymbol iface)
        {
            if(!symbol.IsRecord ||
               !SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, compilation.GetTypeByMetadataName("System.IEquatable`1")))
            {
                return false;
            }

            var recordType = symbol;
            while(recordType != null && !SymbolEqualityComparer.Default.Equals(iface.TypeArguments[0], recordType))
            {
                recordType = recordType.BaseType;
            }

            if(recordType == null || !recordType.IsRecord || recordType.DeclaringSyntaxReferences.IsEmpty)
            {
                return false;
            }

            // Compare constructed interfaces to their definitions when inspecting generic record declarations.
            for(var current = symbol; current != null && current.IsRecord; current = current.BaseType)
            {
                var definitionInterfaces = current.OriginalDefinition.Interfaces;
                for(var i = 0; i < current.Interfaces.Length; i++)
                {
                    if(!SymbolEqualityComparer.Default.Equals(current.Interfaces[i], iface))
                    {
                        continue;
                    }

                    var definitionInterface = definitionInterfaces[i];
                    if(current.OriginalDefinition.DeclaringSyntaxReferences.Any(reference =>
                        reference.GetSyntax() is RecordDeclarationSyntax { BaseList: { } baseList } &&
                        baseList.Types.Any(baseType =>
                            SymbolEqualityComparer.Default.Equals(
                                compilation.GetSemanticModel(baseType.SyntaxTree).GetTypeInfo(baseType.Type).Type, definitionInterface))))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static (string lifetime, string mode, INamedTypeSymbol[] interfaces, string? preprocessorLabel) GetMetadataFromAttribute(
            AttributeData attributeData)
        {
            string lifetime;
            var mode = "Auto";
            INamedTypeSymbol[] interfaces = [];
            string preprocessorLabel = null;

            var constructorArgs = attributeData.ConstructorArguments;

            // Parse meta data based on attribute name
            if(attributeData.AttributeClass?.Name == nameof(InjectableAttribute))
                parseInjectableAttribute();
            else if(attributeData.AttributeClass?.Name == nameof(TransientServiceAttribute))
                parseTransientAttribute();
            else if(attributeData.AttributeClass?.Name == nameof(ScopedServiceAttribute))
                parseScopedAttribute();
            else if(attributeData.AttributeClass?.Name == nameof(SingletonServiceAttribute))
                parseSingletonAttribute();
            else
                throw new Exception($"Invalid attribute: ${attributeData.AttributeClass?.Name ?? "Unknown"}");

            // Check for preprocessor label
            var ppLabelArg = attributeData.NamedArguments.FirstOrDefault(na => na.Key.Equals(nameof(InjectableAttribute.PreprocessorLabel)));
            {
                if(ppLabelArg.Value.Value is string label && !string.IsNullOrWhiteSpace(label))
                    preprocessorLabel = ppLabelArg.Value.Value.ToString();
            }

            return (lifetime, mode, interfaces, preprocessorLabel);

            // Helper methods
            void parseInjectableAttribute()
            {
                // Get positional arguments
                lifetime = constructorArgs[0].Value?.ToString() switch
                {
                    "0" => "Singleton",
                    "1" => "Scoped",
                    "2" => "Transient",
                    _ => "Transient"
                };

                if(constructorArgs.Length > 1)
                {
                    mode = constructorArgs[1].Value?.ToString() switch
                    {
                        "0" => "Auto",
                        "1" => "FirstInterface",
                        "2" => "AllInterfaces",
                        "3" => "Instance",
                        "4" => "Manual",
                        _ => "Auto"
                    };
                }

                if(constructorArgs.Length > 2)
                {
                    interfaces = constructorArgs[2].Values
                                                   .Select(v => v.Value as INamedTypeSymbol)
                                                   .Where(i => i != null)
                                                   .ToArray()!;
                }

                checkNamedArgs();
            }

            void parseTransientAttribute()
            {
                lifetime = "Transient";

                // Check positional arguments
                if(constructorArgs.Length > 0)
                {
                    mode = constructorArgs[0].Value?.ToString() switch
                    {
                        "0" => "Auto",
                        "1" => "FirstInterface",
                        "2" => "AllInterfaces",
                        "3" => "Instance",
                        "4" => "Manual",
                        _ => "Auto"
                    };
                }

                if(constructorArgs.Length > 1)
                {
                    interfaces = constructorArgs[1].Values
                                                   .Select(v => v.Value as INamedTypeSymbol)
                                                   .Where(i => i != null)
                                                   .ToArray()!;
                }

                checkNamedArgs();
            }

            void parseScopedAttribute()
            {
                lifetime = "Scoped";

                // Check positional arguments
                if(constructorArgs.Length > 0)
                {
                    mode = constructorArgs[0].Value?.ToString() switch
                    {
                        "0" => "Auto",
                        "1" => "FirstInterface",
                        "2" => "AllInterfaces",
                        "3" => "Instance",
                        "4" => "Manual",
                        _ => "Auto"
                    };
                }

                if(constructorArgs.Length > 1)
                {
                    interfaces = constructorArgs[1].Values
                                                   .Select(v => v.Value as INamedTypeSymbol)
                                                   .Where(i => i != null)
                                                   .ToArray()!;
                }

                checkNamedArgs();
            }

            void parseSingletonAttribute()
            {
                lifetime = "Singleton";

                // Check positional arguments
                if(constructorArgs.Length > 0)
                {
                    mode = constructorArgs[0].Value?.ToString() switch
                    {
                        "0" => "Auto",
                        "1" => "FirstInterface",
                        "2" => "AllInterfaces",
                        "3" => "Instance",
                        "4" => "Manual",
                        _ => "Auto"
                    };
                }

                if(constructorArgs.Length > 1)
                {
                    interfaces = constructorArgs[1].Values
                                                   .Select(v => v.Value as INamedTypeSymbol)
                                                   .Where(i => i != null)
                                                   .ToArray()!;
                }

                checkNamedArgs();
            }

            void checkNamedArgs()
            {
                // Look for named arguments
                foreach(var namedArg in attributeData.NamedArguments)
                {
                    switch(namedArg.Key)
                    {
                        case "lifetime":
                            lifetime = namedArg.Value.Value?.ToString() switch
                            {
                                "0" => "Singleton",
                                "1" => "Scoped",
                                "2" => "Transient",
                                _ => "Transient"
                            };
                            break;
                        case "mode":
                            mode = namedArg.Value.Value?.ToString() switch
                            {
                                "0" => "Auto",
                                "1" => "FirstInterface",
                                "2" => "AllInterfaces",
                                "3" => "Instance",
                                "4" => "Manual",
                                _ => "Auto"
                            };
                            break;
                        case "interfaces":
                            interfaces = namedArg.Value.Values
                                                 .Select(v => v.Value as INamedTypeSymbol)
                                                 .Where(i => i != null)
                                                 .ToArray()!;
                            break;
                    }
                }
            }
        }

        private static bool IsSameOrDerivedFrom(INamedTypeSymbol? symbol, INamedTypeSymbol potentialBase)
        {
            if(symbol == null)
                return false;

            if(SymbolEqualityComparer.Default.Equals(symbol, potentialBase))
                return true;

            var current = symbol.BaseType;
            while(current != null)
            {
                if(SymbolEqualityComparer.Default.Equals(current, potentialBase))
                    return true;
                current = current.BaseType;
            }

            return false;
        }
    }

    internal record struct PendingRegistration(
        string GroupName,
        string? PreprocessorLabel,
        INamedTypeSymbol ServiceType,
        INamedTypeSymbol ImplementationType,
        string Lifetime,
        bool IsOpenGeneric);
}