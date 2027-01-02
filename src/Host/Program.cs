using Exercita.Host;
using Exercita.Host.PhotoReviews;
using System.Data.Common;
using Exercita.Host.Worksheets;
using Exercita.Host.Repractice;
using Microsoft.EntityFrameworkCore;
using Exercita.Database;
using Exercita.Database.Repositories;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Exercita.Service;
using Exercita.Consul;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddExercitaConsulConfiguration(builder.Configuration);

builder.Configuration.AddExercitaLokiSink();
builder.Host.UseExercitaSerilog("Ruoyu.Study.Homework");

var consulOptions = ExercitaConsulOptions.Bind(builder.Configuration);
var consulRuntimeState = ExercitaConsulRuntimeState.Instance;

// HTTP listen port is hardcoded to 5009 (not configurable via Endpoints:Http).
// host port mapping is controlled by start.sh: -p ${Port}:5009.
const int httpPort = 5009;
const string defaultPostgreSqlPort = "5432";

// 16 MiB admits a 10 MiB practice answer photo carried as base64 JSON (~13.3 MiB) plus its envelope.
const long maxRequestBodySizeBytes = 16 * 1024 * 1024;
// Bound concurrent sockets against socket exhaustion without throttling the portals' pooled
// keep-alive connections; database concurrency is bounded by the Npgsql pool, not by this cap.
const int maxConcurrentConnections = 1024;
const int maxConcurrentUpgradedConnections = 16;

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxRequestBodySizeBytes;
    options.Limits.MaxConcurrentConnections = maxConcurrentConnections;
    options.Limits.MaxConcurrentUpgradedConnections = maxConcurrentUpgradedConnections;
    options.ListenAnyIP(httpPort, listenOptions =>
    {
        listenOptions.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
    });
});

var connectionString = SharedPostgreSqlConnectionStringFactory.BuildOrFallback(
    builder.Configuration,
    builder.Configuration.GetConnectionString("Default"));
builder.Services.AddDbContext<HomeworkDbContext>(options =>
{
    options.UseNpgsql(connectionString);
});

builder.Services.AddScoped<IHomeworkRepository, HomeworkRepository>();
builder.Services.AddScoped<IHomeworkDetailRepository, HomeworkDetailRepository>();
builder.Services.AddScoped<IHomeworkProcessLogRepository, HomeworkProcessLogRepository>();
builder.Services.AddScoped<IHomeworkDailySubmissionRepository, HomeworkDailySubmissionRepository>();
builder.Services.AddScoped<IHomeworkAnnotationRepository, HomeworkAnnotationRepository>();
builder.Services.AddScoped<IHomeworkAttachmentRepository, HomeworkAttachmentRepository>();
ImageProcessing.OrientationOptions.Register(builder.Services,builder.Configuration,connectionString);
builder.Services.AddSingleton<HomeworkImages>();
builder.Services.AddSingleton<IHomeworkPhotos>(services => services.GetRequiredService<HomeworkImages>());
builder.Services.AddSingleton<IAssignmentDeletion>(services => services.GetRequiredService<HomeworkImages>());
builder.Services.AddScoped<IHomeworkImageCleaner, HomeworkImageCleaner>();
builder.Services.AddHostedService<Exercita.Host.HomeworkImageCleanupWorker>();
builder.Services.AddScoped<IUploadDigests, UploadDigests>();
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<HomeworkDomainService>();

builder.Services.AddSingleton<WorksheetFiles>();
builder.Services.AddSingleton<WorksheetRenderer>();
builder.Services.AddHomeworkReview(builder.Configuration);
builder.Services.AddHostedService<WorksheetCleanup>();

builder.AddPractice();
var app = builder.Build();

app.Logger.LogInformation("Exercita Service starting");
app.Logger.LogInformation("Endpoints: HTTP={HttpPort}", httpPort);
app.Logger.LogInformation(
    "Consul startup diagnostics: Address={Address}, Token={Token}, Source={Source}, KeyCount={KeyCount}, Prefixes={Prefixes}, LastError={LastError}",
    $"{consulOptions.Host}:{consulOptions.Port}",
    StartupDiagnosticsFormatter.SecretPresence(consulOptions.Token),
    consulRuntimeState.Source,
    consulRuntimeState.KeyCount,
    StartupDiagnosticsFormatter.SummarizePrefixes(consulRuntimeState.LoadedPrefixes),
    StartupDiagnosticsFormatter.SummarizeError(consulRuntimeState.LastError));
if (!string.IsNullOrEmpty(connectionString))
{
    var csb = new DbConnectionStringBuilder { ConnectionString = connectionString };
    var pool = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
    app.Logger.LogInformation("Database pool: {Pool}", StartupDiagnosticsFormatter.SummarizePostgreSqlPool(
        pool.MaxPoolSize, pool.MinPoolSize, pool.ConnectionIdleLifetime, pool.ConnectionPruningInterval, pool.Timeout, pool.Pooling));
    app.Logger.LogInformation("Database: PostgreSQL {Host}:{Port}/{Database}", csb["Host"], csb.TryGetValue("Port", out var dbPort) ? dbPort : defaultPostgreSqlPort, csb["Database"]);
}
app.Logger.LogInformation(
    "Effective configuration diagnostics: PostgreSqlHost={PostgreSqlHost}, PostgreSqlPort={PostgreSqlPort}, PostgreSqlUsername={PostgreSqlUsername}, PostgreSqlPassword={PostgreSqlPassword}, DatabaseName={DatabaseName}",
    StartupDiagnosticsFormatter.SummarizeValue(builder.Configuration["PostgreSql:Host"]),
    StartupDiagnosticsFormatter.SummarizeValue(builder.Configuration["PostgreSql:Port"]),
    StartupDiagnosticsFormatter.SummarizeValue(builder.Configuration["PostgreSql:Username"]),
    StartupDiagnosticsFormatter.SecretPresence(builder.Configuration["PostgreSql:Password"]),
    StartupDiagnosticsFormatter.SummarizeValue(builder.Configuration["Database:Name"]));

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<HomeworkDbContext>();
    var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
    await DatabaseInitializer.InitializeAsync(dbContext, loggerFactory);
}

app.MapNormalHttpEndpoints(ReviewRoutes.ConsistentReviewAsync);
app.MapHomeworkImages();
app.MapWorksheets();
app.MapPractice();
app.MapHomeworkReview();
app.MapPeriodicCheckInEndpoints();
app.MapVocabularyPlanEndpoints();
app.MapGet("/", () => "Homework WebAPI host is running.");

app.Run();
