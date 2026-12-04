using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BuildingBlocks;

public static class OperatorTokenEndpointExtensions
{
    public static RouteHandlerBuilder RequireOperatorToken(
        this RouteHandlerBuilder endpoint,
        string? configuredToken)
    {
        return endpoint.AddEndpointFilter(async (context, next) =>
        {
            if (string.IsNullOrWhiteSpace(configuredToken))
            {
                return Results.Problem(
                    title: "Operator access is not configured.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var authorization = context.HttpContext.Request.Headers.Authorization.ToString();
            if (!AuthenticationHeaderValue.TryParse(authorization, out var header) ||
                !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(header.Parameter) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(configuredToken),
                    Encoding.UTF8.GetBytes(header.Parameter)))
            {
                context.HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
                return Results.Unauthorized();
            }

            return await next(context);
        });
    }
}
