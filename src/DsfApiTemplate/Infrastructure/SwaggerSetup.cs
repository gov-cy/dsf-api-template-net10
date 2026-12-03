using System.Reflection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace DsfApiTemplate.Infrastructure;

/// <summary>
/// OpenAPI 3.0 description (DSF API Standard §10; CY Connect OpenAPI documentation requirements):
/// bearer and API-key security schemes, X-CorrelationID on every response, WWW-Authenticate on 401.
/// </summary>
public static class SwaggerSetup
{
    public static void Configure(SwaggerGenOptions c)
    {
        c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "DSF API Template",
            Version = "1.0.0",
            Description = "Reference REST API template aligned with the DSF Technical Policy – API Standard v2.0.",
            Contact = new OpenApiContact
            {
                Name = "DSF Tech Team",
                Email = "dsf-tech@dits.dmrid.gov.cy",
                Url = new Uri("https://dsf.dmrid.gov.cy/")
            }
        });

        var xml = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
        if (File.Exists(xml)) c.IncludeXmlComments(xml);

        // Correct scheme type for JWT bearer tokens (was declared as ApiKey in the original template).
        c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "CY Login access token."
        });

        c.AddSecurityDefinition("ClientKey", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            Name = "client-key", // keep in line with ApiKeySettings:HeaderName
            In = ParameterLocation.Header,
            Description = "Backend API key of the consuming application (internal APIs only)."
        });

        c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("Bearer", document)] = [],
            [new OpenApiSecuritySchemeReference("ClientKey", document)] = []
        });

        c.OperationFilter<StandardHeadersOperationFilter>();
    }
}

/// <summary>
/// Documents the standard headers on every operation. The CY Connect headers (X-CorrelationID, WWW-Authenticate)
/// are added only when CyConnect:Enabled and CyConnect:OpenApiHeaders are true; Retry-After is always documented.
/// </summary>
public sealed class StandardHeadersOperationFilter(IOptions<CyConnectOptions> cyConnect) : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var options = cyConnect.Value;
        var documentCyConnect = options.UseOpenApiHeaders && options.UseCorrelationIdHeader;
        var correlationHeader = options.CorrelationIdHeaderName;

        if (documentCyConnect)
        {
            operation.Parameters ??= new List<IOpenApiParameter>();
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = correlationHeader,
                In = ParameterLocation.Header,
                Required = false,
                Description = "Correlation identifier. Created by the API (or CY Connect) if not supplied; returned on every response.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 64 }
            });
        }

        if (operation.Responses is null) return;

        foreach (var (status, response) in operation.Responses)
        {
            if (response is not OpenApiResponse r) continue;
            r.Headers ??= new Dictionary<string, IOpenApiHeader>();

            if (documentCyConnect)
            {
                r.Headers[correlationHeader] = new OpenApiHeader
                {
                    Description = "Correlation identifier of the request.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                };
            }

            if (status == "401" && options.UseOpenApiHeaders)
            {
                r.Headers["WWW-Authenticate"] = new OpenApiHeader
                {
                    Description = "Reason for the authentication failure, e.g. invalid_token.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                };
            }

            if (status == "429")
            {
                r.Headers["Retry-After"] = new OpenApiHeader
                {
                    Description = "Seconds to wait before retrying.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer }
                };
            }
        }
    }
}
