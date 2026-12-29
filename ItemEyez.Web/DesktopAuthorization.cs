using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Caching.Memory;

namespace ItemEyez.Web;

internal sealed record DesktopRequest(int Port, string Challenge, string State)
{
    private static readonly Regex Token = new("^[a-zA-Z0-9_-]{43}\\z", RegexOptions.CultureInvariant);
    public static bool IsToken(string? input) => input is { Length: 43 } && Token.IsMatch(input);
    public string Query => $"?port={Port}&challenge={Challenge}&state={State}";

    public static DesktopRequest? Parse(IQueryCollection query)
    {
        string challenge = query["challenge"].ToString();
        string state = query["state"].ToString();
        return int.TryParse(query["port"], out int port) && port is >= 1024 and <= 65535 &&
            IsToken(challenge) && IsToken(state) ? new DesktopRequest(port, challenge, state) : null;
    }
}

internal sealed record CodeExchange(string Code, string Verifier);

internal static class DesktopAuthorization
{
    private static readonly Lock CodeLock = new();

    public static void MapDesktop(this WebApplication app, SignIn signIn)
    {
        app.MapGet("/auth/desktop", (HttpContext context, IAntiforgery csrf) =>
        {
            var request = DesktopRequest.Parse(context.Request.Query);
            if (request is null) return Results.BadRequest();
            var user = signIn.Current(context.User);
            var links = signIn.Providers.Select(provider =>
                $"<a class=\"button\" href=\"/auth/login/{provider}{WebUtility.HtmlEncode(request.Query)}\">Continue with {provider}</a>");
            string actions = user is null
                ? (signIn.Providers.Count > 0 ? string.Join("", links) : "<p>Sign-in has not been configured on this server.</p>")
                : $"""
                    <p>Signed in as <strong>{WebUtility.HtmlEncode(user.Name)}</strong> with {user.Provider}.</p>
                    <form method="post">
                      <input type="hidden" name="__RequestVerificationToken" value="{csrf.GetAndStoreTokens(context).RequestToken}">
                      <button class="button primary" type="submit">Connect desktop app</button>
                    </form>
                    <details><summary>Use another account</summary>{string.Join("", links)}</details>
                    """;
            return Results.Content($"""
                <!doctype html>
                <html lang="en"><head>
                <meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
                <title>Connect your desktop · ItemEyez</title>
                <link rel="stylesheet" href="/styles.css"><link rel="stylesheet" href="/desktop.css">
                </head>
                <body class="desktop-consent">
                  <main>
                    <img src="/mark.svg" alt="" width="60" height="60">
                    <h1>Connect ItemEyez on this computer</h1>
                    <p>The Windows app will be able to view and edit your inventory for eight hours.
                    Only continue if you just started sign-in from the app.</p>
                    {actions}
                    <a href="/">Cancel and go to the website</a>
                  </main>
                </body></html>
                """, "text/html; charset=utf-8");
        });

        app.MapPost("/auth/desktop", async (HttpContext context, IAntiforgery csrf, IMemoryCache cache) =>
        {
            var request = DesktopRequest.Parse(context.Request.Query);
            if (request is null) return Results.BadRequest();
            if (context.User.Identity?.AuthenticationType != SignIn.Browser ||
                !await csrf.IsRequestValidAsync(context)) return Results.StatusCode(403);

            string code = InventoryStore.RandomToken();
            cache.Set((code, request.Challenge), signIn.Current(context.User)!, TimeSpan.FromMinutes(1));
            // The callback host and path are fixed. No provider tokens or API credentials travel in a URL.
            return Results.Redirect($"http://127.0.0.1:{request.Port}/callback?code={code}&state={request.State}");
        }).RequireAuthorization();

        app.MapPost("/auth/desktop/exchange", (CodeExchange exchange, IMemoryCache cache, InventoryStore store) =>
        {
            if (!DesktopRequest.IsToken(exchange.Code) || !DesktopRequest.IsToken(exchange.Verifier))
                return Results.BadRequest();
            var key = (exchange.Code, InventoryStore.Digest(exchange.Verifier));
            Account? owner;
            lock (CodeLock)
            {
                if (!cache.TryGetValue(key, out owner) || owner is null) return Results.BadRequest();
                cache.Remove(key);
            }

            return Results.Ok(new
            {
                accessToken = store.CreateSession(owner),
                expiresIn = InventoryStore.SessionSeconds,
                owner.Name,
                owner.Provider,
            });
        });
    }
}
