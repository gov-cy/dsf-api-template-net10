using System.Text.Json.Serialization;
using Asp.Versioning;
using DsfApiTemplate.Data;
using DsfApiTemplate.Infrastructure;
using DsfApiTemplate.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Logging: structured JSON with scopes, so the correlation ID appears on every
// log line (Standard §5, §15).
// ---------------------------------------------------------------------------
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);

// Limit request size (Standard §8).
builder.WebHost.ConfigureKestrel(o =>
    o.Limits.MaxRequestBodySize = builder.Configuration.GetValue<long?>("Security:MaxRequestBodyBytes") ?? 1_048_576);

// ---------------------------------------------------------------------------
// Options
// ---------------------------------------------------------------------------
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection(SecurityOptions.Section));
builder.Services.Configure<ApiKeySettings>(builder.Configuration.GetSection(ApiKeySettings.Section));
builder.Services.Configure<ClientRateLimitingOptions>(builder.Configuration.GetSection(ClientRateLimitingOptions.Section));
builder.Services.Configure<ClientRateLimitPolicies>(builder.Configuration.GetSection(ClientRateLimitPolicies.Section));
builder.Services.Configure<CyConnectOptions>(builder.Configuration.GetSection(CyConnectOptions.Section));

// CY Connect switches that shape the application at start-up (routes, OpenAPI, forwarded headers).
var cyConnect = builder.Configuration.GetSection(CyConnectOptions.Section).Get<CyConnectOptions>() ?? new CyConnectOptions();

// ---------------------------------------------------------------------------
// Data (in-memory, demonstration only: replace with your real data store)
// ---------------------------------------------------------------------------
builder.Services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase("DsfApiTemplate"));

// ---------------------------------------------------------------------------
// Application services
// ---------------------------------------------------------------------------
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IPseudonymiser, HmacPseudonymiser>();
builder.Services.AddScoped<ICurrentCaller, CurrentCaller>();
builder.Services.AddScoped<IPersonalDataAuditLogger, PersonalDataAuditLogger>();
builder.Services.AddMemoryCache();
builder.Services.AddTransient<CorrelationIdPropagationHandler>();

// Example outbound client to a back-end system: the correlation ID is passed on
// automatically (Standard §15).
builder.Services.AddHttpClient("backend", c =>
    {
        var baseUrl = builder.Configuration["Backend:BaseUrl"];
        if (!string.IsNullOrWhiteSpace(baseUrl)) c.BaseAddress = new Uri(baseUrl);
        c.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Backend:TimeoutSeconds", 10));
    })
    .AddHttpMessageHandler<CorrelationIdPropagationHandler>();

// ---------------------------------------------------------------------------
// Errors: RFC 9457 Problem Details for every error (Standard §12)
// ---------------------------------------------------------------------------
builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = DsfApiTemplate.Infrastructure.ProblemDetailsDefaults.Customize);
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// ---------------------------------------------------------------------------
// Controllers, JSON, kebab-case routes (Standard §3, BP 8)
// ---------------------------------------------------------------------------
builder.Services.AddRouting(o => o.LowercaseUrls = cyConnect.UseKebabCaseRoutes);
builder.Services
    .AddControllers(o =>
    {
        // Validation error keys use the JSON (camelCase) property names, e.g. "dateOfBirth" (Standard §3, §12).
        o.ModelMetadataDetailsProviders.Add(new Microsoft.AspNetCore.Mvc.ModelBinding.Metadata.SystemTextJsonValidationMetadataProvider());
        if (cyConnect.UseKebabCaseRoutes)
        {
            // CY Connect URI naming: [controller] => kebab-case, e.g. TodoItemsController => todo-items
            o.Conventions.Add(new RouteTokenTransformerConvention(new KebabCaseParameterTransformer()));
        }
    })
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
    .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = ValidationResponses.Create);

// ---------------------------------------------------------------------------
// Versioning: major version in the URI path (Standard §11, CY Connect Versioning)
// ---------------------------------------------------------------------------
builder.Services
    .AddApiVersioning(o =>
    {
        o.DefaultApiVersion = new ApiVersion(1, 0);
        o.AssumeDefaultVersionWhenUnspecified = false;
        o.ReportApiVersions = true;
        o.ApiVersionReader = new UrlSegmentApiVersionReader();
    })
    .AddMvc()
    .AddApiExplorer(o =>
    {
        o.GroupNameFormat = "'v'VVV";
        o.SubstituteApiVersionInUrl = true;
    });

