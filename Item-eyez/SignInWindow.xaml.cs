// Copyright (c) death-scripts. All rights reserved.

using System.IO;
using System.Windows;
using Item_eyez.Database;

namespace Item_eyez
{
    /// <summary>Collects only the site origin. The browser handles provider credentials.</summary>
    public partial class SignInWindow : Window
    {
        private static readonly string ServerFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Item-eyez", "server.txt");

        private CancellationTokenSource? pending;

        /// <summary>Initializes a new instance of the <see cref="SignInWindow"/> class.</summary>
        public SignInWindow()
        {
            this.InitializeComponent();
            this.Server.Text = InitialServer(Environment.GetEnvironmentVariable("ITEMEYEZ_API_URL"), ServerFile);
            this.Closed += (_, _) => this.pending?.Cancel();
        }

        internal static string InitialServer(string? configured, string serverFile)
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return configured.Trim();
            }

            if (File.Exists(serverFile))
            {
                try
                {
                    Uri remembered = DesktopLogin.ParseOrigin(File.ReadAllText(serverFile));
                    if (!remembered.IsLoopback)
                    {
                        return remembered.GetLeftPart(UriPartial.Authority);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Fall back to the production site when the preference is unreadable or malformed.
                }
            }

            return "https://itemeyez.us";
        }

        internal static void RememberServer(Uri site, string serverFile)
        {
            if (site.IsLoopback)
            {
                // Preview sessions must not replace a previously selected site.
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(serverFile)!);
                File.WriteAllText(serverFile, site.GetLeftPart(UriPartial.Authority));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Remembering the origin is optional.
            }
        }

        private async void Continue_Click(object sender, RoutedEventArgs e)
        {
            if (this.pending != null)
            {
                this.pending.Cancel();
                return;
            }

            this.Server.IsEnabled = false;
            this.Continue.Content = "Cancel sign-in";
            this.Status.Text = "Connecting to your site…";
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
            this.pending = timeout;
            InventoryApi? api = null;
            try
            {
                Uri site = DesktopLogin.ParseOrigin(this.Server.Text);
                api = new InventoryApi(site);
                string account = await api.SignInAsync(address =>
                {
                    DesktopLogin.OpenBrowser(address);
                    this.Status.Text = "In your browser, sign in and choose Connect desktop app.";
                }, timeout.Token);
                this.Status.Text = "Opening inventory…";
                var database = await ItemEyezDatabase.OpenAsync(api, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();

                RememberServer(site, ServerFile);

                var window = new MainWindow(api, database, account);
                window.Show();
                Application.Current.MainWindow = window;
                api = null; // MainWindow owns the active session.
                this.Close();
            }
            catch (OperationCanceledException)
            {
                this.Status.Text = "Sign-in canceled or timed out. Please try again.";
            }
            catch (Exception error)
            {
                ItemEyezDatabase.SetCurrent(null);
                this.Status.Text = error.Message;
            }
            finally
            {
                api?.Dispose();
                this.pending = null;
                this.Server.IsEnabled = true;
                this.Continue.Content = "Continue in browser";
            }
        }
    }
}
