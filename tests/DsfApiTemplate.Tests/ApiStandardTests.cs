using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DsfApiTemplate.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace DsfApiTemplate.Tests;

/// <summary>Test host: HTTPS base address, test API key, tight rate limit.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key-0123456789";
    public const string LimitedApiKey = "limited-key-0123456789";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // UseSetting so the values are visible while Program.cs builds the services.
        builder.UseSetting("Authentication:Authority", "https://localhost/test-authority");
        builder.UseSetting("Authentication:Audiences:0", "dsf-api-template-tests");
        builder.UseSetting("Security:PseudonymisationKey", "test-pseudonymisation-key");
        // Same configuration shape as appsettings.json ("ApiKeys", "ApiKeyAuthorizations").
        builder.UseSetting("ApiKeys:client-keys:0", ApiKey);
        builder.UseSetting("ApiKeys:client-keys:1", LimitedApiKey);
        builder.UseSetting($"ApiKeyAuthorizations:{ApiKey}:0", "*");
        builder.UseSetting($"ApiKeyAuthorizations:{LimitedApiKey}:0", "api/v1/validations");
        // Generous limits so functional tests are not throttled.
        for (var i = 0; i < 4; i++) builder.UseSetting($"ClientRateLimiting:GeneralRules:{i}:Limit", "100000");
    }

    public HttpClient CreateHttpsClient(string? apiKey = ApiKey)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (apiKey is not null) client.DefaultRequestHeaders.Add("client-key", apiKey);
        return client;
    }
}

public class ApiStandardTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static async Task<JsonElement> ReadProblem(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact] // §15
    public async Task Every_response_has_a_correlation_id_and_incoming_one_is_reused()
    {
        var client = factory.CreateHttpsClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "/healthcheck");
        request.Headers.Add("X-CorrelationID", "abc-123");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("abc-123", response.Headers.GetValues("X-CorrelationID").Single());
    }

    [Fact] // §6 internal API key option, §12
    public async Task Missing_api_key_returns_401_problem_details()
    {
        var client = factory.CreateHttpsClient(apiKey: null);

        var response = await client.GetAsync("/api/v1/todo-items", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var problem = await ReadProblem(response);
        Assert.Equal(ErrorCodes.ApiKeyMissing, problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("correlationId").GetString()));
    }

    [Fact] // §6
    public async Task Api_key_not_allowed_for_path_returns_403()
    {
        var client = factory.CreateHttpsClient(ApiFactory.LimitedApiKey);

        var response = await client.GetAsync("/api/v1/todo-items", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(ErrorCodes.ApiKeyForbidden, (await ReadProblem(response)).GetProperty("code").GetString());
    }

    [Fact] // §6, §12
    public async Task Missing_token_returns_401_with_www_authenticate_and_problem_details()
    {
        var client = factory.CreateHttpsClient();

        var response = await client.GetAsync("/api/v1/todo-items", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.WwwAuthenticate.Count > 0);
        Assert.Equal(ErrorCodes.Unauthenticated, (await ReadProblem(response)).GetProperty("code").GetString());
    }

    [Fact] // §2
    public async Task Plain_http_is_rejected_not_redirected()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://localhost"),
            AllowAutoRedirect = false
        });

        var response = await client.GetAsync("/api/v1/todo-items", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorCodes.HttpsRequired, (await ReadProblem(response)).GetProperty("code").GetString());
    }

    [Fact] // BP 8: lowercase, hyphenated paths
    public async Task Routes_are_kebab_case()
    {
        var client = factory.CreateHttpsClient();

        var kebab = await client.PostAsJsonAsync("/api/v1/validations/cy-mobile-number", new { value = "99123456" }, cancellationToken: TestContext.Current.CancellationToken);
        var pascal = await client.PostAsJsonAsync("/api/v1/Validations/CyMobileNumber", new { value = "99123456" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, kebab.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, pascal.StatusCode);
    }

    [Theory] // BP 4 (value in body), §12 (422 + code)
    [InlineData("user@example.com", HttpStatusCode.OK)]
    [InlineData("not-an-email", HttpStatusCode.UnprocessableEntity)]
    public async Task Email_validation_uses_body_and_correct_status(string email, HttpStatusCode expected)
    {
        var client = factory.CreateHttpsClient();

        var response = await client.PostAsJsonAsync("/api/v1/validations/email", new { value = email }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.OK)
        {
            Assert.Equal(ErrorCodes.InvalidEmail, (await ReadProblem(response)).GetProperty("code").GetString());
        }
    }

    [Fact] // §12: model validation errors in the standard format (422)
    public async Task Invalid_body_returns_validation_problem()
    {
        var client = factory.CreateHttpsClient();

        var response = await client.PostAsJsonAsync("/api/v1/validations/email", new { }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = await ReadProblem(response);
        Assert.Equal(ErrorCodes.ValidationFailed, problem.GetProperty("code").GetString());
        Assert.True(problem.TryGetProperty("errors", out _));
    }

    [Fact] // §12, BP 6: malformed JSON is 400, not 422
    public async Task Malformed_json_returns_400()
    {
        var client = factory.CreateHttpsClient();
        var content = new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/api/v1/validations/email", content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorCodes.BadRequest, (await ReadProblem(response)).GetProperty("code").GetString());
    }

    [Fact] // §12: unknown routes still return Problem Details
    public async Task Unknown_route_returns_404_problem_details()
    {
        var client = factory.CreateHttpsClient();

        var response = await client.GetAsync("/api/v1/does-not-exist", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ErrorCodes.NotFound, (await ReadProblem(response)).GetProperty("code").GetString());
    }
}

/// <summary>Separate host with a limit of 2 requests per window.</summary>
public sealed class RateLimitedApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Authentication:Authority", "https://localhost/test-authority");
        builder.UseSetting("Authentication:Audiences:0", "dsf-api-template-tests");
        builder.UseSetting("Security:PseudonymisationKey", "test-pseudonymisation-key");
        builder.UseSetting("ApiKeySettings:Enabled", "false");
        builder.UseSetting("ClientRateLimiting:GeneralRules:0:Endpoint", "*");
        builder.UseSetting("ClientRateLimiting:GeneralRules:0:Period", "1m");
        builder.UseSetting("ClientRateLimiting:GeneralRules:0:Limit", "2");
    }
}

