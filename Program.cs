using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using NexusHome.IoT.API.Controllers;
using NexusHome.IoT.API.Middleware;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Adapters;
using NexusHome.IoT.Infrastructure.Configuration;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using Serilog;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Logging
// ---------------------------------------------------------------------------
builder.Host.UseSerilog((context, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    // The "j" writes text as JSON, so a line break in it cannot start a new line in the log.
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:j}{NewLine}{Exception}"));

// ---------------------------------------------------------------------------
// JWT signing key
//
// Resolved before anything binds JwtAuthentication so that the options pattern
// and the JWT bearer handler always agree on the same key. A signing key
// shipped in source control is equivalent to no signing key at all, so refuse
// to start in production rather than accept forged tokens.
// ---------------------------------------------------------------------------
const string JwtSecretKeyPath = "JwtAuthentication:SecretKey";
var configuredSecret = builder.Configuration[JwtSecretKeyPath];

// Defaults and examples from this repository's history, so anyone can sign with them.
string[] publishedKeys =
[
    "A_MUCH_LONGER_AND_MORE_SECURE_SECRET_KEY_FOR_JWT_SIGNING_256_BITS",
    "CHANGE_ME_AT_LEAST_32_CHARACTERS",
    "ChangeThisToARandomLongSecretValue",
    "GENERATE_RANDOM_256_BIT_KEY_HERE_USE_OPENSSL_RAND_BASE64_32",
    "NexusHome-SuperSecure-JWT-SigningKey-2025-Version",
    "SuperSecretKeyForJWTWhichNeedsToBeAtLeast256BitsLong!@#$%",
    "YourVerySecretKeyThatIsLongEnough123!",
    "nexushome-development-only-signing-key-do-not-use-in-production",
    "super_secret_key_at_least_32_chars_long",
    "your-secret-key-min-32-characters"
];
var useRandomKey = string.IsNullOrWhiteSpace(configuredSecret)
    || configuredSecret.Length < 32
    || publishedKeys.Contains(configuredSecret);

if (useRandomKey)
{
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            $"{JwtSecretKeyPath} must be configured with at least 32 characters and must not be an example from this repository. " +
            "Set it via the JwtAuthentication__SecretKey environment variable or a secret store.");
    }

    builder.Configuration[JwtSecretKeyPath] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}

// ---------------------------------------------------------------------------
// Strongly typed configuration
// ---------------------------------------------------------------------------
builder.Services.Configure<JwtAuthenticationSettings>(builder.Configuration.GetSection("JwtAuthentication"));
builder.Services.Configure<MqttBrokerSettings>(builder.Configuration.GetSection("MqttBroker"));
builder.Services.AddOptions<EnergyRetentionSettings>().BindConfiguration("EnergyRetention")
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<EnergyPriceSettings>().BindConfiguration("EnergyPrice")
    .ValidateDataAnnotations().ValidateOnStart();

const string MaxOfflineTimePath = "DeviceConfiguration:MaxOfflineTimeMinutes";
var maxOfflineMinutes = builder.Configuration.GetValue(MaxOfflineTimePath, 5);
if (maxOfflineMinutes < 1)
{
    throw new InvalidOperationException($"{MaxOfflineTimePath} must be at least 1 minute.");
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(services => new DeviceConnectivity(
    services.GetRequiredService<TimeProvider>(), TimeSpan.FromMinutes(maxOfflineMinutes)));

// ---------------------------------------------------------------------------
// Database
//
// The provider is selectable so the platform runs locally with zero external
// dependencies (Sqlite/InMemory) while production keeps using SQL Server.
// ---------------------------------------------------------------------------
var databaseProvider = builder.Configuration.GetValue("Database:Provider", "SqlServer")!;
var defaultConnection = builder.Configuration.GetConnectionString("DefaultConnection");

// Read for each new context, so the start can still make it read-only.
var sqlite = new SqliteConnectionStringBuilder();

switch (databaseProvider.ToLowerInvariant())
{
    case "inmemory":
        builder.Services.AddDbContext<SmartHomeDbContext>(options => options.UseInMemoryDatabase("NexusHomeIoT"));
        break;

    case "sqlite":
        // appsettings.json has an empty one, which SQLite takes as a temporary database for each connection.
        sqlite.ConnectionString = string.IsNullOrWhiteSpace(defaultConnection) ? "Data Source=nexushome.db" : defaultConnection;
        builder.Services.AddDbContext<SmartHomeDbContext, SqliteSmartHomeDbContext>(options =>
            options.UseSqlite(sqlite.ConnectionString));
        break;

    default:
        builder.Services.AddDbContext<SmartHomeDbContext>(options =>
            options.UseSqlServer(defaultConnection, sqlOptions =>
            {
                // Transient faults are expected when the database container is
                // still warming up alongside the app.
                sqlOptions.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(30),
                    errorNumbersToAdd: null);
                sqlOptions.CommandTimeout(120);
            }));
        break;
}

