using MarketAPI.Diagnostics;
using MarketAPI.Extensions.System;

await using var app = AppBuilderExtensions.BuildMarketWatch();
var recorder = app.Services.GetRequiredService<FlightRecorder>();
var diagnostics = app.Services.GetRequiredService<OperationalMonitor>();
var graceful = false;
var operation = "ConfigureHost";

Exception? FindWorkerFault()
{
    try
    {
        return app.Services.GetServices<IHostedService>().OfType<BackgroundService>()
            .Select(service => service.ExecuteTask?.Exception?.GetBaseException())
            .FirstOrDefault(exception => exception != null);
    }
    catch (Exception)
    {
        // Host construction can fail before every hosted service can be resolved.
        return null;
    }
}

void OnUnhandledException(object sender, UnhandledExceptionEventArgs args)
{
    if (args.IsTerminating && args.ExceptionObject is Exception error)
    {
        // The fatal thread may be in logging code. Make a bounded attempt without logging providers.
        recorder.RecordCritical(recorder.NewEvent(FlightEventKind.FatalManagedException) with
        {
            Operation = "UnhandledManagedException",
            Error = DiagnosticError.Classify(error)
        });
    }
}

AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
try
{
    await recorder.StartAsync();
    diagnostics.ReportLifecycle(FlightEventKind.Startup);
    diagnostics.ReportPreviousInstance();
    app.UseMarketWatch();
    operation = "InitializeSqlite";
    await app.InitializeMarketWatchAsync();
    operation = "StartHost";
    await app.StartAsync();
    operation = "RunHost";
    await app.WaitForShutdownAsync();
    var workerFault = FindWorkerFault();
    if (workerFault == null)
        graceful = true;
    else
    {
        diagnostics.RecordFailure(FlightEventKind.FatalManagedException, "BackgroundService", workerFault, critical: true);
        Environment.ExitCode = 1;
    }
}
catch (Exception ex)
{
    // A worker can stop the host while Kestrel is still starting. Retain its
    // failure alongside the original host exception propagated to the caller.
    var workerFault = operation is "StartHost" or "RunHost" ? FindWorkerFault() : null;
    diagnostics.RecordFailure(
        workerFault != null || operation == "RunHost" ? FlightEventKind.FatalManagedException : FlightEventKind.StartupFailed,
        workerFault == null ? operation : "BackgroundService", workerFault ?? ex, critical: true);
    throw;
}
finally
{
    AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
    if (await recorder.StopAsync(graceful))
        diagnostics.ReportLifecycle(FlightEventKind.GracefulShutdown);
}
