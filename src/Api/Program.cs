using Bitai.LDAPGateway.Api.Extensions;
using Bitai.LDAPGateway.Api.Middleware;
using Bitai.LDAPGateway.Api.Options;
using Bitai.LDAPGateway.Application;
using Bitai.LDAPGateway.Infrastructure;
using Bitai.LDAPGateway.Api.Authorization;
using Bitai.LDAPGateway.Infrastructure.Messaging.Health;
using JasperFx;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWolverine(builder.Configuration, builder.Environment);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
builder.Services.AddControllers();
builder.Services.ConfigureRouteConstraints();
builder.Services.AddCorsConfiguration(builder.Configuration);
builder.Services.AddApiSecurity(builder.Configuration);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddWebApiConfiguration(builder.Configuration);

var app = builder.Build();

app.UseMiddleware<ExceptionHandlingMiddleware>();

app.UseSwaggerUiIfConfigured();

app.UseHttpsRedirection();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.LogSecurityByPassConfiguration();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
}).AllowAnonymous();
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
}).AllowAnonymous();
// Informational and restricted: not part of /health/ready, so reads and authentication stay available when
// PostgreSQL or RabbitMQ are not. Unhealthy answers 503, degraded 200. The body has counts and ages only.
app.MapHealthChecks("/health/messaging", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains(MessagingHealthCheck.Tag),
    ResponseWriter = Bitai.LDAPGateway.Api.Extensions.MessagingHealthResponseWriter.WriteAsync
}).RequireAuthorization(ApiAuthorizationPolicies.Administrator);
app.MapControllers();

return await app.RunJasperFxCommands(args);

public partial class Program;