// ---------------------------------------------------------------------------
// Authentication & authorization
// ---------------------------------------------------------------------------
var jwtSettings = builder.Configuration.GetSection("JwtAuthentication").Get<JwtAuthenticationSettings>()
    ?? new JwtAuthenticationSettings();
if (jwtSettings.ExpirationMinutes < 1)
{
    throw new InvalidOperationException("JwtAuthentication:ExpirationMinutes must be at least 1 minute.");
}

if (jwtSettings.RefreshTokenExpirationDays is < 1 or > 365)
{
    throw new InvalidOperationException("JwtAuthentication:RefreshTokenExpirationDays must be 1 to 365 days.");
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = jwtSettings.ValidateIssuer,
            ValidateAudience = jwtSettings.ValidateAudience,
            ValidateLifetime = jwtSettings.ValidateLifetime,
            ValidateIssuerSigningKey = jwtSettings.ValidateIssuerSigningKey,
            ValidIssuer = jwtSettings.Issuer,
            ValidAudience = jwtSettings.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.SecretKey)),
            ClockSkew = TimeSpan.FromMinutes(jwtSettings.ClockSkewMinutes)
        };

        // Browsers cannot set Authorization headers on WebSocket handshakes, so
        // SignalR clients pass the token as a query string parameter instead.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) &&
                    context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                {
                    context.Token = accessToken;
                }

                return Task.CompletedTask;
            },

            // The database decides on every request, so signing out, a new password, another role and
            // a disabled account count at once, and not when the access token expires.
            OnTokenValidated = async context =>
            {
                var identity = (ClaimsIdentity)context.Principal!.Identity!;
                var session = Guid.TryParse(identity.FindFirst(AuthController.SessionClaim)?.Value, out var sessionId)
                    ? await context.HttpContext.RequestServices.GetRequiredService<SmartHomeDbContext>()
                        .UserSessions.AsNoTracking().Include(s => s.User).SingleOrDefaultAsync(s => s.Id == sessionId)
                    : null;
                if (session is not { User.IsActive: true } || session.PasswordStamp != session.User.PasswordStamp)
                {
                    context.Fail("This sign-in has ended.");
                    return;
                }

                foreach (var role in identity.FindAll(ClaimTypes.Role).ToList())
                {
                    identity.RemoveClaim(role);
                }

                // Every policy asks for a role. Without one, only changing the password is left.
                if (!session.User.MustChangePassword)
                {
                    identity.AddClaim(new Claim(ClaimTypes.Role, session.User.Role));
                }
            },

            OnForbidden = context => context.Response.WriteAsJsonAsync(
                new ProblemDetails
                {
                    Status = StatusCodes.Status403Forbidden,
                    Title = "Not allowed",
                    Detail = context.HttpContext.User.HasClaim(claim => claim.Type == ClaimTypes.Role)
                        ? "Your account may not do this."
                        : "Your password is temporary. Choose your own first, with POST /api/v1/Auth/change-password."
                },
                options: null,
                contentType: "application/problem+json")
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminAccess", policy => policy.RequireRole("Administrator"));
    options.AddPolicy("UserAccess", policy => policy.RequireRole("User", "Administrator"));

    // Applies to every endpoint without its own attribute, so forgetting one
    // leaves the endpoint closed. Login and the health probes opt out.
    options.FallbackPolicy = options.GetPolicy("UserAccess");
});

