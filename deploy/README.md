# Deployment scripts

Small PowerShell deploy for the Collateral Appraisal System onto Windows
Server / IIS. No external CI/CD infra — build a versioned bundle on your build
box, copy it to a **temp** folder on each app server, then swap **temp → live**.

The end-to-end runbook for bank IT is
[`docs/deployment/production-deployment-guide.html`](../docs/deployment/production-deployment-guide.html).

```
deploy/
  deploy.config.ps1           # per-server settings (paths, pool name, health URL) — EDIT THIS
  Publish.ps1                 # build box (macOS or Windows, pwsh): produce CAS-<ver>.zip
  New-DbDeploymentScripts.ps1 # build box: generate the db/ SQL bundle (called by Publish.ps1)
  Invoke-SqlDeploy.ps1        # DBA: run the db/ SQL bundle with sqlcmd, in order, abort on error
                              #      (00_CreateDatabase.sql in that bundle creates the database)
  Invoke-DbMigrate.ps1        # legacy fallback: run Database.exe instead of the SQL bundle
  Deploy-App.ps1              # server: safe in-place backend swap (run on each server)
  Deploy-Web.ps1              # server: frontend static-file swap (run on each server)
```

## Prerequisites

- **Build box:** PowerShell 7 (`pwsh`), .NET 9 SDK, `dotnet-ef`, Node + **pnpm**.
  On macOS: `brew install --cask powershell`, `dotnet tool install --global dotnet-ef`,
  `npm i -g pnpm`. The frontend repo enforces pnpm (`preinstall: only-allow pnpm`).
- **Frontend `.env.<mode>`:** the SPA bakes `VITE_API_URL` in at build time.
  Create `.env.production` in the frontend repo with the target environment's
  public API/app URLs. `Publish.ps1` fails fast if it is missing.
- **App servers:** Windows Server + IIS with the **ASP.NET Core 9 Hosting
  Bundle** (ANCM) and the **URL Rewrite** module (needed by the SPA site). Run
  the `Deploy-*.ps1` scripts from an elevated PowerShell.
- **DBA workstation / SQL host:** `sqlcmd` or SSMS. Nothing else.

## Release flow

**0. First deployment to a new environment only — configure the servers.** Skip this on a
redeploy; `appsettings.Production.json` is preserved across deployments (see *What gets
preserved* below), so it only has to be right once. See *First-time setup on a new server* for
the IIS/certificate side.

On each app server, create `appsettings.Production.json` from
`Bootstrapper/Api/appsettings.Production.json.template` and substitute **every** `#{TOKEN}#`.
`ConnectionStrings:Database` must be right or the app cannot start.

> **The application no longer seeds data.** `SeedData:RunSeeders` gates every data seeder and
> **fails closed** — unset means off, and the production template sets it to `false` explicitly.
> Seeding is a fresh-install convenience for Development only. On a live database the
> whole-table-guarded seeders were already no-ops, while the per-key ones silently re-inserted rows
> an admin had deleted, undoing their work on every app-pool recycle. Reference data that code
> depends on now ships as a one-off script in `Database/Migration/Scripts/`, applied once per
> database by the `db/` bundle; everything else belongs to the admin UI and is never rewritten.

### Standing up a brand-new environment

Because seeding is off, a **new, empty** database will have no permissions, menus, roles, workflow
groups or admin account, and — unlike before — **this no longer self-heals on restart**. For a new
environment, one of the following is required:

1. Restore or script the reference data from an existing environment (preferred — the C# blueprints
   have drifted from the real databases in places, so the live data is the more truthful source), or
2. Set `SeedData:RunSeeders: true` for the **first boot only**, confirm sign-in works, then set it
   back to `false` before the environment is handed over.

If you take option 2, these two values must be correct *at that first boot*, or the deployment looks
healthy while nobody can sign in:

| Setting | If it is wrong/missing at the seeding boot |
|---|---|
| `SeedData:AdminUser` | no admin account is created — nobody can sign in |
| `Cors:AllowedOrigins` | the `spa` OAuth client is skipped and logged as an error — nobody can sign in |

This does not apply to an already-live environment, where those rows exist already.

