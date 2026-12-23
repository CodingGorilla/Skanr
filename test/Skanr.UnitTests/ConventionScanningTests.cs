using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Skanr.Attributes;
using Skanr.Conventions;

namespace Skanr.UnitTests;

public sealed class ConventionScanningTests
{
    [Theory]
    [InlineData("MatchingInterface", "services.AddScoped<global::ConventionTests.IFoo, global::ConventionTests.Foo>();")]
    [InlineData("AllInterfaces", "services.AddScoped<global::ConventionTests.IPrimary, global::ConventionTests.AllInterfaces>();")]
    [InlineData("Self", "services.AddScoped<global::ConventionTests.SelfService, global::ConventionTests.SelfService>();")]
    public void ScanServices_ConventionMapsExpectedServiceType(string convention, string expected)
    {
        var source = $@"
            using Skanr.Conventions;
            using Skanr.Attributes;
            using Microsoft.Extensions.DependencyInjection;

            [assembly: ScanServices(ScanConvention.{convention}, ServiceLifetime.Scoped{GetNamedProperties(convention)})]

            namespace ConventionTests
            {{
                public interface IFoo {{ }}
                public interface IPrimary {{ }}
                public interface ISecondary {{ }}
                public class BaseFoo : IFoo {{ }}
                public class Matching : BaseFoo {{ }}
                public class Foo : IFoo {{ }}
                public class AllInterfaces : IPrimary, ISecondary {{ }}
                public class SelfService {{ }}
            }}";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain(expected);
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_MatchingInterface_UsesInheritedEligibleInterfaces()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.MatchingInterface, ServiceLifetime.Transient)]
            namespace ConventionTests {
                public interface IFoo { }
                public interface IExtra { }
                public abstract class FooBase : IFoo { }
                public class Foo : FooBase, IExtra { }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddTransient<global::ConventionTests.IFoo, global::ConventionTests.Foo>();");
        result.GeneratedCode.ShouldNotContain("services.AddTransient<global::ConventionTests.IExtra, global::ConventionTests.Foo>();");
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("ConventionTests", "Exact")]
    [InlineData("ConventionTests.Child", "Descendant")]
    public void ScanServices_NamespaceFilterMatchesExactNamespaceAndDescendants(string namespaceFilter, string className)
    {
        var source = $@"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Singleton, Namespace = ""{namespaceFilter}"")]
            namespace ConventionTests {{
                public class Exact {{ }}
                namespace Child {{ public class Descendant {{ }} }}
                namespace Sibling {{ public class Outside {{ }} }}
            }}";

        var result = RunGenerator(source);

        var included = namespaceFilter == "ConventionTests"
            ? $"services.AddSingleton<global::ConventionTests.{className}, global::ConventionTests.{className}>();"
            : "services.AddSingleton<global::ConventionTests.Child.Descendant, global::ConventionTests.Child.Descendant>();";
        result.GeneratedCode.ShouldContain(included);
        if (namespaceFilter == "ConventionTests")
        {
            result.GeneratedCode.ShouldContain("services.AddSingleton<global::ConventionTests.Child.Descendant, global::ConventionTests.Child.Descendant>();");
        }
        else
        {
            result.GeneratedCode.ShouldNotContain("services.AddSingleton<global::ConventionTests.Exact, global::ConventionTests.Exact>();");
        }
    }

    [Fact]
    public void ScanServices_SelectedReferencedAssemblyIsScannedAndUnselectedReferenceIsIgnored()
    {
        var selected = CompileAssembly("SelectedAssembly", @"
            namespace SelectedTypes {
                public interface ISelected { }
                public class SelectedMarker { }
                public class SelectedService : ISelected { }
            }");
        var unselected = CompileAssembly("UnselectedAssembly", @"
            namespace UnselectedTypes {
                public interface IUnselected { }
                public class UnselectedMarker { }
                public class UnselectedService : IUnselected { }
            }");
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped,
                Assemblies = new[] { typeof(SelectedTypes.SelectedMarker) })]
            namespace ConventionTests { public class Consumer { } }";
        var result = RunGenerator(source, [selected.Reference, unselected.Reference]);

        result.GeneratedCode.ShouldContain("SelectedService");
        result.GeneratedCode.ShouldContain("ISelected");
        result.GeneratedCode.ShouldNotContain("UnselectedService");
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData(", Assemblies = new System.Type[] { }")]
    public void ScanServices_OmittedOrEmptyAssembliesUseSharedAssembliesForEveryRule(string assemblies)
    {
        var first = CompileAssembly("FirstSharedAssembly", @"
            namespace FirstShared {
                public class Marker { }
                public interface IFoo { }
                public class Foo : IFoo { }
            }");
        var second = CompileAssembly("SecondSharedAssembly", @"
            namespace SecondShared {
                public class Marker { }
                public interface IBar { }
                public class Bar : IBar { }
            }");
        var unselected = CompileAssembly("UnselectedAssembly", "namespace Unselected { public class Service { } }");
        var source = $@"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanAssembly(typeof(FirstShared.Marker))]
            [assembly: ScanAssembly(typeof(SecondShared.Marker))]
            [assembly: ScanServices(ScanConvention.MatchingInterface, ServiceLifetime.Scoped{assemblies})]
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Singleton{assemblies})]
            namespace ConventionTests {{
                public interface ILocal {{ }}
                public class Local : ILocal {{ }}
            }}";

        var result = RunGenerator(source, [first.Reference, second.Reference, unselected.Reference]);

        foreach (var name in new[] { "FirstShared.Foo", "SecondShared.Bar", "ConventionTests.Local" })
        {
            result.GeneratedCode.ShouldContain($"services.AddSingleton<global::{name}, global::{name}>();");
        }
        result.GeneratedCode.ShouldContain("services.AddScoped<global::FirstShared.IFoo, global::FirstShared.Foo>();");
        result.GeneratedCode.ShouldContain("services.AddScoped<global::SecondShared.IBar, global::SecondShared.Bar>();");
        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.ILocal, global::ConventionTests.Local>();");
        result.GeneratedCode.ShouldNotContain("Unselected.Service");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_NonemptyRuleAssembliesReplaceSharedAssemblies()
    {
        var shared = CompileAssembly("SharedAssembly", "namespace Shared { public class Marker { } public class Service { } }");
        var selected = CompileAssembly("SelectedAssembly", "namespace Selected { public class Marker { } public class Service { } }");
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanAssembly(typeof(Shared.Marker))]
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Scoped,
                Assemblies = new[] { typeof(Selected.Marker) })]
            namespace ConventionTests { public class Local { } }";

        var result = RunGenerator(source, [shared.Reference, selected.Reference]);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::Selected.Service, global::Selected.Service>();");
        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.Local, global::ConventionTests.Local>();");
        result.GeneratedCode.ShouldNotContain("global::Shared.");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_OverrideDoesNotChangeOtherRulesSharedScope()
    {
        var shared = CompileAssembly("SharedAssembly", @"
            namespace Shared { public class Marker { } public interface IFoo { } public class Foo : IFoo { } }");
        var selected = CompileAssembly("SelectedAssembly", @"
            namespace Selected { public class Marker { } public interface IBar { } public class Bar : IBar { } }");
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanAssembly(typeof(Shared.Marker))]
            [assembly: ScanServices(ScanConvention.MatchingInterface, ServiceLifetime.Scoped)]
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Singleton,
                Assemblies = new[] { typeof(Selected.Marker) })]
            namespace ConventionTests { public interface ILocal { } public class Local : ILocal { } }";

        var result = RunGenerator(source, [shared.Reference, selected.Reference]);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::Shared.IFoo, global::Shared.Foo>();");
        result.GeneratedCode.ShouldNotContain("services.AddSingleton<global::Shared.Foo, global::Shared.Foo>();");
        result.GeneratedCode.ShouldContain("services.AddSingleton<global::Selected.Bar, global::Selected.Bar>();");
        result.GeneratedCode.ShouldNotContain("services.AddScoped<global::Selected.IBar, global::Selected.Bar>();");
        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.ILocal, global::ConventionTests.Local>();");
        result.GeneratedCode.ShouldContain("services.AddSingleton<global::ConventionTests.Local, global::ConventionTests.Local>();");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_CurrentAssemblyMarkerOverridesSharedAssemblies()
    {
        var shared = CompileAssembly("SharedAssembly", "namespace Shared { public class Marker { } public class Service { } }");
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanAssembly(typeof(Shared.Marker))]
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Transient,
                Assemblies = new[] { typeof(ConventionTests.Marker) })]
            namespace ConventionTests { public class Marker { } public class Local { } }";

        var result = RunGenerator(source, [shared.Reference]);

        result.GeneratedCode.ShouldContain("services.AddTransient<global::ConventionTests.Local, global::ConventionTests.Local>();");
        result.GeneratedCode.ShouldNotContain("global::Shared.");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScanServices_DuplicateSharedOrRuleMarkersScanEachAssemblyOnce(bool overrideAssemblies)
    {
        var shared = CompileAssembly("SharedAssembly", @"
            namespace Shared { public class MarkerOne { } public class MarkerTwo { } public class Service { } }");
        var assemblies = overrideAssemblies
            ? ", Assemblies = new[] { typeof(Shared.MarkerOne), typeof(Shared.MarkerTwo), typeof(ConventionTests.Marker) }"
            : "";
        var source = $@"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanAssembly(typeof(Shared.MarkerOne))]
            [assembly: ScanAssembly(typeof(Shared.MarkerTwo))]
            [assembly: ScanAssembly(typeof(ConventionTests.Marker))]
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Scoped{assemblies})]
            namespace ConventionTests {{ public class Marker {{ }} public class Local {{ }} }}";

        var result = RunGenerator(source, [shared.Reference]);

        const string externalRegistration = "services.AddScoped<global::Shared.Service, global::Shared.Service>();";
        const string localRegistration = "services.AddScoped<global::ConventionTests.Local, global::ConventionTests.Local>();";
        result.GeneratedCode.Split(externalRegistration).Length.ShouldBe(2);
        result.GeneratedCode.Split(localRegistration).Length.ShouldBe(2);
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanAssembly_WithoutScanServicesDoesNotScanAnyAssembly()
    {
        var shared = CompileAssembly("SharedAssembly", "namespace Shared { public class Marker { } public class Service { } }");
        var source = @"
            using Skanr.Attributes;
            using Skanr.Conventions;
            [assembly: ScanAssembly(typeof(Shared.Marker))]
            namespace ConventionTests {
                public interface IService { }
                [TransientService] public class ExplicitService : IService { }
                public class DiscoveredService : IService { }
            }";

        var result = RunGenerator(source, [shared.Reference]);

        result.GeneratedCode.ShouldContain("services.AddTransient<global::ConventionTests.IService, global::ConventionTests.ExplicitService>();");
        result.GeneratedCode.ShouldNotContain("DiscoveredService");
        result.GeneratedCode.ShouldNotContain("global::Shared.");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanAssembly_InvalidMarkerReportsDiagnosticAtAttribute()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanAssembly(null)]
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Scoped)]
            namespace ConventionTests { public class Local { } }";

        var result = RunGenerator(source);

        var diagnostic = result.Diagnostics.Single(d => d.Id == "SG010");
        diagnostic.GetMessage().ShouldContain("ScanAssembly must contain a valid marker type");
        diagnostic.Location.SourceTree.ShouldBe(result.SourceTree);
        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.Local, global::ConventionTests.Local>();");
    }

    [Fact]
    public void ScanServices_NoRulesPreservesExplicitRegistrationOnly()
    {
        var source = @"
            using Skanr.Attributes;
            namespace ConventionTests {
                public interface IService { }
                [TransientService] public class ExplicitService : IService { }
                public class DiscoveredService : IService { }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddTransient<global::ConventionTests.IService, global::ConventionTests.ExplicitService>();");
        result.GeneratedCode.ShouldNotContain("DiscoveredService");
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_AllTypesOfRegistersInterfaceImplementationsAndBaseClassDescendants()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Transient, typeof(ConventionTests.IBase))]
            [assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Singleton, typeof(ConventionTests.BaseService))]
            namespace ConventionTests {
                public interface IBase { }
                public class InterfaceOne : IBase { }
                public class BaseService { }
                public class DerivedService : BaseService { }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddTransient<global::ConventionTests.IBase, global::ConventionTests.InterfaceOne>();");
        result.GeneratedCode.ShouldContain("services.AddSingleton<global::ConventionTests.DerivedService, global::ConventionTests.DerivedService>();");
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_ImplementationsClosingMapsClosedInterfaces()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.ImplementationsClosing, ServiceLifetime.Scoped, typeof(ConventionTests.IHandler<>))]
            namespace ConventionTests {
                public interface IHandler<T> { }
                public class Order { }
                public class OrderHandler : IHandler<Order> { }
                public class OpenHandler<T> : IHandler<T> { }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.IHandler<global::ConventionTests.Order>, global::ConventionTests.OrderHandler>();");
        result.GeneratedCode.ShouldNotContain("typeof(global::ConventionTests.IHandler<>)");
        result.GeneratedCode.ShouldNotContain("OpenHandler");
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_OpenGenericMappingFollowsSG007Rules()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Singleton)]
            namespace ConventionTests {
                public interface IRoot<T> { }
                public interface IChild<T> : IRoot<System.Collections.Generic.List<T>> { }
                public class ValidOpen<T> : IRoot<T> { }
                public class InvalidOpen<T> : IChild<T> { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.ShouldContain(d => d.Id == "SG007");
        result.GeneratedCode.ShouldContain("typeof(global::ConventionTests.IRoot<>), typeof(global::ConventionTests.ValidOpen<>)");
        result.GeneratedCode.ShouldNotContain("typeof(global::ConventionTests.IRoot<,>)");
    }

    [Theory]
    [InlineData("Disposable")]
    [InlineData("AsyncDisposable")]
    [InlineData("Enumerable")]
    [InlineData("Enumerator")]
    [InlineData("GenericEnumerable")]
    [InlineData("GenericEnumerator")]
    [InlineData("AsyncEnumerable")]
    [InlineData("AsyncEnumerator")]
    [InlineData("Comparable")]
    [InlineData("GenericComparable")]
    [InlineData("Equatable")]
    public void ScanServices_AllInterfacesIgnoresCuratedSystemInterfaces(string interfaceName)
    {
        var (systemInterface, members) = interfaceName switch
        {
            "Disposable" => ("System.IDisposable", "public void Dispose() { }"),
            "AsyncDisposable" => ("System.IAsyncDisposable", "public System.Threading.Tasks.ValueTask DisposeAsync() => default;"),
            "Enumerable" => ("System.Collections.IEnumerable", "public System.Collections.IEnumerator GetEnumerator() => null;"),
            "Enumerator" => ("System.Collections.IEnumerator", "public object Current => null; public bool MoveNext() => false; public void Reset() { }"),
            "GenericEnumerable" => ("System.Collections.Generic.IEnumerable<T>", "public System.Collections.Generic.IEnumerator<T> GetEnumerator() => null; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();"),
            "GenericEnumerator" => ("System.Collections.Generic.IEnumerator<T>", "public T Current => default; object System.Collections.IEnumerator.Current => Current; public bool MoveNext() => false; public void Reset() { } public void Dispose() { }"),
            "AsyncEnumerable" => ("System.Collections.Generic.IAsyncEnumerable<T>", "public System.Collections.Generic.IAsyncEnumerator<T> GetAsyncEnumerator(System.Threading.CancellationToken cancellationToken = default) => null;"),
            "AsyncEnumerator" => ("System.Collections.Generic.IAsyncEnumerator<T>", "public T Current => default; public System.Threading.Tasks.ValueTask<bool> MoveNextAsync() => default; public System.Threading.Tasks.ValueTask DisposeAsync() => default;"),
            "Comparable" => ("System.IComparable", "public int CompareTo(object other) => 0;"),
            "GenericComparable" => ("System.IComparable<T>", "public int CompareTo(T other) => 0;"),
            "Equatable" => ("System.IEquatable<T>", "public bool Equals(T other) => true;"),
            _ => throw new ArgumentOutOfRangeException(nameof(interfaceName))
        };
        var source = $@"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped)]
            namespace ConventionTests {{
                public interface IService<T> {{ }}
                public class Service<T> : IService<T>, {systemInterface} {{ {members} }}
            }}";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped(typeof(global::ConventionTests.IService<>), typeof(global::ConventionTests.Service<>));");
        result.GeneratedCode.ShouldNotContain("global::System.");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_MatchingInterfaceIgnoresSystemInterfaceButRetainsSameNamedUserInterface()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.MatchingInterface, ServiceLifetime.Scoped)]
            namespace ConventionTests {
                public interface IDisposable { }
                public class Disposable : IDisposable { }
                public class Comparable : System.IComparable { public int CompareTo(object other) => 0; }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.IDisposable, global::ConventionTests.Disposable>();");
        result.GeneratedCode.ShouldNotContain("global::System.IComparable");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_AllInterfacesKeepsOtherSystemInterfaces()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped)]
            namespace ConventionTests {
                public class Comparer : System.Collections.Generic.IEqualityComparer<string> {
                    public bool Equals(string x, string y) => true;
                    public int GetHashCode(string value) => 0;
                }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::System.Collections.Generic.IEqualityComparer<string>, global::ConventionTests.Comparer>();");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_ExplicitConventionsCanTargetIgnoredSystemInterfaces()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Scoped, typeof(System.IDisposable))]
            [assembly: ScanServices(ScanConvention.ImplementationsClosing, ServiceLifetime.Singleton, typeof(System.Collections.Generic.IEnumerable<>))]
            namespace ConventionTests {
                public class Resource : System.IDisposable { public void Dispose() { } }
                public class Sequence : System.Collections.Generic.IEnumerable<int> {
                    public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null;
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::System.IDisposable, global::ConventionTests.Resource>();");
        result.GeneratedCode.ShouldContain("services.AddSingleton<global::System.Collections.Generic.IEnumerable<int>, global::ConventionTests.Sequence>();");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_ExplicitAttributeRegistrationOfIgnoredInterfaceIsPreserved()
    {
        var source = @"
            using Skanr.Attributes;
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped)]
            namespace ConventionTests {
                [ScopedService(RegistrationMode.Manual, typeof(System.IDisposable))]
                public class Resource : System.IDisposable { public void Dispose() { } }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::System.IDisposable, global::ConventionTests.Resource>();");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_AttributeAllInterfacesStillRegistersSystemInterface()
    {
        var source = @"
            using Skanr.Attributes;
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped)]
            namespace ConventionTests {
                [ScopedService(RegistrationMode.AllInterfaces)]
                public class Resource : System.IDisposable { public void Dispose() { } }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::System.IDisposable, global::ConventionTests.Resource>();");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_OpenGenericOverlapsDifferentImplementationsReportSG011ByDefault()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped)]
            namespace ConventionTests {
                public interface IOpenService<T> { }
                public class FirstOpenImplementation<T> : IOpenService<T> { }
                public class SecondOpenImplementation<T> : IOpenService<T> { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.ShouldContain(d => d.Id == "SG011");
    }

    [Fact]
    public void ScanServices_OpenGenericOverlapsRegisterBothWhenAllRulesAllowMultiple()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            namespace ConventionTests {
                public interface IOpenService<T> { }
                public class FirstOpenImplementation<T> : IOpenService<T> { }
                public class SecondOpenImplementation<T> : IOpenService<T> { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.Where(d => d.Id == "SG011").ShouldBeEmpty();
        result.GeneratedCode.ShouldContain("typeof(global::ConventionTests.IOpenService<>), typeof(global::ConventionTests.FirstOpenImplementation<>)");
        result.GeneratedCode.ShouldContain("typeof(global::ConventionTests.IOpenService<>), typeof(global::ConventionTests.SecondOpenImplementation<>)");
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_ExplicitOpenGenericRegistrationConflictsWithScannedImplementationWhenMultipleEnabled()
    {
        var source = @"
            using Skanr.Attributes;
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            namespace ConventionTests {
                public interface IOpenService<T> { }
                [TransientService(RegistrationMode.Manual, typeof(IOpenService<>))]
                public class ExplicitOpenImplementation<T> : IOpenService<T> { }
                public class ScannedOpenImplementation<T> : IOpenService<T> { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.ShouldContain(d => d.Id == "SG011");
        result.GeneratedCode.ShouldContain("services.AddTransient(typeof(global::ConventionTests.IOpenService<>), typeof(global::ConventionTests.ExplicitOpenImplementation<>));");
        result.GeneratedCode.ShouldNotContain("typeof(global::ConventionTests.IOpenService<>), typeof(global::ConventionTests.ScannedOpenImplementation<>)");
    }

    [Fact]
    public void ScanServices_OverlappingRulesAllowMultipleWithDifferentImplementations()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            namespace ConventionTests {
                public interface IService { }
                public class ImplementationOne : IService { }
                public class ImplementationTwo : IService { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.Where(d => d.Id == "SG011").ShouldBeEmpty();
        result.GeneratedCode.ShouldContain("ImplementationOne");
        result.GeneratedCode.ShouldContain("ImplementationTwo");
    }

    [Fact]
    public void ScanServices_OverlappingRulesMixedAllowMultipleSettingsReportSG011()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped)]
            namespace ConventionTests {
                public interface IService { }
                public class ImplementationOne : IService { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.ShouldContain(d => d.Id == "SG011");
    }

    [Fact]
    public void ScanServices_DuplicatePairBetweenRulesAlwaysReportsSG011()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            namespace ConventionTests {
                public interface IService { }
                public class Implementation : IService { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.ShouldContain(d => d.Id == "SG011");
    }

    [Fact]
    public void ScanServices_ExplicitAndScannedRegistrationAlwaysReportsSG011()
    {
        var source = @"
            using Skanr.Attributes;
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped, AllowMultipleRegistrations = true)]
            namespace ConventionTests {
                public interface IService { }
                [ScopedService(RegistrationMode.AllInterfaces)]
                public class Implementation : IService { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.ShouldContain(d => d.Id == "SG011");
    }

    [Fact]
    public void ScanServices_InvalidRuleConfigurationsReportSG010AtAssemblyAttribute()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Scoped)]
            [assembly: ScanServices(ScanConvention.ImplementationsClosing, ServiceLifetime.Singleton)]
            [assembly: ScanServices((ScanConvention)999, ServiceLifetime.Transient)]
            [assembly: ScanServices(ScanConvention.AllTypesOf, (ServiceLifetime)999, typeof(string))]
            namespace ConventionTests { public class Valid { } }";

        var result = RunGenerator(source);

        var errors = result.Diagnostics.Where(d => d.Id == "SG010").ToArray();
        errors.Length.ShouldBe(4);
        errors.All(d => d.Location.SourceTree == result.SourceTree).ShouldBeTrue();
        errors.All(d => d.Location.SourceSpan.Start >= 0).ShouldBeTrue();
    }

    [Fact]
    public void ScanServices_AbstractStaticAndInaccessibleTypesAreFilteredWithValidTypesRetained()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Transient)]
            namespace ConventionTests {
                public abstract class AbstractService { }
                public static class StaticService { }
                internal class InternalService { }
                public class ValidService { }
                public class Container {
                    private class PrivateService { }
                    internal class InternalNestedService { }
                }
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddTransient<global::ConventionTests.ValidService, global::ConventionTests.ValidService>();");
        result.GeneratedCode.ShouldNotContain("AbstractService, global::ConventionTests.AbstractService");
        result.GeneratedCode.ShouldNotContain("StaticService, global::ConventionTests.StaticService");
        result.GeneratedCode.ShouldNotContain("services.AddTransient<global::ConventionTests.Container.PrivateService, global::ConventionTests.Container.PrivateService>();");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).All(d => d.Id is "SG009" or "SG010").ShouldBeTrue();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_AllInterfacesIgnoresImplicitAndDeclaredRecordEquatable()
    {
        var source = @"
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllInterfaces, ServiceLifetime.Scoped)]
            namespace ConventionTests {
                public interface IRecordService { }
                public record ImplicitEquatableRecord : IRecordService;
                public record ExplicitEquatableRecord : System.IEquatable<ExplicitEquatableRecord>;
            }";

        var result = RunGenerator(source);

        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.IRecordService, global::ConventionTests.ImplicitEquatableRecord>();");
        result.GeneratedCode.ShouldNotContain("IEquatable<global::ConventionTests.ImplicitEquatableRecord>");
        result.GeneratedCode.ShouldNotContain("IEquatable<global::ConventionTests.ExplicitEquatableRecord>");
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        result.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void ScanServices_MixedValidAndInvalidGenerationKeepsValidRegistrationAndReportsInvalidRule()
    {
        var source = @"
            using Skanr.Attributes;
            using Skanr.Conventions;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Transient)]
            namespace ConventionTests {
                public interface IService { }
                [ScopedService(RegistrationMode.AllInterfaces)]
                public class ValidExplicit : IService { }
                public class ValidScanned : IService { }
            }";

        var result = RunGenerator(source);

        result.Diagnostics.ShouldContain(d => d.Id == "SG010");
        result.GeneratedCode.ShouldContain("services.AddScoped<global::ConventionTests.IService, global::ConventionTests.ValidExplicit>();");
    }

    private static string GetNamedProperties(string convention) => convention switch
    {
        "MatchingInterface" => ", Namespace = \"ConventionTests\"",
        "AllInterfaces" => "",
        "Self" => "",
        _ => ""
    };

    private sealed record PeCompile(byte[] Bytes, MetadataReference Reference);

    private static PeCompile CompileAssembly(string assemblyName, string source)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
        var bytes = stream.ToArray();
        return new PeCompile(bytes, MetadataReference.CreateFromImage(bytes));
    }

    private static GeneratorResult RunGenerator(string source, MetadataReference[]? additionalReferences = null, SyntaxTree[]? additionalTrees = null)
    {
        var sourceTree = CSharpSyntaxTree.ParseText(source);
        var trees = new List<SyntaxTree> { sourceTree };
        if (additionalTrees is not null) trees.AddRange(additionalTrees);
        var references = GetMetadataReferences().Concat(additionalReferences ?? []).ToArray();
        var compilation = CSharpCompilation.Create(
            "ConventionTestAssembly",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new ServiceRegistrationGenerator();
        var driver = CSharpGeneratorDriver.Create(generator);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

        var generatedCode = string.Join(
            Environment.NewLine,
            outputCompilation.SyntaxTrees
                .Where(tree => tree.FilePath.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
                .Select(tree => tree.ToString()));
        return new GeneratorResult(outputCompilation, diagnostics, generatedCode, sourceTree);
    }

    private static IReadOnlyList<MetadataReference> GetMetadataReferences()
    {
        var dotnetPath = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return
        [
            MetadataReference.CreateFromFile(Path.Combine(dotnetPath, "System.Private.CoreLib.dll")),
            MetadataReference.CreateFromFile(Path.Combine(dotnetPath, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(dotnetPath, "System.ComponentModel.dll")),
            MetadataReference.CreateFromFile(typeof(InjectableAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ScanServicesAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ServiceLifetime).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(dotnetPath, "netstandard.dll"))
        ];
    }

    private sealed record GeneratorResult(
        Compilation OutputCompilation,
        IReadOnlyList<Diagnostic> Diagnostics,
        string GeneratedCode,
        SyntaxTree SourceTree);
}