// ---------------------------------------------------------------------------
// CORS
// ---------------------------------------------------------------------------
// Not in appsettings.json, where a list would win over a comma-separated environment variable.
var allowedOrigins = CorsOrigins.Resolve(
    builder.Configuration,
    "Cors:AllowedOrigins",
    builder.Environment.IsDevelopment()
        ? ["http://localhost:5000", "https://localhost:5001", "http://localhost:5179"]
        : []);

builder.Services.AddCors(options =>
{
    options.AddPolicy("BlazorClient", policy => policy
        .WithOrigins(allowedOrigins)
        .AllowAnyMethod()
        .AllowAnyHeader()
        .AllowCredentials());
});

// ---------------------------------------------------------------------------
// SignalR and the Redis backplane
//
// The multiplexer is registered as a lazy factory. Connecting eagerly here
// would take the whole process down whenever Redis is briefly unavailable.
// ---------------------------------------------------------------------------
var redisConnectionString = builder.Configuration.GetConnectionString("Redis");
builder.Services.AddSingleton<AccountConnections>();
var signalRBuilder = builder.Services.AddSignalR(options =>
{
    options.AddFilter<AccountConnections>();
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
});

if (!string.IsNullOrWhiteSpace(redisConnectionString))
{
    var redisOptions = ConfigurationOptions.Parse(redisConnectionString);
    redisOptions.AbortOnConnectFail = false;

    builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisOptions));
    signalRBuilder.AddStackExchangeRedis(redisConnectionString, options =>
    {
        options.Configuration.AbortOnConnectFail = false;
        options.Configuration.ChannelPrefix = RedisChannel.Literal("NexusHome");
    });
}

// ---------------------------------------------------------------------------
// Web API
// ---------------------------------------------------------------------------
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DefaultIgnoreCondition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });
builder.Services.Configure<ProblemDetailsOptions>(options => options.CustomizeProblemDetails = context =>
{
    if (context.ProblemDetails is HttpValidationProblemDetails)
    {
        context.ProblemDetails.Title = "Validation failed";
    }
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "NexusHome IoT API",
        Version = "v1",
        Description = "Smart home energy management and IoT control platform."
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme.",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Each client address has its own allowance, so nobody can use up someone else's.
    options.AddPolicy("StandardApiLimiter", http => RateLimitPartition.GetFixedWindowLimiter(
        ClientNetwork(http.Connection.RemoteIpAddress),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("RateLimit:PermitLimit", 1000),
            Window = TimeSpan.FromSeconds(builder.Configuration.GetValue("RateLimit:WindowSeconds", 60)),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 100
        }));

    // For signing in, refreshing and changing a password, each counted separately.
    options.AddPolicy("AttemptLimiter", http => RateLimitPartition.GetFixedWindowLimiter(
        (ClientNetwork(http.Connection.RemoteIpAddress), http.GetEndpoint()?.DisplayName),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("RateLimit:AttemptsPerAddress", 10),
            Window = TimeSpan.FromMinutes(1)
        }));
});

// The same attempts per account, whatever the address. AuthController uses it
// once it knows the account. Higher than the limit per address, so that one
// client alone cannot lock a user out.
builder.Services.AddSingleton(_ => PartitionedRateLimiter.Create<string, string>(account =>
    RateLimitPartition.GetFixedWindowLimiter(account, _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = builder.Configuration.GetValue("RateLimit:AttemptsPerAccount", 30),
        Window = TimeSpan.FromMinutes(1)
    })));

// ---------------------------------------------------------------------------
// Health checks
// ---------------------------------------------------------------------------
builder.Services.AddHealthChecks()
    .AddDbContextCheck<SmartHomeDbContext>("database", customTestQuery: async (context, cancellationToken) =>
        !context.Database.IsRelational()
        // Another process can finish an upgrade that failed here, but this one still cannot write.
        || (!(context.Database.IsSqlite() && sqlite.Mode == SqliteOpenMode.ReadOnly)
            && !(await context.Database.GetPendingMigrationsAsync(cancellationToken)).Any()));

// ---------------------------------------------------------------------------
// Application services
// ---------------------------------------------------------------------------
builder.Services.AddScoped<ISmartDeviceManager, SmartDeviceManager>();
builder.Services.AddScoped<IAutomationRuleEngine, AutomationRuleEngine>();
builder.Services.AddScoped<IPredictiveMaintenanceService, PredictiveMaintenanceService>();
builder.Services.AddScoped<IEnergyOptimizationService, EnergyOptimizationService>();
builder.Services.AddScoped<IMatterService, MatterService>();
builder.Services.AddScoped<DeviceAlerts>();

