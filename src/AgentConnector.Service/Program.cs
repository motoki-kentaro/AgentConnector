using AgentConnector.Service;

try
{
    using var host = ServiceHost.Build();
    var log = host.Services.GetRequiredService<ILogger<Program>>();
    var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

    // Last-chance diagnostic only. Never suppress a fatal runtime exception.
    AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        log.LogCritical(args.ExceptionObject as Exception, "AgentConnector unhandled exception");

    using var stopping = lifetime.ApplicationStopping.Register(
        () => log.LogInformation("AgentConnector stop requested"));

    try
    {
        log.LogInformation("AgentConnector starting");
        await host.StartAsync();
        log.LogInformation("AgentConnector HTTP listener started on 127.0.0.1:{Port}", ServiceHost.Port);
        if (ServiceHost.Status(lifetime) == "ready")
            log.LogInformation("AgentConnector ready");
    }
    catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
    {
        // Stop can race with binding the socket.
    }
    catch (Exception error)
    {
        log.LogCritical(error, "AgentConnector startup failed");
        return 1;
    }

    try
    {
        await host.WaitForShutdownAsync();
        log.LogInformation("AgentConnector stopped");
        return 0;
    }
    catch (Exception error)
    {
        log.LogCritical(error, "AgentConnector terminated abnormally");
        return 1;
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"AgentConnector host initialization or disposal failed: {error.GetType().Name}");
    return 1;
}
