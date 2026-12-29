// Copyright (c) death-scripts. All rights reserved.

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace Item_eyez.Database
{
    /// <summary>Sign in through the system browser. Only a single-use code crosses loopback.</summary>
    internal static class DesktopLogin
    {
        internal static Uri ParseOrigin(string input)
        {
            if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out Uri? origin) ||
                !(origin.Scheme == Uri.UriSchemeHttps || (origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)) ||
                origin.UserInfo != "" || origin.AbsolutePath != "/" || origin.Query != "" || origin.Fragment != "")
            {
                throw new ArgumentException("Enter the HTTPS address of your ItemEyez site, without a path.");
            }

            return origin;
        }

        internal static async Task<Session> SignInAsync(HttpClient client, Action<Uri> openBrowser, CancellationToken cancellation)
        {
            string state = Encode(RandomNumberGenerator.GetBytes(32));
            string verifier = Encode(RandomNumberGenerator.GetBytes(32));
            string challenge = Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            openBrowser(new Uri(client.BaseAddress!, $"/auth/desktop?port={port}&challenge={challenge}&state={state}"));

            string? code;
            do
            {
                using TcpClient connection = await listener.AcceptTcpClientAsync(cancellation);
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    code = await ReadCallbackAsync(connection.GetStream(), state, timeout.Token);
                }
                catch (Exception error) when (error is IOException || (error is OperationCanceledException && !cancellation.IsCancellationRequested))
                {
                    // Browsers may preconnect without sending a request.
                    code = null;
                }
            }
            while (code == null);

            listener.Stop();
            using HttpResponseMessage response = await client.PostAsJsonAsync("/auth/desktop/exchange", new { code, verifier }, cancellation);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException("This sign-in code is no longer valid. Start sign-in again.");
            }

            Session? session = await response.Content.ReadFromJsonAsync<Session>(cancellation);
            return session != null && !string.IsNullOrWhiteSpace(session.AccessToken)
                ? session
                : throw new InvalidDataException("The site did not return a desktop session.");
        }

        internal static void OpenBrowser(Uri address) => Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });

        private static string Encode(byte[] input) => Convert.ToBase64String(input).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static async Task<string?> ReadCallbackAsync(NetworkStream stream, string expectedState, CancellationToken cancellation)
        {
            byte[] buffer = new byte[16384];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(offset), cancellation);
                if (count == 0)
                {
                    return null;
                }

                offset += count;
                if (buffer.AsSpan(0, offset).IndexOf("\r\n\r\n"u8) >= 0)
                {
                    break;
                }
            }

            string? code = null;
            string[] parts = Encoding.ASCII.GetString(buffer, 0, offset).Split("\r\n", 2)[0].Split(' ');
            if (parts.Length == 3 && parts[0] == "GET" && parts[1].StartsWith("/callback?", StringComparison.Ordinal))
            {
                var query = HttpUtility.ParseQueryString(parts[1]["/callback?".Length..]);
                if (query["state"] == expectedState && !string.IsNullOrWhiteSpace(query["code"]))
                {
                    code = query["code"];
                }
            }

            string status = code == null ? "400 Bad Request" : "200 OK";
            string body = code == null ? "Invalid sign-in callback." : "Return to ItemEyez to finish signing in. You can close this tab.";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{body}"), cancellation);
            return code;
        }

        internal sealed class Session
        {
            public required string Name { get; init; }

            public required string Provider { get; init; }

            public required string AccessToken { get; init; }
        }
    }
}
