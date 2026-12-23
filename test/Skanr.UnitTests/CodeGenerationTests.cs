using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Skanr.Attributes;
using Xunit.Abstractions;

namespace Skanr.UnitTests
{
    public class CodeGenerationTests
    {
        private readonly ITestOutputHelper _testOutputHelper;

        public CodeGenerationTests(ITestOutputHelper testOutputHelper)
        {
            _testOutputHelper = testOutputHelper;
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode()
        {
            // Arrange
            var source = @"
                using Skanr.Attributes;
                using Microsoft.Extensions.DependencyInjection;

                namespace TestNamespace
                {
                    [Injectable(ServiceLifetime.Transient)]
                    public class TestService : ITestService
                    {
                    }

                    public interface ITestService
                    {
                    }
                }
            ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            // Print the location of each metadata reference
            foreach(var reference in metadataReferences)
            {
                _testOutputHelper.WriteLine(reference.Display);
            }

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var initialDiagnostics = compilation.GetDiagnostics();
            foreach(var diag in initialDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
            {
                _testOutputHelper.WriteLine($"Pre-generator error: {diag}");
            }

            initialDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty("Compilation failed"); // Fail fast if compilation is broken

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            // Print diagnostics
            foreach(var diagnostic in diagnostics)
            {
                _testOutputHelper.WriteLine(diagnostic.ToString());
            }

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_SameTypeNamesInDifferentNamespaces_GeneratesCompilableRegistrations()
        {
            var source = @"
                using Skanr.Attributes;

                namespace First
                {
                    public interface IService { }
                    [TransientService] public class Service : IService { }
                }
                namespace Second
                {
                    public interface IService { }
                    [ScopedService] public class Service : IService { }
                }
            ";

            AssertGeneratedRegistrationsCompile(source,
                "services.AddTransient<global::First.IService, global::First.Service>();",
                "services.AddScoped<global::Second.IService, global::Second.Service>();");
        }

        [Fact]
        public void Test_Execute_ClosedGenericWithCrossNamespaceTypeArgument_GeneratesCompilableRegistration()
        {
            var source = @"
                using Skanr.Attributes;

                namespace Contracts { public interface IRepository<T> { } }
                namespace Models { public class Customer { } }
                namespace Services
                {
                    [TransientService]
                    public class Repository : Contracts.IRepository<Models.Customer> { }
                }
            ";

            AssertGeneratedRegistrationsCompile(source,
                "services.AddTransient<global::Contracts.IRepository<global::Models.Customer>, global::Services.Repository>();");
        }

        [Fact]
        public void Test_Execute_GlobalNamespaceTypes_GeneratesCompilableRegistration()
        {
            var source = @"
                using Skanr.Attributes;

                public interface IServiceCollection { }
                public interface IService { }
                [SingletonService] public class Service : IService { }
            ";

            AssertGeneratedRegistrationsCompile(source,
                "services.AddSingleton<global::IService, global::Service>();");
        }

        [Theory]
        [InlineData("Company.Product", "Company.Product")]
        [InlineData("My-App", "My_App")]
        [InlineData("123.Services", "_123.Services")]
        [InlineData("My.class", "My.@class")]
        [InlineData("Company..Product", "Company._.Product")]
        [InlineData("-42+Name", "_42_Name")]
        [InlineData("Company.9-A.class", "Company._9_A.@class")]
        [InlineData("Company.var", "Company.var")]
        [InlineData("N\u00e4me.Service", "N\u00e4me.Service")]
        public void Test_Execute_AssemblyName_GeneratesUsableNamespace(string assemblyName, string expectedNamespace)
        {
            var serviceTree = CSharpSyntaxTree.ParseText(@"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    [TransientService]
                    public class TestService : IService { }
                    public interface IService { }
                }
            ");
            var consumerTree = CSharpSyntaxTree.ParseText($@"
                using Microsoft.Extensions.DependencyInjection;
                using {expectedNamespace};

                namespace TestNamespace
                {{
                    public class Consumer
                    {{
                        public void Register(IServiceCollection services) => services.RegisterServices();
                    }}
                }}

                namespace {expectedNamespace}
                {{
                    public static partial class SkanrServiceRegistration
                    {{
                        static partial void RegisterAdditionalServices(IServiceCollection services) {{ }}
                    }}
                }}
            ");
            var compilation = CSharpCompilation.Create(assemblyName,
                [serviceTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            compilation = compilation.AddSyntaxTrees(consumerTree);

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(2).Single().ToString();
            generatedCode.ShouldContain($"namespace {expectedNamespace};");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IService, global::TestNamespace.TestService>();");
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_AttributedCandidates_TracksChangesAndPreservesPartialRegistrations()
        {
            var serviceTree = CSharpSyntaxTree.ParseText(@"
                using Skanr.Attributes;
                namespace TestNamespace
                {
                    [TransientService]
                    public partial class TestService : IService { }
                    public interface IService { }
                }
            ");
            var otherTree = CSharpSyntaxTree.ParseText(@"
                namespace TestNamespace
                {
                    public partial class TestService { }
                    public class NewService { }
                    [System.Obsolete] public class OtherAttributedClass { }
                    [System.Obsolete] public record struct ValueRecord;
                }
            ");
            var compilation = CSharpCompilation.Create("TestAssembly",
                [serviceTree, otherTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                [new ServiceRegistrationGenerator().AsSourceGenerator()],
                driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var candidates = driver.GetRunResult().Results.Single().TrackedSteps["AttributedTypeDeclarations"]
                .SelectMany(step => step.Outputs)
                .Where(output => output.Reason != IncrementalStepRunReason.Removed)
                .Select(output => ((TypeDeclarationSyntax)output.Value).Identifier.ValueText)
                .OrderBy(name => name)
                .ToArray();
            candidates.ShouldBe(new[] { "OtherAttributedClass", "TestService" });
            diagnostics.ShouldContain(diagnostic => diagnostic.Id == "SG100" && diagnostic.GetMessage(null).Contains(" on TestService"));
            diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var updatedTree = CSharpSyntaxTree.ParseText(@"
                namespace TestNamespace
                {
                    public partial class TestService { }
                    [Skanr.Attributes.ScopedService] public class NewService { }
                    [System.Obsolete] public class OtherAttributedClass { }
                    [System.Obsolete] public record struct ValueRecord;
                }
            ");
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation.ReplaceSyntaxTree(otherTree, updatedTree),
                out outputCompilation, out diagnostics);

            candidates = driver.GetRunResult().Results.Single().TrackedSteps["AttributedTypeDeclarations"]
                .SelectMany(step => step.Outputs)
                .Where(output => output.Reason != IncrementalStepRunReason.Removed)
                .Select(output => ((TypeDeclarationSyntax)output.Value).Identifier.ValueText)
                .OrderBy(name => name)
                .ToArray();
            candidates.ShouldBe(new[] { "NewService", "OtherAttributedClass", "TestService" });
            diagnostics.ShouldContain(diagnostic => diagnostic.Id == "SG100" && diagnostic.GetMessage(null).Contains(" on NewService"));
            diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(2).Single().ToString();
            generatedCode.Split('\n')
                .Count(line => line.Trim() == "services.AddTransient<global::TestNamespace.IService, global::TestNamespace.TestService>();").ShouldBe(1);
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.NewService, global::TestNamespace.NewService>();");
            outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_PartialClass_GeneratesOneRegistration()
        {
            var attributedPart = CSharpSyntaxTree.ParseText(@"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    [TransientService]
                    public partial class TestService : ITestService
                    {
                    }

                    public interface ITestService
                    {
                    }
                }
            ");
            var otherPart = CSharpSyntaxTree.ParseText(@"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    [SingletonService]
                    public partial class TestService
                    {
                    }
                }
            ");
            var compilation = CSharpCompilation.Create("TestAssembly",
                [attributedPart, otherPart],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(2).Single().ToString();
            var registrationCount = generatedCode.Split('\n')
                .Count(line => line.Trim() == "services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
            registrationCount.ShouldBe(1);
            var singletonRegistrationCount = generatedCode.Split('\n')
                .Count(line => line.Trim() == "services.AddSingleton<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
            singletonRegistrationCount.ShouldBe(1);
        }

        [Theory]
        [InlineData("record")]
        [InlineData("record class")]
        public void Test_Execute_RecordClass_RegistersDeclaredInterfaceOrSelf(string declaration)
        {
            var source = $@"
                using Skanr.Attributes;

                namespace TestNamespace
                {{
                    [TransientService(RegistrationMode.AllInterfaces)]
                    public {declaration} ServiceWithInterface : IService
                    {{
                    }}

                    [SingletonService]
                    public {declaration} ServiceWithoutInterface
                    {{
                    }}

                    [ScopedService(RegistrationMode.AllInterfaces)]
                    public {declaration} ExplicitEquatable : System.IEquatable<ExplicitEquatable>
                    {{
                    }}

                    public interface IService
                    {{
                    }}
                }}
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IService, global::TestNamespace.ServiceWithInterface>();");
            generatedCode.ShouldContain("services.AddSingleton<global::TestNamespace.ServiceWithoutInterface, global::TestNamespace.ServiceWithoutInterface>();");
            generatedCode.ShouldNotContain("IEquatable<global::TestNamespace.ServiceWithInterface>");
            generatedCode.ShouldContain("services.AddScoped<global::System.IEquatable<global::TestNamespace.ExplicitEquatable>, global::TestNamespace.ExplicitEquatable>();");
            generatedCode.Split('\n').Count(line => line.TrimStart().StartsWith("services.Add")).ShouldBe(3);
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_PartialRecordClass_GeneratesOneRegistration()
        {
            var firstPart = CSharpSyntaxTree.ParseText(@"
                using Skanr.Attributes;
                namespace TestNamespace
                {
                    [TransientService]
                    public partial record TestService : IService;
                    public interface IService { }
                }
            ");
            var secondPart = CSharpSyntaxTree.ParseText(@"
                namespace TestNamespace
                {
                    public partial record TestService;
                }
            ");
            var compilation = CSharpCompilation.Create("TestAssembly",
                [firstPart, secondPart],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(2).Single().ToString();
            var registrationCount = generatedCode.Split('\n')
                .Count(line => line.Trim() == "services.AddTransient<global::TestNamespace.IService, global::TestNamespace.TestService>();");
            registrationCount.ShouldBe(1);
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Theory]
        [InlineData("CustomServiceAttribute", "InjectableAttribute", "global::Microsoft.Extensions.DependencyInjection.ServiceLifetime.Transient")]
        [InlineData("CustomServiceAttribute", "TransientServiceAttribute", "")]
        [InlineData("TransientServiceAttribute", "InjectableAttribute", "global::Microsoft.Extensions.DependencyInjection.ServiceLifetime.Transient")]
        public void Test_Execute_CustomDerivedAttribute_ReportsDiagnosticAndGeneratesBuiltInRegistrations(
            string attributeName, string baseAttribute, string baseArguments)
        {
            var source = $@"
                namespace Custom
                {{
                    public class {attributeName} : global::Skanr.Attributes.{baseAttribute}
                    {{
                        public {attributeName}() : base({baseArguments}) {{ }}
                    }}
                }}

                namespace TestNamespace
                {{
                    [Custom.{attributeName}]
                    [global::Skanr.Attributes.ScopedService]
                    public class TestService : IService {{ }}

                    [global::Skanr.Attributes.TransientService]
                    public class OtherService : IOtherService {{ }}

                    public interface IService {{ }}
                    public interface IOtherService {{ }}
                }}
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var diagnostic = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Single();
            diagnostic.Id.ShouldBe("SG006");
            diagnostic.GetMessage().ShouldContain($"Custom.{attributeName}");
            diagnostic.Location.SourceTree.ShouldBe(syntaxTree);
            source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
                .ShouldBe($"Custom.{attributeName}");
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.IService, global::TestNamespace.TestService>();");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IOtherService, global::TestNamespace.OtherService>();");
            generatedCode.Split('\n').Count(line => line.TrimStart().StartsWith("services.Add")).ShouldBe(2);
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_OnlyCustomAttributeOnPartialClass_ReportsOneDiagnostic()
        {
            var firstPart = CSharpSyntaxTree.ParseText(@"
                namespace TestNamespace
                {
                    public partial class TestService { }
                }
            ");
            var secondSource = @"
                namespace TestNamespace
                {
                    public class CustomServiceAttribute : Skanr.Attributes.TransientServiceAttribute { }

                    [CustomService]
                    public partial class TestService { }
                }
            ";
            var secondPart = CSharpSyntaxTree.ParseText(secondSource);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [firstPart, secondPart],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var diagnostic = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Single();
            diagnostic.Id.ShouldBe("SG006");
            diagnostic.Location.SourceTree.ShouldBe(secondPart);
            secondSource.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
                .ShouldBe("CustomService");
            outputCompilation.SyntaxTrees.Count().ShouldBe(2);
        }

        [Fact]
        public void Test_Execute_InvalidImplementations_ReportAttributeDiagnosticsAndKeepValidRegistrations()
        {
            var source = @"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    public interface IService { }

                    [TransientService, SingletonService]
                    public abstract class AbstractService : IService { }

                    [ScopedService]
                    public static class StaticService { }

                    public class Container
                    {
                        [TransientService] private class PrivateService : IService { }
                        private class HiddenContainer
                        {
                            [SingletonService] public class HiddenService : IService { }
                        }
                        [ScopedService] internal class InternalNestedService : IService { }
                    }

                    [ScopedService] internal class InternalService : IService { }
                    [TransientService] file class FileService : IService { }
                    file class FileContainer
                    {
                        [TransientService] public class FileNestedService : IService { }
                    }
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var errors = diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            errors.Length.ShouldBe(7);
            errors.All(diagnostic => diagnostic.Id == "SG009" && diagnostic.Location.SourceTree == syntaxTree).ShouldBeTrue();

            var expected = new[]
            {
                (Type: "AbstractService", Reason: "abstract", Attribute: "TransientService"),
                (Type: "AbstractService", Reason: "abstract", Attribute: "SingletonService"),
                (Type: "StaticService", Reason: "static", Attribute: "ScopedService"),
                (Type: "PrivateService", Reason: "accessible", Attribute: "TransientService"),
                (Type: "HiddenService", Reason: "accessible", Attribute: "SingletonService"),
                (Type: "FileService", Reason: "accessible", Attribute: "TransientService"),
                (Type: "FileNestedService", Reason: "accessible", Attribute: "TransientService")
            };
            foreach(var item in expected)
            {
                var diagnostic = errors.Single(error =>
                    error.GetMessage().Contains(item.Type) &&
                    source.Substring(error.Location.SourceSpan.Start, error.Location.SourceSpan.Length) == item.Attribute);
                diagnostic.GetMessage().ShouldContain(item.Reason);
            }

            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.IService, global::TestNamespace.InternalService>();");
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.IService, global::TestNamespace.Container.InternalNestedService>();");
            generatedCode.Split('\n').Count(line => line.TrimStart().StartsWith("services.Add")).ShouldBe(2);
            outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_OnlyInvalidImplementation_ReportsErrorWithoutGeneratedSource()
        {
            var source = @"
                using Skanr.Attributes;
                namespace TestNamespace
                {
                    [TransientService] public abstract class AbstractService { }
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var error = diagnostics.Single(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            error.Id.ShouldBe("SG009");
            error.Location.SourceTree.ShouldBe(syntaxTree);
            source.Substring(error.Location.SourceSpan.Start, error.Location.SourceSpan.Length).ShouldBe("TransientService");
            outputCompilation.SyntaxTrees.Count().ShouldBe(1);
        }

        [Fact]
        public void Test_Execute_AllInterfaces_RegistersInheritedInterfacesOnce()
        {
            var source = @"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    public interface IRoot { }
                    public interface ILeft : IRoot { }
                    public interface IRight : IRoot { }
                    public interface IBase : IRoot { }
                    public class Base : IBase { }

                    [TransientService(RegistrationMode.AllInterfaces)]
                    public class Service : Base, ILeft, IRight { }
                    [ScopedService(RegistrationMode.AllInterfaces)]
                    public class OnlyBase : Base { }
                    [ScopedService(RegistrationMode.FirstInterface)]
                    public class FirstService : Base, ILeft, IRight { }
                    [SingletonService]
                    public class AutoService : Base, ILeft, IRight { }
                    [TransientService]
                    public class FallbackService : Base { }

                    public interface IGenericRoot<T> { }
                    public interface IGenericChild<T> : IGenericRoot<T> { }
                    public interface IGenericBase<T> { }
                    public class GenericBase<T> : IGenericBase<T> { }
                    [SingletonService(RegistrationMode.AllInterfaces)]
                    public class GenericService<T> : GenericBase<T>, IGenericChild<T> { }
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ILeft, global::TestNamespace.Service>();");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IRight, global::TestNamespace.Service>();");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IBase, global::TestNamespace.Service>();");
            generatedCode.Split('\n')
                .Count(line => line.Trim() == "services.AddTransient<global::TestNamespace.IRoot, global::TestNamespace.Service>();").ShouldBe(1);
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.IBase, global::TestNamespace.OnlyBase>();");
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.IRoot, global::TestNamespace.OnlyBase>();");
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.ILeft, global::TestNamespace.FirstService>();");
            generatedCode.ShouldContain("services.AddSingleton<global::TestNamespace.ILeft, global::TestNamespace.AutoService>();");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.FallbackService, global::TestNamespace.FallbackService>();");
            generatedCode.ShouldContain("services.AddSingleton(typeof(global::TestNamespace.IGenericChild<>), typeof(global::TestNamespace.GenericService<>));");
            generatedCode.ShouldContain("services.AddSingleton(typeof(global::TestNamespace.IGenericRoot<>), typeof(global::TestNamespace.GenericService<>));");
            generatedCode.ShouldContain("services.AddSingleton(typeof(global::TestNamespace.IGenericBase<>), typeof(global::TestNamespace.GenericService<>));");
            generatedCode.Split('\n').Count(line => line.TrimStart().StartsWith("services.Add")).ShouldBe(12);
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_AllInterfacesOnDerivedRecords_ExcludesImplicitEquality()
        {
            var source = @"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    public interface IBase<T> { }
                    public interface IChild<T> : IBase<T> { }
                    public record Base<T>;
                    [TransientService(RegistrationMode.AllInterfaces)]
                    public record Derived<T> : Base<T>, IChild<T>;

                    public record ExplicitBase<T> : System.IEquatable<ExplicitBase<T>>;
                    [ScopedService(RegistrationMode.AllInterfaces)]
                    public record ExplicitDerived<T> : ExplicitBase<T>;

                    public record ExplicitBase : System.IEquatable<ExplicitBase>;
                    [ScopedService(RegistrationMode.AllInterfaces)]
                    public record ExplicitDerived : ExplicitBase;
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            errors.Length.ShouldBe(1);
            errors[0].Id.ShouldBe("SG007");
            errors[0].GetMessage().ShouldContain("IEquatable");
            errors[0].GetMessage().ShouldContain("ExplicitDerived");
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.IChild<>), typeof(global::TestNamespace.Derived<>));");
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.IBase<>), typeof(global::TestNamespace.Derived<>));");
            generatedCode.ShouldContain("services.AddScoped<global::System.IEquatable<global::TestNamespace.ExplicitBase>, global::TestNamespace.ExplicitDerived>();");
            generatedCode.Split('\n').Count(line => line.TrimStart().StartsWith("services.Add")).ShouldBe(3);
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_AllInterfaces_ReportsUnsupportedInheritedGenericMapping()
        {
            var source = @"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    public interface IBase<T> { }
                    public interface IChild<T> : IBase<System.Collections.Generic.List<T>> { }
                    [TransientService(RegistrationMode.AllInterfaces)]
                    public class Service<T> : IChild<T> { }
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var diagnostic = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Single();
            diagnostic.Id.ShouldBe("SG007");
            diagnostic.GetMessage().ShouldContain("IBase");
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.IChild<>), typeof(global::TestNamespace.Service<>));");
            generatedCode.ShouldNotContain("IBase");
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_AllInterfaces_ReportsInaccessibleInheritedInterface()
        {
            var externalTree = CSharpSyntaxTree.ParseText(@"
                namespace External
                {
                    internal interface IHidden { }
                    internal class Hidden { }
                    public interface IWrapped<T> { }
                    public class Base : IHidden, IWrapped<Hidden> { }
                }
            ");
            var externalCompilation = CSharpCompilation.Create("ExternalAssembly",
                [externalTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var stream = new MemoryStream();
            var emitResult = externalCompilation.Emit(stream);
            emitResult.Success.ShouldBeTrue(string.Join(Environment.NewLine, emitResult.Diagnostics));

            var source = @"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    public interface IVisible { }
                    [TransientService(RegistrationMode.AllInterfaces)]
                    public class Service : External.Base, IVisible { }
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var references = GetMetadataReferences().Append(MetadataReference.CreateFromImage(stream.ToArray()));
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            errors.Length.ShouldBe(2);
            errors.All(d => d.Id == "SG008" && d.Location.SourceTree == syntaxTree).ShouldBeTrue();
            errors.Any(d => d.GetMessage().Contains("IHidden")).ShouldBeTrue();
            errors.Any(d => d.GetMessage().Contains("IWrapped")).ShouldBeTrue();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IVisible, global::TestNamespace.Service>();");
            generatedCode.ShouldNotContain("IHidden");
            generatedCode.ShouldNotContain("IWrapped");
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_OpenGenericServices_GeneratesUsableRegistrations()
        {
            var source = @"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    public interface IRepository<T> { }
                    public interface IFirst<TFirst, TSecond> { }
                    public interface ISecond<TFirst, TSecond> { }
                    public interface IBase<T> { }
                    public interface IDerived<T> : IBase<T> { }
                    public interface IConstrained<T> where T : class { }
                    public interface IRecord<T> { }

                    [TransientService]
                    public class Repository<T> : IRepository<T> { }

                    [ScopedService(RegistrationMode.Instance)]
                    public class Cache<T> { }

                    [TransientService]
                    public class Default<T> { }

                    [SingletonService(RegistrationMode.AllInterfaces)]
                    public class Pair<TFirst, TSecond> : IFirst<TFirst, TSecond>, ISecond<TFirst, TSecond> { }

                    [TransientService(RegistrationMode.Manual, typeof(IBase<>))]
                    public class Manual<T> : IDerived<T> { }

                    [ScopedService]
                    public class Constrained<T> : IConstrained<T> where T : class { }

                    [TransientService]
                    public record GenericRecord<T> : IRecord<T>;

                    public class Container
                    {
                        public interface INested<T> { }
                        [TransientService]
                        public class Nested<T> : INested<T> { }
                    }

                    [ScopedService]
                    public class ClosedRepository : IRepository<int> { }
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.IRepository<>), typeof(global::TestNamespace.Repository<>));");
            generatedCode.ShouldContain("services.AddScoped(typeof(global::TestNamespace.Cache<>), typeof(global::TestNamespace.Cache<>));");
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.Default<>), typeof(global::TestNamespace.Default<>));");
            generatedCode.ShouldContain("services.AddSingleton(typeof(global::TestNamespace.IFirst<,>), typeof(global::TestNamespace.Pair<,>));");
            generatedCode.ShouldContain("services.AddSingleton(typeof(global::TestNamespace.ISecond<,>), typeof(global::TestNamespace.Pair<,>));");
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.IBase<>), typeof(global::TestNamespace.Manual<>));");
            generatedCode.ShouldContain("services.AddScoped(typeof(global::TestNamespace.IConstrained<>), typeof(global::TestNamespace.Constrained<>));");
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.IRecord<>), typeof(global::TestNamespace.GenericRecord<>));");
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.Container.INested<>), typeof(global::TestNamespace.Container.Nested<>));");
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.IRepository<int>, global::TestNamespace.ClosedRepository>();");
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            using var stream = new MemoryStream();
            var emitResult = outputCompilation.Emit(stream);
            emitResult.Success.ShouldBeTrue(string.Join(Environment.NewLine, emitResult.Diagnostics));
            var assembly = System.Reflection.Assembly.Load(stream.ToArray());
            var register = assembly.GetType("TestAssembly.SkanrServiceRegistration")!.GetMethod("RegisterServices")!;
            var services = new TestServiceCollection();
            register.Invoke(null, [services]);

            var repository = assembly.GetType("TestNamespace.Repository`1")!;
            var repositoryInterface = assembly.GetType("TestNamespace.IRepository`1")!;
            var descriptor = services.Single(d => d.ServiceType == repositoryInterface);
            descriptor.ImplementationType.ShouldBe(repository);
            descriptor.Lifetime.ShouldBe(ServiceLifetime.Transient);
            repositoryInterface.MakeGenericType(typeof(string))
                .IsAssignableFrom(descriptor.ImplementationType!.MakeGenericType(typeof(string))).ShouldBeTrue();
            services.Count.ShouldBe(10);
        }

        [Theory]
        [InlineData("NestedTypeArgument")]
        [InlineData("ReorderedTypeArguments")]
        [InlineData("ArityMismatch")]
        [InlineData("NonGenericService")]
        [InlineData("GenericContainingType")]
        [InlineData("GenericServiceContainingType")]
        [InlineData("UnimplementedManualInterface")]
        [InlineData("ClosedManualInterface")]
        [InlineData("OpenServiceWithClosedImplementation")]
        public void Test_Execute_UnsupportedGenericMapping_ReportsDiagnostic(string scenario)
        {
            var declarations = scenario switch
            {
                "NestedTypeArgument" => @"
                    public interface IService<T> { }
                    [TransientService] public class Repository<T> : IService<System.Collections.Generic.List<T>> { }",
                "ReorderedTypeArguments" => @"
                    public interface IService<TFirst, TSecond> { }
                    [TransientService] public class Repository<TFirst, TSecond> : IService<TSecond, TFirst> { }",
                "ArityMismatch" => @"
                    public interface IService<T> { }
                    [TransientService] public class Repository<TFirst, TSecond> : IService<TFirst> { }",
                "NonGenericService" => @"
                    public interface IService { }
                    [TransientService] public class Repository<T> : IService { }",
                "GenericContainingType" => @"
                    public interface IService { }
                    public class Outer<T> { [TransientService] public class Repository : IService { } }",
                "GenericServiceContainingType" => @"
                    public class Outer<TOuter> { public interface IService<T> { } }
                    [TransientService] public class Repository<T> : Outer<int>.IService<T> { }",
                "UnimplementedManualInterface" => @"
                    public interface IService<T> { }
                    [TransientService(RegistrationMode.Manual, typeof(IService<>))] public class Repository<T> { }",
                "ClosedManualInterface" => @"
                    public interface IService<T> { }
                    [TransientService(RegistrationMode.Manual, typeof(IService<int>))]
                    public class Repository<T> : IService<T> { }",
                "OpenServiceWithClosedImplementation" => @"
                    public interface IService<T> { }
                    [TransientService(RegistrationMode.Manual, typeof(IService<>))]
                    public class Repository : IService<int> { }",
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            var source = $@"
                using Skanr.Attributes;
                namespace TestNamespace
                {{
                    {declarations}
                }}
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            var diagnostic = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Single();
            diagnostic.Id.ShouldBe("SG007");
            diagnostic.GetMessage().ShouldContain("Repository");
            diagnostic.Location.SourceTree.ShouldBe(syntaxTree);
            source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
                .ShouldContain("TransientService");
            outputCompilation.SyntaxTrees.Count().ShouldBe(1);
        }

        [Fact]
        public void Test_Execute_MixedGenericMappings_ReportsErrorAndGeneratesValidRegistrations()
        {
            var source = @"
                using Skanr.Attributes;

                namespace TestNamespace
                {
                    public interface IValid<T> { }
                    public interface IInvalid<T> { }
                    [TransientService(RegistrationMode.AllInterfaces)]
                    public class Repository<T> : IValid<T>, IInvalid<System.Collections.Generic.List<T>> { }

                    [ScopedService(RegistrationMode.Instance)]
                    public class OtherService { }
                }
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Single().Id.ShouldBe("SG007");
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain("services.AddTransient(typeof(global::TestNamespace.IValid<>), typeof(global::TestNamespace.Repository<>));");
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.OtherService, global::TestNamespace.OtherService>();");
            generatedCode.ShouldNotContain("IInvalid");
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_ReportsDiagnosticWhenInjectableAttributeNotFound()
        {
            // Arrange
            var source = @"
                namespace TestNamespace
                {
                    public class TestService
                    {
                    }
                }
            ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);

            // Assert
            diagnostics.ShouldContain(d => d.Id == "SG300");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForTransientServiceAttribute()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService]
            public class TestService : ITestService
            {
            }

            public interface ITestService
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForScopedServiceAttribute()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [ScopedService]
            public class TestService : ITestService
            {
            }

            public interface ITestService
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                new[] { syntaxTree },
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddScoped<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForSingletonServiceAttribute()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [SingletonService]
            public class TestService : ITestService
            {
            }

            public interface ITestService
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                new[] { syntaxTree },
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddSingleton<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForFirstInterfaceMode_WithNamedArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(mode:RegistrationMode.FirstInterface)]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForFirstInterfaceMode_WithPositionalArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(RegistrationMode.FirstInterface)]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForAllInterfacesMode_WithNamedArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(mode:RegistrationMode.AllInterfaces)]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForAllInterfacesMode_WithPositionalArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(RegistrationMode.AllInterfaces)]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForInstanceMode_WithNamedArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(mode:RegistrationMode.Instance)]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.TestService, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForInstanceMode_WithPositionalArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(RegistrationMode.Instance)]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.TestService, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }


        [Theory]
        [InlineData("Injectable(ServiceLifetime.Transient, RegistrationMode.Manual, typeof(ISecond), typeof(IThird))", "Transient")]
        [InlineData("ScopedService(RegistrationMode.Manual, typeof(ISecond), typeof(IThird))", "Scoped")]
        [InlineData("SingletonService(RegistrationMode.Manual, typeof(ISecond), typeof(IThird))", "Singleton")]
        public void Test_Execute_ManualModeWithPositionalArguments_RegistersSpecifiedInterfaces(string attribute, string lifetime)
        {
            var source = $@"
                using Skanr.Attributes;
                using Microsoft.Extensions.DependencyInjection;

                namespace TestNamespace
                {{
                    [{attribute}]
                    public class TestService : IFirst, ISecond, IThird {{ }}
                    public interface IFirst {{ }}
                    public interface ISecond {{ }}
                    public interface IThird {{ }}
                }}
            ";
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            generatedCode.ShouldContain($"services.Add{lifetime}<global::TestNamespace.ISecond, global::TestNamespace.TestService>();");
            generatedCode.ShouldContain($"services.Add{lifetime}<global::TestNamespace.IThird, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain($"services.Add{lifetime}<global::TestNamespace.IFirst, global::TestNamespace.TestService>();");
            generatedCode.Split('\n').Count(line => line.TrimStart().StartsWith("services.Add")).ShouldBe(2);
            outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForManualMode_WithNamedArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(mode:RegistrationMode.Manual, interfaces:typeof(IBaseService))]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2 : IBaseService
            {
            }

            public interface IBaseService
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IBaseService, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.TestService, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_ForManualMode_WithPositionalArg()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [TransientService(RegistrationMode.Manual, typeof(IBaseService))]
            public class TestService : ITestService2, ITestService
            {
            }

            public interface ITestService
            {
            }
            public interface ITestService2 : IBaseService
            {
            }

            public interface IBaseService
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.IBaseService, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.TestService, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService2, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_WithPreprocessorLabel()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;

        namespace TestNamespace
        {
            [Injectable(ServiceLifetime.Transient, PreprocessorLabel = ""MY_FEATURE"")]
            public class TestService : ITestService
            {
            }

            public interface ITestService
            {
            }
        }
    ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences();

            var compilation = CSharpCompilation.Create("TestAssembly",
                new[] { syntaxTree },
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("#if MY_FEATURE");
            generatedCode.ShouldContain("services.AddTransient<global::TestNamespace.ITestService, global::TestNamespace.TestService>();");
            generatedCode.ShouldContain("#endif");
        }


        private static void AssertGeneratedRegistrationsCompile(string source, params string[] expectedRegistrations)
        {
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

            var driver = CSharpGeneratorDriver.Create(new ServiceRegistrationGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var generatedCode = outputCompilation.SyntaxTrees.Skip(1).Single().ToString();
            foreach(var registration in expectedRegistrations)
            {
                generatedCode.ShouldContain(registration);
            }
        }

        private sealed class TestServiceCollection : List<ServiceDescriptor>, IServiceCollection
        {
        }

        private static IEnumerable<MetadataReference> GetMetadataReferences()
        {
            var dotnetPath = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            IEnumerable<MetadataReference>? metadataReferences =
            [
                MetadataReference.CreateFromFile(Path.Combine(dotnetPath, "System.Private.CoreLib.dll")),
                MetadataReference.CreateFromFile(Path.Combine(dotnetPath, "System.Runtime.dll")), // Explicitly add System.Runtime
                MetadataReference.CreateFromFile(Path.Combine(dotnetPath, "System.ComponentModel.dll")),
                MetadataReference.CreateFromFile(typeof(InjectableAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ServiceLifetime).Assembly.Location), // Ensure all necessary references are included
                // Explicitly add netstandard.dll
                MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "netstandard.dll"))
            ];
            return metadataReferences;
        }

        [Fact]
        public void Test_Execute_GeneratesExpectedCode_WithExternalNamespace()
        {
            // Arrange
            var source = @"
        using Skanr.Attributes;
        using Microsoft.Extensions.DependencyInjection;
        using Skanr.UnitTests.Fakes;

        namespace TestNamespace
        {
        [Injectable(ServiceLifetime.Transient)]
        public class TestService : Skanr.UnitTests.Fakes.IFakeInterface
        {
        }
        }
        ";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);

            var metadataReferences = GetMetadataReferences().ToList();
            // Add reference to the assembly containing FakeImpl and IFakeInterface
            metadataReferences.Add(MetadataReference.CreateFromFile(typeof(Fakes.IFakeInterface).Assembly.Location));

            var compilation = CSharpCompilation.Create("TestAssembly",
                [syntaxTree],
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new ServiceRegistrationGenerator();
            var driver = CSharpGeneratorDriver.Create(generator);

            // Act
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

            // Print generated source code
            foreach(var tree in outputCompilation.SyntaxTrees)
            {
                _testOutputHelper.WriteLine(tree.ToString());
            }

            // Assert
            var generatedTrees = outputCompilation.SyntaxTrees.ToList();
            generatedTrees.Count.ShouldBe(2);
            var generatedCode = generatedTrees[1].ToString();
            generatedCode.ShouldContain("public static partial class SkanrServiceRegistration");
            generatedCode.ShouldContain("services.AddTransient<global::Skanr.UnitTests.Fakes.IFakeInterface, global::TestNamespace.TestService>();");
            generatedCode.ShouldNotContain("using global::Skanr.UnitTests.Fakes;");
        }
    }
}