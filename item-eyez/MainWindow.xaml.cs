// ----------------------------------------------------------------------------
// <copyright company="death-scripts">
// Copyright (c) death-scripts. All rights reserved.
// </copyright>
//                   ██████╗ ███████╗ █████╗ ████████╗██╗  ██╗
//                   ██╔══██╗██╔════╝██╔══██╗╚══██╔══╝██║  ██║
//                   ██║  ██║█████╗  ███████║   ██║   ███████║
//                   ██║  ██║██╔══╝  ██╔══██║   ██║   ██╔══██║
//                   ██████╔╝███████╗██║  ██║   ██║   ██║  ██║
//                   ╚═════╝ ╚══════╝╚═╝  ╚═╝   ╚═╝   ╚═╝  ╚═╝
//
//              ███████╗ ██████╗██████╗ ██╗██████╗ ████████╗███████╗
//              ██╔════╝██╔════╝██╔══██╗██║██╔══██╗╚══██╔══╝██╔════╝
//              ███████╗██║     ██████╔╝██║██████╔╝   ██║   ███████╗
//              ╚════██║██║     ██╔══██╗██║██╔═══╝    ██║   ╚════██║
//              ███████║╚██████╗██║  ██║██║██║        ██║   ███████║
//              ╚══════╝ ╚═════╝╚═╝  ╚═╝╚═╝╚═╝        ╚═╝   ╚══════╝
// ----------------------------------------------------------------------------
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Item_eyez.Database;
using Item_eyez.Themes;
using Item_eyez.Viewmodels;

namespace Item_eyez
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml.
    /// </summary>
    /// <seealso cref="System.Windows.Window" />
    /// <seealso cref="System.Windows.Markup.IComponentConnector" />
    public partial class MainWindow : Window
    {
        private readonly InventoryApi api;
        private readonly ItemEyezDatabase database;
        private bool closing;
        private bool signOut;

        internal MainWindow(InventoryApi api, ItemEyezDatabase database, string account)
        {
            this.api = api;
            this.database = database;
            ItemEyezDatabase.SetCurrent(database);
            this.InitializeComponent();
            this.Account.Text = account;
            database.StatusChanged += (_, _) => this.UpdateStatus();
            database.InventoryReplaced += (_, _) => UndoRedoManager.Instance.Clear();
            this.UpdateStatus();
        }

        /// <inheritdoc/>
        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel || this.closing)
            {
                return;
            }

            e.Cancel = true;
            if (this.IsEnabled)
            {
                Keyboard.ClearFocus();
                this.IsEnabled = false;
                _ = this.FinishClosingAsync();
            }
        }

        private async Task FinishClosingAsync()
        {
            // Allow the first Closing event and any pending cell edits to finish.
            await Task.Yield();
            await this.database.PendingSave;
            if (!this.ConfirmDiscard())
            {
                this.signOut = false;
                this.IsEnabled = true;
                return;
            }

            if (this.signOut)
            {
                try
                {
                    await this.api.SignOutAsync();
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, $"Signed out locally. The server could not revoke this session. {error.Message}", "Sign out", MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                var login = new SignInWindow();
                Application.Current.MainWindow = login;
                login.Show();
            }

            this.api.Dispose();
            UndoRedoManager.Instance.Clear();
            this.closing = true;
            this.Close();
            ItemEyezDatabase.SetCurrent(null);
        }

        private bool ConfirmDiscard() => !this.database.HasUnsavedChanges || MessageBox.Show(
            this, $"Your changes have not been saved. {this.database.SaveError}\n\nDiscard them? Choose No to retry or export a backup.",
            "Unsaved changes", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

        private void UpdateStatus()
        {
            this.SyncStatus.Foreground = this.database.SaveError == null ? Brushes.DarkSlateGray : Brushes.Firebrick;
            this.SyncStatus.Text = this.database.SaveError != null
                ? $"Unsaved changes. {this.database.SaveError} Use Account to retry or refresh."
                : this.database.HasUnsavedChanges ? "Saving…" : "Saved to server";
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            Keyboard.ClearFocus();
            this.IsEnabled = false;
            try
            {
                await this.database.PendingSave;
                if (this.ConfirmDiscard())
                {
                    this.SyncStatus.Text = "Refreshing…";
                    await this.database.RefreshAsync(discardChanges: true);
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "Refresh failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                this.UpdateStatus();
                this.IsEnabled = true;
            }
        }

        private void Retry_Click(object sender, RoutedEventArgs e) => this.database.RetrySave();

        private void SignOut_Click(object sender, RoutedEventArgs e)
        {
            this.signOut = true;
            this.Close();
        }

        private void Theme1_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.ApplyTheme(ThemeManager.Theme1Source);
            ThemeManager.SaveThemeSource(ThemeManager.Theme1Source);
        }

        private void Theme2_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.ApplyTheme(ThemeManager.Theme2Source);
            ThemeManager.SaveThemeSource(ThemeManager.Theme2Source);
        }

        private void Theme3_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.ApplyTheme(ThemeManager.Theme3Source);
            ThemeManager.SaveThemeSource(ThemeManager.Theme3Source);
        }

        private void Theme4_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.ApplyTheme(ThemeManager.Theme4Source);
            ThemeManager.SaveThemeSource(ThemeManager.Theme4Source);
        }
    }
}
