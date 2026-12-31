using System.Text.Json.Serialization;
using MiniErp.Api.Hosting;
using MiniErp.Catalog;
using MiniErp.Inventory;
using MiniErp.Invoicing;
using MiniErp.Platform;
using MiniErp.Platform.Auditing;
using MiniErp.Platform.Database;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;
using MiniErp.Sales;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddObservability();

// Errors leave the API as RFC 9457 Problem Details (application/problem+json).
builder.Services.AddProblemDetails();

// Enums travel as names ("Standard"), not numbers, so the API is readable and adding an enum
// member can't silently shift meanings.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi(options => options.AddDocumentTransformer<BearerSecuritySchemeTransformer>()
    .AddOperationTransformer<IdempotencyKeyHeaderTransformer>());
builder.Services.AddMiniErpDatabase(builder.Configuration);

// The server's clock, behind TimeProvider so tests can set it (for example to half past midnight).
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMiniErpSecurity(builder.Configuration);
builder.Services.AddRateLimits(builder.Configuration);

builder.AddEncryptionKeys();

builder.Services
    .AddCatalogModule()
    .AddInventoryModule()
    .AddSalesModule()
    .AddInvoicingModule()
    .AddEInvoicing(builder.Configuration);

builder.Services.AddOutboxDispatcher(builder.Configuration);
builder.Services.AddAuditCleanUp();

var app = builder.Build();

// The API never changes the database schema: it connects as the application role, and
// MiniErp.Migrator applies the migrations as the owner role beforehand (ADR-0012).

// Every log entry of a request says for which tenant and user it was written. First, so that the entry about an
// unhandled exception does too.
app.UseLogScopeOfRequest();

// Unhandled exceptions become a 500 Problem Details response without internal details;
// error status codes without a body (404, 401, 403) get a Problem Details body too.
app.UseExceptionHandler();
app.UseStatusCodePages();

app.UseAuthentication();
app.UseUserInLogs();
app.UseRateLimiter(); // knows the user, and counts also what the authorization refuses
app.UseAuthorization();
app.UseIdempotencyKeys();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();                // OpenAPI document: /openapi/v1.json
    app.MapScalarApiReference().AllowAnonymous();     // API reference UI: /scalar
}

app.MapHealthEndpoints();
app.MapPlatformEndpoints();

app.MapCatalogModule();
app.MapInventoryModule();
app.MapSalesModule();
app.MapInvoicingModule();

await app.RunAsync();
