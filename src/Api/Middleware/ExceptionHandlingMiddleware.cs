using Bitai.LDAPGateway.Application.Common.Exceptions;
using FluentValidation;

namespace Bitai.LDAPGateway.Api.Middleware;

public sealed class ExceptionHandlingMiddleware
{
   private readonly RequestDelegate _next;
   private readonly ILogger<ExceptionHandlingMiddleware> _logger;

   public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
   {
      _next = next;
      _logger = logger;
   }

   public async Task Invoke(HttpContext context)
   {
      try
      {
         await _next(context);
      }
      catch (ValidationException ex)
      {
         context.Response.StatusCode = StatusCodes.Status400BadRequest;
         await context.Response.WriteAsJsonAsync(new
         {
            type = "https://datatracker.ietf.org/doc/html/rfc7807",
            title = "Validation failed",
            status = StatusCodes.Status400BadRequest,
            detail = ex.Message,
            errors = ex.Errors.Select(e => new { e.PropertyName, e.ErrorMessage })
         });
      }
      catch (MessagingUnavailableException ex)
      {
         // Raised before the directory is called: nothing changed and the client can retry. Not an unexpected error.
         _logger.LogWarning(ex, "Account change rejected: the message store is unavailable or the outbound backlog is over its limit.");

         context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
         if (ex.RetryAfter is { } retryAfter)
         {
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
         }

         await context.Response.WriteAsJsonAsync(new
         {
            type = "https://datatracker.ietf.org/doc/html/rfc7807",
            title = "Account changes are temporarily unavailable",
            status = StatusCodes.Status503ServiceUnavailable,
            detail = "The change was not applied. Retry later."
         });
      }
      catch (Exception ex)
      {
         _logger.LogError(ex, "Unhandled exception in request pipeline");

         context.Response.StatusCode = StatusCodes.Status500InternalServerError;
         await context.Response.WriteAsJsonAsync(new
         {
            type = "https://datatracker.ietf.org/doc/html/rfc7807",
            title = "Unexpected server error",
            status = StatusCodes.Status500InternalServerError,
            detail = "An unexpected error occurred."
         });
      }
   }
}
