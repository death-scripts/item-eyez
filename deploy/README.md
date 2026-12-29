# Deploy ItemEyez to the Azure Windows VM

The website and API share a dedicated IIS site and application pool named **ItemEyez**. The VM pulls releases from GitHub every two minutes, just as it does for Death March. ItemEyez tracks **master**. Protect that branch and limit release publishing to trusted maintainers. Deployed code has access to the inventory and sign-in credentials.

## Before installing

1. The installer defaults to **itemeyez.us**. At setup, both GoDaddy nameservers returned `172.210.10.186` for the root A record (`@`), the address used by Death March. Run `Resolve-DnsName itemeyez.us -Type A` and check that it matches the VM's public IPv4 address. If the registration is new, public DNS can take time to pick up the record. Leave other sites' DNS and IIS bindings alone. Use port 443 for HTTPS and keep port 80 available for HTTP certificate validation. There is no separate database or deployment port.
2. Verify that IIS has the ASP.NET Core Module V2 from the [.NET Hosting Bundle](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/hosting-bundle?view=aspnetcore-10.0). The site ships with the .NET runtime. The installer enables IIS scripting tools on Windows Server if needed.
3. Register one or both sign-in providers using the **same hostname** as IIS. Use separate production credentials. Complete each provider's consent and publishing requirements before inviting users outside your test group.

   | Provider | Setup | Exact redirect URI |
   | --- | --- | --- |
   | Google | Create a **Web application** OAuth client in [Google Cloud](https://console.cloud.google.com/auth/clients). Save the client ID and secret. [Google setup guide](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/social/google-logins?view=aspnetcore-10.0) | `https://itemeyez.us/signin-google` |
   | Facebook | Create an app with Facebook Login for Web in [Meta for Developers](https://developers.facebook.com/apps/). Save the app ID and secret. [Facebook setup guide](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/social/facebook-logins?view=aspnetcore-10.0) | `https://itemeyez.us/signin-facebook` |

4. The public repository permits anonymous downloads. To avoid [GitHub's shared IP rate limit](https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api), or if the repository becomes private, create a [fine-grained token](https://github.com/settings/personal-access-tokens/new?name=ItemEyez-VM&target_name=death-scripts&contents=read) for **death-scripts/item-eyez** only, with [Contents read access](https://docs.github.com/en/rest/releases/assets#get-a-release-asset). Keep all credentials off GitHub, out of the desktop app and out of command lines.

## First installation

Push the changes to `master`. Once the [deployment workflow](https://github.com/death-scripts/item-eyez/actions/workflows/production.yml) succeeds, download **ItemEyez-VM-Setup.zip** from the corresponding [production release](https://github.com/death-scripts/item-eyez/releases). Extract the ZIP to a folder on the VM. Open **64-bit Windows PowerShell as Administrator** in that folder.

To publish the landing page and enable deployment before the provider registrations are ready, run the command below. It uses public GitHub downloads and leaves all inventory access disabled on a new installation. It preserves existing provider settings on subsequent runs. Once HTTPS and the providers are ready, rerun the installer with `-RefreshProviders` in place of `-DeferSignIn` and enter the IDs and secrets at the prompts.

```powershell
.\Install-ItemEyez.ps1 -DeferSignIn
```

If you have a valid certificate for this hostname with a private key in the local machine's Personal store, supply its thumbprint without spaces. This installs a dedicated [HTTPS binding with SNI](https://learn.microsoft.com/en-us/iis/configuration/system.applicationhost/sites/site/bindings/binding).

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-ItemEyez.ps1 -CertificateThumbprint YOUR_CERTIFICATE_THUMBPRINT
```

If the VM's certificate manager creates bindings, run the command below instead. It creates the HTTP host binding so you can select **ItemEyez** in the certificate manager.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-ItemEyez.ps1
```

Enter the GitHub token at the hidden prompt or press Enter for anonymous access. Then enter the OAuth IDs and secrets. Leave an ID blank to disable that provider. Configure at least one. The installer checks the GitHub branch, creates the site and **ItemEyez-PullProduction** scheduled task, and runs the updater immediately.

If you omitted the thumbprint, issue a certificate for the ItemEyez hostname and install it on **ItemEyez only**. Verify automatic renewal, SNI, port 443 and the hostname in IIS. Keep the port 80 host binding for local deployment checks. Exempt loopback requests to `/health` and `/itemeyez-revision.txt` from any IIS redirect rule.

1. Open [itemeyez.us](https://itemeyez.us/) and verify the certificate and sign-in buttons. The production host is the root domain, without `www`.
2. Check [site health](https://itemeyez.us/health) for `OK` and [deployed revision](https://itemeyez.us/itemeyez-revision.txt) for the Git commit.
3. Sign in, create a test item, and connect the desktop app to `https://itemeyez.us` with the same provider and account. Refresh and verify the item appears in both clients before importing an inventory.

## Operation and recovery

After publishing, the workflow waits up to seven minutes for the VM to serve that commit over HTTPS. It checks the home page, database, anonymous session, and inventory access. A newer push takes over verification if the VM skips an intermediate release. A failed public check flags the workflow for investigation. The VM handles local rollback separately.

Run the same read-only checks from a checkout of the deployed commit. Omit either provider until you have configured it, or omit the entire `-RequireProvider` argument while registration is pending. This confirms the advertised providers. Complete a browser login to test the credentials.

```powershell
.\deploy\Test-Production.ps1 -Revision (git rev-parse HEAD) -RequireProvider Google,Facebook
```

* Every push to `master` tests the API and deployment scripts, starts a copy of the published Windows x64 site to check its database and home page, then uploads a release tagged `production-<commit SHA>`. Use **Run workflow** on `master` to resume an incomplete release. Desktop installer releases use a separate workflow.
* The updater checks the branch head and release SHA-256 checksum before switching IIS to a new folder in `C:\inetpub\ItemEyez\releases`. Only the ItemEyez pool recycles. A failed health or revision check restores the previous site files. The updater keeps the previous release and skips a failed commit until a new one arrives.
* Check `C:\ProgramData\ItemEyez\update.log` for deployment results. If a VM issue caused a rejection, fix it, remove **only** `C:\ProgramData\ItemEyez\rejected-sha.txt` and start the scheduled task again. A missing release leaves the previous version serving requests.
* The [IIS application pool identity](https://learn.microsoft.com/en-us/iis/manage/configuring-security/application-pool-identities) can read the website and `C:\ProgramData\ItemEyez\app\settings.json`. The latter contains the OAuth secrets in plain text, protected by Windows permissions. Only administrators and SYSTEM can access the updater's machine-encrypted GitHub token. Rerun the installer with the same hostname and `-RefreshToken` or `-RefreshProviders` to rotate credentials. The latter replaces the whole provider list, so enter all providers you wish to keep. Future site releases leave these files alone. To update the privileged updater itself, rerun the installer from a reviewed setup ZIP.
* The SQLite database and application keys live in `C:\ProgramData\ItemEyez\app\data`, the pool's writable directory. Set up regular encrypted backups outside the VM. Use an [online SQLite backup](https://www.sqlite.org/backup.html) or pause the scheduled task, stop the ItemEyez pool, and back up the entire `app` directory before restarting the pool and resuming the task. Keep a secure copy of the provider settings. Test restoration before relying on backups. Deployment rollback changes site files only. Future schema changes must remain compatible with the previous site version.
