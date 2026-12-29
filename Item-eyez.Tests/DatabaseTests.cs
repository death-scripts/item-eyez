using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Item_eyez.Database;

namespace Item_eyez.Tests
{
    [TestClass]
    public class DatabaseTests
    {
        private static readonly Uri Site = new("https://inventory.example");
        private const string EmptyInventory = """{"rooms":[],"containers":[],"items":[],"itemRooms":[],"itemContainers":[]}""";

        [TestMethod]
        public void SignIn_DefaultsToProductionAndIgnoresStalePreviewSettings()
        {
            string file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                Assert.AreEqual("https://itemeyez.us", SignInWindow.InitialServer(null, file));
                File.WriteAllText(file, "http://127.0.0.1:5272");
                Assert.AreEqual("https://itemeyez.us", SignInWindow.InitialServer(" ", file));
                File.WriteAllText(file, "not a URL");
                Assert.AreEqual("https://itemeyez.us", SignInWindow.InitialServer(null, file));
            }
            finally
            {
                File.Delete(file);
            }
        }

        [TestMethod]
        public void SignIn_RespectsOverridesAndPreservesSavedSiteAfterPreview()
        {
            string file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                SignInWindow.RememberServer(Site, file);
                Assert.AreEqual("https://inventory.example", SignInWindow.InitialServer(null, file));
                const string preview = "http://localhost:5272";
                Assert.AreEqual(preview, SignInWindow.InitialServer(preview, file));
                SignInWindow.RememberServer(new Uri(preview), file);
                Assert.AreEqual("https://inventory.example", SignInWindow.InitialServer(null, file));
            }
            finally
            {
                File.Delete(file);
            }
        }

        [STATestMethod]
        [DoNotParallelize]
        public void Windows_InitializeWithNoDatabaseUntilAuthenticated()
        {
            var login = new SignInWindow();
            Assert.IsTrue(login.Continue.IsEnabled);
            login.Close();
            Assert.ThrowsException<InvalidOperationException>(() => ItemEyezDatabase.Instance());
            using var api = new InventoryApi(Site, new TestServer(_ => Task.FromResult(InventoryResponse())));
            var database = ItemEyezDatabase.OpenAsync(api).GetAwaiter().GetResult();
            try
            {
                var inventory = new MainWindow(api, database, "John (Google)");
                Assert.AreEqual("John (Google)", inventory.Account.Text);
                Assert.AreEqual("Saved to server", inventory.SyncStatus.Text);
                Assert.AreSame(database, ItemEyezDatabase.Instance());
                inventory.Close();
                inventory.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            }
            finally
            {
                ItemEyezDatabase.SetCurrent(null);
            }
        }

        [TestMethod]
        public async Task BrowserLogin_BindsStateAndVerifierThenUsesBearerForInventoryAndLogout()
        {
            string? challenge = null;
            int count = 0;
            using var api = new InventoryApi(Site, new TestServer(async request =>
            {
                Assert.AreEqual("1", request.Headers.GetValues("X-ItemEyez").Single());
                count++;
                if (request.RequestUri!.AbsolutePath == "/api/session")
                {
                    Assert.IsNull(request.Headers.Authorization);
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { providers = new[] { "Google" } }) };
                }

                if (request.RequestUri.AbsolutePath == "/auth/desktop/exchange")
                {
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Assert.IsNull(request.Headers.Authorization);
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
                    Assert.AreEqual("valid", body.GetProperty("code").GetString());
                    var verifier = body.GetProperty("verifier").GetString()!;
                    var digest = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
                    Assert.AreEqual(challenge, Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
                    return new(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { accessToken = "demo-token", expiresIn = 28800, name = "John", provider = "Google" }),
                    };
                }

                Assert.AreEqual("Bearer demo-token", request.Headers.Authorization?.ToString());
                if (request.RequestUri.AbsolutePath == "/auth/logout")
                {
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    return new(HttpStatusCode.NoContent);
                }

                Assert.AreEqual("/api/inventory", request.RequestUri.AbsolutePath);
                return InventoryResponse();
            }));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
            async Task SimulateBrowserAsync(Uri url)
            {
                Assert.AreEqual("/auth/desktop", url.AbsolutePath);
                var query = HttpUtility.ParseQueryString(url.Query);
                var state = query["state"]!;
                Assert.AreEqual(43, state.Length);
                challenge = query["challenge"];
                var callback = $"http://127.0.0.1:{query["port"]}/callback";
                using var rejected = await browser.GetAsync($"{callback}?code=wrong&state=wrong", timeout.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
                using var accepted = await browser.GetAsync($"{callback}?code=valid&state={state}", timeout.Token);
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
            }

            Task? browserTask = null;
            var account = await api.SignInAsync(url => browserTask = SimulateBrowserAsync(url), timeout.Token);
            await browserTask!;
            Assert.AreEqual("John (Google)", account);
            await ItemEyezDatabase.OpenAsync(api, timeout.Token);
            await api.SignOutAsync();
            Assert.AreEqual(4, count);
        }

        [TestMethod]
        public async Task BrowserLogin_NoConfiguredProviderDoesNotLaunchBrowser()
        {
            using var api = new InventoryApi(Site, new TestServer(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { providers = Array.Empty<string>() }) })));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                api.SignInAsync(_ => Assert.Fail("Unexpected browser launch"), CancellationToken.None));
        }

        [DataTestMethod]
        [DataRow("http://inventory.example")]
        [DataRow("file:///C:/Users/test")]
        [DataRow("https://user:pass@inventory.example")]
        [DataRow("https://inventory.example/path")]
        [DataRow("https://inventory.example?token=1")]
        public void SiteOrigin_RejectsUnsafeOrInvalidAddress(string url)
        {
            Assert.ThrowsException<ArgumentException>(() => DesktopLogin.ParseOrigin(url));
            Assert.AreEqual(Site, DesktopLogin.ParseOrigin(Site.ToString()));
            Assert.AreEqual("localhost", DesktopLogin.ParseOrigin("http://localhost:5080").Host);
        }

        [TestMethod]
        public async Task Save_ProtectsEditsMadeDuringRequestWithNewVersion()
        {
            TaskCompletionSource firstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<(string? Tag, DatabaseExportModel Snapshot)> writes = [];
            using var api = new InventoryApi(Site, new TestServer(async request =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return InventoryResponse();
                }

                var inventory = await request.Content!.ReadFromJsonAsync<DatabaseExportModel>();
                writes.Add((request.Headers.IfMatch.Single().Tag, inventory!));
                if (writes.Count == 1)
                {
                    firstRequest.SetResult();
                    await releaseFirst.Task;
                }

                return Saved(writes.Count + 1);
            }));
            var database = await ItemEyezDatabase.OpenAsync(api);
            database.AddRoom("Kitchen", "");
            await firstRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
            database.AddItem("Tray", "", 8.15m, "Baking");
            releaseFirst.SetResult();
            await database.PendingSave;
            Assert.IsFalse(database.HasUnsavedChanges, database.SaveError);
            Assert.AreEqual(2, writes.Count);
            Assert.AreEqual("\"1\"", writes[0].Tag);
            Assert.AreEqual("\"2\"", writes[1].Tag);
            Assert.AreEqual(0, writes[0].Snapshot.Items.Count);
            Assert.AreEqual("Kitchen", writes[1].Snapshot.Rooms.Single().Name);
            Assert.AreEqual("Tray", writes[1].Snapshot.Items.Single().Name);
        }

        [TestMethod]
        public async Task Save_ConflictKeepsLocalBackupUntilExplicitRefresh()
        {
            using var api = new InventoryApi(Site, new TestServer(request => Task.FromResult(
                request.Method == HttpMethod.Get ? InventoryResponse() : new HttpResponseMessage(HttpStatusCode.PreconditionFailed))));
            var database = await ItemEyezDatabase.OpenAsync(api);
            var id = database.AddContainer("Box", "");
            await database.PendingSave;
            Assert.IsTrue(database.HasUnsavedChanges);
            StringAssert.Contains(database.SaveError!, "Another client");
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => database.RefreshAsync(discardChanges: false));
            string file = Path.GetTempFileName();
            try
            {
                database.ExportData(file);
                Assert.AreEqual(id, InventoryJson.Read(File.ReadAllBytes(file)).Containers.Single().Id);
                await database.RefreshAsync(discardChanges: true);
                Assert.AreEqual(0, database.GetContainersWithRelationships().Count);
                Assert.IsFalse(database.HasUnsavedChanges);
            }
            finally
            {
                File.Delete(file);
            }
        }

        [TestMethod]
        public async Task Save_FailedRequestRetriesWithSameVersion()
        {
            int attempts = 0;
            using var api = new InventoryApi(Site, new TestServer(request =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return Task.FromResult(InventoryResponse());
                }

                Assert.AreEqual("\"1\"", request.Headers.IfMatch.Single().Tag);
                if (++attempts == 1)
                {
                    throw new HttpRequestException("Offline");
                }

                return Task.FromResult(Saved(2));
            }));
            var database = await ItemEyezDatabase.OpenAsync(api);
            database.AddRoom("Office", "");
            await database.PendingSave;
            Assert.IsTrue(database.HasUnsavedChanges);
            database.RetrySave();
            await database.PendingSave;
            Assert.IsFalse(database.HasUnsavedChanges, database.SaveError);
            Assert.AreEqual(2, attempts);
        }

        [TestMethod]
        public async Task LegacyImport_FailedConversionDoesNotPublishPartialChanges()
        {
            int writes = 0;
            using var api = new InventoryApi(Site, new TestServer(request =>
            {
                if (request.Method == HttpMethod.Put)
                {
                    writes++;
                    return Task.FromResult(Saved(2));
                }

                return Task.FromResult(InventoryResponse());
            }));
            var database = await ItemEyezDatabase.OpenAsync(api);
            Assert.ThrowsException<InvalidDataException>(() => database.ImportLegacy(staging =>
            {
                staging.AddRoom("Office", "");
                staging.AddItem("", "", 0, "");
            }));
            Assert.AreEqual(0, database.GetRoomsList().Count);
            Assert.IsFalse(database.HasUnsavedChanges);
            database.ImportLegacy(staging =>
            {
                staging.AddRoom("Office", "");
                staging.AddItem("Desk", "", 0, "");
            });
            await database.PendingSave;
            Assert.AreEqual(1, writes);
            Assert.AreEqual("Office", database.GetRoomsList().Single().Name);
        }

        [TestMethod]
        public async Task LegacyBackup_RoundTripsNestedRelationshipsAndRejectsMalformedReplacement()
        {
            DatabaseExportModel? saved = null;
            using var api = new InventoryApi(Site, new TestServer(async request =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return InventoryResponse();
                }

                saved = await request.Content!.ReadFromJsonAsync<DatabaseExportModel>();
                return Saved(2);
            }));
            var database = await ItemEyezDatabase.OpenAsync(api);
            var room = Guid.NewGuid();
            var closet = Guid.NewGuid();
            database.BeginBatch();
            database.AddRoom(room, "Bedroom", "");
            database.AddRoom(closet, "Closet", "");
            database.SetRoomParent(closet, room);
            var box = database.AddContainer("Box", "");
            var caseId = database.AddContainer("Case", "");
            database.SetItemsContainer(caseId, box);
            database.SetItemsRoom(box, closet);
            var id = database.AddItem("Watch", "", 9.95m, "Jewelry");
            database.SetItemsContainer(id, caseId);
            database.EndBatch();
            await database.PendingSave;
            Assert.IsFalse(database.HasUnsavedChanges, database.SaveError);
            Assert.AreEqual(2, saved!.ItemContainers.Count);

            string file = Path.GetTempFileName();
            try
            {
                database.ExportData(file);
                database.Reset();
                database.ImportData(file, resetExisting: true);
                Assert.AreEqual(room, database.GetRoomParent(closet));
                Assert.AreEqual("Closet", database.GetItemsRoom(id).Name);
                Assert.AreEqual(caseId, database.GetContainerIdForEntity(id));
                File.WriteAllText(file, "{}");
                Assert.ThrowsException<InvalidDataException>(() => database.ImportData(file, resetExisting: true));
                Assert.AreEqual(id, database.GetItemsWithRelationships().Single().Id);
                database.DeleteContainer(box);
                database.DeleteRoom(room);
                Assert.IsNull(database.GetContainerIdForEntity(caseId));
                Assert.IsNull(database.GetRoomParent(closet));
                await database.PendingSave;
                Assert.IsFalse(database.HasUnsavedChanges, database.SaveError);
            }
            finally
            {
                File.Delete(file);
            }
        }

        private static HttpResponseMessage InventoryResponse() => new(HttpStatusCode.OK)
        {
            Content = new StringContent(EmptyInventory, Encoding.UTF8, "application/json"),
            Headers = { ETag = new("\"1\"") },
        };

        private static HttpResponseMessage Saved(int revision) => new(HttpStatusCode.NoContent)
        {
            Headers = { ETag = new($"\"{revision}\"") },
        };

        private sealed class TestServer(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request);
        }
    }
}