public class RateLimitTests(RateLimitedApiFactory factory) : IClassFixture<RateLimitedApiFactory>
{
    [Fact] // §13
    public async Task Exceeding_the_limit_returns_429_with_retry_after()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        HttpResponseMessage? last = null;
        for (var i = 0; i < 3; i++)
        {
            last = await client.PostAsJsonAsync("/api/v1/validations/cy-mobile-number", new { value = "99123456" }, cancellationToken: TestContext.Current.CancellationToken);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last!.StatusCode);
        Assert.NotNull(last.Headers.RetryAfter);
    }
}

/// <summary>Host with the CY Connect switches turned off.</summary>
public sealed class CyConnectOffApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Authentication:Authority", "https://localhost/test-authority");
        builder.UseSetting("Authentication:Audiences:0", "dsf-api-template-tests");
        builder.UseSetting("Security:PseudonymisationKey", "test-pseudonymisation-key");
        builder.UseSetting("ApiKeySettings:Enabled", "false");
        builder.UseSetting("CyConnect:Enabled", "false");
    }
}

public class CyConnectSwitchTests(CyConnectOffApiFactory factory) : IClassFixture<CyConnectOffApiFactory>
{
    [Fact]
    public async Task With_CyConnect_off_no_correlation_header_is_returned_but_problem_details_keep_correlationId()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        var response = await client.GetAsync("/api/v1/does-not-exist", TestContext.Current.CancellationToken);

        Assert.False(response.Headers.Contains("X-CorrelationID"));
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("correlationId").GetString()));
    }

    [Fact]
    public async Task With_CyConnect_off_routes_use_controller_names()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        var response = await client.PostAsJsonAsync("/api/v1/Validations/email", new { value = "user@example.com" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
