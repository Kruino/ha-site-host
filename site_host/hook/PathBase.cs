using System.Runtime.Loader;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

[assembly: HostingStartup(typeof(SiteHostPathBase.Startup))]

// An app at example.com/shop has to know about "/shop" to make correct links and redirects.
// ASP.NET calls that the PathBase, and normally the app's own code sets it. This assembly sets
// it from outside, so the same build works under a path and on a hostname of its own.
//
// .NET runs StartupHook.Initialize before the app's Main (DOTNET_STARTUP_HOOKS), and ASP.NET then
// looks the assembly up by name (ASPNETCORE_HOSTINGSTARTUPASSEMBLIES).
internal class StartupHook
{
    public static void Initialize()
    {
        var self = typeof(StartupHook).Assembly;
        AssemblyLoadContext.Default.Resolving += (_, name) => name.Name == self.GetName().Name ? self : null;
    }
}

namespace SiteHostPathBase
{
    public class Startup : IHostingStartup
    {
        public void Configure(IWebHostBuilder builder) =>
            builder.ConfigureServices(s => s.AddTransient<IStartupFilter, Filter>());
    }

    class Filter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                // Only the router can reach this app, and it always replaces what a visitor sends here.
                var prefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
                if (prefix.StartsWith('/')) ctx.Request.PathBase = new PathString(prefix);
                return nextMiddleware(ctx);
            });
            next(app);
        };
    }
}
