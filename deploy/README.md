# Deploy ItemEyez to the Azure Windows VM

The website and API share a dedicated IIS site and application pool named **ItemEyez**. The VM pulls releases from GitHub every two minutes, just as it does for Death March. ItemEyez tracks **master**. Protect that branch and limit release publishing to trusted maintainers. Deployed code has access to the inventory and sign-in credentials.

## Before installing

1. The installer defaults to **itemeyez.us**. At setup, both GoDaddy nameservers returned `172.210.10.186` for the root A record (`@`), the address used by Death March. Run `Resolve-DnsName itemeyez.us -Type A` and check that it matches the VM's public IPv4 address. If the registration is new, public DNS can take time to pick up the record. Leave other sites' DNS and IIS bindings alone. Use port 443 for HTTPS and keep port 80 available for HTTP certificate validation. There is no separate database or deployment port.
2. Verify that the VM has SQL Server Express 2016 or newer with database compatibility level 130 or higher and IIS has the ASP.NET Core Module V2 from the [.NET Hosting Bundle](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/hosting-bundle?view=aspnetcore-10.0). The site ships with the .NET runtime. The installer enables IIS scripting tools on Windows Server if needed.
3. Register one or both sign-in providers using the **same hostname** as IIS. Use separate production credentials. Complete each provider's consent and publishing requirements before inviting users outside your test group.

   | Provider | Setup | Exact redirect URI |
   | --- | --- | --- |
   | Google | Create a **Web application** OAuth client in [Google Cloud](https://console.cloud.google.com/auth/clients). Save the client ID and secret. [Google setup guide](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/social/google-logins?view=aspnetcore-10.0) | `https://itemeyez.us/signin-google` |
   | Facebook | Create an app with Facebook Login for Web in [Meta for Developers](https://developers.facebook.com/apps/). Save the app ID and secret. [Facebook setup guide](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/social/facebook-logins?view=aspnetcore-10.0) | `https://itemeyez.us/signin-facebook` |

4. The public repository permits anonymous downloads. To avoid [GitHub's shared IP rate limit](https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api), or if the repository becomes private, create a [fine-grained token](https://github.com/settings/personal-access-tokens/new?name=ItemEyez-VM&target_name=death-scripts&contents=read) for **death-scripts/item-eyez** only, with [Contents read access](https://docs.github.com/en/rest/releases/assets#get-a-release-asset). Keep all credentials off GitHub, out of the desktop app and out of command lines.

## First installation

Push the changes to `master`. Once the [deployment workflow](https://github.com/death-scripts/item-eyez/actions/workflows/production.yml) succeeds, download **ItemEyez-VM-Setup.zip** from the corresponding [production release](https://github.com/death-scripts/item-eyez/releases). Extract the ZIP to a folder on the VM. Open **64-bit Windows PowerShell as Administrator** in that folder.

Start by publishing the landing page and enabling deployment. This uses public GitHub downloads, disables sign-in on a new installation and preserves existing provider settings on subsequent runs. An existing IIS installation with sign-in pending can go directly to [SQL Server Express](#sql-server-express) when the latest release is live.

```powershell
.\Install-ItemEyez.ps1 -DeferSignIn
```

If you have a valid certificate for this hostname with a private key in the local machine's Personal store, supply its thumbprint without spaces. This installs a dedicated [HTTPS binding with SNI](https://learn.microsoft.com/en-us/iis/configuration/system.applicationhost/sites/site/bindings/binding).

```powershell
.\Install-ItemEyez.ps1 -DeferSignIn -CertificateThumbprint YOUR_CERTIFICATE_THUMBPRINT
```

The installer checks the GitHub branch, creates the site and **ItemEyez-PullProduction** scheduled task, and runs the updater immediately. Without a thumbprint, select **ItemEyez** in the VM's certificate manager and issue a certificate for this hostname only. Verify automatic renewal, SNI and port 443. Keep the port 80 host binding for local deployment checks. Exempt loopback requests to `/health` and `/itemeyez-revision.txt` from any IIS redirect rule.

## SQL Server Express

**Run the PowerShell installer on the IIS VM. Do not execute `SqlServer.sql` in SSMS.** The installer selects the standalone database, provisions the IIS account and configures the API. Running the schema alone skips those steps.

Use a Windows account with local administrator and SQL provisioning rights. Extract the **ItemEyez-VM-Setup.zip** matching the [live revision](https://itemeyez.us/itemeyez-revision.txt). Keep the SQL file and script together. In elevated 64-bit Windows PowerShell run the following from that directory.

```powershell
.\Install-ItemEyezSql.ps1
```

The script detects a single local Express instance. If several are installed, specify `-Instance '.\SQLEXPRESS'` or use `-Instance '.'` for a default Express instance. It creates the dedicated **ITEMEYEZ** database and grants the local Windows identity `IIS APPPOOL\ItemEyez` only the table permissions needed by the API. SQL remains local to the VM. Keep database ports closed. Only the ItemEyez pool restarts.

First activation requires a pending site with no SQLite accounts or sessions. The script refuses to replace any unrelated database or redirect an existing SQL configuration. If the site already has SQLite data, stop and plan an account-preserving migration before switching. Never point this installer at the original desktop SQL database. The script preserves the SQLite file and rolls back the configuration if the SQL health check fails.

Connect in SSMS on the VM with Windows Authentication to the instance printed by the installer. Refresh **Databases** and expand **ITEMEYEZ → Tables**. Verify the schema and row counts without exposing inventory details.

```sql
USE [ITEMEYEZ];
SELECT @@SERVERNAME AS [Server], DB_NAME() AS [Database], [Version] FROM dbo.ItemEyezSchema;
SELECT (SELECT COUNT(*) FROM dbo.Accounts) AS Accounts,
       (SELECT COUNT(*) FROM dbo.Items) AS Items,
       (SELECT COUNT(*) FROM dbo.Containers) AS Containers,
       (SELECT COUNT(*) FROM dbo.Rooms) AS Rooms;
```

Inventory rows and the `ItemRooms` and `ItemContainers` relationships are scoped by `AccountId`. An empty database is expected until the first login and import. The connection string in `C:\ProgramData\ItemEyez\app\sqlserver.json` uses Windows authentication, independently of the OAuth settings. Check `/health` for HTTP 200 with `X-ItemEyez-Database: SqlServer`. A configured SQL connection that fails never falls back to SQLite.

## Enable sign-in

After HTTPS and SQL Server are verified, enable Google and/or Facebook.

```powershell
.\Install-ItemEyez.ps1 -RefreshProviders
```

Enter every provider you want to keep. Leave unused IDs blank. Enter secrets only at the hidden prompts.

1. Open [itemeyez.us](https://itemeyez.us/) and verify the certificate and sign-in buttons. The production host is the root domain, without `www`.
2. Check [site health](https://itemeyez.us/health) for `OK` and [deployed revision](https://itemeyez.us/itemeyez-revision.txt) for the Git commit.
3. Sign in, create a test item, and connect the desktop app to `https://itemeyez.us` with the same provider and account. Refresh and verify the item appears in both clients before importing an inventory.

## Operation and recovery

After publishing, the workflow waits up to seven minutes for the VM to serve that commit over HTTPS. It checks the home page, SQL Server connection, anonymous session and inventory access. On a fresh VM, complete SQL setup before the public check can pass. A newer push takes over verification if the VM skips an intermediate release. A failed public check flags the workflow for investigation. The VM handles local rollback separately.

Run the same read-only checks from a checkout of the deployed commit. Omit either provider until you have configured it, or omit the entire `-RequireProvider` argument while registration is pending. This confirms the advertised providers. Complete a browser login to test the credentials.

```powershell
.\deploy\Test-Production.ps1 -Revision (git rev-parse HEAD) -RequireSqlServer -RequireProvider Google,Facebook
```

* Every push to `master` tests the API and deployment scripts, starts a copy of the published Windows x64 site to check its database and home page, then uploads a release tagged `production-<commit SHA>`. Use **Run workflow** on `master` to resume an incomplete release. Desktop installer releases use a separate workflow.
* The updater checks the branch head and release SHA-256 checksum before switching IIS to a new folder in `C:\inetpub\ItemEyez\releases`. Only the ItemEyez pool recycles. A failed health or revision check restores the previous site files. The updater keeps the previous release and skips a failed commit until a new one arrives.
* Check `C:\ProgramData\ItemEyez\update.log` for deployment results. If a VM issue caused a rejection, fix it, remove **only** `C:\ProgramData\ItemEyez\rejected-sha.txt` and start the scheduled task again. A missing release leaves the previous version serving requests.
* The [IIS application pool identity](https://learn.microsoft.com/en-us/iis/manage/configuring-security/application-pool-identities) can read the website and `C:\ProgramData\ItemEyez\app\settings.json`. The latter contains the OAuth secrets in plain text, protected by Windows permissions. Only administrators and SYSTEM can access the updater's machine-encrypted GitHub token. Rerun the installer with the same hostname and `-RefreshToken` or `-RefreshProviders` to rotate credentials. The latter replaces the whole provider list, so enter all providers you wish to keep. Future site releases leave these files alone. To update the privileged updater itself, rerun the installer from a reviewed setup ZIP.
* Schedule regular [SQL Server database backups](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/create-a-full-database-backup-sql-server) for **ITEMEYEZ** and store encrypted copies off the VM. Back up the protected settings and key ring in `C:\ProgramData\ItemEyez\app` separately. Test restoration. Code rollback changes site files only. After SQL activation, only roll back to SQL-capable releases. Apply future schema changes separately with an administrator account before deploying code that needs them.