builder.Services.AddSingleton<IMqttClientService, EnhancedMqttClientService>();

// Holds live mDNS discovery state, so it must outlive a single request scope.
builder.Services.AddSingleton<MatterDiscoveryService>();
// One for all requests, because it keeps the shadows in memory when there is no Redis.
builder.Services.AddSingleton<DeviceShadowService>();
builder.Services.AddScoped<IDeviceAdapter, MatterDeviceAdapter>();
builder.Services.AddScoped<MatterDeviceAdapter>();
builder.Services.AddScoped<BleSimulationService>();

// Invents readings for the demo devices, so it must never run next to real ones.
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHostedService<DeviceDataCollectionService>();
}

builder.Services.AddHostedService<OfflineAlertService>();
builder.Services.AddHostedService<AutomationRuleProcessorService>();
builder.Services.AddOptions<EnergyOptimizationSettings>()
    .BindConfiguration("EnergyOptimization")
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddHostedService<EnergyOptimizationBackgroundService>();
builder.Services.AddHostedService<EnergyRetentionService>();
// Before the connection, which stops first and so leaves the intake to save what has arrived.
builder.Services.AddHostedService<MqttIntakeService>();
builder.Services.AddHostedService<MqttConnectionService>();

var app = builder.Build();

if (useRandomKey)
{
    app.Logger.LogWarning(
        "{Path} is missing, too short or a published example. Using a random key, so tokens stop working when the API restarts",
        JwtSecretKeyPath);
}

// ---------------------------------------------------------------------------
// HTTP pipeline
// ---------------------------------------------------------------------------
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
    app.UseSwagger();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", "NexusHome IoT API v1"));
}

// Must run before authentication so the scheme and client IP reflect the
// original request when running behind a reverse proxy or load balancer.
// Loopback is always trusted. Anyone else could claim to be any client.
var forwardedHeaders = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
const string TrustedProxiesPath = "ForwardedHeaders:TrustedProxies";
foreach (var proxy in CorsOrigins.Resolve(builder.Configuration, TrustedProxiesPath, []))
{
    if (IPAddress.TryParse(proxy, out var address))
    {
        forwardedHeaders.KnownProxies.Add(address);
    }
    else if (System.Net.IPNetwork.TryParse(proxy, out var network))
    {
        forwardedHeaders.KnownIPNetworks.Add(network);
    }
    else
    {
        throw new InvalidOperationException($"{TrustedProxiesPath} must list IP addresses or networks such as 10.0.0.0/24, not '{proxy}'.");
    }
}

app.UseForwardedHeaders(forwardedHeaders);

// After the headers, because it answers only requests that came over HTTPS.
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseMiddleware<ErrorHandlingMiddleware>();
app.UseMiddleware<RequestLoggingMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();

// Containers terminate TLS at the ingress, so an in-container redirect would
// produce a loop against a plain-HTTP listener.
if (builder.Configuration.GetValue("Security:UseHttpsRedirection", !app.Environment.IsDevelopment()))
{
    app.UseHttpsRedirection();
}

// The web client's files come before routing, so they need no login. An address that is neither a
// file nor below one of these paths is a page of the client.
string[] serverPaths = ["/api", "/hubs", "/health", "/swagger"];
app.Use((context, next) =>
{
    var request = context.Request;
    if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && !Path.HasExtension(request.Path)
        && !serverPaths.Any(path => request.Path.StartsWithSegments(path)))
    {
        request.Path = "/index.html";
    }

    return next(context);
});
var clientSettings = new ConfigurationBuilder()
    .AddJsonFile(app.Environment.WebRootFileProvider, "appsettings.json", optional: true, reloadOnChange: false)
    .Build();
