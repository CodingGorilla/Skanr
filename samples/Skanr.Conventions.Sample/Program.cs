using Microsoft.Extensions.DependencyInjection;
using Skanr.Conventions.Sample;
using Skanr.Conventions.Sample.AllInterfaces;
using Skanr.Conventions.Sample.Handlers;
using Skanr.Conventions.Sample.Matching;
using Skanr.Conventions.Sample.Plugins;
using Skanr.Conventions.Sample.Processors;
using Skanr.Conventions.Sample.Self;

// The source generator creates RegisterServices at compile time from the rules
// in ScanRules.cs; no runtime assembly scanning is needed.
var services = new ServiceCollection();
services.RegisterServices();

// Scope validation catches scoped services resolved from the root provider.
using var provider = services.BuildServiceProvider(validateScopes: true);
using var scope = provider.CreateScope();
using var anotherScope = provider.CreateScope();

// MatchingInterface finds both local and shared-assembly greetings.
// Scoped instances are reused within a scope, but not across scopes.
var greeting = scope.ServiceProvider.GetRequiredService<IGreeting>();
Console.WriteLine($"MatchingInterface: {greeting.Greet()}");
Console.WriteLine($"Shared assembly: {scope.ServiceProvider.GetRequiredService<IExternalGreeting>().Greet()}");
Console.WriteLine($"Scoped: same scope = {ReferenceEquals(greeting, scope.ServiceProvider.GetRequiredService<IGreeting>())}, " +
                  $"different scope = {ReferenceEquals(greeting, anotherScope.ServiceProvider.GetRequiredService<IGreeting>())}");

// Both interfaces are registered separately; resolving them does not imply
// that the container shares one ReportSource instance between the interfaces.
Console.WriteLine($"AllInterfaces: {scope.ServiceProvider.GetRequiredService<IReportSource>().GetReport()}, " +
                  scope.ServiceProvider.GetRequiredService<IHealthStatus>().GetStatus());

// Self registers Clock as a singleton. The rule's assembly override excludes
// ExternalOnlyService, despite the shared ScanAssembly declaration.
var clock = scope.ServiceProvider.GetRequiredService<Clock>();
Console.WriteLine($"Self singleton: shared across scopes = {ReferenceEquals(clock, anotherScope.ServiceProvider.GetRequiredService<Clock>())}");
Console.WriteLine($"Self assembly override: external service excluded = {provider.GetService<ExternalOnlyService>() is null}");

// GetServices returns all implementations allowed by the plugin rule.
// A class target instead registers the matching descendant by its concrete type.
var plugins = scope.ServiceProvider.GetServices<IPlugin>()
    .Select(plugin => plugin.Name)
    .OrderBy(name => name);
Console.WriteLine($"AllTypesOf interface: {string.Join(", ", plugins)}");
Console.WriteLine($"AllTypesOf base class: {scope.ServiceProvider.GetRequiredService<JsonProcessor>().Process()}");

// The open generic target discovers a closed IHandler<Order> registration.
// Transient services are created each time they are resolved.
var orderHandler = scope.ServiceProvider.GetRequiredService<IHandler<Order>>();
Console.WriteLine($"ImplementationsClosing: {orderHandler.Handle(new Order("A-123"))}");
Console.WriteLine($"Transient: new instance = {!ReferenceEquals(orderHandler, scope.ServiceProvider.GetRequiredService<IHandler<Order>>())}");
