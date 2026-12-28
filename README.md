# Odoo Invoice Intake

[![CI](https://github.com/dotnetpy/odoo-invoice-intake/actions/workflows/ci.yml/badge.svg)](https://github.com/dotnetpy/odoo-invoice-intake/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**InvoiceDrop** turns purchase invoices, uploaded as PDFs or photos, into draft vendor bills in Odoo. It reads each invoice, validates its Portuguese tax data, checks for duplicates and creates the draft with the original attached. Anything it cannot post with confidence waits for a person to review it.

Built with .NET 10: a Blazor WebAssembly site and an Azure Functions API and queue processor, designed to run within Azure's free tiers.

## The problem

Entering supplier invoices into an accounting system by hand is slow and error-prone: someone has to read every document, type the supplier's VAT number, dates, VAT rates and totals, look for duplicates and attach the original. Invoices arrive in mixed forms, from clean PDFs to phone photos.

Portuguese invoices carry a QR code defined by the tax authority (AT) with most of that data, but not every document has one, and photos are often hard to read. InvoiceDrop reads what it can for free, asks AI services only for what is still missing, validates the result against the tax rules, and leaves the final step, posting the bill, to a person in Odoo.

## Features

- **Upload** of PDFs and photos (JPEG, PNG, WebP; HEIC converted in the browser), organized in folders, with a recycle bin. The API checks the file's content, not its name, and limits uploads to 20 MB.
- **Layered reading**: the AT QR code first, then Azure AI Document Intelligence, Gemini or Groq, each asked only for the fields still missing or in doubt.
- **Validation** of VAT numbers (check digit), dates, VAT rates and totals, and **duplicate detection** by file hash, supplier and document number, and ATCUD, plus a lookup of the bills already in Odoo.
- **Review** beside the original, with each correction recorded with its author and time.
- **Draft vendor bills in Odoo** through its JSON-2 API, creating the supplier when needed and attaching the original. A dry-run mode, the default, writes nothing.
- **Dashboard** of invoices by status and of the calls made to each reading service, with CSV export.
- **Sign-in** with Microsoft Entra External ID, multifactor authentication and two roles, `Member` and `Admin`.

The interface is in European Portuguese; code and documentation are in English.

## Screenshots

Taken from a local run with synthetic invoices, a fictitious supplier and test VAT numbers, and Odoo in dry-run mode.

**Invoices waiting for review**, with the supplier and total read from each:

![Invoices waiting for review](docs/images/library.png)

**Review beside the original**, with the source and confidence of each field:

![Review of an invoice whose totals do not match](docs/images/review.png)

**Dashboard** of the period by status, review reason and reading layer:

![Dashboard](docs/images/dashboard.png)

**On a phone**, in the dark theme:

<img src="docs/images/library-mobile.png" alt="Invoices waiting for review on a phone, dark theme" width="260">

## Architecture

```mermaid
flowchart LR
    browser["Blazor WebAssembly site<br/>(Static Web Apps)"]
    entra["Microsoft Entra External ID"]
    subgraph functions["Azure Functions"]
        api["HTTP API"]
        processor["Queue processor"]
    end
    queue[["Storage queue"]]
    blob[("Blob Storage<br/>originals")]
    cosmos[("Cosmos DB<br/>invoice records")]
    readers["Document Intelligence,<br/>Gemini, Groq"]
    odoo["Odoo<br/>JSON-2 API"]

    browser -- sign-in --> entra
    browser -- "HTTPS, bearer token" --> api
    api --> blob
    api --> cosmos
    api --> queue
    queue --> processor
    processor --> blob
    processor --> cosmos
    processor --> readers
    processor --> odoo
```

An upload is stored in Blob Storage, recorded in Cosmos DB and queued. The processor takes one message at a time and:

1. reads the invoice through the reading cascade;
2. validates the result and checks for duplicates;
3. in `Live` mode, creates the supplier if needed and the draft vendor bill, and attaches the original;
4. otherwise, or when anything is in doubt, keeps the invoice in review with the reason shown on the site.

## Design decisions and trade-offs

- **Cheapest reliable source first.** The AT QR code is free and exact, so it is always read first. For PDFs, Document Intelligence comes next and Gemini last; for photos, Gemini comes next, and Groq and Document Intelligence are reserves used only when Gemini fails. A layer runs only when a field is missing, doubtful or in conflict, and it is asked only for those fields. *Trade-off:* more orchestration code in exchange for fewer paid or rate-limited calls.
- **Defer instead of wait.** When a service is rate-limited or out of quota, the invoice goes back to the queue with a retry time, and the readings already made are kept so that a retry does not pay for the same call twice. Nothing sleeps inside a function, so no billable time is spent waiting.
- **One message at a time.** The queue trigger processes a single invoice per instance (`batchSize: 1`). Throughput is low, but calls to rate-limited services stay predictable; the number of instances is capped in the infrastructure.
- **Odoo writes behind an allow-list.** A single Odoo client performs all calls. Reads are limited to a fixed set of methods, and writes are allowed only in `Live` mode and only for suppliers, supplier tags, draft vendor bills and attachments to those bills. The only deletion allowed is of a bill the client itself created, to roll back a draft whose attachment failed. Everything else is refused before it reaches Odoo.
- **People post the bills.** The app creates drafts only. Posting, and therefore any effect on the accounts, stays a human decision in Odoo.
- **Domain logic without I/O.** `InvoiceDrop.Core` holds the reading cascade, validation, tax rules and processing workflow behind interfaces, with no Azure dependency. That keeps most of the behaviour testable with unit and property-based tests.
- **Deny by default.** Every HTTP function is listed in an access policy with the role it needs; a function missing from the list is refused. Tokens are validated for issuer, audience, scope and signature algorithm. Only the health endpoint is anonymous, and a development sign-in mode is refused when running on Azure.
- **No keys for Azure services.** The Function App reaches Cosmos DB, Storage and Document Intelligence with its managed identity, and the storage account has shared-key access disabled. Deployments sign in to Azure with OIDC, so no Azure secret is stored in GitHub.
- **Free tiers by design.** A Flex Consumption Function App with no always-ready instances, a Static Web App on the Free plan, a container in a free-tier Cosmos DB account using the database's shared throughput, and Document Intelligence F0. A budget with alerts and a scheduled runbook stops the Function Apps once the budget is spent. *Trade-off:* this is not a hard cap, because cost data lags by hours.
- **A static site.** The Blazor WebAssembly site is static files served by Static Web Apps, with a Content Security Policy and security headers. Its settings, such as the API address and the sign-in authority, are public by nature and hold no secrets.

## Tech stack

| Area | Technologies |
|---|---|
| Language and runtime | C#, .NET 10 |
| Frontend | Blazor WebAssembly, Fluent UI Blazor, MSAL |
| Backend | Azure Functions (isolated worker, Flex Consumption), Storage queues |
| Data | Azure Cosmos DB, Azure Blob Storage |
| Document reading | ZXing-C++ for QR codes, Azure AI Document Intelligence, Gemini, Groq |
| Accounting | Odoo JSON-2 API |
| Identity | Microsoft Entra External ID |
| Infrastructure | Bicep, GitHub Actions with OIDC |
| Testing | xUnit v3, bUnit, CsCheck |

## Getting Started

### Prerequisites

Required:

- .NET SDK 10.0, version 10.0.405 or later (see `global.json`)
- Azure Functions Core Tools v4
- Docker, for the Cosmos DB emulator and Azurite

Optional: a Gemini API key, to read invoices without an AT QR code; the Azure CLI, signed in, to use Document Intelligence locally; `gitleaks`, for the pre-commit hook.

### Configuration

Locally, the API runs with `Auth__Mode=Development` (a local administrator, no sign-in) and the site skips sign-in; the API refuses this mode on Azure. `Odoo:Mode` defaults to `DryRun`, and Odoo itself is optional: without it, validated invoices stop at review.

Gemini is enabled by default and needs `Gemini:ApiKey` and `Gemini:Model` for the API to start. Set `Gemini:Enabled` to `false` to run without external services; invoices without an AT QR code then go to review. Keys belong in the Functions project's user secrets:

```sh
dotnet user-secrets set "Gemini:ApiKey" "<key>" --project src/InvoiceDrop.Functions
dotnet user-secrets set "Gemini:Model" "<model>" --project src/InvoiceDrop.Functions
```

All settings: [docs/configuration.md](docs/configuration.md).

### Run locally

From the repository root, start the emulators:

```sh
docker run -d --name invoicedrop-cosmos -p 8081:8081 mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-latest
docker run -d --name invoicedrop-azurite -p 10000-10002:10000-10002 mcr.microsoft.com/azure-storage/azurite \
  azurite --blobHost 0.0.0.0 --queueHost 0.0.0.0 --tableHost 0.0.0.0
```

Create the local settings:

```sh
cp src/InvoiceDrop.Functions/local.settings.example.json src/InvoiceDrop.Functions/local.settings.json
```

Add `"Cosmos__Key"` under `Values`, set to the emulator's well-known key from the [Cosmos DB emulator documentation](https://learn.microsoft.com/azure/cosmos-db/emulator).

Start the API in one terminal:

```sh
cd src/InvoiceDrop.Functions
func start
```

In a second terminal, from the repository root, start the site:

```sh
dotnet run --project src/InvoiceDrop.Web
```

The site is at `http://localhost:5080` and the API at `http://localhost:7071/api`.

## Tests

```sh
dotnet build InvoiceDrop.slnx
dotnet test --solution InvoiceDrop.slnx
dotnet format InvoiceDrop.slnx --verify-no-changes
```

The suite has unit, property-based (CsCheck), Blazor component (bUnit) and emulator integration tests. The emulator tests are skipped unless both emulators run and `INVOICEDROP_EMULATORS=1` and `INVOICEDROP_COSMOS_KEY` (the emulator key) are set. All test data is synthetic.

CI runs the build with warnings as errors, the format check and the tests, and scans the history for secrets with gitleaks. Packages are restored in locked mode.

## Project Structure

| Path | Responsibility |
|---|---|
| `src/InvoiceDrop.Core` | Domain model, reading cascade, validation, tax rules and processing workflow; no Azure and no I/O |
| `src/InvoiceDrop.Functions` | HTTP API, queue processor, storage, Odoo client, document readers, token validation |
| `src/InvoiceDrop.Web` | Blazor WebAssembly site: library, review and dashboard |
| `tests/InvoiceDrop.Tests` | Unit, property-based, component and emulator tests |
| `infra` | Bicep templates for the application and the External ID setup script |
| `infra/shared` | Subscription-wide resources: Cosmos DB, Document Intelligence and the budget guard |

## Deployment

The infrastructure is described in Bicep and deployed from a terminal after a what-if. A manual GitHub Actions workflow tests and deploys the API and the site, signing in to Azure with OIDC, and finishes with a smoke test that checks that the API refuses calls without a valid token. The workflow reads its settings from environment secrets, so its logs show no addresses or ids.

Deploying needs your own Azure subscription, External ID tenant and, for `Live` mode, an Odoo database. See [Deployment and operations](docs/deployment.md).

## Documentation

- [Configuration](docs/configuration.md): settings, local authentication, uploads, quotas and CSV export
- [Deployment and operations](docs/deployment.md): External ID, Bicep, GitHub OIDC
- [Contributing](CONTRIBUTING.md): conventions, lock files and Git hooks
- [Security policy](SECURITY.md)

## License

[MIT](LICENSE) © Alan Viana
