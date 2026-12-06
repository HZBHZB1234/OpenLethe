using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Plugins;

namespace OpenLethe.TestPlugin;

/// Marker type the loader tests look for in the host's service collection.
public sealed record FixtureMarker(string Id);

/// A normal plugin: registers a marker service and maps one route.
public sealed class FixturePlugin : IPlugin
{
    public string Id => "fixture-one";

    public void ConfigureServices(IServiceCollection services, IConfiguration cfg) =>
        services.AddSingleton(new FixtureMarker(Id));

    public void MapEndpoints(IEndpointRouteBuilder app) =>
        app.MapGet("/plugin/fixture-one", () => "one");
}

/// A second plugin in the SAME assembly: the loader must instantiate every IPlugin it finds.
public sealed class SecondFixturePlugin : IPlugin
{
    public string Id => "fixture-two";

    public void ConfigureServices(IServiceCollection services, IConfiguration cfg)
    {
    }

    public void MapEndpoints(IEndpointRouteBuilder app) =>
        app.MapGet("/plugin/fixture-two", () => "two");
}

/// Throws before the host is built: it must be logged and skipped, never fatal.
public sealed class ThrowingPlugin : IPlugin
{
    public string Id => "fixture-throws";

    public void ConfigureServices(IServiceCollection services, IConfiguration cfg) =>
        throw new InvalidOperationException("fixture: ConfigureServices deliberately fails");

    public void MapEndpoints(IEndpointRouteBuilder app) =>
        app.MapGet("/plugin/fixture-throws", () => "should never be mapped");
}
