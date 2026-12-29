using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Item_eyez.Database;
using Microsoft.AspNetCore.Authentication.Facebook;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ItemEyez.Web.Tests;

[TestClass]
public class ApiTests
{
    private const string Origin = "https://itemeyez.us";
    private const string Inventory = "/api/inventory";
    private string data = null!;
    private WebApplicationFactory<Program> site = null!;

    [TestInitialize]
    public void SetUp()
    {
        data = Directory.CreateTempSubdirectory("itemeyez-").FullName;
        site = CreateSite();
    }

    private WebApplicationFactory<Program> CreateSite()
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ItemEyez:SettingsPath", Path.Combine(data, "no-settings.json"));
            builder.UseSetting("ItemEyez:DataPath", data);
            builder.UseSetting("PublicOrigin", Origin);
            builder.UseSetting("Authentication:AllowDevelopmentLogin", "true");
            builder.UseSetting("Authentication:Google:ClientId", "google-test");
            builder.UseSetting("Authentication:Google:ClientSecret", "sample-google-secret");
            builder.UseSetting("Authentication:Facebook:AppId", "facebook-test");
            builder.UseSetting("Authentication:Facebook:AppSecret", "sample-facebook-secret");
            builder.ConfigureServices(services =>
            {
                services.Configure<GoogleOptions>("Google", options => options.BackchannelHttpHandler = new Provider());
                services.Configure<FacebookOptions>("Facebook", options => options.BackchannelHttpHandler = new Provider());
            });
        });
    }

    [TestCleanup]
    public void TearDown()
    {
        site.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(data, recursive: true);
    }

    private HttpClient Client()
    {
        var client = site.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(Origin),
            AllowAutoRedirect = false,
        });
        client.DefaultRequestHeaders.Add("X-ItemEyez", "1");
        return client;
    }

    // Only the external HTTP backchannel is fake. Exercise each real OAuth handler,
    // correlation cookie, callback, principal, browser session and database.
    private sealed class Provider : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object reply = request.Method == HttpMethod.Post || request.RequestUri!.AbsolutePath.Contains("access_token")
                ? new { access_token = "short-lived", token_type = "Bearer", expires_in = 3600 }
                : new { id = "same-identifier", sub = "same-identifier", name = "Test Account" };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply) });
        }
    }

    private static async Task Login(HttpClient client, string provider = "Google", string query = "")
    {
        var challenge = await client.GetAsync("/auth/login/" + provider + query);
        Assert.AreEqual(HttpStatusCode.Redirect, challenge.StatusCode);
        var fields = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        string callback = fields["redirect_uri"].ToString();
        Assert.AreEqual(Origin + "/signin-" + provider.ToLowerInvariant(), callback);
        var result = await client.GetAsync(QueryHelpers.AddQueryString(callback + "?code=example", "state", fields["state"].ToString()));
        Assert.AreEqual(HttpStatusCode.Redirect, result.StatusCode);
        Assert.AreEqual(query == "" ? "/" : "/auth/desktop" + query, result.Headers.Location!.OriginalString);
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.AreEqual(provider, session.GetProperty("user").GetProperty("provider").GetString());
    }

    private static async Task<HttpResponseMessage> Put(HttpClient client, EntityTagHeaderValue tag, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Inventory) { Content = JsonContent.Create(body) };
        request.Headers.IfMatch.Add(tag);
        return await client.SendAsync(request);
    }

    [TestMethod]
    public async Task DeferredSetupOnlyServesTheLandingPageAndKeepsInventoryPrivate()
    {
        var path = Path.Combine(data, "settings.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            PublicOrigin = Origin,
            Authentication = new { PendingRegistration = true }
        }));
        using var pending = site.WithWebHostBuilder(builder => builder.UseSetting("ItemEyez:SettingsPath", path));
        using var client = pending.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(Origin),
            AllowAutoRedirect = false,
        });
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        Assert.AreEqual("OK", await client.GetStringAsync("/health"));
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.AreEqual(0, session.GetProperty("providers").GetArrayLength());
        foreach (var provider in new[] { "Google", "Facebook", "Development" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/auth/login/" + provider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Inventory)).StatusCode);
        client.DefaultRequestHeaders.Add("X-ItemEyez", "1");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(Inventory, Example())).StatusCode);
    }

    [TestMethod]
    public async Task ProductionHostRedirectsToHttpsAndKeepsTheLocalIisProbeWorking()
    {
        using var client = Client();
        var redirect = await client.GetAsync("http://itemeyez.us/auth/login/Google");
        Assert.AreEqual(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.AreEqual(new Uri(Origin + "/auth/login/Google"), redirect.Headers.Location);
        Assert.AreEqual("OK", await client.GetStringAsync("http://itemeyez.us/health"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("https://www.itemeyez.us/api/session")).StatusCode);
    }

    [TestMethod]
    public async Task AnonymousRequestsCannotReadOrWriteAndDevelopmentLoginIsOff()
    {
        using var client = Client();
        Assert.AreEqual("OK", await client.GetStringAsync("/health"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Inventory)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(Inventory, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/auth/login/Development")).StatusCode);
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.AreEqual(JsonValueKind.Null, session.GetProperty("user").ValueKind);
        Assert.AreEqual(2, session.GetProperty("providers").GetArrayLength());
        client.DefaultRequestHeaders.Host = "another.example.org";
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/auth/login/Google")).StatusCode);
    }

    [TestMethod]
    public async Task AccountsAreIsolatedAndStaleOrCrossAccountWritesAreRejected()
    {
        using var google = Client();
        using var facebook = Client();
        await Login(google);
        await Login(facebook, "Facebook");
        var tag = (await google.GetAsync(Inventory)).Headers.ETag!;
        var content = Example();
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await Put(facebook, tag, content)).StatusCode);
        var writes = await Task.WhenAll(Put(google, tag, content), Put(google, tag, content));
        Assert.AreEqual(1, writes.Count(write => write.StatusCode == HttpStatusCode.NoContent));
        Assert.AreEqual(1, writes.Count(write => write.StatusCode == HttpStatusCode.PreconditionFailed));
        var updated = writes.Single(write => write.IsSuccessStatusCode).Headers.ETag;
        Assert.AreNotEqual(tag, updated);
        Assert.AreEqual(updated, (await google.GetAsync(Inventory)).Headers.ETag);
        Assert.AreEqual(1, (await google.GetFromJsonAsync<DatabaseExportModel>(Inventory))!.Items.Count);
        Assert.AreEqual(0, (await facebook.GetFromJsonAsync<DatabaseExportModel>(Inventory))!.Items.Count);
        Assert.AreEqual(HttpStatusCode.NoContent, (await google.PostAsync("/auth/logout", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await google.GetAsync(Inventory)).StatusCode);
    }

    [TestMethod]
    public async Task InvalidOrCrossOriginEditsLeaveTheOriginalVersionUntouched()
    {
        using var client = Client();
        await Login(client);
        var tag = (await client.GetAsync(Inventory)).Headers.ETag!;
        Assert.AreEqual(HttpStatusCode.PreconditionRequired, (await client.PutAsJsonAsync(Inventory, Example())).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Put(client, tag, new { })).StatusCode);
        var invalid = Example();
        invalid.Rooms[0].ParentRoomId = invalid.Rooms[1].Id;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Put(client, tag, invalid)).StatusCode);
        invalid = Example();
        invalid.ItemContainers.Add(new() { ItemId = invalid.Containers[0].Id, ContainerId = invalid.Containers[1].Id });
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Put(client, tag, invalid)).StatusCode);
        invalid = Example();
        invalid.Items[0].Value = 1.123m;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Put(client, tag, invalid)).StatusCode);
        invalid = Example();
        invalid.ItemRooms[0].RoomId = Guid.NewGuid();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Put(client, tag, invalid)).StatusCode);
        client.DefaultRequestHeaders.Add("Origin", "https://example.net");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Put(client, tag, Example())).StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Remove("X-ItemEyez");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Put(client, tag, Example())).StatusCode);
        Assert.AreEqual(tag, (await client.GetAsync(Inventory)).Headers.ETag);
    }

    [TestMethod]
    public async Task DesktopRequiresConsentAndOneTimeVerifierAndSharesBrowserInventory()
    {
        using var browser = Client();
        using var desktop = Client();
        string verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        string challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        string query = $"?port=52348&challenge={challenge}&state={state}";
        string consent = "/auth/desktop" + query;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await browser.GetAsync(consent.Replace("52348", "443"))).StatusCode);
        await Login(browser, "Google", query);
        string form = await browser.GetStringAsync(consent);
        var token = Regex.Match(form, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.IsFalse(string.IsNullOrEmpty(token));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await browser.PostAsync(consent, null)).StatusCode);
        var approval = await browser.PostAsync(consent, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token) }));
        Assert.AreEqual(HttpStatusCode.Redirect, approval.StatusCode);
        var callback = approval.Headers.Location!;
        Assert.AreEqual("http://127.0.0.1:52348/callback", callback.GetLeftPart(UriPartial.Path));
        var fields = QueryHelpers.ParseQuery(callback.Query);
        Assert.AreEqual(state, fields["state"].ToString());
        string code = fields["code"].ToString();
        const string exchange = "/auth/desktop/exchange";
        Assert.AreEqual(HttpStatusCode.BadRequest, (await desktop.PostAsJsonAsync(exchange, new { code, verifier = state })).StatusCode);
        var grant = await desktop.PostAsJsonAsync(exchange, new { code, verifier });
        grant.EnsureSuccessStatusCode();
        var credentials = await grant.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await desktop.PostAsJsonAsync(exchange, new { code, verifier })).StatusCode);
        desktop.DefaultRequestHeaders.Authorization = new("Bearer", credentials.GetProperty("accessToken").GetString());
        var tag = (await desktop.GetAsync(Inventory)).Headers.ETag!;
        Assert.AreEqual(HttpStatusCode.NoContent, (await Put(desktop, tag, Example())).StatusCode);
        Assert.AreEqual(1, (await browser.GetFromJsonAsync<DatabaseExportModel>(Inventory))!.Items.Count);
        Assert.AreEqual(HttpStatusCode.NoContent, (await desktop.PostAsync("/auth/logout", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await desktop.GetAsync(Inventory)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await browser.GetAsync(Inventory)).StatusCode);
    }

    [TestMethod]
    public async Task DesktopHttpClientSignsInOverLoopbackAndSavesToTheBrowserAccount()
    {
        using var browser = Client();
        using var desktop = new InventoryApi(browser.BaseAddress!, site.Server.CreateHandler());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var opened = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = desktop.SignInAsync(opened.SetResult, timeout.Token);
        Uri address = await opened.Task.WaitAsync(timeout.Token);
        Assert.AreEqual("/auth/desktop", address.AbsolutePath);
        await Login(browser, "Facebook", address.Query);
        string form = await browser.GetStringAsync(address);
        string token = Regex.Match(form, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        var approved = await browser.PostAsync(address, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token) }));
        var callback = approved.Headers.Location!;
        Assert.IsTrue(callback.IsLoopback);
        using var local = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        (await local.GetAsync(callback, timeout.Token)).EnsureSuccessStatusCode();
        Assert.AreEqual("Test Account (Facebook)", await login);

        var (loaded, tag) = await desktop.LoadAsync(timeout.Token);
        Assert.AreEqual(0, loaded.Items.Count);
        var next = await desktop.SaveAsync(InventoryJson.Serialize(Example()), tag);
        Assert.AreEqual(next, (await browser.GetAsync(Inventory)).Headers.ETag);
        Assert.AreEqual("Tape", (await browser.GetFromJsonAsync<DatabaseExportModel>(Inventory))!.Items.Single().Name);
        await desktop.SignOutAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => desktop.LoadAsync(timeout.Token));
    }

    [TestMethod]
    public async Task RestartRetainsAccountInventoryAndVersion()
    {
        using var original = Client();
        await Login(original);
        var tag = (await original.GetAsync(Inventory)).Headers.ETag!;
        var saved = await Put(original, tag, Example());
        Assert.AreEqual(HttpStatusCode.NoContent, saved.StatusCode);

        // Simulate an IIS pool recycle with the same persistent data directory.
        site.Dispose();
        SqliteConnection.ClearAllPools();
        site = CreateSite();
        using var reopened = Client();
        await Login(reopened);
        var response = await reopened.GetAsync(Inventory);
        Assert.AreEqual(saved.Headers.ETag, response.Headers.ETag);
        Assert.AreEqual("Tape", (await response.Content.ReadFromJsonAsync<DatabaseExportModel>())!.Items.Single().Name);
    }

    [TestMethod]
    public async Task LegacyBackupRoundTripsWithoutChangingRecordsOrLinks()
    {
        var source = Environment.GetEnvironmentVariable("ITEMEYEZ_TEST_BACKUP");
        var snapshot = source is null ? Example() : InventoryJson.Read(await File.ReadAllBytesAsync(source));
        Assert.IsNull(InventoryValidation.Validate(snapshot));
        using var client = Client();
        await Login(client);
        var tag = (await client.GetAsync(Inventory)).Headers.ETag!;
        (await Put(client, tag, snapshot)).EnsureSuccessStatusCode();
        var actual = await client.GetFromJsonAsync<DatabaseExportModel>(Inventory);
        Assert.IsTrue(JsonSerializer.Serialize(actual) == JsonSerializer.Serialize(snapshot));
    }

    private static DatabaseExportModel Example()
    {
        Guid room = Guid.NewGuid(), closet = Guid.NewGuid(), bin = Guid.NewGuid(), box = Guid.NewGuid(), item = Guid.NewGuid();
        return new DatabaseExportModel
        {
            Rooms = [new() { Id = room, Name = "Office" }, new() { Id = closet, Name = "Closet", ParentRoomId = room }],
            Containers = [new() { Id = bin, Name = "Bin" }, new() { Id = box, Name = "Box" }],
            Items = [new() { Id = item, Name = "Tape", Value = 1.50m, Categories = "Supplies" }],
            ItemRooms = [new() { ItemId = bin, RoomId = closet }],
            ItemContainers = [new() { ItemId = box, ContainerId = bin }, new() { ItemId = item, ContainerId = box }],
        };
    }
}
