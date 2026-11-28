using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Exercita.Database;
using Exercita.Database.Repositories;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Exercita.Service;
using Exercita.Consul;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddExercitaConsulConfiguration(builder.Configuration);

// ========== Serilog (Console + Grafana Loki) ==========
builder.Configuration.AddExercitaLokiSink();
builder.Host.UseExercitaSerilog("Ruoyu.Study.Homework");

var consulOptions = ExercitaConsulOptions.Bind(builder.Configuration);
var consulRuntimeState = ExercitaConsulRuntimeState.Instance;

// HTTP listen port is hardcoded to 5009 (not configurable via Endpoints:Http).
// host port mapping is controlled by start.sh: -p ${Port}:5009.
const int httpPort = 5009;

builder.WebHost.ConfigureKestrel(options =>
{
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
builder.Services.AddHttpClient<IHomeworkImageCleaner, HomeworkImageCleaner>(client =>
{
    client.BaseAddress = new Uri((builder.Configuration["StudentService:Url"] ?? "http://localhost:5005").TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<Exercita.Host.HomeworkImageCleanupWorker>();
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<HomeworkDomainService>();

// The BFF is the user authentication and authorization boundary. This internal service trusts
// canonical identifiers injected into request bodies and queries and does not parse user JWTs.
// The pipeline still calls UseAuthentication/UseAuthorization. AddStorageReferences used to
// register the authentication and authorization services that make those calls valid; ADR-0030
// step 4 removed it without a replacement, so the host crashed at startup (issue IKTMXN).
// Register the (empty) services the same way the other Study hosts do; no scheme or policy is
// added because this service parses no user JWTs.
builder.Services.AddAuthentication();
builder.Services.AddAuthorization();


var app = builder.Build();

app.Logger.LogInformation("Homework Service starting");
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
    app.Logger.LogInformation("Database: PostgreSQL {Host}:{Port}/{Database}", csb["Host"], csb.TryGetValue("Port", out var dbPort) ? dbPort : "5432", csb["Database"]);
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

app.UseAuthentication();
app.UseAuthorization();

app.MapNormalHttpEndpoints();
app.MapPeriodicCheckInEndpoints();
app.MapVocabularyPlanEndpoints();
app.MapGet("/", () => "Homework WebAPI host is running.").AllowAnonymous();


app.Run();
