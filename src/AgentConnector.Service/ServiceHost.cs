using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;

namespace AgentConnector.Service;

internal static class ServiceHost
{
    internal const string Name = "AgentConnector";
    internal const int Port = 8780;

    // No default configuration providers: neither URLs nor extra Kestrel endpoints
    // can be supplied by launch arguments, environment variables or JSON files.
    internal static IHost Build(int port = Port, ServiceIpcOptions? ipcOptions = null)
    {
        var effectiveIpc = ipcOptions ?? ServiceIpcOptions.CreateDefault();
        var builder = new HostBuilder()
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureLogging(logging =>
            {
                logging.AddFilter("Microsoft", LogLevel.Warning);
                if (!WindowsServiceHelpers.IsWindowsService())
                    logging.AddSimpleConsole(options => options.SingleLine = true);
            })
            .UseWindowsService(options => options.ServiceName = Name)
            .ConfigureServices(services =>
            {
                // Use an existing source. LocalService must not create registry keys.
                services.PostConfigure<EventLogSettings>(settings =>
                {
                    settings.SourceName = "Application";
                    settings.Filter = (_, level) => level >= LogLevel.Information;
                });

                services.AddSingleton(effectiveIpc);
                services.AddSingleton<PipeIpcHostedService>();
                services.AddHostedService(sp => sp.GetRequiredService<PipeIpcHostedService>());
            })
            .ConfigureWebHost(web => web
                .UseSetting(WebHostDefaults.PreventHostingStartupKey, "true")
                .UseKestrel(options =>
                {
                    options.AddServerHeader = false;
                    options.Listen(IPAddress.Loopback, port);
                })
                .Configure(app =>
                {
                    var lifetime = app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>();
                    app.Run(context => HealthAsync(context, lifetime));
                }), options => options.SuppressEnvironmentConfiguration = true);

        return builder.Build();
    }

    // ApplicationStarted fires after Kestrel starts. Cancellation tokens are
    // monotonic, including when a stop request overlaps startup.
    internal static string Status(IHostApplicationLifetime lifetime)
    {
        bool started = lifetime.ApplicationStarted.IsCancellationRequested;
        return lifetime.ApplicationStopping.IsCancellationRequested ? "stopping"
            : started ? "ready" : "starting";
    }

    private static async Task HealthAsync(HttpContext context, IHostApplicationLifetime lifetime)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";

        if (request.Host.Value != $"127.0.0.1:{context.Connection.LocalPort}" ||
            request.Headers.ContainsKey("Origin"))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (context.Features.Get<IHttpRequestFeature>()?.RawTarget != "/health")
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (request.Method != HttpMethods.Get)
        {
            response.Headers.Allow = HttpMethods.Get;
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var status = Status(lifetime);
        if (status != "ready")
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;

        await response.WriteAsJsonAsync(new { status }, context.RequestAborted);
    }
}
