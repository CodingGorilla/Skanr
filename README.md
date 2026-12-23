![Skanr logo](icon.png)

# Skanr

Skanr generates .NET dependency injection (DI) registrations at compile time. Unlike runtime scanners, it adds no reflection-based assembly scanning at startup, and its generated type references support trimming and Native AOT.

Version 1.4.0 adds opt-in convention scanning alongside attribute-based registration.

## Before and after

Without Skanr, every service is registered by hand, and each new service means another line to remember:

```csharp
builder.Services.AddSingleton<IClock, Clock>();
builder.Services.AddScoped<IOrderService, OrderService>();
builder.Services.AddScoped<IOrderRepository, OrderRepository>();
builder.Services.AddTransient<IEmailSender, EmailSender>();
// ...and another line for every new service
```

With Skanr, each class is marked once, where it is defined, and one call registers them all. The registrations are generated at compile time:

```csharp
[SingletonService]
public class Clock : IClock { }

[ScopedService]
public class OrderService : IOrderService { }

[ScopedService]
public class OrderRepository : IOrderRepository { }

[TransientService]
public class EmailSender : IEmailSender { }
```

```csharp
builder.Services.RegisterServices();
```

With [convention scanning](#convention-scanning), classes that follow a naming pattern need no attributes at all:

```csharp
[assembly: ScanServices(ScanConvention.MatchingInterface, ServiceLifetime.Scoped)]
```

## Table of Contents
- [Before and after](#before-and-after)
- [Description](#description)
- [Project links](#project-links)
- [Installation](#installation)
- [Usage](#usage)
- [Attributes](#attributes)
- [Convention scanning](#convention-scanning)
- [Samples](#samples)
- [License](#license)

## Description

Use built-in attributes or convention rules to discover services and generate standard `Microsoft.Extensions.DependencyInjection` registrations with your chosen lifetimes. Convention rules can scan the current assembly and selected referenced assemblies at build time.

Trimming and Native AOT compatibility also depend on your application's services, registrations, and dependencies.

## Project links

- [Source code](https://github.com/CodingGorilla/Skanr)
- [Report an issue](https://github.com/CodingGorilla/Skanr/issues)
- [Releases](https://github.com/CodingGorilla/Skanr/releases)

## Installation

To install Skanr, add the following package reference to your .NET project:

```xml
<PackageReference Include="Skanr" Version="1.4.1" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
<PackageReference Include="Skanr.Attributes" Version="1.4.1" />
```

## Usage

To use Skanr, apply the provided attributes to your classes and configure the DI container in the `Program.cs` file.

The generated `SkanrServiceRegistration` class uses a namespace derived from the assembly name, which may differ from the project's root namespace. Each dot-separated segment is normalized as follows:

- Invalid identifier characters are replaced with `_`, and empty segments become `_`.
- A segment starting with a character valid only after the first position, such as a digit, is prefixed with `_`.
- C# keywords are escaped with `@`.

For example, `My-App` becomes `My_App`, `123.Services` becomes `_123.Services`, and `My.class` becomes `My.@class`. Import that namespace to call `RegisterServices`, and use the same namespace when implementing the optional partial `SkanrServiceRegistration` class. Different assembly names can normalize to the same namespace.

### Example

```csharp name=samples/Skanr.AspNetWebAPI/Program.cs
namespace Skanr.AspNetWebAPI
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Add services to the container.
            builder.Services.AddAuthorization();

            // Register Skanr services
            builder.Services.RegisterServices();

            var app = builder.Build();

            // Configure the HTTP request pipeline.
            app.UseHttpsRedirection();
            app.UseAuthorization();

            var summaries = new[]
            {
                "Freezing", "Bracing", "Chilly", "Cool", "Mild", "Warm", "Balmy", "Hot", "Sweltering", "Scorching"
            };

            app.MapGet("/weatherforecast", (HttpContext httpContext) =>
            {
                var forecast = Enumerable.Range(1, 5).Select(index =>
                    new WeatherForecast
                    {
                        Date = DateOnly.FromDateTime(DateTime.Now.AddDays(index)),
                        TemperatureC = Random.Shared.Next(-20, 55),
                        Summary = summaries[Random.Shared.Next(summaries.Length)]
                    })
                    .ToArray();
                return forecast;
            });

            app.Run();
        }
    }
}
```

### Applying Attributes

Use the provided attributes to mark classes or record classes for DI registration:

```csharp
using Skanr.Attributes;

public interface IClock
{
}

[SingletonService]
public record class Clock : IClock;
```

Partial classes and partial record classes are processed once per type, even when they have multiple declarations. Each applied registration attribute is still honored.

## Attributes

Skanr provides several attributes to control the DI registration of your classes:

- `InjectableAttribute`: Base attribute for DI registration.
- `SingletonServiceAttribute`: Registers the class as a singleton service.
- `ScopedServiceAttribute`: Registers the class with a scoped lifetime.
- `TransientServiceAttribute`: Registers the class with a transient lifetime.

Only these built-in attributes are supported. Applying a custom attribute derived from one of them produces an `SG006` error.
Abstract, static, or inaccessible implementation classes (including file-local classes) produce an `SG009` error and are not registered.

### Registration modes

All four attributes support the following `RegistrationMode` values:

- `Auto` (default): register the first directly declared interface, or the class itself if there are none.
- `FirstInterface`: register the first directly declared interface, or the class itself if there are none.
- `AllInterfaces`: register every implemented interface, including interfaces inherited through a base class or another interface. An interface inaccessible to generated code produces an `SG008` error.
- `Instance`: register the class itself.
- `Manual`: register the interfaces supplied to the attribute, or the class itself if none are supplied.

For example, manual mode selects the requested interfaces rather than the first one:

```csharp
using Skanr.Attributes;

[ScopedService(RegistrationMode.Manual, typeof(IReader), typeof(IWriter))]
public class Store : IReader, IWriter { }

public interface IReader { }
public interface IWriter { }
```

For records declared in source, compiler-generated `IEquatable<T>` interfaces are excluded from automatic interface selection; explicitly declared implementations are retained. For inherited records from referenced assemblies, this distinction is not always available, so inherited interfaces are retained.

### Multiple implementations

Apply a service attribute to each implementation to register multiple services for the same interface. The .NET DI container can then inject all registrations as `IEnumerable<T>`:

```csharp
using System.Collections.Generic;
using Skanr.Attributes;

public interface IWork
{
    void Execute();
}

[TransientService(RegistrationMode.Manual, typeof(IWork))]
public class FirstWork : IWork
{
    public void Execute() { }
}

[TransientService(RegistrationMode.Manual, typeof(IWork))]
public class SecondWork : IWork
{
    public void Execute() { }
}

public interface IWorkProcessor
{
    void Process();
}

[TransientService]
public class WorkProcessor(IEnumerable<IWork> work) : IWorkProcessor
{
    public void Process()
    {
        foreach (var item in work)
        {
            item.Execute();
        }
    }
}
```

After calling `RegisterServices`, DI supplies both `IWork` implementations to `WorkProcessor`. Manual mode explicitly selects `IWork`; the default mode selects the first directly declared interface. Do not rely on the order of registrations generated by Skanr.

### Open generic services

Open generic classes can be registered as themselves or against interfaces with matching type parameters in the same order:

```csharp
[TransientService]
public class Repository<T> : IRepository<T> { }

public interface IRepository<T> { }
```

For manual registration, specify an implemented open interface, for example:

```csharp
[TransientService(RegistrationMode.Manual, typeof(IRepository<>))]
public class Repository<T> : IRepository<T> { }
```

Mappings such as `IRepository<List<T>>`, reordered parameters, and types nested in generic types produce an `SG007` error. Generic constraints must still be satisfied when the container closes the implementation type.

### Example

```csharp name=samples/Skanr.AspNetWebAPI/WeatherService.cs
using System;
using Skanr.Attributes;

namespace Skanr.AspNetWebAPI
{
    [TransientService(RegistrationMode.AllInterfaces)]
    [SingletonService(RegistrationMode.Instance)]
    public class WeatherService : IFirstInterface, ISecondInterface
    {
    }

    public interface IFirstInterface
    {
    }

    public interface ISecondInterface
    {
    }
}
```

## Convention scanning

Convention scanning is opt-in. Add `Skanr.Conventions` alongside the packages above:

```xml
<PackageReference Include="Skanr.Conventions" Version="1.4.1" />
```

Declare one or more assembly-level `ScanServices` attributes. Each rule requires a convention and a lifetime:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Skanr.Conventions;

[assembly: ScanServices(ScanConvention.MatchingInterface, ServiceLifetime.Scoped,
    Namespace = "MyApp.Repositories")]
[assembly: ScanServices(ScanConvention.AllTypesOf, ServiceLifetime.Singleton,
    typeof(MyApp.IPlugin))]
[assembly: ScanServices(ScanConvention.ImplementationsClosing, ServiceLifetime.Transient,
    typeof(MyApp.IHandler<>))]
```

Each rule scans the current assembly. To share additional assemblies across rules, declare marker types from those assemblies:

```csharp
[assembly: ScanAssembly(typeof(ExternalServices.AssemblyMarker))]
[assembly: ScanAssembly(typeof(OtherServices.AssemblyMarker))]
```

By default, each rule scans the shared assemblies. A nonempty `Assemblies` list replaces the shared assemblies for that rule:

```csharp
[assembly: ScanServices(ScanConvention.Self, ServiceLifetime.Transient,
    Assemblies = new[] { typeof(SpecificServices.AssemblyMarker) })]
```

The current assembly is always scanned. To scan only it, set `Assemblies` to a marker type from the current assembly. An omitted or empty list uses the shared assemblies. Repeated markers for the same assembly are deduplicated.

The optional `Namespace` filter matches that namespace and its descendants. Scanning considers concrete classes and record classes accessible to the generated code; abstract, static, private, and file-local implementations are excluded. Without any `ScanServices` attributes, no convention scanning occurs.

Available conventions:

- `MatchingInterface`: register each class against implemented interfaces named `I` followed by the class name.
- `AllInterfaces`: register each class against its implemented interfaces, including inherited interfaces, except the interfaces listed below.
- `Self`: register each class as itself.
- `AllTypesOf`: provide a closed interface or class type. Matching interface implementations are registered as that interface; matching class descendants are registered as themselves.
- `ImplementationsClosing`: provide an open generic interface such as `typeof(IHandler<>)`. Each matching closed interface, such as `IHandler<Order>`, is registered against its implementation.

`MatchingInterface` and `AllInterfaces` ignore these interfaces during automatic discovery:
`IDisposable`, `IAsyncDisposable`, `IEnumerable`, `IEnumerator`, `IEnumerable<T>`, `IEnumerator<T>`,
`IAsyncEnumerable<T>`, `IAsyncEnumerator<T>`, `IComparable`, `IComparable<T>`, and `IEquatable<T>`.
Other system interfaces remain eligible. These interfaces can still be selected explicitly with `AllTypesOf` or `ImplementationsClosing`.

Open-generic registrations have the same mapping restrictions described above. Invalid rules produce `SG010`; unsupported generic mappings produce `SG007`.

Rules that register the same service conflict by default. To permit different implementations of the same service, set `AllowMultipleRegistrations = true` on every participating rule. Duplicate service/implementation pairs and conflicts with explicit service attributes always produce `SG011`.

The [convention scanning sample](samples/Skanr.Conventions.Sample) demonstrates all five conventions, service lifetimes, multiple implementations, and assembly selection. Run `dotnet run` from the sample directory. It uses project references to build Skanr from this repository.

## Samples

- [ASP.NET Core Web API](samples/Skanr.AspNetWebAPI): attribute-based registration and custom registrations through a partial class.
- [Convention scanning](samples/Skanr.Conventions.Sample): all five conventions, service lifetimes, multiple implementations, and assembly selection. Its [referenced library](samples/Skanr.Conventions.Sample.External) demonstrates scanning another assembly.

Both runnable samples use project references to build Skanr from this repository. Run `dotnet run` from the sample's directory.

## License

This project is licensed under the MIT License. See the [LICENSE](LICENSE) file for more details.
