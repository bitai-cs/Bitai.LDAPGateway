using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bitai.LDAPGateway.Api.Extensions;

/// <summary>Writes the messaging health report as JSON: status, description and counters; no account identifiers.</summary>
public static class MessagingHealthResponseWriter
{
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var body = new
        {
            status = report.Status.ToString(),
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                description = entry.Value.Description,
                data = entry.Value.Data
            })
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(body, new JsonSerializerOptions { WriteIndented = false }));
    }
}
