using Microsoft.AspNetCore.Http;
using System.Threading.Tasks;

namespace NexusHome.IoT.API.Middleware
{
    public class SecurityHeadersMiddleware
    {
        private readonly RequestDelegate _next;

        public SecurityHeadersMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        /// <summary>The Content-Security-Policy of the web client's pages.</summary>
        /// <param name="apiAddress">The client's <c>ApiBaseUrl</c>. Empty if this server is also its API</param>
        public static string PagePolicy(string? apiAddress)
        {
            // Live updates use a WebSocket, which has a scheme of its own.
            var api = Uri.TryCreate(apiAddress, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
                ? $" {address!.GetLeftPart(UriPartial.Authority)} ws{address.GetLeftPart(UriPartial.Authority)["http".Length..]}"
                : "";

            // Blazor needs wasm-unsafe-eval, and the charts set their sizes in style attributes.
            return "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src-attr 'unsafe-inline'; "
                + $"connect-src 'self'{api}; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
        }

        public async Task InvokeAsync(HttpContext context)
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["X-XSS-Protection"] = "1; mode=block";
            await _next(context);
        }
    }
}
