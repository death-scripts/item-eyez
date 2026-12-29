# ItemEyez

ItemEyez keeps a home inventory of items, containers and rooms. The website and Windows WPF app use one ASP.NET Core API. An account is identified by its provider and the provider's user ID. **Use the same provider and account on every device.** Signing in with Google and Facebook creates separate inventories even if both accounts have the same email address.

## Try the app on Windows

Run [Start-Preview.cmd](Start-Preview.cmd), then visit [the local preview](http://127.0.0.1:5272/) and choose **Open development account**. Use sample data. Anyone on this computer who can reach that address can open the preview account. Stop it with Ctrl+C. Its data is separate from production in `%LOCALAPPDATA%\ItemEyez\preview\data`.

The launcher uses the self-contained build under `artifacts\website` when present. In a source checkout, it runs the project with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). To test from current source even if you have a packaged copy, use a new PowerShell window in this folder.

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Authentication__AllowDevelopmentLogin = 'true'
dotnet run --project ItemEyez.Web -- --urls http://127.0.0.1:5272
```

Start the Windows app in a second window with `dotnet run --project Item-eyez/Item-eyez.csproj` or open the installed app. Enter `http://127.0.0.1:5272` for local testing. Choose **Continue in browser**, sign in and approve **Connect desktop app**. Return to Windows and add an item. Refresh the website to see it.

## Deploy to the Azure VM

The production address is [https://itemeyez.us](https://itemeyez.us). The VM installer and Windows app use this hostname by default. Follow the [IIS setup and update guide](deploy/README.md) for DNS, HTTPS and provider registration. Register `https://itemeyez.us/signin-google` with [Google](https://console.cloud.google.com/auth/clients) and `https://itemeyez.us/signin-facebook` with [Facebook](https://developers.facebook.com/apps/). Enter credentials at the VM installer's prompts. Keep secrets out of source control, the desktop installer and GitHub releases.

* Each push to `master` runs [production.yml](.github/workflows/production.yml). GitHub tests the API and website, publishes a self-contained Windows x64 site and creates a release for that commit.
* One-time VM setup creates the **ItemEyez** IIS site and scheduled updater. Every two minutes it looks for the current commit's release, verifies the package checksum, switches to the new files and checks the revision and database. Failed checks restore the last site files.
* Production uses **SQL Server Express** on the IIS VM. In SSMS connect locally to `.\SQLEXPRESS` (or the Express instance printed by setup) and expand **Databases → ITEMEYEZ → Tables**. The web API connects with its Windows app pool identity. The desktop and browser never need SQL credentials. The protected IIS settings and key ring are separate from the database. See the [SQL setup and backup instructions](deploy/README.md#sql-server-express).
* The separate [Windows release workflow](.github/workflows/release.yml) creates the MSI and EXE on a version tag such as `v1.0.2.0` or a manual release. The desktop app remembers the site address. Set `ITEMEYEZ_API_URL` to prefill it. Use the site's HTTPS origin without a path.

## Move an existing inventory

**Keep the old SQL Server and your raw backup until you verify both clients.** The previous bundle's uninstall command can remove SQL Express. Avoid running that old uninstaller. The new installer upgrades the MSI without invoking the old bundle.

1. Close the old app. From the repository root, run the read-only exporter using Windows PowerShell with your usual SQL Express account.

   ```powershell
   powershell.exe -NoProfile -File .\migration\Export-ItemEyez.ps1
   ```

2. The script reads `ITEMEYEZ` on `.\SQLEXPRESS` using Windows authentication. It writes a timestamped JSON backup under `%LOCALAPPDATA%\ItemEyez\migration` and reports the **ImportFile** path. If old links reference deleted items or containers, the raw file retains them and a separate `.import.json` omits only those links. It never uploads anything. An existing valid **Export Data Backup** JSON also works.
3. Open the **production** site, sign in with the account that should own this inventory, and check its name and provider. Export any existing cloud entries first. **Import replaces that account's entire inventory.** Choose **Import**, select the reported file, check the counts and confirm. You can instead use **File → Import Data Backup** in the new Windows app. Import once.
4. Refresh both clients and verify the counts, item values, locations and nested containers. In Windows use **Account → Refresh from Server**. New edits save automatically. If another device changed the inventory, export your unsaved copy before refreshing and reapply your edits to the current version.

The optional legacy Access import in Windows requires the x64 ACE provider. Normal use requires neither Access nor SQL Express.

## Build and test

Use the .NET 10 SDK, Windows x64 for the WPF app and WiX packaging, and Node 22.7 or later for the JavaScript tests.

```powershell
dotnet build item-eyez.sln -c Release
dotnet test Item-eyez.Tests -c Release
dotnet test ItemEyez.Web.Tests -c Release
node --test ItemEyez.Web.Tests/inventory.test.mjs
powershell.exe -NoProfile -File .\deploy\Test-Deployment.ps1
powershell.exe -NoProfile -File .\deploy\Test-SqlExpress.ps1
dotnet build Item-eyez.Bootstrapper/Item-eyez.Bootstrapper.wixproj -c Release
dotnet publish ItemEyez.Web -c Release -r win-x64 --self-contained true -o artifacts/website
```

The MSI is in `Item-eyez.Installer\bin\x64\Release` and the bundle is in `Item-eyez.Bootstrapper\bin\x64\Release`. The default web tests and local preview use SQLite. Both authentication handlers use simulated provider responses in tests. Run the SQL test script from Windows PowerShell with permission to create a database on local Express. It creates a random `ItemEyezTest_<guid>` database, applies the schema twice, runs the API tests and drops only that database. CI uses `-Instance '(localdb)\MSSQLLocalDB'`. Set `ITEMEYEZ_TEST_BACKUP` to a local import file to exercise its round trip.

## API and sessions

* `GET /api/session` reports the signed-in name, provider and enabled login methods. Cookies are HTTP-only. Provider tokens and secrets stay off the desktop.
* Desktop sign-in uses an external browser, consent, a loopback callback with state and a one-time code bound to a verifier. The session token stays in process memory for up to eight hours. **Sign Out** revokes that desktop token. Sign out on the website separately on shared PCs.
* `GET /api/inventory` returns the signed-in account's current JSON and ETag. `PUT /api/inventory` saves the complete validated inventory atomically with `If-Match` and `X-ItemEyez: 1`. Missing versions return 428 and conflicts return 412. The limit is 10 MiB per snapshot. This design suits a single VM and personal inventories.
* `GET /health` checks database availability. With no public origin configured, the service accepts only loopback clients. Development login also requires the Development environment and the explicit opt-in flag.
