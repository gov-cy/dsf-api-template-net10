# DSF API Template (.NET 10) – compliant edition

A reference RESTful API for DSF services, based on [gov-cy/dsf-api-template-net6](https://github.com/gov-cy/dsf-api-template-net6) and updated to follow the **DSF Technical Policy – API Standard v2.0** and the **CY Connect API Standards**.

> **Status:** reworked from the original template. This version has not yet been compiled. Run `dotnet build` and `dotnet test` (or the CI workflow) before adopting it, and check the NuGet package versions.

## What changed and why

| Area | Original template | This version | Standard |
|---|---|---|---|
| Errors | HTTP 200 with `errorCode` in the body; stack traces returned (`ex.ToString()`) | Real HTTP status codes; every error is RFC 9457 Problem Details with `code` and `correlationId`; no exception details returned | §12, BP 6 |
| Token validation | `ValidateAudience = false`; scope policy defined but not used | Audience, issuer, lifetime and type validated; `submission_access` scope policy applied | §6 |
| API keys | 400 / 401 used incorrectly; crash if a key has no `ApiKeyAuthorizations` entry | Same `ApiKeys` / `ApiKeyAuthorizations` settings; constant-time comparison; 401 missing/invalid, 403 not allowed; only a fingerprint is logged; can be switched off (`ApiKeySettings:Enabled`) | §6 |
| Rate limiting | `ClientRateLimiting` configured but the middleware was never enabled; typo in a client policy | Same `ClientRateLimiting` / `ClientRateLimitPolicies` settings, now enforced; 429 + `Retry-After` + Problem Details | §13 |
| HTTPS | Redirected HTTP to HTTPS (API key checked first) | Plain HTTP rejected with 400; HSTS; no HTTP launch profile | §2 |
| Correlation | None | Correlation ID on every log line and error; `X-CorrelationID` accepted, returned and passed to back-end calls when the CY Connect switch is on | §15 |
| Personal data | Civil ID used as database key and returned; all users' items returned; unsalted SHA-256 of Civil ID | Pseudonymised owner key (HMAC with secret key); users see only their own data; identifiers handled as strings (works for eIDAS users) | §5, §8 |
| Audit | No record of personal data disclosure | `Audit.PersonalData` log entry for every read/write of contact details (no personal data in the log) | §5 |
| Identifiers | Sequential numbers (`/TodoItems/5`) | UUIDs | §8 |
| URIs | `/api/v1/TodoItems`, e-mail and phone in the URL | `/api/v1/todo-items`; validation values in the request body | BP 4, BP 8 |
| Paging | All items returned | `offset` / `limit` (max 100) with `total` and `next` | BP 4 |
| Retries | POST created duplicates; PUT saved even after a 400 | `Idempotency-Key` on POST; `ETag` / `If-Match` on PUT (412 on conflict) | §14 |
| Versioning | Deprecated `Microsoft.AspNetCore.Mvc.Versioning` | `Asp.Versioning`, major version in the URL path | §11 |
| OpenAPI | Bearer declared as `apiKey`; no error responses documented | `http`/`bearer` scheme plus `client-key` scheme; all responses documented; `X-CorrelationID`, `WWW-Authenticate`, `Retry-After` headers; OpenAPI 3.0 output | §10 |
| Swagger UI | Enabled in production | Enabled only by configuration (`Swagger:Enabled`, on in Development) | §10 |
| CY Connect | – | CY Connect-specific behaviour (X-CorrelationID, kebab-case routes, OpenAPI 3.0 and headers, gateway proxies) switchable in the `CyConnect` section | §17 |
| CI | Outdated actions (cache@v1 retired); no dependency scanning; no tests | Updated actions; build + tests + vulnerable package check; Dependabot; SonarQube kept | §8 |
| Health | `/healthcheck` exempted but not implemented | `/healthcheck` endpoint | – |

## Endpoints (v1)

| Method | Path | Auth | Notes |
|---|---|---|---|
| GET | `/api/v1/todo-items?offset=0&limit=20` | CY Login token + scope | Paged, own items only |
| GET | `/api/v1/todo-items/{id}` | CY Login token + scope | Returns `ETag` |
| POST | `/api/v1/todo-items` | CY Login token + scope | 201 + `Location`; optional `Idempotency-Key` |
| PUT | `/api/v1/todo-items/{id}` | CY Login token + scope | Optional `If-Match` |
| DELETE | `/api/v1/todo-items/{id}` | CY Login token + scope | 204 |
| GET / PUT | `/api/v1/contact-info` | CY Login token + scope | Signed-in user's details; audited |
| POST | `/api/v1/validations/email` | API key | Body: `{ "value": "user@example.com" }` |
| POST | `/api/v1/validations/cy-mobile-number` | API key | Body: `{ "value": "99123456" }` |
| POST | `/api/v1/user-feedback` | API key + `service-id` header | 202 |
| POST | `/api/v1/user-feedback/authenticated` | API key + CY Login token + `service-id` | 202 |
| GET | `/api/v1/identity/claims` | CY Login token | Development only (`Features:IdentityEcho`) |
| GET | `/healthcheck` | none | |

All requests also need the `client-key` header while `ApiKeySettings:Enabled` is `true` (internal APIs behind CY Connect or a local gateway). For APIs published only through CY Connect with OAuth 2.0, you can set it to `false`.

## Configuration

### API keys and rate limits (same format as the original template)

```json
"ApiKeys": { "client-keys": [ "12345678901234567890123456789000" ] },
"ApiKeyAuthorizations": {
  "12345678901234567890123456789000": [ "*" ]          // or e.g. "api/v1/todo-items"
},
"ClientRateLimiting": {
  "ClientIdHeader": "client-key",
  "HttpStatusCode": 429,
  "GeneralRules": [ { "Endpoint": "*", "Period": "1s", "Limit": 10 } ]
},
"ClientRateLimitPolicies": { "ClientRules": [ { "ClientId": "<key value>", "Rules": [ ... ] } ] }
```

The keys in `appsettings.json` are **examples only**. For real services, override them with environment variables or a secrets manager (e.g. `ApiKeys__client-keys__0`) and do not commit real keys (Standard §6). `ApiKeyAuthorizations` paths now use the lower-case routes, e.g. `api/v1/validations/email`. Endpoint-specific rate-limit rules (`"get:/api/v1/todo-items"`) apply when `EnableEndpointRateLimiting` is `true`.

### CY Connect switches

The CY Connect-specific requirements can be turned on or off. A feature is active only when `CyConnect:Enabled` **and** its own switch are `true`.

| Setting | Default | Effect when on |
|---|---|---|
| `CyConnect:Enabled` | `true` | Master switch for everything below |
| `CyConnect:CorrelationIdHeader` | `true` | Reads, creates and returns `X-CorrelationID` (name set by `CorrelationIdHeaderName`) and passes it to back-end calls. When off, a correlation ID is still created for logs and error responses but no header is used. |
| `CyConnect:KebabCaseRoutes` | `true` | Lower-case, hyphenated paths (`/api/v1/todo-items`). When off, paths use controller names (`/api/v1/TodoItems`). |
| `CyConnect:OpenApi30` | `true` | OpenAPI document generated as version 3.0 (CY Connect requires 3.0.1) |
| `CyConnect:OpenApiHeaders` | `true` | Documents `X-CorrelationID` on every response and `WWW-Authenticate` on 401 |
| `CyConnect:GatewayProxies` | `[]` | IP addresses of the gateway; `X-Forwarded-For` / `X-Forwarded-Proto` are trusted only from these |

Switches that change routes or the OpenAPI document are read at start-up, so restart the API after changing them.

## Setup

```bash
cd src/DsfApiTemplate

# 1. Audience of the access tokens this API accepts (required; the API will not start without it)
dotnet user-secrets set "Authentication:Audiences:0" "<your-api-audience>"

# 2. Secret key for pseudonymising user identifiers (required outside Development)
dotnet user-secrets set "Security:PseudonymisationKey" "<long-random-secret>"

# 3. API keys: the examples in appsettings.json work for local testing (header client-key)

dotnet run
```

In test and production environments, provide the same settings through environment variables (e.g. `Security__PseudonymisationKey`) or a secrets manager such as Azure Key Vault. Do not commit them.

If TLS ends at a gateway or reverse proxy, add its IP address to `CyConnect:GatewayProxies` so the API trusts `X-Forwarded-Proto`. Otherwise all requests will be rejected as plain HTTP.

## Before production

- Replace the in-memory database with your data store. In-memory rate-limit and idempotency data does not work across several instances; rely on the gateway limits or use a distributed cache.
- Move the API keys out of `appsettings.json` (environment variables or a secrets manager).
- Send the `Audit.PersonalData` log category to protected storage with the required retention period.
- Publish the OpenAPI file on CY Connect and check it with the CY Connect OpenAPI documentation requirements.
- Set rate limits per consumer category and document them.

## References

- DSF Technical Policy – API Standard (v2.0 draft)
- CY Connect API Standards: https://dev.azure.com/cyprus-gov-cds/Documentation/_wiki/wikis/Documentation/74/CY-Connect
- CY Login: https://dev.azure.com/cyprus-gov-cds/Documentation/_wiki/wikis/Documentation/14/CY-Login
- CY Notify: https://dev.azure.com/cyprus-gov-cds/Documentation/_wiki/wikis/Documentation/64/CY-Notify
- Connecting Digital Services: https://dsf.dmrid.gov.cy/2024/10/08/connecting-digital-services/

## License

MIT – see LICENSE.md.