**1. Build (build box):**
```bash
pwsh deploy/Publish.ps1 -Version 20260723-101500 -FrontendMode production
# -> dist-artifacts/CAS-20260723-101500.zip  (api/ web/ tools/ db/ database/)
```
Building on macOS is fine. The .NET outputs are published *framework-dependent*
(the server's ASP.NET Core 9 Hosting Bundle supplies the runtime) but **RID-qualified
to `win-x64`**, so the bundle always contains the Windows apphosts — `api\Api.exe`,
`database\Database.exe` and `tools\CasSecretTool.exe` — whatever OS did the build.
That matters: a plain publish on macOS emits a Mach-O binary and **no `.exe` at all**,
which would leave the operator with no `CasSecretTool.exe` to run. Override with
`-RuntimeIdentifier ''` to publish portable instead.

**Version stamping.** Without `-Version`, the version is `git describe --tags --always --dirty` of this
repo: `v6.3.0` on a tag, `v6.2.0-14-g1a2b3c4` past one, `-dirty` with uncommitted changes (a timestamp only if
git fails). Every build then says which code it came from:
- the Api's `InformationalVersion` is `<version>+<full BE sha>`; `/health/details` shows it as `releaseId`
  (`version` is the part before the `+`). AssemblyVersion is left at its default on purpose (outbox rows store it).
- the SPA build gets `VITE_APP_VERSION` (the same `<version>`, so one zip carries one label) and `VITE_GIT_SHA` (the FE sha).
- `version.json` at the zip root: version, BE and FE describe + sha, and the local build time.

**2. Copy** `CAS-<ver>.zip` to `C:\Deploy\temp\` on each app server and expand it
so you have `C:\Deploy\temp\<ver>\{api,web,tools,db,database}`. Hand `db\` to the DBA.
The `tools\` folder holds `CasSecretTool` for encrypting config secrets — see the operator
manual `docs/deployment/cas-secret-tool-manual.md` (background in
`docs/deployment/multi-server-deployment.md` §2.12).

**3. Deploy the database — ONCE per release**, before any new app instance starts.
The `db/` folder is plain SQL; `Database.exe` is not needed on the server.

> This step is **mandatory, not a convenience**. The application does not apply migrations — on
> startup it only checks for pending ones and refuses to boot if the schema is behind the build
> (`Shared/Shared/Data/Extensions/MigrationExtension.cs`). Deploying the app first will simply
> fail its health check. Data seeding is a separate thing that still happens at app start —
> see step 4.

**On a new environment, review `00_CreateDatabase.sql` first.** The bundle creates the database
itself — this used to happen implicitly (`Database.Migrate()` creates a missing database; the app
no longer migrates). It runs against `[master]`, uses the **instance default data/log paths**, and
then applies production settings: fixed-MB autogrowth, `RECOVERY FULL`,
`READ_COMMITTED_SNAPSHOT ON`, `AUTO_SHRINK OFF`, statistics options, `PAGE_VERIFY CHECKSUM` and
Query Store. Its `DECLARE` block at the top is the only part to edit:

- **Collation** — nothing in the codebase pins one, so whatever is set here is what production
  gets. Thai text is `nvarchar`, so this governs sorting and comparison rather than storage — but
  a production database that differs from UAT will sort and compare differently with nothing to
  catch it. **Match UAT** unless the bank mandates otherwise.
- **File sizes / growth** — sized so autogrowth never fires in normal operation. Adjust to the
  environment.
- **`@DbName`** — the database to create. If you change it, pass the same name to
  `Invoke-SqlDeploy.ps1 -Database`; that script verifies the database exists afterwards and fails
  with a pointed message if the two disagree.

Two consequences worth planning for: `RECOVERY FULL` means the transaction log grows until a log
backup truncates it, so **a transaction-log backup schedule must exist before go-live** or the log
volume will fill; and RCSI (enabled per this repo's own
[`docs/SQL_Server_Locking_&_Isolation_Reference.md`](../docs/SQL_Server_Locking_&_Isolation_Reference.md))
keeps row versions in tempdb, so size and monitor tempdb accordingly. Explicit lock hints in the
application are unaffected.

The deploy login needs `db_owner` on the database, plus permission to create it. Schemas
(`appraisal`, `request`, `workflow`, `auth`, …) are created by the EF scripts.

```powershell
.\deploy\Invoke-SqlDeploy.ps1 -ServerInstance SQLHOST -Database CollateralAppraisal `
    -ScriptPath C:\Deploy\temp\20260723-101500\db -TrustedConnection
```
or, in SSMS/sqlcmd, run the files in this order — every one is idempotent:

| File | Runs against | Contents |
|---|---|---|
| `00_CreateDatabase.sql` | **`master`** | creates the database (default file paths) + production settings |
| `00_Prepare.sql` | target db | `dbo.DatabaseMigrationHistory` (the journal table) |
| `01_EF_01..11_*.sql` | target db | EF Core idempotent schema scripts, **in numeric order** |
| `02_Repeatable_ViewsAndProcs.sql` | target db | 60 views/procs, `CREATE OR ALTER`, dependency-ordered |
| `03_OneTime_DataScripts.sql` | target db | 40 seed/data scripts, each skipped if already journaled |
| `99_Verify.sql` | target db | read-only verification — run last, read the output |

`Invoke-SqlDeploy.ps1` handles the `master` connection for the first file automatically, then
verifies the database exists before running anything inside it.

**Running the files by hand in SSMS?** All of them are plain T-SQL — no SQLCMD Mode, no `:setvar`,
nothing to enable. Just connect to the right database and press Execute. Two points only:

- `00_CreateDatabase.sql` must be run against **`master`**, and its `DECLARE @DbName` in the EDIT
  block at the top must match the database you then use for the rest.
- `99_Verify.sql` is read-only; run it last and read the output.

**4. Deploy the app on each server** (elevated PowerShell, **one server at a time**):
```powershell
.\deploy\Deploy-App.ps1 -Version 20260723-101500
.\deploy\Deploy-Web.ps1 -Version 20260723-101500
```
On startup each node verifies the schema is current and refuses to boot if it is behind the build.
**No data is written at startup** — see the seeding note above. The Workflow module additionally
logs `CRITICAL` if any required `workflow.ActivityProcessConfigurations` row is missing, which is
the signal that a `Database/Migration/Scripts/` script shipped with a feature was not applied;
it logs rather than throws, so it will not stop a node from serving.

Health endpoints return `application/health+json` (IETF draft-inadarei-api-health-check: `status` pass/warn/fail,
per-check `observedValue` in ms). HTTP codes are unchanged (Unhealthy = 503).

| Endpoint | Access | Use |
|---|---|---|
| `/health/live` | anonymous | process is up, no dependencies |
| `/health/ready` | anonymous | SQL Server, Redis, RabbitMQ; intended for the F5 monitor, and the post-deploy gate |
| `/health/external` | anonymous | LDAP, SMTP, SFTP in/out; integration alerts |
| `/health` | anonymous | everything above |
| `/health/details` | localhost or `LOGS_VIEW` | all checks plus `version`, `releaseId`, `node`, `totalDurationMs` and per-check `output` (hostnames, error text) |
| `/health/ui` | anonymous page | dashboard that polls the endpoints above every 30 s |

`/health/ready` is the endpoint intended for the F5 pool monitor, but the monitor itself is the bank network team's
configuration, not something this repo sets: they must create an HTTP(S) monitor `GET /health/ready` that expects 200
(a 503 means a core dependency is down).

The anonymous endpoints carry status and timings only, no version, node or hostnames. `version` and `releaseId` come
from the Api assembly's `AssemblyInformationalVersion`.

`/health/details` allows a request whose remote address is loopback, otherwise it needs a signed-in user with
`LOGS_VIEW` (401 anonymous, 403 without the permission). Two caveats, both in the comment in `Program.cs`:
the loopback test runs after `UseForwardedHeaders`, and `KnownProxies`/`KnownNetworks` are still cleared, so a caller can
spoof `X-Forwarded-For: 127.0.0.1` until they are set to the F5 addresses (planned follow-up); and it assumes IIS
in-process hosting, since out-of-process would make every request look like loopback.

IIS Manager → Browse opens the health page (`/` redirects to `/health/ui`).

After a deploy, open `https://localhost:<port>/health/ui` on each node (browser on the server itself): it shows node,
version and build there; from elsewhere it shows only status and timings, plus the same detail after signing in.
The page ships its own `Content-Security-Policy` (hashes of its one script and style); history bars are kept in the
browser tab only.

Confirm `/health/ready` before moving to the next server — an F5 courtesy so one node keeps
serving throughout the rollout. (This used to be a hard requirement because the insert-only
seeders would race on check-then-insert if both nodes started together. With seeding disabled
that race is gone, but rolling one server at a time is still the right way to deploy.)

**5. Post-deployment steps that are NOT automated.** These are manual on purpose —
they need per-environment values the repo cannot hold:

| Step | Why it is manual |
|---|---|
| `Database/Scripts/Maintenance/WebhookSubscriptions_LOS_PMA.sql` | Registers the LOS PMA push subscription. Contains `<LOS-HOST>` and `<LOS-PROVIDED-CLIENT-SECRET>` placeholders that **must** be replaced with the real LOS values before running. Not in the `db/` bundle. |
| Committee members | Committees and thresholds exist, but members resolve by username, so a production database gets **no members**. Add them via the admin UI. |
| `los` / `cls` OAuth clients | Not created by the app (seeding is off). Create them via `/admin/clients`, or set `Authentication:Clients:<id>:ClientSecret` and use a first-boot seeding run on a new environment only. |

Everything else — schema, views, procs, reference data, menus, permissions, roles and
the workflow assignment groups — is applied by the `db/` bundle.

The application writes no *reference data* at startup. The one exception is `JobSchedules`:
`UseModuleRecurringJobs` inserts a row for any recurring job that does not have one yet
(`Shared/Shared/Scheduling/RecurringJobScheduleExtensions.cs`), which is deliberate and safe — an
existing row always wins over the code default, so a cron edited through `/admin/job-schedules`
is re-applied on every boot and never overwritten.

## How the SQL bundle is generated

`New-DbDeploymentScripts.ps1` reproduces exactly what `Database.exe migrate` does,
as files:

- **EF schema** — `dotnet ef migrations script --idempotent` per DbContext, in the
  same dependency order as `Database/Migration/EfCoreMigrationService.cs`.
- **Repeatable objects** — every `Database/Scripts/{Views,StoredProcedures}/**.sql`.
  The runtime tool resolves view-on-view dependencies by retrying on SQL error 208;
  offline, the generator topologically sorts them instead (comments are stripped
  before the scan — header comments naming sibling views otherwise create false
  cycles). Each script is followed by a journal upsert carrying the **same SHA-256
  checksum** the tool computes, so a later `Database.exe` run treats them as unchanged.
- **One-time scripts** — every `Database/Migration/Scripts/*.sql`, each wrapped in a
  journal check that uses `SET NOEXEC ON` to skip an already-applied block (these
  scripts contain their own `GO` batches, so a plain `IF … BEGIN … END` guard would
  not work).

Regenerate just the SQL sections (skipping the slow EF step) with:
```bash
pwsh deploy/New-DbDeploymentScripts.ps1 -OutDir ./out/db -SkipEf -ApiBaseUrl https://host:7111
```

### Per-environment value: `-ApiBaseUrl`

The browser now signs in through the API (it is the OIDC client of its own OpenIddict), so the `spa`
OAuth client must have `{API}/signin-oidc` and `{API}/signout-callback-oidc` registered, where `{API}` is
the environment's public API URL — the same value as `AppBaseUrl` in `appsettings.Production.json`.
The one-time script `20261010090000_SeedData_SpaBffRedirectUris.sql` writes them and takes the URL as
the DbUp variable `$ApiBaseUrl$`:

| How the scripts are applied | Where the value comes from |
|---|---|
| `Publish.ps1` / `New-DbDeploymentScripts.ps1` (the `db/` bundle) | `-ApiBaseUrl https://host:7111`. `Publish.ps1` defaults it to `VITE_API_URL` of `.env.<FrontendMode>` (the same public API address), so a normal release needs nothing extra. It is substituted into the generated `03_OneTime_DataScripts.sql`; check the `PRINT` lines of that block in the run log. |
| `Database.exe migrate <env>` (`Invoke-DbMigrate.ps1`, dev) | `Environments:<env>:Variables:ApiBaseUrl` in `appsettings.Database.json`, or the environment variable `Environments__<env>__Variables__ApiBaseUrl`. Development ships with `https://localhost:7111`. |

> **Host rule.** `VITE_API_URL` (the SPA's build-time API address) should equal `AppBaseUrl` — same host and port.
> The sign-in callback and the host-scoped session cookie land on `AppBaseUrl`; an SPA calling the API under another
> host would sign in on one host and never send the cookie on the next. The API cannot judge this from the Host it
> sees (that depends on how the load balancer forwards it), so it does not block: `GET /auth/login` only logs a
> `[AUTH-HOST-MISMATCH]` warning once, and a sign-in that cannot complete (state/correlation failure) logs an
> `[AUTH-OIDC-STATE-FAILURE]` error naming the request host and `AppBaseUrl`, and the final "Sign-in failed"
> response repeats the hint. Nothing needs the F5 to preserve Host.
>
> **Session cookie names** end in a suffix derived from the `AppBaseUrl` port (`-7112`), so environments that share
> a host (SIT1-4, UAT2-4) do not overwrite each other's cookies. There is nothing to configure: the template carries
> `Auth:Session:CookieSuffix` commented out with its token `#{SESSION_COOKIE_SUFFIX}#`; uncomment it (and supply the
> value) only to override.
>
> **`Auth:Idp:PublicBaseUrl`** is optional and also commented out in the template, with its token
> `#{AUTH_IDP_PUBLIC_BASE_URL}#`: leave it commented until the IdP is split out of the API, then uncomment it and
> supply the address browsers use to reach the IdP's login and sign-out pages.
>
> Both tokens are used only if the line is uncommented. If the deployment's token-replacement step fails on unknown
> tokens even inside comments, define those two variables (empty is fine while the lines stay commented).

If the `spa` client exists and no value was supplied the script **stops with an error** that says what to
set; it never guesses. A database without a `spa` client (fresh install, CI) needs no value. If a bundle
was generated without it, either regenerate with `-ApiBaseUrl`, or replace the `$ApiBaseUrl$` token in that
script block by hand and re-run — the block is skipped once journaled, and a failed run is not journaled.

## What gets preserved (never overwritten on the server)

`Deploy-App.ps1` uses `robocopy /MIR` (so stale DLLs are cleaned) but excludes,
via `/XF` and `/XD`, the files configured in `deploy.config.ps1`:

- `appsettings.Production.json` — generated on the server from the `.template`. Every `#{TOKEN}#`
  must be substituted. In particular `Cors:AllowedOrigins` drives the SPA's OAuth redirect URIs
  (the `spa` client is skipped if it is empty, and nobody can sign in), and the `los` / `cls`
  client secrets are skipped — with an error logged — if left as placeholders.
- `web.config` — server-owned; carries `maxAllowedContentLength`, **62914560 while
  `FileStorage:MaxFileSizeBytes` is 52428800** — the two move together, and the number is
  deliberately **above** the application's own limit rather than equal to it. Because this file
  is never overwritten, a node built before that number was raised still holds the old `52428800`
  — now *below* the application's limit, so a full-size upload there is refused by IIS with a bare
  `404.13`. A node whose `web.config` was regenerated by a clean publish is worse off still: the
  published file carries no `<requestLimits>` at all, so IIS falls back to its own 30,000,000
  default. Re-apply §6.5 of the production deployment guide on every existing node once, and check
  for the element rather than assuming a value is there. IIS measures
  Content-Length — which carries the multipart envelope as well as the file — and it answers before
  ASP.NET Core runs, so a value set to the file size would reject every oversized upload itself
  with a bare `404.13` that the SPA cannot turn into a message. With headroom the application
  answers instead, with the size limit in the `detail` field, and IIS remains the outer guard. The
  matching in-process limit is raised in code, per upload endpoint; web.config cannot reach it.
  The OCR preview (`/requests/titles/ocr-preview`) takes up to 100 MB per request, so it needs
  `maxAllowedContentLength` ≥ **106954752** (102 MB) on every node, or large OCR uploads get IIS `404.13`.
- `logs/`, `DataProtection-Keys/` — guarded. (Data Protection keys are actually
  stored in the DB here, so this is just belt-and-braces.)

## AS400 file interfaces — paths and file names (one-off per environment)

Every row in `integration.FileInterfaceConfigs` is seeded to a **dev default** (`./outbound`,
`./hostlink/inbox`, `AS400_COLLATLINK_*.txt`, …). None of those match what the bank actually sends
and collects, so each environment has to be pointed at the real folders once, after a migrate:

```bash
# edit the three DECLAREs at the top of the script first
sqlcmd -S <server> -d CollateralAppraisal -I -i deploy/sql/Configure-FileInterfaces.sql
```

(`-I` matters: `sqlcmd` disables `QUOTED_IDENTIFIER` by default.)

The script is intentionally not a DbUp migration: the values below exist only on the bank's network,
and journalling them would push `D:\SFTP\...` onto laptops and CI too. What ships in migrations is
the `InterfaceCode` — the part C# looks up by name — and all five rows are already seeded.

| InterfaceCode | Dir | File name | Notes |
|---|---|---|---|
| `REAPPRAISAL` | `@CasDir` | `AS400_COLLATREV_20260831.txt` | inbound, matched by `AS400_COLLATREV_*.txt` |
| `HOST_COLLATERAL_LINK` | `@CasDir` | `AS400_COLLAT_20260826.txt` | inbound, matched by `AS400_COLLAT_*.txt` |
| `COLLATERAL_RESULT` | `@CasDir` | `CAS_APPRE_20260630.txt` | outbound, daily |
| `REGULATORY` | `@RdtDir` | `RDTCLSINT4.txt` | outbound, **no date — overwritten monthly** |
| `REGULATORY_XLSX` | `\\172.20.0.14\Data_AS400\Risk\CAS` | `CAS RE Listing_20260818.xlsx` | outbound, SMB share |

**`@CasDir` and `@RdtDir` are SFTP paths, not Windows paths.** UAT and production set
`FileTransfer:Inbound:FileSource` / `:Outbound:FileSource` to `Sftp`, so `Directory` is what the
SFTP account sees after login — `D:\SFTP\FTP_DATA\CAS` is the file server's own disk layout, which
the app never touches. Confirm the account's home with `sftp <user>@<host>` then `pwd`; if it is
`D:\SFTP\FTP_DATA` the two values are `/CAS` and `/RDT`. Getting this wrong fails silently in both
directions — outbound, `SftpFileSink` creates the remote directory it was given, so the export
"succeeds" into a folder nobody collects; inbound, a folder with no matching file is just a no-op.

`REGULATORY_XLSX` is the exception and stays a UNC path: the workbook is written through the keyed
`FileSystem` sink (always `LocalFileSink`) so a `\\server\share` destination is never handed to SFTP.
The **`CAS-Api` app pool identity must have Modify rights on that share** — the file is written by
the application account directly. This is why the pool runs as a domain service account; the
built-in `ApplicationPoolIdentity` cannot authenticate to a remote share at all. Setting
`IsActive = 0` on that row stops the workbook being produced; the `.txt` is governed by the separate
`REGULATORY` row and goes out to RDT regardless.

Two settings on the `REGULATORY` row need a word, because they look like mistakes:

- `FileNameDateFormat = ''` (empty string, **not** NULL) means "no date in the name" — NULL means
  "use the job's default", which is `yyyyMMdd`. It only works from the build that added
  `OutboundFileName.Build`; on an older binary an empty format reaches `DateTime.ToString("")`,
  which .NET reads as `"G"` and returns `6/30/2026 2:00:00 AM`, and the job throws. Deploy, then run
  the script.
- `REGULATORY_XLSX` therefore has to spell `yyyyMMdd` out. The workbook inherits any field the
  `REGULATORY` row sets when its own is NULL, so leaving it NULL would strip the date from the
  workbook too — and the Risk team keeps every month's file.

Both inbound rows get `ProcessedDirectory = NULL`, which turns archiving off: the drop folder
belongs to AS400 and we cannot move anything out of it. `integration.InboundFileLogs` is what
prevents a file being ingested twice. The trade-off is that quarantined files also stay put, so a
file that could not be parsed shows up only in that table and in Seq.

## Menu parents ungated — NOT backward-compatible (this release)

Two scripts in the `db/` bundle — `20260925120000_UpdateSeed_UngateMenuGroups.sql` and
`20260926120000_UpdateSeed_UngateMenuParents.sql` — remove the Path and view permission from every
menu parent: a group now shows whenever any entry inside it is visible. The previous app build hides
an ungated node **and its whole subtree**, so for this release:

1. Run the bundle (step 3) and deploy the new API **and** SPA (step 4) back to back, and **do not
   restart an old-build API node in between**. An old node shows the old menu only while its cached
   copy lasts: its first menu request after a (re)start, or any save/reorder/delete at `/admin/menus`
   on it, reloads the new rows and hides every section for everyone — `/admin/menus` included. Keep
   the window short and freeze `/admin/menus` edits during it. Starting the new build is the restart
   the menu cache needs; nothing else is required afterwards.
2. **App rollback:** first run `rollback\Restore_MenuParentGates.sql` from the release zip (source:
   `deploy/rollback/`). It is one transaction and refuses — listing them — while any other item is
   ungated (e.g. a group an admin created), until each has a view permission. Run it with `-b` so a
   refusal fails the command instead of exiting 0:
   ```powershell
   sqlcmd -S <server> -d <database> -E -b -i rollback\Restore_MenuParentGates.sql
   # SQL authentication: replace -E with -U <user> -P <password>
   ```
   Only when it succeeds, roll back the app. **Before deploying again — the same zip or any later build** (all of them contain these scripts),
   delete the two scripts' rows from the journal so the bundle applies them again — otherwise they are
   skipped as already run and the parents keep their old gates:
   ```sql
   DELETE FROM dbo.DatabaseMigrationHistory
   WHERE ScriptName LIKE N'%20260925120000_UpdateSeed_UngateMenuGroups.sql'
      OR ScriptName LIKE N'%20260926120000_UpdateSeed_UngateMenuParents.sql';
   ```
3. Ask users to **reload open browser tabs** after the SPA deploy: a tab still running the old SPA
   renders the new menu with duplicate keys (two path-less sub-groups side by side) until reloaded.
4. Tell the admins: removing a parent's permission no longer hides that whole section — only the
   entries gated on that code. It changes what a role sees for `REQUEST_VIEW`, `TASK_LIST_VIEW`,
   `QUOTATION_VIEW`, `INVOICE_VIEW`, `REPORT_VIEW`, `USER_MANAGE`, `COLLATERAL_ADMIN` (Master Data),
   `SLA_CONFIG_MANAGE` (Business Rules), `LOGS_VIEW` (System) and `STANDALONE_USE` (Standalone, which
   no longer gates anything). To hide a section, remove the permissions of the entries inside it.

## Log viewer / Serilog config (this release)

> **MUST DO before starting the new build: regenerate `appsettings.Production.json`'s `Serilog`
> and `TimeZone` sections from the template on every server.** Skipping this breaks in one of these ways
> depending on what the server's file currently has:
> - **Old `Using` naming a sink package that's gone** (`Serilog.Sinks.Seq`, `Serilog.Sinks.Console`,
>   `Serilog.Sinks.Grafana.Loki`) **fails host startup outright** — Serilog can't resolve the sink
>   type named in `Using` and throws before the app binds to a port.
> - **Old `columnOptionsSection`** keeps writing the old column set: the new `UserName`,
>   `SourceContext`, `RequestPath` and `MessageTemplate` columns stay NULL, `RequestId` keeps
>   holding ASP.NET connection ids, and `Properties` keeps the duplicated message — the log page's
>   `user:`, top problems and `request:` filters then find nothing on new rows.
> - **No `Database` (MSSqlServer) sink at all** → nothing reaches `dbo.Logs` and the log page is
>   empty.

**Regenerate `appsettings.Production.json` from the template — don't hand-patch the old file.**
The template is self-contained: production runs on that one file, so its `Serilog` section carries
everything — the `Database` sink (`MSSqlServer` → `dbo.Logs`, with the new `UserName`,
`SourceContext`, `RequestPath` columns and `RequestId` ← `CasRequestId`), the `File` sink, the level
overrides and `Enrich`. `Using`/`WriteTo` changed from JSON arrays to keyed objects (`"Database"`,
`"File"`); an old array-shaped file must be replaced wholesale from the `.template`, then
re-substitute your environment's real values (`ConnectionStrings:Database`, etc.). No Console, no Seq
(the `Serilog.Sinks.Seq` package is no longer referenced at all).

**Level changes vs the old template:** `MassTransit` drops from `Information` to `Warning` and
`OpenIddict` is now `Warning` (both were most of the noise); `Workflow` has no override and stays at
the `Information` default, same as before; `Microsoft.EntityFrameworkCore.Model.Validation` is
`Error` (prod only).

**`File`'s `restrictedToMinimumLevel` is `Warning`, not `Information` — this is a deliberate,
user-approved decision, not an oversight.** The file is the fallback for when the DB sink is down,
not a mirror of it. The HTTP request/response logging line (see `Program.cs`) is Information level
and can carry customer PII in its body; keeping it DB-only (behind the `LOGS_VIEW` permission) and
off the server's local disk was the whole point. Don't "fix" this by raising it back to Information.

**`Observability:Tracing:OtlpEndpoint` / `#{OTLP_ENDPOINT}#` is gone.** There was never an OTLP
collector in any environment; when regenerating `appsettings.Production.json` from the template you
will no longer be asked to fill in that token — nothing else to do.

**`TimeZone` in the template is now `Asia/Bangkok` / `ForceUtc: false`.** The old template said
`UTC` / `ForceUtc: true`, which was stale — production has always run Thai local time. Servers whose
`appsettings.Production.json` already has the Thai values need nothing; regenerating from the template
now gives the right values instead of the wrong ones.

**Migration `AddLogViewerSchema` — DBA note.** This is a schema-only migration (`01_EF_*.sql` in the
bundle), no data backfill. It drops and recreates `IX_Logs_TimeStamp` on `dbo.Logs` (adding an
`INCLUDE(Level)`) and adds a new `IX_Logs_Level_TimeStamp`. Neither is marked online — Standard
Edition can't do online index ops, so the generated script can't assume it either. Before running
the bundle in production:
1. Check `SELECT COUNT(*) FROM dbo.Logs` first — the table only retains 30 days (`LogsCleanupJob`),
   so this is normally small, but confirm before the rebuild rather than finding out mid-lock.
2. Run the `db/` bundle in a low-traffic window; the index rebuild takes an exclusive lock on
   `dbo.Logs` for its duration and every write to that table (i.e. every log line the app emits)
   blocks until it completes.
3. **Don't pre-create these two indexes yourself.** The EF idempotent script only checks whether
   the *migration* has already run (`__EFMigrationsHistory`), not whether each index already exists
   — it emits a plain `CREATE INDEX`, no `IF NOT EXISTS`. A pre-created index makes that statement
   fail with "already exists" and aborts the bundle partway through. Either accept the lock in a
   low-traffic window, or — on Enterprise/Developer — edit the generated `01_EF_*.sql` file for this
   migration before running it and add `WITH (ONLINE = ON)` to both `CREATE INDEX` statements.

**Deploy API and SPA together.** `/admin/logs`'s query/response contract changed in this release
(new filters, cursor-based paging, the system-metrics panel) — an old SPA build against the new API,
or vice versa, will not render the page correctly. Same one-node-at-a-time rollout as usual (see
step 4 above) is fine; just don't leave a mismatched pair serving side by side for long.

## RabbitMQ — one-off unbind when a consumer changes message type (do this release)

MassTransit declares exchange→queue bindings at startup and **never removes obsolete ones**. When a
consumer keeps its class name but starts consuming a different message type, its queue stays bound to
the old exchange forever.

`AppraisalCompletedWebhookConsumer` now consumes `AppraisalResultReadyIntegrationEvent` instead of
`AppraisalCompletedIntegrationEvent` (the outbound `APPRAISAL_COMPLETED` webhook waits for the
post-approval summary to be attached). Its queue name is unchanged — `appraisal-completed-webhook` —
so without an unbind:

- every completed appraisal still routes a copy of `AppraisalCompletedIntegrationEvent` into that
  queue, finds no consumer for the type, and lands in `appraisal-completed-webhook_skipped`, which
  grows with no error anywhere;
- anything already sitting unconsumed in the queue at cutover is skipped rather than delivered, so
  **those appraisals get no webhook at all** — not from the old path, not from the new one.

Each app node has its own broker, so do this **per node**:

1. Stop **both** app nodes before starting either new one. Do not roll one at a time: a node on the
   old build fires the webhook off the completion event while a node on the new build fires it off
   the result-ready event, and LOS receives `APPRAISAL_COMPLETED` twice.
2. Confirm `appraisal-completed-webhook` is drained (management UI, or `rabbitmqctl list_queues`).
3. Remove the binding from the `Shared.Messaging.Events:AppraisalCompletedIntegrationEvent` exchange
   to that queue — or simply delete the queue and let the app recreate it on start.
4. Start the nodes. Verify the queue's bindings now list only the `AppraisalResultReadyIntegrationEvent`
   exchange, and that `..._skipped` stops growing.

After cutover, check for appraisals completed during the window that never got a webhook
(`integration.WebhookDeliveries` has no `APPRAISAL_COMPLETED` row for them) and re-notify with
`POST /appraisals/{appraisalId}/documents/regenerate-summary`.

## First-time setup on a new server (one-off, not scripted)

See §6 of the production deployment guide. In short: Hosting Bundle + URL Rewrite
+ WebSockets, a domain service account, two app pools (`CAS-Api`, `CAS-Web`), two
websites, the OAuth2 certificates with private-key ACLs, and the upload limit (62914560 bytes —
see above).

## Rollback

Every `Deploy-App` / `Deploy-Web` run mirrors the previous live folder to
`C:\Deploy\backups\<timestamp>\{api,web}` first:
```powershell
.\deploy\Deploy-App.ps1 -ArtifactApiPath C:\Deploy\backups\<timestamp>\api -SkipBackup
```
Database migrations are **not** auto-rolled-back — schema changes are
backward-compatible across a single release so the previous app build still runs.
Reversing a migration means restoring the pre-deployment backup.

> **Exceptions — the release that ungates the menu parents and encrypts webhook secrets.** The previous
> build cannot use either change:
> - **Menu:** run `rollback\Restore_MenuParentGates.sql` first — see "Menu parents ungated" above.
> - **Webhook secrets:** any secret saved by this release is stored as `ENC:v1:…`, which the previous
>   build would send as-is (wrong HMAC key / wrong LOS client secret). After rolling back, write each
>   such secret back in plaintext (the old screen can set SecretKey only; ClientSecret needs SQL):
>   ```sql
>   -- find them (BIN2: case-sensitive, like the app's own check)
>   SELECT Id, SystemCode, EventType FROM integration.WebhookSubscriptions
>   WHERE SecretKey    LIKE N'ENC:v1:%' COLLATE Latin1_General_BIN2
>      OR ClientSecret LIKE N'ENC:v1:%' COLLATE Latin1_General_BIN2;
>   -- then, per row, with the real value from the receiving system:
>   UPDATE integration.WebhookSubscriptions SET ClientSecret = N'<plaintext>' WHERE Id = '<id>';
>   UPDATE integration.WebhookSubscriptions SET SecretKey    = N'<plaintext>' WHERE Id = '<id>';
>   ```
