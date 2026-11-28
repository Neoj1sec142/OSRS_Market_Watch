using System.Net;
using System.Text;
using MarketAPI.Data;
using MarketAPI.Extensions.System;
using MarketAPI.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketAPI.Tests;

internal sealed class IngestionFixture : IAsyncLifetime
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("market-ingestion-");
    public string DatabasePath => Path.Combine(_directory.FullName, "market.db");
    public IngestionHost Host { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Host = new IngestionHost(DatabasePath);
        await Host.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await Host.DisposeAsync();
        _directory.Delete(recursive: true);
    }
}

internal sealed class IngestionHost : IAsyncDisposable
{
    public const string CrashMarker = "Collection paused inside aggregate insert";
    public const string FaultKey = "MarketCollector:SimulateFailureAfterSnapshots";
    public const long BucketTimestamp = 1_800_000_000;

    private readonly string _connectionString;
    public ServiceProvider Services { get; }
    public ConfigurationManager Configuration { get; } = new();
    public TestEnvironment Environment { get; } = new();
    public TestLogs Logs { get; } = new();
    public AdjustableClock Clock { get; } = new();
    public long Price { get; set; } = 120;
    public long AggregatePrice { get; set; } = 115;

    public IngestionHost(string path)
    {
        Environment.ContentRootPath = Path.GetDirectoryName(path)!;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            ForeignKeys = true
        }.ToString();
        Configuration["ConnectionStrings:MarketDb"] = _connectionString;
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Configuration);
        services.AddSingleton<IHostEnvironment>(Environment);
        services.AddSingleton<IWebHostEnvironment>(Environment);
        services.AddLogging(logging => logging.AddProvider(Logs));
        services.AddDataStores(Configuration);
        services.AddRequiredServices();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddAppSettings(Configuration);
        services.AddHttpClient<OsrsWikiClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new WikiHandler(this));
        Services = services.BuildServiceProvider();
    }

    public Task InitializeAsync() =>
        SqliteDatabaseInitializer.InitializeAsync(Services, _connectionString);

    public MarketDbContext CreateContext() =>
        Services.GetRequiredService<IDbContextFactory<MarketDbContext>>().CreateDbContext();

    public async Task<MarketIngestionResult> IngestAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MarketIngestionService>().IngestAsync();
    }

    public ValueTask DisposeAsync() => Services.DisposeAsync();

    private sealed class WikiHandler(IngestionHost host) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            var json = request.RequestUri!.Segments[^1] switch
            {
                "mapping" => """[{"id":1,"name":"Test item"}]""",
                "latest" => $$$$"""{"data":{"1":{"high":{{{{host.Price}}}},"low":100,"highTime":1800000000},"999":{"high":1}}}""",
                "5m" or "1h" => $$$$"""{"timestamp":{{{{BucketTimestamp}}}},"data":{"1":{"avgHighPrice":{{{{host.AggregatePrice}}}},"avgLowPrice":108,"highPriceVolume":10,"lowPriceVolume":15},"999":{"avgHighPrice":1}}}""",
                _ => throw new InvalidOperationException($"Unexpected Wiki request {request.RequestUri}")
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}

internal sealed class AdjustableClock : TimeProvider
{
    private long _offsetTicks;

    public void Advance(TimeSpan offset) => Interlocked.Add(ref _offsetTicks, offset.Ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));
}

internal sealed class TestEnvironment : IWebHostEnvironment
{
    public string EnvironmentName { get; set; } = Environments.Development;
    public string ApplicationName { get; set; } = "MarketAPI.Tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}

internal sealed class TestLogs : ILoggerProvider
{
    public List<(string Message, Dictionary<string, object?> Fields)> Warnings { get; } = [];
    public Action<string>? BeforeLog { get; set; }

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);

    public void Dispose() { }

    private sealed class CaptureLogger(TestLogs capture) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning || capture.BeforeLog is not null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            capture.BeforeLog?.Invoke(formatter(state, exception));
            if (logLevel == LogLevel.Warning && state is IEnumerable<KeyValuePair<string, object?>> fields)
                capture.Warnings.Add((formatter(state, exception), fields.ToDictionary()));
        }
    }
}