var pagePolicy = SecurityHeadersMiddleware.PagePolicy(clientSettings["ApiBaseUrl"]);
// ponytail: files are sent uncompressed, MapStaticAssets sends the smaller copies from .NET 9 on
app.UseStaticFiles(new StaticFileOptions
{
    // The client cannot start without its .dat and, after a plain build, .pdb files.
    ServeUnknownFileTypes = true,
    // Browsers ask whether a file changed, so an update never mixes old and new ones.
    OnPrepareResponse = file =>
    {
        file.Context.Response.Headers.CacheControl = "no-cache";
        file.Context.Response.Headers.ContentSecurityPolicy = pagePolicy;
    }
});

app.UseRouting();
app.UseCors("BlazorClient");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers().Add(endpoint =>
{
    // RequireRateLimiting would override the attribute of an action that has its own limit.
    if (!endpoint.Metadata.OfType<EnableRateLimitingAttribute>().Any())
    {
        endpoint.Metadata.Add(new EnableRateLimitingAttribute("StandardApiLimiter"));
    }
});

// Otherwise a connection stays open after the sign-in behind it has ended.
Action<HttpConnectionDispatcherOptions> closeWithToken = options => options.CloseOnAuthenticationExpiration = true;
app.MapHub<SmartDeviceStatusHub>("/hubs/deviceStatus", closeWithToken);
app.MapHub<EnergyMonitoringHub>("/hubs/energy", closeWithToken);
app.MapHub<SystemNotificationHub>("/hubs/notifications", closeWithToken);
app.MapHub<MaintenanceAlertHub>("/hubs/maintenance", closeWithToken);

// Liveness must not depend on external systems, otherwise a transient database
// outage causes the orchestrator to kill an otherwise healthy container.
app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false
}).AllowAnonymous();
app.MapHealthChecks("/health/ready").AllowAnonymous();

// The host checks the settings too, but only after the database has been upgraded.
app.Services.GetRequiredService<IStartupValidator>().Validate();

if (!await InitializeDatabaseAsync(app))
{
    // Requests and background services must not write to a SQLite file that is not upgraded.
    sqlite.Mode = SqliteOpenMode.ReadOnly;
}

await app.RunAsync();

// An IPv6 client usually owns a whole /64 network, so its addresses count as one.
static string ClientNetwork(IPAddress? address)
{
    if (address is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false })
    {
        return Convert.ToHexString(address.GetAddressBytes(), 0, 8);
    }

    return address?.MapToIPv4().ToString() ?? "unknown";
}

// Tells whether the database has the schema of this version.
static async Task<bool> InitializeDatabaseAsync(WebApplication app)
{
    using var scope = app.Services.CreateScope();
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<Program>>();
    var hasSchema = false;

    try
    {
        var context = services.GetRequiredService<SmartHomeDbContext>();

        if (context.Database.IsRelational())
        {
            var requestTimeout = context.Database.GetCommandTimeout();
            if (context.Database.IsSqlite())
            {
                await SqliteUpgrade.PrepareAsync(context, logger);
            }
            else
            {
                // Changing a column rewrites its table, which can take longer than a request may.
                context.Database.SetCommandTimeout(TimeSpan.FromHours(1));
            }

            // MigrateAsync writes to the database even when there is nothing to migrate.
            if ((await context.Database.GetPendingMigrationsAsync()).Any())
            {
                if (context.Database.IsSqlite() && await context.Database.CanConnectAsync())
                {
                    // A start that was killed while migrating leaves this lock, and EF Core would wait for it forever.
                    // Two starts at once then do not wait for each other: one can fail and must be restarted.
                    await context.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS \"__EFMigrationsLock\"");
                }

                await context.Database.MigrateAsync();
                logger.LogInformation("Applied database migrations ({Provider})", context.Database.ProviderName);
            }

            context.Database.SetCommandTimeout(requestTimeout);
        }
        else
        {
            await context.Database.EnsureCreatedAsync();
        }

        hasSchema = true;
        await DatabaseSeeder.SeedAsync(context, services, logger, app.Environment);
        logger.LogInformation("Database initialization completed");
    }
    catch (Exception exception)
    {
        // A database that is not reachable yet should not prevent the API from
        // serving liveness probes while the orchestrator retries dependencies.
        logger.LogError(exception, "Database initialization failed: {Reason}", exception.Message);
    }

    return hasSchema;
}

/// <summary>
/// Exposed so <c>WebApplicationFactory&lt;Program&gt;</c> can bootstrap the
/// application in integration tests.
/// </summary>
public partial class Program;
