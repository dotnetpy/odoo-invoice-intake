# Deployment and operations

Odoo Invoice Intake is deployed in three parts:

- the identity tenant, configured once;
- the Azure infrastructure, deployed from a terminal with Bicep;
- the code, deployed by a manual GitHub Actions workflow.

Every infrastructure change starts with a what-if.

## Identity: Microsoft Entra External ID

Sign-in uses an External ID tenant. `infra/external-id.sh` configures an existing tenant through Microsoft Graph. Each command looks up what exists before creating anything, so it can be run again. It creates no secret, and a new user's random password is discarded.

```sh
az login --tenant <tenant id> --allow-no-subscriptions
infra/external-id.sh apps https://<site host>     # API and site app registrations, admin consent
infra/external-id.sh flow                         # sign-in only user flow (sign-up off) for the site
infra/external-id.sh mfa                          # prints the multifactor setup steps
infra/external-id.sh user <email> <Member|Admin> [display name]
```

The tenant has two app registrations:

- **API.** Exposes the scope `access` (`api://<API application id>/access`) and defines the app roles `Member` and `Admin`. Users get one of these roles on its enterprise application. A signed-in user without a role gets 403 from the API and a "no access" page on the site.
- **Site.** A single-page application with the redirect URI `https://<site host>/authentication/login-callback`, allowed to request the API scope. It signs in with the authorization code flow and PKCE.

The API accepts only RS256 tokens issued by that tenant for that audience with the `access` scope. It checks the role on every operation: deleting folders needs `Admin`, everything else needs `Member`, and `Admin` includes `Member`. The health endpoint is anonymous.

Multifactor authentication uses an email code or an authenticator app, never SMS. It is enforced with Conditional Access, which needs the tenant's security defaults turned off. Two policies are used: one for the tenant's administrators, and one for all users signing in to the site.

## Infrastructure

`infra/main.bicep` deploys at subscription scope. It creates the application resource group with:

- a Static Web App (Free) for the site;
- a Flex Consumption Function App with a system-assigned identity, no always-ready instances, 512 MB instances and at most 4 of them;
- a storage account (Standard LRS, no shared-key access) for the deployment package, the originals and the queues; originals are deleted after `originalsRetentionDays` (365 by default);
- Log Analytics with a daily cap and 30-day retention, and Application Insights;
- a monthly budget for the resource group.

In the shared resource group, it adds the `invoice-intake` container to the existing Cosmos DB database, using the database's shared throughput. It also grants the Function App's identity data access to that container only, and the Cognitive Services User role on Document Intelligence. The Function App reaches Cosmos DB, Storage and Document Intelligence with that identity: no account keys are used. CORS on the Function App allows only the site's origin.

Parameters are kept in a git-ignored file. Keys for Gemini, Groq and Odoo, the Odoo address and the tax ids go in a second git-ignored JSON file, passed as `externalSettings`:

```sh
cp infra/main.example.bicepparam infra/main.local.bicepparam
# infra/settings.local.json: {"Odoo__Url": "...", "Odoo__Database": "...", "Odoo__ApiKey": "...", "Gemini__ApiKey": "...", ...}
az deployment sub what-if -l <region> -f infra/main.bicep -p infra/main.local.bicepparam -p externalSettings=@infra/settings.local.json
az deployment sub create  -l <region> -f infra/main.bicep -p infra/main.local.bicepparam -p externalSettings=@infra/settings.local.json
```

The app settings are replaced on every deployment, so pass the settings file each time. `Odoo:Mode` comes from the `odooMode` parameter. A setting changed only in the portal is lost at the next deployment. `budgetStartDate` is fixed in the parameter file, so a later deployment keeps the same budget period.

### Shared resources

`infra/shared` defines what is shared by every project in the subscription, because the free tiers allow one of each:

- `shared.bicep`: the Cosmos DB account with the free tier, capped at 1000 RU/s and shared by the database, and Document Intelligence F0.
- `budget.bicep`: the subscription budget with email alerts at 50, 80 and 100% actual and 100% forecasted, a daily cost anomaly alert, and an Automation runbook. Every 6 hours, the runbook stops the Function Apps tagged `budget-guard=true` once the budget is spent, and an alert reports failed runs. This is not a hard cap: cost data lags by hours and only Function Apps are stopped.

When these resources already exist in the subscription, the templates describe them. Copy `shared.example.bicepparam` and `budget.example.bicepparam` to `*.local.bicepparam` with their names. A second deployment of `budget.bicep` adds another schedule to the runbook, so update the runbook script on its own:

```sh
az automation runbook replace-content -g <shared resource group> --automation-account-name <automation account> \
  -n stop-function-apps --content @infra/shared/runbooks/stop-function-apps.ps1
az automation runbook publish -g <shared resource group> --automation-account-name <automation account> -n stop-function-apps
```

## Code deployment

The `Deploy` workflow (`.github/workflows/deploy.yml`) runs only by hand. It deploys the API, the site or both. It restores with locked packages, builds and tests. It then publishes the API for `linux-x64` to the Function App, and builds the site and uploads it to the Static Web App. Finally, it checks that the API is healthy and refuses calls without a token or with an invalid one.

Azure sign-in uses OIDC, with no stored Azure secret. The deploy identity is an app registration in the subscription's tenant with Contributor on the application resource group. Its federated credential uses GitHub's ID-based subject:

```text
repo:<owner>@<owner id>/<repo>@<repo id>:environment:prod
```

The workflow reads its settings from secrets of the GitHub environment `prod`. They are not sensitive in themselves, but GitHub masks secrets in run logs and does not mask variables, so the logs show neither the addresses nor the ids. The workflow also masks the hosts derived from them, including the site's address, before any step prints them. Restrict the environment to the `main` branch.

| Secret | Value |
|---|---|
| `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | Deploy identity |
| `RESOURCE_GROUP`, `FUNCTION_APP_NAME`, `STATIC_SITE_NAME` | From the Bicep outputs |
| `API_BASE_URL` | `https://<function app>.azurewebsites.net/api/` |
| `AUTH_AUTHORITY`, `AUTH_CLIENT_ID`, `AUTH_API_SCOPE` | External ID authority, site application id and API scope |

The site's `appsettings.json` is written from these settings at deploy time. `src/OdooInvoiceIntake.Web/wwwroot/staticwebapp.config.json` sets the security headers, including a Content Security Policy. Its `connect-src`, `frame-src` and `form-action` hold the placeholders `__API_ORIGIN__` and `__AUTH_ORIGIN__`, which the workflow replaces with the API and sign-in origins. The deployment fails if any placeholder remains.

## Operations

- **Switching Odoo writes on or off.** Set `Odoo__Mode` to `Live` or `DryRun` in the Function App settings, and the `odooMode` parameter to the same value, so that the next infrastructure deployment keeps it. Invoices left in review by a dry run are not posted by the switch: each one must be reprocessed.
- **Failed processing.** After the last delivery attempt, a queue message moves to the poison queue, and the invoice goes to review with the reason shown on the site. Reprocessing it from the site queues it again.
- **Budget stop.** Function Apps stopped by the budget guard stay stopped until they are started by hand, after the costs are reviewed.
- **Logs.** Application Insights holds the API and processor logs. Odoo errors carry the status and Odoo's error name, never Odoo's message, the URL or the key.
- **Sign-in diagnostics.** In a browser where sign-in misbehaves, set `localStorage["invoiceintake.log"] = "debug"` in the developer console and reload: the site then logs each sign-in step to the console, without tokens. Remove the entry to stop.
