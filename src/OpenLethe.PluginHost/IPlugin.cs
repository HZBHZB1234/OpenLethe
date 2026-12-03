using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace OpenLethe.Plugins;

/// A server-side DLL mod. One plugin.json per plugin directory selects the assembly; the host
/// instantiates the single implementation, calls ConfigureServices BEFORE the web host is
/// built (so plugin services can be injected into anything, including later plugins' routes),
/// and MapEndpoints afterwards, so the routes exist when the pipeline starts.
///
/// Implementations must expose a public parameterless constructor and a stable Id - it is the
/// directory name and the log file name.
public interface IPlugin
{
    string Id { get; }

    /// Register services on the host's container. Exceptions here disable the plugin for this
    /// run (logged to logs/plugins/&lt;id&gt;.log); the server keeps starting.
    void ConfigureServices(IServiceCollection services, IConfiguration cfg);

    /// Add routes. Called after Build(), before Run(). Exceptions here are logged and the
    /// server keeps running with whatever the plugin mapped before throwing.
    void MapEndpoints(IEndpointRouteBuilder app);
}
