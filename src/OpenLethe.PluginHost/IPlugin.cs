using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace OpenLethe.Plugins;

/// A server-side DLL mod. Dropping the assembly (plus whatever private dependencies it needs)
/// into the plugin directory is the whole installation: the host scans that tree recursively,
/// instantiates every IPlugin implementation it finds, calls ConfigureServices BEFORE the web
/// host is built (so plugin services can be injected into anything, including later plugins'
/// routes), and MapEndpoints afterwards, so the routes exist when the pipeline starts.
///
/// Implementations must expose a public parameterless constructor. Id is free-form but must be
/// unique - it names the plugin in the host log.
public interface IPlugin
{
    string Id { get; }

    /// Register services on the host's container. Exceptions here disable the plugin for this
    /// run (logged to logs/plugins/&lt;assembly&gt;.log); the server keeps starting.
    void ConfigureServices(IServiceCollection services, IConfiguration cfg);

    /// Add routes. Called after Build(), before Run(). Exceptions here are logged and the
    /// server keeps running with whatever the plugin mapped before throwing.
    void MapEndpoints(IEndpointRouteBuilder app);
}
