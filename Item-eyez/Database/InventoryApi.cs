// Copyright (c) death-scripts. All rights reserved.

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Item_eyez.Database
{
    /// <summary>One signed-in account. Its bearer token never leaves this HTTP client.</summary>
    internal sealed class InventoryApi : IDisposable
    {
        private readonly HttpClient client;

        internal InventoryApi(Uri origin, HttpMessageHandler? handler = null)
        {
            this.client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = origin,
                Timeout = TimeSpan.FromSeconds(30),
                MaxResponseContentBufferSize = 10 * 1024 * 1024,
            };
            this.client.DefaultRequestHeaders.Add("X-ItemEyez", "1");
        }

        internal async Task<string> SignInAsync(Action<Uri> openBrowser, CancellationToken cancellation)
        {
            using HttpResponseMessage response = await this.client.GetAsync("/api/session", cancellation);
            CheckResponse(response);
            var options = await response.Content.ReadFromJsonAsync<SignInOptions>(cancellation);
            if (options?.Providers is not { Length: > 0 })
            {
                throw new InvalidOperationException("Sign-in has not been configured on this site.");
            }

            DesktopLogin.Session session = await DesktopLogin.SignInAsync(this.client, openBrowser, cancellation);
            this.client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            return $"{session.Name} ({session.Provider})";
        }

        internal async Task<(DatabaseExportModel Inventory, EntityTagHeaderValue Version)> LoadAsync(CancellationToken cancellation)
        {
            using HttpResponseMessage response = await this.client.GetAsync("/api/inventory", cancellation);
            CheckResponse(response);
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellation);
            return (InventoryJson.Read(bytes), GetVersion(response));
        }

        internal async Task<EntityTagHeaderValue> SaveAsync(byte[] snapshot, EntityTagHeaderValue version)
        {
            using HttpRequestMessage request = new(HttpMethod.Put, "/api/inventory") { Content = new ByteArrayContent(snapshot) };
            request.Headers.IfMatch.Add(version);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using HttpResponseMessage response = await this.client.SendAsync(request);
            CheckResponse(response);
            return GetVersion(response);
        }

        internal async Task SignOutAsync()
        {
            using HttpResponseMessage response = await this.client.PostAsync("/auth/logout", null);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                response.EnsureSuccessStatusCode();
            }
        }

        public void Dispose()
        {
            this.client.DefaultRequestHeaders.Authorization = null;
            this.client.Dispose();
        }

        private static void CheckResponse(HttpResponseMessage response)
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.PreconditionFailed:
                    throw new InvalidOperationException("Another client changed this inventory. Export a backup before refreshing.");
                case HttpStatusCode.Unauthorized:
                    throw new InvalidOperationException("Session expired. Export any unsaved changes and sign in again.");
                case HttpStatusCode.RequestEntityTooLarge:
                    throw new InvalidOperationException("Inventory exceeds the 10 MiB limit.");
                default:
                    response.EnsureSuccessStatusCode();
                    break;
            }
        }

        private static EntityTagHeaderValue GetVersion(HttpResponseMessage response) =>
            response.Headers.ETag is { IsWeak: false, Tag: not "*" } version
                ? version
                : throw new InvalidDataException("The server did not provide an inventory version.");

        private sealed record SignInOptions(string[] Providers);
    }

    internal static class InventoryJson
    {
        private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        };

        internal static DatabaseExportModel Read(byte[] bytes)
        {
            using JsonDocument json = JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Expected an ItemEyez inventory.");
            }

            var fields = json.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!fields.SetEquals(["rooms", "containers", "items", "itemContainers", "itemRooms"]) ||
                json.RootElement.EnumerateObject().Count() != fields.Count)
            {
                throw new InvalidDataException("Inventory must contain rooms, containers, items and both lists of relationships.");
            }

            DatabaseExportModel? inventory = json.RootElement.Deserialize<DatabaseExportModel>(Options);
            if (InventoryValidation.Validate(inventory) is string message)
            {
                throw new InvalidDataException(message);
            }

            return inventory!;
        }

        internal static byte[] Serialize(DatabaseExportModel inventory)
        {
            if (InventoryValidation.Validate(inventory) is string message)
            {
                throw new InvalidDataException(message);
            }

            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inventory, Options);
            return bytes.Length <= 10 * 1024 * 1024
                ? bytes
                : throw new InvalidDataException("Inventory exceeds the 10 MiB limit.");
        }
    }
}
