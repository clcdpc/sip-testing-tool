# SIP Testing Tool download Worker

The Worker serves the public landing page and resolves platform links against GitHub's latest stable release. Browsers download the versioned packages directly from GitHub.

## Routes

Attach these Worker routes to the `clcohio.org` zone.

| Route | Behavior |
| --- | --- |
| `siptool.clcohio.org/` | Canonical landing page at `https://siptool.clcohio.org/` |
| `siptool.clcohio.org/download` | Redirects to the canonical landing page |
| `siptool.clcohio.org/download/*` | Handles `/download/`, `/download/index.html`, the platform links and `/download/latest` |

Select **Route** when adding each pattern. Routes leave IIS as the origin for unmatched requests, including `/setup.exe`, `/sip-testing-tool.application` and `/Application Files/*`. A Worker **Custom Domain** makes the Worker the origin for the hostname. [Cloudflare route setup](https://developers.cloudflare.com/workers/configuration/routing/routes/#set-up-a-route-in-the-dashboard)

Cloudflare matches the entire URL, including the query string. The exact routes for `/` and `/download` therefore send requests with query strings through normal IIS routing. The wildcard in `/download/*` covers `/download/` and deeper paths, with or without a query string. Use the platform paths as written, without a trailing slash. [Cloudflare route matching](https://developers.cloudflare.com/workers/configuration/routing/routes/#matching-behavior)

## Deploy the Worker

Use PowerShell 7.4 or later and Node.js 22.12 or later. Run the following commands from `deployment/cloudflare` in an interactive terminal.

1. Generate a fine-grained personal access token named `sip-tool-download-worker`. Select your personal GitHub account as **Resource owner** and **Public repositories (read-only)** for repository access. Leave additional repository and account permissions empty. Select **No expiration** if your policy permits it, or use an allowed lifetime. [Create a fine-grained token](https://github.com/settings/personal-access-tokens/new) · [GitHub token settings](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens#creating-a-fine-grained-personal-access-token)
2. Run the deployment script. If prompted, select the Cloudflare account that manages `clcohio.org` or pass `-AccountId` on the command line. Review the account and operation and type `DEPLOY` to confirm.

   ```powershell
   pwsh -File ./Deploy.ps1
   ```

3. Enter the token at Wrangler's masked prompt when `GITHUB_TOKEN` is missing. Saving the secret can deploy a Worker version immediately. For a new Worker, accept Wrangler's creation prompt. The script checks that the new Worker has the secret before deploying the code. [Cloudflare Worker secrets](https://developers.cloudflare.com/workers/configuration/secrets/#via-wrangler)

For subsequent deployments, the same command reuses the stored secret.

```powershell
pwsh -File ./Deploy.ps1
```

The script runs the tests and dry run, signs in with restricted Cloudflare scopes when needed, and checks for the encrypted secret by name. If a later deployment or verification step fails, the script reports whether Wrangler already saved the secret.

As an alternative, open **Workers & Pages → sip-tool-downloads → Settings → Variables and Secrets** in the Cloudflare dashboard, add `GITHUB_TOKEN` as a **Secret**, and approve **Deploy** for the secret change. [Cloudflare dashboard instructions](https://developers.cloudflare.com/workers/configuration/secrets/#via-the-dashboard)

Before and after deployment and during `-VerifyOnly`, the script checks ClickOnce route isolation with HTTP 200 HEAD responses from `/setup.exe` and `/sip-testing-tool.application`. The Worker tests verify that the configured routes leave ClickOnce paths with IIS. The ClickOnce publishing process validates its manifests and packages.

[wrangler.toml](wrangler.toml) configures the three routes, disables workers.dev and version URLs, and provisions the SQLite-backed `ReleaseCooldown` Durable Object. Cloudflare applies the Durable Object configuration during `wrangler deploy`. [Durable Object class exports](https://developers.cloudflare.com/durable-objects/reference/durable-objects-migrations/)

You can confirm the three routes under **Settings → Domains & Routes** in the Cloudflare dashboard. If the dashboard offers a route failure mode, choose **Fail open** so quota exhaustion falls through to IIS. [Route setup](https://developers.cloudflare.com/workers/configuration/routing/routes/#set-up-a-route-in-the-dashboard) · [Request limits](https://developers.cloudflare.com/workers/platform/limits/#request)

### Rotate the GitHub token

Run the deployment script with `-RotateToken`, review the confirmation, type `DEPLOY`, and enter the replacement at Wrangler's masked prompt. If the secret is missing, the script creates it. `-RotateToken` requires a deployment and cannot be combined with `-DryRun` or `-VerifyOnly`.

```powershell
pwsh -File ./Deploy.ps1 -RotateToken
```

For routine rotation, provision the same replacement separately on the PRTG probe. Wait at least 10 minutes after replacing the secret for the release metadata cache to expire, then run `pwsh -File ./Deploy.ps1 -VerifyOnly` to verify the production downloads. Run **Scan Now** on the PRTG GitHub token health sensor. Revoke the previous token only after both checks succeed. Revoke a compromised token immediately. [PRTG setup and rotation](../prtg/README.md)

### Verify after deployment

Run `pwsh -File ./Deploy.ps1 -VerifyOnly` to repeat the HTTP checks. It checks both x64 desktop links, any advertised ARM64 desktop links, and all eight Windows and Linux command-line routes. Advertised routes must return HTTP 302 to the exact product, architecture, and stable tag on the page. Command-line routes without a link must return HTTP 503 without a redirect. The six retired macOS routes must return HTTP 410. Add `-RequireArm64` to require both desktop ARM64 links and redirects. The script makes up to four attempts, five seconds apart, and honors a valid `Retry-After` on unexpected HTTP 429 or 503 responses. If verification fails after Wrangler succeeds, the script reports the Worker deployment and gives the verification command.

Complete these checks on production after deployment.

- Open the landing page and check the available packages, current stable version, release notes and source links. Open `/download`, `/download/` and `/download/index.html` and confirm each redirects to `/`. [Landing page](https://siptool.clcohio.org/)
- After the metadata cache expires (about 10 minutes), send a HEAD request with `curl -I` to each advertised download. Expect HTTP 302, `Cache-Control: no-store`, and the versioned GitHub asset in `Location`. Repeat one with `?verify=1` and confirm the destination is identical. Follow each advertised link to confirm GitHub serves its asset.
- Check that `/download/latest` redirects to the GitHub latest-release page and that an unknown path under `/download/` returns 404.
- Confirm IIS still serves `/setup.exe` and `/sip-testing-tool.application` with HTTP 200 from HEAD requests.
- On the actual PRTG probe, use **Scan Now** and confirm both the GitHub token health sensor and the native HTTP v2 download sensor work. [PRTG setup](../prtg/README.md)

### Rollback

Remove the three Worker routes from **Domains & Routes**. Requests resume normal IIS routing. Recheck the two ClickOnce HEAD URLs.

## Future releases

Publish a stable GitHub release with the versioned asset names below. The Worker authenticates to GitHub's latest-release API and caches release metadata for about 10 minutes per Cloudflare data center when both x64 desktop assets validate. A new stable release may take that long to appear at a given location. Download redirects carry `Cache-Control: no-store`. [GitHub latest-release API](https://docs.github.com/en/rest/releases/releases?apiVersion=2026-03-10#get-the-latest-release) · [Cloudflare Cache API](https://developers.cloudflare.com/workers/runtime-apis/cache/)

| Endpoint | Asset |
| --- | --- |
| `/download/windows` | `SIP-Testing-Tool_win-x64_v<version>.zip` |
| `/download/windows-arm64` | `SIP-Testing-Tool_win-arm64_v<version>.zip` |
| `/download/linux` | `SIP-Testing-Tool_linux-x64_v<version>.AppImage` |
| `/download/linux-arm64` | `SIP-Testing-Tool_linux-arm64_v<version>.AppImage` |
| `/download/console/<rid>` | `SIP-Console_<rid>_v<version>.<format>` |
| `/download/mock-server/<rid>` | `SIP-Mock-Server_<rid>_v<version>.<format>` |

The command-line routes accept `win-x64`, `win-arm64`, `linux-x64`, and `linux-arm64`. Windows uses `zip` and Linux uses `tar.gz`. The old macOS paths (`/download/mac-arm64`, `/download/mac-x64`, and `osx-arm64` and `osx-x64` under each command-line product) return HTTP 410 with a link to historical GitHub releases.

The Windows and Linux ARM64 cards appear individually when their assets validate in the same stable release. Historical releases with macOS assets or without ARM64 remain compatible. When GitHub metadata is unavailable, the page shows the two x64 desktop cards and omits the version. An unavailable asset returns HTTP 503 with a GitHub Releases fallback and a retry interval.

Both CLI sections use that same cached stable release and link only to assets that match their product, platform, and architecture. During the desktop-only transition the sections show their usage guides and an availability message. A missing or invalid CLI asset leaves the other validated downloads available. Prereleases and older versions remain accessible through GitHub Releases.

With stable release metadata, the page highlights only packages with validated assets. When metadata is unavailable, it can still highlight a confirmed Windows or Linux x64 match. Visitors on macOS and other unsupported systems see the download grid, the supported platforms, and a source repository link.

On Windows and Linux, Client Hints with an `x86` or `arm` family and `64` bitness confirm the matching architecture. A processor family hint limits the options to that family even when bitness is unavailable. When the family hint is unavailable, an `ARM64` or `aarch64` user-agent marker limits the options to ARM64. Other supported desktop requests see all validated options for their OS, including browsers that report `x64` in the user agent. Unconfirmed options use architecture labels.

The Worker requests missing architecture hints so supporting browsers can refine the recommendation. User-agent architecture markers can rule out incompatible or contradictory requests. Unsupported or unknown platforms, identifiable mobile devices, ChromeOS, and conflicting platform information fall back to the download grid. Some tablets in desktop mode send the same headers as a supported desktop and can receive its recommendations.

GitHub rate-limit responses set a deadline under an authenticated Durable Object name for the requesting Cloudflare data center. The object keeps the later deadline when responses overlap. The Worker honors the later of the usable `Retry-After` and exhausted primary rate-limit reset deadlines, with a 60-second fallback when neither provides a future deadline. During the cooldown it serves valid cached metadata and skips requests to the GitHub metadata API. Any platform download returning 503 during the cooldown reports the remaining wait in `Retry-After`. `/download/latest` redirects directly to GitHub. [GitHub REST API rate limits](https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api#exceeding-the-rate-limit)

Requests already in flight or handled by another data center can still reach GitHub. If the Durable Object is unavailable, a rate-limited response still reports the wait supplied by GitHub or the 60-second fallback.

The same Worker serves future releases automatically. Update it if the GitHub repository, naming convention, supported platforms, page design or relevant Cloudflare or GitHub APIs change.

### First combined release

Deploy and verify the updated Worker before publishing the first release without macOS packages. The previous Worker needs both macOS desktop ZIPs to cache release metadata.

1. Preview the Worker locally and run the package quick starts, then approve and merge PR #33. [Local validation](#local-validation) · [Local package commands](../../README.md#local-command-line-packages)
2. Update your local `master` checkout with `git pull --ff-only`.
3. With the existing stable release still current, run `pwsh -File ./Deploy.ps1` from `deployment/cloudflare`. Select the account if prompted and type `DEPLOY` to confirm.
4. Run `pwsh -File ./Deploy.ps1 -VerifyOnly` from the same directory and confirm the landing page shows the existing stable tag.

   - Verify each available Windows and Linux desktop redirect against that tag. Add `-RequireArm64` if the existing release has both ARM64 desktop packages.
   - This stage intentionally accepts unavailable console and mock server packages on historical desktop-only releases.
   - Confirm all six retired macOS routes return HTTP 410 and both ClickOnce URLs, `/setup.exe` and `/sip-testing-tool.application`, return HTTP 200.

5. After the first verification succeeds, push a fresh stable tag for the merged `master` commit. [Release instructions](../../README.md#github-release-builds)
6. Wait for GitHub Actions to publish the release and confirm it contains exactly 12 application packages.
7. Allow up to 10 minutes for the Worker metadata cache to refresh.
8. Run `pwsh -File ./Deploy.ps1 -VerifyOnly -RequireArm64` and confirm it reports 12 available application downloads. Manually check that the landing page shows the tag you pushed and that all 12 redirects point to their exact GitHub assets for that tag. Follow each link to confirm GitHub serves the file.
9. Confirm all six retired macOS routes still return HTTP 410 and both ClickOnce URLs still return HTTP 200.

## Local validation

From this directory, run `pwsh -File ./Deploy.ps1 -DryRun` for the Worker tests and credential-free Wrangler 4.171.0 dry run. Run `pwsh -File ./tests/Deploy.Tests.ps1` for the deployment tests. The Worker tests mock GitHub and storage. The deployment tests mock HTTP and Wrangler. GitHub Actions runs both suites and the dry run.

For a credential-free runtime smoke test, use a checkout without local GitHub credentials. Run `npm ci` and start Wrangler in one terminal, then run `npm run test:runtime` in a second terminal in this directory.

```sh
npm ci
npm exec -- wrangler dev --local --ip 127.0.0.1 --port 8787
```

Open [the local preview](http://127.0.0.1:8787/) in a browser. The smoke test confirms redirects, HEAD behavior, and the landing page and platform responses with the secret missing. The Worker tests exercise available links for both desktop-only and combined GitHub fixtures. Verify the production routes on the hostname after deployment. [Cloudflare Cache API availability](https://developers.cloudflare.com/workers/runtime-apis/cache/#background)
