# SIP Testing Tool download Worker

The Worker serves the public landing page and resolves the four platform links against GitHub's designated latest stable release. Browsers download the original versioned packages directly from GitHub.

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

Use PowerShell 7.4 or later and Node.js 22.12 or later. From `deployment/cloudflare`, run the credential-free tests and the Wrangler 4.171.0 dry run.

```powershell
pwsh -File ./Deploy.ps1 -DryRun
```

For the first authenticated deployment, generate a fine-grained personal access token named `sip-tool-download-worker`. Select your personal GitHub account as **Resource owner** and **Public repositories (read-only)** for repository access. Leave additional repository and account permissions empty. Select **No expiration** if your policy permits it, or use an allowed lifetime. [Create a fine-grained token](https://github.com/settings/personal-access-tokens/new) · [GitHub token settings](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens#creating-a-fine-grained-personal-access-token)

1. In the Cloudflare account that manages `clcohio.org`, open **Workers & Pages → sip-tool-downloads → Settings → Variables and Secrets**. Add a variable of type **Secret**, name it `GITHUB_TOKEN`, and paste the token into the value field. Review and approve **Deploy** for this secret change. It deploys a new Worker version immediately. [Cloudflare Worker secrets](https://developers.cloudflare.com/workers/configuration/secrets/#via-the-dashboard)
2. Run the command below. If prompted, select the Cloudflare account that manages `clcohio.org` or pass `-AccountId` on the command line. Confirm the account and type `DEPLOY` when prompted.

```powershell
pwsh -File ./Deploy.ps1
```

The script runs the tests and dry run, signs in with restricted Cloudflare scopes when needed, checks for the encrypted secret by name, and verifies ClickOnce before and after deployment. It retries the post-deployment download checks up to four attempts. Use the same command for later updates. Wrangler reuses the existing secret.

To replace a revoked or expiring token, update the secret in the dashboard and provision the same replacement on the PRTG probe. Run `pwsh -File ./Deploy.ps1 -VerifyOnly` and **Scan Now** in PRTG. Revoke the old token after the replacement works if it is still active. [PRTG setup and rotation](../prtg/README.md)

[wrangler.toml](wrangler.toml) configures the three routes, disables workers.dev and version URLs, and provisions the SQLite-backed `ReleaseCooldown` Durable Object. Cloudflare applies the Durable Object configuration during `wrangler deploy`. [Durable Object class exports](https://developers.cloudflare.com/durable-objects/reference/durable-objects-migrations/)

In the Cloudflare dashboard, confirm the three routes under **Settings → Domains & Routes**. If the dashboard offers a route failure mode, choose **Fail open** so quota exhaustion falls through to IIS. [Route setup](https://developers.cloudflare.com/workers/configuration/routing/routes/#set-up-a-route-in-the-dashboard) · [Request limits](https://developers.cloudflare.com/workers/platform/limits/#request)

### Verify after deployment

- Open `https://siptool.clcohio.org/` and check the four options, current stable version, release notes and source links. Open `/download`, `/download/` and `/download/index.html` and confirm each redirects to `/`.
- Send a HEAD request with `curl -I` to each of `/download/windows`, `/download/linux`, `/download/mac-arm64` and `/download/mac-x64`. Expect HTTP 302, `Cache-Control: no-store`, and the corresponding versioned GitHub asset in `Location`. Repeat one with `?verify=1` and confirm the destination is identical. Follow a download link to confirm GitHub serves the file.
- Check that `/download/latest` redirects to the GitHub latest-release page and that an unknown path under `/download/` returns 404.
- Verify IIS still serves `/setup.exe`, `/sip-testing-tool.application` and a package file under `/Application%20Files/` referenced by the deployment manifest. Compare with their pre-deployment responses and check the deployment provider URL in the manifest.

### Rollback

Remove the three Worker routes from **Domains & Routes**. Requests resume normal IIS routing. Recheck the ClickOnce installer, manifest and referenced package file.

## Future releases

Publish a stable GitHub release with the existing versioned names. The Worker authenticates to GitHub's latest-release API and caches complete, validated metadata for about 10 minutes per Cloudflare data center. A new stable release may take that long to appear at a given location. Download redirects carry `Cache-Control: no-store`. [GitHub latest-release API](https://docs.github.com/en/rest/releases/releases?apiVersion=2026-03-10#get-the-latest-release) · [Cloudflare Cache API](https://developers.cloudflare.com/workers/runtime-apis/cache/)

| Endpoint | Asset |
| --- | --- |
| `/download/windows` | `SIP-Testing-Tool_win-x64_v<version>.zip` |
| `/download/linux` | `SIP-Testing-Tool_linux-x64_v<version>.AppImage` |
| `/download/mac-arm64` | `SIP-Testing-Tool_osx-arm64_v<version>.zip` |
| `/download/mac-x64` | `SIP-Testing-Tool_osx-x64_v<version>.zip` |

If GitHub metadata is unavailable, the landing page omits the version and continues to show its links. An unavailable package returns 503 with a GitHub Releases fallback and a retry interval.

GitHub rate-limit responses set a deadline under an authenticated Durable Object name for the requesting Cloudflare data center. The object keeps the later deadline when responses overlap. The Worker honors the later of the usable `Retry-After` and exhausted primary rate-limit reset deadlines, with a 60-second fallback when neither provides a future deadline. During the cooldown it serves valid cached metadata and skips requests to the GitHub metadata API. Any platform download returning 503 during the cooldown reports the remaining wait in `Retry-After`. `/download/latest` redirects directly to GitHub. [GitHub REST API rate limits](https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api#exceeding-the-rate-limit)

Requests already in flight or handled by another data center can still reach GitHub. If the Durable Object is unavailable, a rate-limited response still reports the wait supplied by GitHub or the 60-second fallback.

The same Worker serves future releases automatically. Update it if the GitHub repository, naming convention, supported platforms, page design or relevant Cloudflare or GitHub APIs change.

## Local validation

From this directory, run `npm test` with Node.js 22 or newer. The tests use fake credentials, mocked GitHub responses and mocked storage. The GitHub Actions workflow runs the tests and the credential-free Wrangler dry run.

For a credential-free runtime smoke test, use a checkout without local GitHub credentials. Run `npm ci` and start Wrangler in one terminal, then run `npm run test:runtime` in a second terminal in this directory.

```sh
npm ci
npm exec -- wrangler dev --local --ip 127.0.0.1 --port 8787
```

The smoke test confirms redirects, HEAD behavior, and the public landing page and platform responses when the secret is missing. Dashboard editor previews have limited cache behavior. Verify the production routes on the hostname after deployment. [Cloudflare Cache API availability](https://developers.cloudflare.com/workers/runtime-apis/cache/#background)
