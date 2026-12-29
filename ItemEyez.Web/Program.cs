using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Item_eyez.Database;
using ItemEyez.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
string? settings = builder.Configuration["ItemEyez:SettingsPath"];
if (settings is null && OperatingSystem.IsWindows())
{
    settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ItemEyez", "app", "settings.json");
}

bool configured = File.Exists(settings);
if (configured) builder.Configuration.AddJsonFile(settings!, optional: false, reloadOnChange: false);
string dataPath = builder.Configuration["ItemEyez:DataPath"] ?? (configured
    ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings!))!, "data")
    : Path.Combine(builder.Environment.ContentRootPath, "App_Data"));
string? origin = builder.Configuration["PublicOrigin"]?.TrimEnd('/');
if ((configured || origin is not null) &&
    (!Uri.TryCreate(origin, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
     url.GetLeftPart(UriPartial.Authority) != origin || url.UserInfo.Length > 0))
{
    throw new InvalidOperationException("Set PublicOrigin to the site's HTTPS origin without a path.");
}

bool development = builder.Environment.IsDevelopment() && origin is null;
var signIn = new SignIn(builder, development);
if (origin is not null && signIn.Providers.Count == 0 &&
    !builder.Configuration.GetValue<bool>("Authentication:PendingRegistration"))
    throw new InvalidOperationException("Configure at least one external login provider.");
builder.Services.AddSingleton(signIn);
builder.Services.AddAuthorization();
builder.Services.AddMemoryCache();
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.SecurePolicy = development ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});
var keys = builder.Services.AddDataProtection().SetApplicationName("ItemEyez")
    .PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(dataPath, "keys")));
if (OperatingSystem.IsWindows() && configured) keys.ProtectKeysWithDpapi(protectToLocalMachine: true);
var store = new InventoryStore(dataPath);
store.Initialize();
builder.Services.AddSingleton(store);

var app = builder.Build();
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    context.Response.StatusCode = 500;
    await context.Response.WriteAsJsonAsync(new { error = "The server could not complete the request." });
}));
app.Use(async (context, next) =>
{
    var request = context.Request;
    var response = context.Response;
    bool loopback = context.Connection.RemoteIpAddress is not { } ip || IPAddress.IsLoopback(ip);
    bool probe = loopback && HttpMethods.IsGet(request.Method) &&
        (request.Path == "/health" || request.Path == "/itemeyez-revision.txt");

    // Local-only without a configured origin. Never derive OAuth callback URLs from an arbitrary Host.
    if (origin is null)
    {
        if (!loopback || !Uri.TryCreate($"http://{request.Host}", UriKind.Absolute, out var local) || !local.IsLoopback)
        {
            response.StatusCode = 400;
            return;
        }
    }
    else if (!probe)
    {
        if (!string.Equals($"https://{request.Host}", origin, StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 400;
            return;
        }
        if (!request.IsHttps)
        {
            response.Redirect(origin + request.PathBase + request.Path + request.QueryString);
            return;
        }
        response.Headers.StrictTransportSecurity = "max-age=31536000";
    }

    response.Headers.XContentTypeOptions = "nosniff";
    response.Headers["Referrer-Policy"] = "no-referrer";
    response.Headers.ContentSecurityPolicy = "default-src 'self'; base-uri 'none'; object-src 'none'; frame-ancestors 'none'; form-action 'self' http://127.0.0.1:*";
    if (request.Path.StartsWithSegments("/api") || request.Path.StartsWithSegments("/auth"))
    {
        response.Headers.CacheControl = "no-store";
        // Browser forms cannot set this header. There is no cross-origin CORS policy.
        // The desktop consent form uses its own ASP.NET Core antiforgery token.
        if (!HttpMethods.IsGet(request.Method) && request.Path != "/auth/desktop" &&
            (request.Headers["X-ItemEyez"] != "1" ||
             request.Headers.Origin.Count > 0 && request.Headers.Origin != $"{request.Scheme}://{request.Host}"))
        {
            response.StatusCode = 403;
            return;
        }
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => store.Healthy() ? Results.Text("OK") : Results.StatusCode(503));
signIn.Map(app);
app.MapDesktop(signIn);

var inventory = app.MapGroup("/api/inventory").RequireAuthorization();
inventory.MapGet("", (HttpContext context) =>
{
    var current = store.Read(signIn.Current(context.User)!);
    context.Response.Headers.ETag = $"\"{current.Version}\"";
    return Results.Content(current.Json, "application/json");
});

// A truncated import or {} must never be interpreted as a request to empty an account.
var resolver = new DefaultJsonTypeInfoResolver();
resolver.Modifiers.Add(info =>
{
    if (info.Type == typeof(DatabaseExportModel))
        foreach (var property in info.Properties) property.IsRequired = true;
});
var format = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    TypeInfoResolver = resolver,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    NumberHandling = JsonNumberHandling.Strict,
};
inventory.MapPut("", async (HttpContext context) =>
{
    const int limit = 10 * 1024 * 1024;
    var request = context.Request;
    if (request.ContentLength > limit) return Results.StatusCode(413);
    if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        feature.MaxRequestBodySize = limit;
    if (!request.HasJsonContentType()) return Results.StatusCode(415);
    if (!request.Headers.ContainsKey("If-Match")) return Results.StatusCode(428);
    string expected = request.Headers.IfMatch.ToString();
    if (expected.Length != 34 || expected[0] != '"' || expected[^1] != '"')
        return Results.StatusCode(412);

    DatabaseExportModel? snapshot;
    try
    {
        snapshot = await request.ReadFromJsonAsync<DatabaseExportModel>(format, context.RequestAborted);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "Expected a complete ItemEyez inventory in JSON format." });
    }

    if (InventoryValidation.Validate(snapshot) is string error)
        return Results.BadRequest(new { error });
    string payload = JsonSerializer.Serialize(snapshot, format);
    if (System.Text.Encoding.UTF8.GetByteCount(payload) > limit) return Results.StatusCode(413);
    string? version = store.Replace(signIn.Current(context.User)!, expected[1..^1], payload);
    if (version is null) return Results.StatusCode(412);
    context.Response.Headers.ETag = $"\"{version}\"";
    return Results.NoContent();
});
app.Run();

public partial class Program;
