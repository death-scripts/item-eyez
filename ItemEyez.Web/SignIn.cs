using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace ItemEyez.Web;

internal sealed class SignIn
{
    public const string Browser = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string Desktop = "Desktop";
    private const string ProviderClaim = "itemeyez:provider";
    private readonly List<string> providers = [];
    public IReadOnlyList<string> Providers => providers;

    public SignIn(WebApplicationBuilder builder, bool localDevelopment)
    {
        var auth = builder.Services.AddAuthentication(options =>
        {
            options.DefaultScheme = "ItemEyez";
            options.DefaultSignInScheme = Browser;
        }).AddPolicyScheme("ItemEyez", null, options =>
        {
            options.ForwardDefaultSelector = context => context.Request.Headers.ContainsKey(HeaderNames.Authorization)
                ? Desktop : Browser;
        }).AddCookie(Browser, options =>
        {
            options.Cookie.Name = localDevelopment ? "ItemEyez.Local" : "__Host-ItemEyez";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
            options.Cookie.SecurePolicy = localDevelopment ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;
            options.Events.OnValidatePrincipal = context =>
            {
                if (Current(context.Principal!) is null) context.RejectPrincipal();
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
        }).AddScheme<AuthenticationSchemeOptions, DesktopAuthentication>(Desktop, null);

        // Public landing page only while the operator sets up HTTPS and registers providers.
        if (builder.Configuration.GetValue<bool>("Authentication:PendingRegistration")) return;

        var google = builder.Configuration.GetSection("Authentication:Google");
        if (Configured(google, "ClientId", "ClientSecret"))
        {
            providers.Add("Google");
            auth.AddGoogle(options =>
            {
                options.ClientId = google["ClientId"]!;
                options.ClientSecret = google["ClientSecret"]!;
                options.Scope.Remove("https://www.googleapis.com/auth/userinfo.email");
                options.Scope.Remove("email");
                options.UsePkce = true;
                ConfigureOAuth(options, "Google");
            });
        }

        var facebook = builder.Configuration.GetSection("Authentication:Facebook");
        if (Configured(facebook, "AppId", "AppSecret"))
        {
            providers.Add("Facebook");
            auth.AddFacebook(options =>
            {
                options.AppId = facebook["AppId"]!;
                options.AppSecret = facebook["AppSecret"]!;
                options.Scope.Remove("email");
                options.Fields.Remove("email");
                ConfigureOAuth(options, "Facebook");
            });
        }

        if (localDevelopment && builder.Configuration.GetValue<bool>("Authentication:AllowDevelopmentLogin"))
        {
            providers.Add("Development");
        }
    }

    private static bool Configured(IConfigurationSection settings, string id, string secret)
    {
        bool hasId = !string.IsNullOrWhiteSpace(settings[id]);
        if (hasId != !string.IsNullOrWhiteSpace(settings[secret]))
            throw new InvalidOperationException($"Incomplete {settings.Key} sign-in configuration.");
        return hasId;
    }

    private static void ConfigureOAuth(OAuthOptions options, string provider)
    {
        options.SignInScheme = Browser;
        options.SaveTokens = false;
        options.Events.OnCreatingTicket = context =>
        {
            string? id = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("Missing account identifier.");
            context.Principal = Principal(new Account(provider, id, context.Principal?.Identity?.Name ?? provider), Browser);
            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            context.Response.Redirect("/?error=login");
            return Task.CompletedTask;
        };
    }

    public static ClaimsPrincipal Principal(Account account, string scheme) => new(new ClaimsIdentity(
    [
        new Claim(ProviderClaim, account.Provider),
        new Claim(ClaimTypes.NameIdentifier, account.Subject),
        new Claim(ClaimTypes.Name, account.Name),
    ], scheme));

    public Account? Current(ClaimsPrincipal principal)
    {
        string? provider = principal.FindFirstValue(ProviderClaim);
        string? subject = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return principal.Identity?.IsAuthenticated == true &&
            !string.IsNullOrEmpty(provider) && providers.Contains(provider) && !string.IsNullOrEmpty(subject)
            ? new Account(provider, subject, principal.Identity.Name ?? provider) : null;
    }

    public void Map(WebApplication app)
    {
        app.MapGet("/api/session", (HttpContext context) =>
        {
            Account? owner = Current(context.User);
            return Results.Ok(new { user = owner is null ? null : new { owner.Name, owner.Provider }, providers });
        });

        app.MapGet("/auth/login/{provider}", (string provider, HttpContext context) =>
        {
            if (!providers.Contains(provider)) return Results.NotFound();
            string redirect = "/";
            if (context.Request.Query.ContainsKey("port"))
            {
                var desktop = DesktopRequest.Parse(context.Request.Query);
                if (desktop is null) return Results.BadRequest();
                redirect = "/auth/desktop" + desktop.Query;
            }

            var properties = new AuthenticationProperties { RedirectUri = redirect };
            if (provider == "Development")
            {
                return Results.SignIn(Principal(new Account("Development", "local", "Local inventory"), Browser),
                    properties, Browser);
            }

            return Results.Challenge(properties, [provider]);
        });

        app.MapPost("/auth/logout", async (HttpContext context, InventoryStore store) =>
        {
            if (context.User.Identity?.AuthenticationType == Desktop)
                store.Revoke(context.Request.Headers.Authorization.ToString()["Bearer ".Length..]);
            else
                await context.SignOutAsync(Browser);
            return Results.NoContent();
        }).RequireAuthorization();
    }
}

internal sealed class DesktopAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, InventoryStore store, SignIn signIn)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string header = Request.Headers.Authorization.ToString();
        if (header.Length == 50 && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
            store.Lookup(header[7..]) is Account owner && signIn.Providers.Contains(owner.Provider))
        {
            var ticket = new AuthenticationTicket(SignIn.Principal(owner, Scheme.Name), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }

        return Task.FromResult(AuthenticateResult.Fail("Invalid or expired desktop session."));
    }
}
