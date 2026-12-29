# Changelog

All notable changes to **Tamp.Kudu** are recorded here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow [SemVer](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.4.1] - 2026-12-28 - clients that share an `HttpClient` each send to their own host

### Fixed

- **Clients built on one `HttpClient` sent requests to the first client's host, with their own credential** (#33).
  The cause was in `Tamp.Http` (tamp-build/tamp-http#19); this version moves from `Tamp.Http` 0.1.1 to 0.3.1. Each client now
  sends to its own host, and an `HttpClient` you pass in is no longer modified.

  **You were affected if you passed the same `HttpClient` to more than one `KuduClient` or `ManagementClient`,** shared it with a
  client from another package built on `Tamp.Http`, or passed one that already had another `BaseAddress`. A client without the
  `http:` argument was not affected. What went wrong depends on which client was constructed first:

  | First | Later | What went to the first client's host |
  |---|---|---|
  | `KuduClient` | `ManagementClient` | every call, with the **ARM bearer token**, to `<site>.scm.azurewebsites.net` |
  | `ManagementClient` | `KuduClient` | `Command` and `Settings` calls, with the **publishing credentials**, to `management.azure.com` |
  | `KuduClient` | `KuduClient` for another site or slot | `Command` and `Settings` calls, with the later site's credentials, to the first site |

  `Vfs` and `Deployment` calls went to the right host in every case.

  **Replace the credentials that were sent to the wrong host:**

  - **Publishing credentials** of a `KuduClient` that was not the first client: reset the publish profile of that site or slot, or
    the user-level deployment credentials if you use those. They do not expire.
  - **ARM token** of a `ManagementClient` that was not the first client: a token from `az account get-access-token` cannot be
    changed and stops working when it expires. If you passed a credential that lives longer, replace it.

  Between a `KuduClient` and a `ManagementClient`, both hosts belong to Microsoft and the requests went over HTTPS. It is still
  a disclosure: an ARM token can reach much more than one site, and it was sent to the SCM site of a single app, which runs
  beside that app. If the first client was one from another package, or the `HttpClient` had a `BaseAddress` of its own, the
  credentials went to that host instead, which may not be Microsoft's.

  **If you shared an `HttpClient` between sites or slots, check the first one.** `ExecuteBashScriptAsync` uploaded the script to
  the later site and then ran `bash` on the first, and `Settings.SetAsync` and `Settings.DeleteAsync` changed the first site. That
  took effect wherever the first site accepted the later client's credential, which user-level deployment credentials and
  ARM tokens can allow.

  After upgrading, your code needs no change, and calls that failed for this reason start to work.

### Changed

What else comes with `Tamp.Http` 0.2.0 to 0.3.1:

- **`RequestTimeout`** on both clients sets the limit for a request, and can be above 100 s. Before, a client that made its own
  `HttpClient` always stopped at 100 s. The default is still 100 s.
- **Timeouts and connection failures say more:** the URL, the time spent and the innermost cause. They are now
  `ApiTimeoutException` and `ApiTransportException`, which derive from `TaskCanceledException` and `HttpRequestException`, so
  existing `catch` blocks still match. A check for the exact type does not.
- **HTTP error messages of `Command`, `Settings` and `ManagementClient` calls end with the time taken**, such as `(after 0.3 s)`, and
  `ApiException.Elapsed` holds it. Adjust code that compares the whole message.
- **`User-Agent`:** each request names only the client that sent it. On a shared `HttpClient` it used to name all of them. If your code read
  `BaseAddress` or the default headers from the `HttpClient` after constructing a client, read `BaseUri` instead.

## [0.4.0] - 2026-12-28 - async zip-deploy status, VFS upload failures and `If-Match`, as Kudu's source has them

Each fix below follows Kudu's published source. None has been run against a live App Service site.

### Fixed

- **`ZipDeployAsync(async: true)` read Kudu's deployment status numbers the wrong way round** (#17).
  It took 0 for Success and 1 for Failed. Kudu's `DeployStatus` is 0 Pending, 1 Building, 2 Deploying,
  3 Failed, 4 Success. So a deployment that had only been queued was reported as succeeded (the usual
  case on Linux, where Kudu reports every in-flight deployment as Pending), a deployment that was building
  was reported as failed, and one that had finished was polled until the timeout. Only 3 and 4 end the
  polling now, and a 202 answer always means "still running".

  Everyone who deploys with `async: true` is affected. **After upgrading, the call takes as long as
  the deployment does, and it can return `Failed` where it used to return `Success`.** Earlier green
  results do not show that a deployment succeeded; check the site's deployment list if that matters. If your
  code reads `DeploymentEntry.Status` as a number, following the old doc comment, correct it: compare
  `DeploymentEntry.DeployStatus` with `DeployStatus.Success` or `DeployStatus.Failed`.

- **The async poll now uses the path and query of the `Location` URL Kudu returned**, instead of a URL
  rebuilt from its last path segment (#17). The request always goes to the client's own SCM host.

- **`Vfs.UploadAsync` and `Vfs.UploadTextAsync` ignored the HTTP status** (#18), so an upload that Kudu
  refused looked like one that worked. They now throw `ApiClientException` (4xx) or
  `ApiServerException` (5xx) with Kudu's answer in `ResponseBody`. `Command.ExecuteBashScriptAsync` throws the
  same exception and no longer runs the script when its upload failed; before, it ran whatever file of
  that name was already on the host.

  **After upgrading, a build step whose upload was failing unnoticed will fail.** With `overwrite: false`,
  an existing file is a 412 `ApiClientException`.

- **VFS upload and delete sent `If-Match: "*"`; Kudu accepts only the bare `*`** (#19). It read the quoted form as
  the ETag of one particular version and refused it. Overwriting an existing file did not change it,
  `Vfs.DeleteAsync` threw for every existing file, and `ExecuteBashScriptAsync` left its script behind in
  `wwwroot` in spite of `keepScript: false`, so that the next run under the same name executed the old script.

  **After upgrading, look in `site/wwwroot` for scripts that earlier versions left there.** The next run under
  the same name replaces and then deletes one; the others stay until you delete them.

### Added

- **`DeployStatus`** enum with Kudu's numbers, and **`DeploymentEntry.DeployStatus`**, which gives the
  existing numeric `Status` as that enum (#17).

## [0.3.0] - 2026-11-20 - .NET 11 in, .NET 8 and .NET 9 out

### Changed

- **Multi-targets `net10.0;net11.0`** instead of `net8.0;net9.0;net10.0` ([ADR 0015](https://github.com/tamp-build/tamp/blob/main/docs/adr/0015-target-framework-strategy.md)). .NET 11 shipped 2026-11-10 and .NET 8 and .NET 9 reached end of support the same day; the rule is to add a TFM the day a release ships and drop one the day Microsoft ends its support. `global.json` pins SDK 11.0.100.

  **If you target `net8.0` or `net9.0`, stay on the previous version** — this one carries no assets your project can resolve.

- **`Tamp.*` pinned to 1.21.0**, which carries a SARIF fix worth knowing about if this project's output is read as evidence: before 1.21.0, a SARIF result whose scanner omitted `level` was read as `none` — the least severe value — instead of the declared `warning`, on every runtime before net11 ([tamp#166](https://github.com/tamp-build/tamp/issues/166)).

- **Publishing moved to nuget.org trusted publishing (OIDC).** The `tamp_nuget_api_key` org secret expired 2026-11-01 along with every other pre-2026-08-17 nuget.org key. The publish job now mints a short-lived key from its own OIDC token, so there is no long-lived credential to rotate or leak.

## [0.2.3] — 2026-09-27

### Added

- Package now ships XML documentation files (`.xml`) alongside the assembly, so consumers get IntelliSense and API docs. (Mirrors [tamp-build/tamp#3](https://github.com/tamp-build/tamp/pull/50).)


## [0.2.2] - 2026-05-13

### Fixed

- **`ManagementClient.GetConfigReferencesAsync` was deserializing against the wrong response shape.**
  The 0.2.1 URL fix unblocked the request but the model expected
  `{ properties: { keyToReferenceStatuses: {...} } }` (a dict at the leaf) while ARM actually
  returns `{ value: [{ id, name, location, properties: {...}, type }, ...] }` (a resource list).
  The deserializer didn't fail; it just produced an empty dictionary — same silent-zero failure
  family as the original URL bug. Caught by strata-scott against `strata-api-dev` immediately
  after the 0.2.1 bump.

  Fix: deserialize into a new public `ConfigReferencesRawResponse` then project into the existing
  dict-shaped `ConfigReferencesResponse` keyed by `entry.Name`. Public API unchanged — adopter
  code still uses `refs.Properties.KeyToReferenceStatuses[settingName]`. Adopters who want the
  full resource metadata (id, location, type) can call `GetAsync<ConfigReferencesRawResponse>(...)`
  directly via the protected base methods.

### Added

- **`ManagementClient.GetConfigReferenceAsync(settingName)`** — single-resource getter for the
  per-setting endpoint `/config/configreferences/appsettings/{settingName}`. Returns the
  `ConfigReferenceStatus` directly (null on 404). Useful when you have a specific setting in
  hand and don't want to round-trip the whole list.

- **`ConfigReferenceStatus.ActiveVersion`** — the currently-resolved version of the KV secret
  (the GUID portion of the active reference URI). Surfaces from ARM but wasn't in the prior
  model. Useful for rotation tracking when a setting points at a versionless KV reference.

- **`ConfigReferencesRawResponse`** + **`ConfigReferenceResourceEntry`** — public raw-shape
  types matching ARM's wire format. Exposed so adopters can bypass the dict projection when
  they need the full resource metadata.

## [0.2.1] - 2026-05-13

### Fixed

- **`ManagementClient.GetConfigReferencesAsync` was emitting the wrong ARM URL** — bug present
  in both 0.1.0 and 0.2.0. The endpoint lives at `/sites/{}/config/configreferences/appsettings`
  (alongside the rest of the `WebApps_*-Configurations` family — `/config/appsettings/list`,
  `/config/connectionstrings/list`); the implementation was missing the `/config/` segment and
  hitting `/sites/{}/configreferences/appsettings`, which ARM 404s.

  Symptom on adopters: `ApiClientException: GET ... -> 404 Not Found` from any
  `CheckKvRefs`-style diagnostic target. Other ManagementClient endpoints (`/stop`, `/start`,
  `/restart`, `/config/appsettings/list`, `/config/publishingcredentials/list`) were correct
  — this was the lone misshapen URL.

  Caught by strata-scott against `strata-api-dev` shortly after wiring `CheckKvRefs` into the
  build script under Tamp.Core 1.5.0. Test now pins the correct path
  (`/config/configreferences/appsettings`) as a regression fence.

## [0.2.0] - 2026-05-13

### Added — DeploymentClient (TAM-184)

- **`KuduClient.Deployment`** — new sub-client wrapping `/api/zipdeploy` plus the
  `/api/deployments` introspection routes. The canonical Azure App Service deploy path.

- **`DeploymentClient.ZipDeployAsync(zipPath, async?, pollInterval?, timeout?, ct?)`** —
  zip-deploy from a file path. Streams as raw body to `/api/zipdeploy` with
  `Content-Type: application/zip`.

  - `async: false` (default) — Kudu holds the connection open until provisioning completes;
    suitable for small zips and fast provisioning.
  - `async: true` — wrapper posts with `?isAsync=true`, captures the deployment ID from the
    `Location` header, polls `/api/deployments/{id}` until terminal state or `timeout`
    (default 10 min) elapses. *(Correction: this release read the status numbers wrongly. See 0.4.0.)*

- **`DeploymentClient.ZipDeployAsync(Stream, ...)`** — same flow for in-memory zips.

- **`DeploymentClient.GetStatusAsync(deploymentId)`** — typed `DeploymentEntry?` for a specific
  deployment. Returns null on 404.

- **`DeploymentClient.ListAsync()`** — recent deployments.

- **`ZipDeployResult`** — `IsSuccess` / `DeploymentId` / `Status` / `StatusCode` / `LogText`.
  Status values: `Success`, `Failed`, `TimedOut`.

- **`DeploymentEntry`** — JSON-mapped record for the `/api/deployments` shape. Numeric
  `Status` field documented inline. *(Correction: the numbers documented here were wrong. Kudu's are
  0 Pending, 1 Building, 2 Deploying, 3 Failed, 4 Success. See 0.4.0.)*

### Notes

- Driven by strata-scott's 2026-05-13 universal-friction report. Every Azure App Service deploy
  step in any Tamp adopter's pipeline either zips + zip-deploys or shells out to
  `az webapp deploy --type zip` (same endpoint underneath). Pre-0.2.0 Strata had to keep using
  either the `AzureWebApp@1` ADO task or a manual `az` shell-out for DeployApi.

- **Zip creation is project-side.** Adopters use `System.IO.Compression.ZipFile.CreateFromDirectory`
  or any other zip producer — Tamp does not opine on the layout (per the universal-design rule).

- 10 new unit tests; 33/33 green across net8/9/10. Test seam: `HttpMessageHandler` shims for
  both `RecordingHandler` and `ScriptedHandler` exercise the POST → 202 → poll → terminal-state
  cycle deterministically without real Kudu.

## [0.1.0] - 2026-05-13

### Added

- Initial release. Two clients covering the App Service operational surface adjacent to
  Kudu. Filed under TAM-173.

- **`KuduClient`** at `https://<site>.scm.azurewebsites.net/` with HTTP Basic auth from
  publishing credentials. Sub-clients:
  - `Vfs` — `UploadAsync`, `UploadTextAsync`, `DownloadAsync`, `ListAsync`, `DeleteAsync`.
    URL construction bakes in the `/home` vfs-root convention; `If-Match` is set
    automatically on PUT/DELETE for overwrite semantics. *(Correction: it was sent in a quoted form that Kudu
    refuses. See 0.4.0.)*
  - `Command` — `ExecuteAsync` for inline strings, plus `ExecuteBashScriptAsync` that
    uploads a `.sh` file via vfs and invokes it via `bash /home/...` in one call (the
    recommended pattern for non-trivial scripts).
  - `Settings` — Kudu-flavored app settings (`/api/settings`); does NOT resolve KV refs.

- **`ManagementClient`** at `https://management.azure.com/` with Bearer auth (ARM token).
  Covers App Service operations that aren't on the Kudu surface:
  - Lifecycle: `StartAsync`, `StopAsync`, `RestartAsync`.
  - `ListPublishingCredentialsAsync` returns the publishing-profile username + password
    + SCM URI; downstream callers wrap the password in a `Secret` at the boundary.
  - `GetConfigReferencesAsync` returns the `configreferences/appsettings` payload —
    the most useful diagnostic when a KV reference isn't resolving (per Strata's
    STRATA-453 incident). The `ConfigReferenceStatus` record surfaces vault name,
    secret name, identity type, and a `Details` string with the resolution error.
  - `ListAppSettingsAsync` / `SetAppSettingsAsync` — the Management-side appsettings
    route, which resolves KV references (unlike the Kudu side).

### Notes

- Driven by Strata's adoption-wave gap list 2026-05-13 (P0 priority — multiple sessions
  spent doing Kudu ops by hand: STRATA-356, STRATA-453, migration-runner bring-up).
  Pinned to `Tamp.Core` / `Tamp.NetCli.V10` at 1.4.1 (the version whose
  `InternalsVisibleTo` list includes `Tamp.Kudu`).
