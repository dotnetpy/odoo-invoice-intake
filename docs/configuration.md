# Configuration

The Functions app reads standard .NET configuration: `appsettings.json` for defaults, `local.settings.json` and user secrets locally, and app settings on Azure, where `:` is written `__`. Keys and endpoints are never stored in the repository. Locally they go in the Functions project's user secrets: `dotnet user-secrets set "<name>" "<value>" --project src/OdooInvoiceIntake.Functions`. On Azure they come from the deployment, as described in [deployment.md](deployment.md).

## Settings

| Section | Setting | Notes |
|---|---|---|
| `Auth` | `Mode` | `Entra` (default) or `Development`. Development signs every request in as a local administrator and is refused on Azure. |
| | `Authority`, `Audience`, `Scope` | The External ID tenant's authority (`https://<subdomain>.ciamlogin.com/<tenant id>/v2.0`), the API application id, and the scope (`access`). |
| `Cosmos` | `Endpoint`, `Database`, `Container` | `Container` defaults to `invoice-intake`. |
| | `Key` | Accepted only for a local endpoint (the emulator); Azure uses the managed identity. |
| | `CreateIfMissing` | Creates the database and container on start; for local use. |
| `Blob` | `Container` | Defaults to `invoice-intake-originals`. Storage uses `AzureWebJobsStorage`. |
| `Gemini` | `Enabled`, `ApiKey`, `Model` | Enabled by default; `ApiKey` and `Model` are then required. Switching plan or model is a configuration change only. |
| `Groq` | `ApiKey`, `Model`, `Endpoint` | Used only when `ApiKey` is set, and only for photos. |
| `DocumentIntelligence` | `Endpoint`, `Pages` | Used only when `Endpoint` is set, with the managed identity or the local Azure CLI sign-in. Reads pages `1-2` by default. |
| `Odoo` | `Mode` | `DryRun` (default) reads only and keeps the prepared draft on the invoice record; `Live` creates draft vendor bills. |
| | `Url`, `Database`, `ApiKey` | Required in `Live`. `Url` must use https; plain http is accepted only for a server on the same machine. |
| | `PartnerTag` | Tag added to suppliers created by the app. |
| `Taxes` | `PurchaseTaxMap`, `IntraEuGoodsTaxId`, `IntraEuServicesTaxId`, `IntraEuDefaultSupply`, `NonEuTaxId` | Ids of the Odoo purchase taxes to use per VAT rate and supplier regime. When they do not match the purchase taxes in Odoo, invoices stop at review. |
| `Reading` | `ConfidenceThreshold`, `MaxImageSide` | Minimum confidence for an AI reading to be accepted without review (0.8), and the longest image side sent to readers. |
| `Processing` | `MaxTransientFailures`, `TransientWaitMinutes`, `MaxWaitHours`, `MaxUploadMegabytes` | Retry policy for temporary failures, and the upload limit (20 MB). |
| `Quotas` | `Gemini`, `Groq`, `DocumentIntelligence` | Optional limits shown on the dashboard; see below. |

## Local authentication

With `Auth__Mode=Development` in `local.settings.json`, the API needs no token. The site skips sign-in when the `Auth` section of `src/OdooInvoiceIntake.Web/wwwroot/appsettings.json` is empty. It finds the API through `Api:BaseUrl` in the same file. The local API allows the site's origin through `Host:CORS` in `local.settings.json` (`http://localhost:5080`).

A file can be uploaded without the site:

```sh
curl -F file=@invoice.pdf http://localhost:7071/api/invoices
```

## Uploads

The API checks the file content, not its name, and accepts PDF, JPEG, PNG and WebP. HEIC photos are converted to JPEG in the browser when it can decode them, and refused with an explanation otherwise.

## Service quotas

The dashboard counts the calls made to Gemini, Groq and Document Intelligence today and this month. Free-tier limits vary by plan and model, so none is assumed. To compare against them, set `Quotas:<service>:PerDay` or `Quotas:<service>:PerMonth` to the values shown in each service's console. Gemini's day follows Pacific time; the others are counted in UTC.

## CSV export

The invoice list exports to CSV for spreadsheets set to Portuguese: semicolons, decimal commas, UTF-8 with a byte order mark. Text that a spreadsheet would run as a formula is quoted as text.

## Formats and time zones

The site is in English, with Portuguese number and date formats: `1.234,50 €`, `dd/MM/yyyy`, and a decimal comma when typing amounts. Fiscal dates, such as whether an invoice date is in the future, displayed times and the dashboard's periods use Europe/Lisbon. See [Adapting to other countries](../README.md#adapting-to-other-countries).