// ---------------------------------------------------------------------------
// Authentication: CY Login (OIDC) access tokens, fully validated (Standard §6)
// ---------------------------------------------------------------------------
var authority = builder.Configuration["Authentication:Authority"]
    ?? throw new InvalidOperationException("Authentication:Authority is not configured.");
var audiences = builder.Configuration.GetSection("Authentication:Audiences").Get<string[]>() ?? [];
if (audiences.Length == 0 || audiences.Any(a => string.IsNullOrWhiteSpace(a) || a.StartsWith('<')))
{
    throw new InvalidOperationException(
        "Authentication:Audiences is not configured. Set the audience(s) of the access tokens this API accepts.");
}
var requiredScope = builder.Configuration["Authentication:RequiredScope"] ?? "dsf.submission";

// Refuse to start outside Development with the example API keys from appsettings.json (Standard §6).
string[] exampleApiKeys = ["12345678901234567890123456789000", "B1234567890123456789012345678900"];
var configuredApiKeys = builder.Configuration.GetSection("ApiKeys:client-keys").Get<string[]>() ?? [];
if (!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing")
    && configuredApiKeys.Intersect(exampleApiKeys).Any())
{
    throw new InvalidOperationException(
        "The example API keys from appsettings.json must be replaced (environment variables or a secrets manager) outside Development.");
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.MapInboundClaims = false; // keep CY Login claim names (scope, unique_identifier, ...)
        options.TokenValidationParameters.ValidateIssuer = true;
        options.TokenValidationParameters.ValidateAudience = true;
        options.TokenValidationParameters.ValidAudiences = audiences;
        options.TokenValidationParameters.ValidateLifetime = true;
        options.TokenValidationParameters.RequireExpirationTime = true;
        options.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
        options.TokenValidationParameters.ValidTypes = ["at+jwt", "JWT"]; // CY Login currently issues "JWT"

        if (builder.Configuration.GetValue<bool>("Proxy:ProxyEnabled"))
        {
            options.BackchannelHttpHandler = new HttpClientHandler
            {
                Proxy = new System.Net.WebProxy(builder.Configuration["Proxy:ProxyAddress"]!)
            };
        }
    });

builder.Services.AddAuthorization(o =>
{
    o.AddPolicy(Policies.Submission, p => p
        .RequireAuthenticatedUser()
        .RequireAssertion(ctx => ScopeHelper.HasScope(ctx.User, requiredScope)));
});

// ---------------------------------------------------------------------------
// Health checks, forwarded headers (when behind a gateway / reverse proxy)
// ---------------------------------------------------------------------------
builder.Services.AddHealthChecks();
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Trust only the configured CY Connect gateway / reverse proxy addresses.
    foreach (var ip in cyConnect.GatewayProxies)
    {
        o.KnownProxies.Add(System.Net.IPAddress.Parse(ip));
    }
});

// ---------------------------------------------------------------------------
// OpenAPI 3.0 documentation (Standard §10, CY Connect OpenAPI requirements)
// ---------------------------------------------------------------------------
builder.Services.AddSwaggerGen(SwaggerSetup.Configure);

var app = builder.Build();

// ---------------------------------------------------------------------------
// HTTP pipeline (order matters)
// ---------------------------------------------------------------------------
app.UseForwardedHeaders();
app.UseMiddleware<CorrelationIdMiddleware>();      // §15: first, so every log line has it (X-CorrelationID when CY Connect is on)
app.UseExceptionHandler();                         // §12: unhandled errors => 500 Problem Details, no stack trace
app.UseStatusCodePages();                          // §12: empty 4xx/5xx (401, 403, 404, 405 ...) => Problem Details

if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
{
    app.UseHsts();                                 // §2
}
app.UseMiddleware<HttpsOnlyMiddleware>();          // §2: reject plain HTTP, do not redirect
app.UseMiddleware<SecurityHeadersMiddleware>();

if (app.Configuration.GetValue<bool>("Swagger:Enabled"))
{
    app.UseSwagger(o =>
    {
        if (cyConnect.UseOpenApi30) o.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_0;
    });
    app.UseSwaggerUI(o => o.SwaggerEndpoint("/swagger/v1/swagger.json", "DSF API Template v1"));
}

app.UseMiddleware<ClientRateLimitMiddleware>();   // §13: "ClientRateLimiting" settings, 429 + Retry-After (before the key check, so invalid keys are limited too)
app.UseMiddleware<ApiKeyMiddleware>();             // §6: "ApiKeys" / "ApiKeyAuthorizations" settings
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks(HealthCheckPaths.Health).AllowAnonymous();
app.MapControllers();

app.Run();

/// <summary>Exposed for integration tests.</summary>
public partial class Program;
