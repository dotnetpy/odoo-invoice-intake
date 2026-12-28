# Odoo Invoice Intake

[![CI](https://github.com/dotnetpy/odoo-invoice-intake/actions/workflows/ci.yml/badge.svg)](https://github.com/dotnetpy/odoo-invoice-intake/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

This is the public English edition of an automation project used in a real company to make it easier for the finance team to enter supplier invoices into Odoo. The finance team uploads PDFs or photos of invoices. The app reads them, checks them, and creates draft vendor bills in Odoo with the original attached. Anything it is unsure about waits for a person.

- **What it does:** turns supplier invoices into draft vendor bills in Odoo. The site works like a file library, with folders, a details pane and a review screen beside the original document.
- **Data pipeline:** uploads are stored and queued. A processor reads each invoice in layers, from a free QR code to AI services, then validates the result, catches duplicates and retries temporary failures later.
- **Stack:** .NET 10, Blazor WebAssembly with Fluent UI, Azure Functions, Cosmos DB, Storage queues and blobs, Bicep and GitHub Actions. It is designed to fit Azure's free tiers.
- **Human approval:** the app only creates drafts. A person reviews anything in doubt and posts the bills in Odoo.

> The current tax rules and QR code reading target Portuguese invoices. Other countries or Odoo setups need customization; see [Adapting to other countries](#adapting-to-other-countries).

## Problem and solution

Entering supplier invoices by hand is slow and easy to get wrong. Someone reads each document, types the supplier's VAT number, the dates, the VAT lines and the totals, checks it was not entered before, and attaches the original. Invoices arrive as clean PDFs, scans and phone photos.

Odoo Invoice Intake does the reading and checking. It reads what it can for free first, and asks AI services only for the fields still missing. It checks the result against the tax rules and the bills already in Odoo. Then it creates a draft vendor bill, or sends the invoice to review with a plain reason and a next step.

The file library is inspired by OneDrive, which the finance team already knows, so the layout feels familiar. It is an independent design: it uses no Microsoft logos and is not affiliated with Microsoft.

## Screenshots

All screenshots come from a local run with synthetic suppliers, invoices and VAT numbers, and Odoo in dry-run mode.

**Library**, with the invoices that need review and the details of the selected one:

![Library with invoices that need review](docs/images/library.png)

**Review** beside the original, with the source and confidence of each field:

![Review of an invoice whose totals do not match](docs/images/review.png)

**Dashboard** of a period by status, review reason and reading service:

![Dashboard](docs/images/dashboard.png)

**On a phone:**

<img src="docs/images/library-mobile.png" alt="Library on a phone" width="260">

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

1. reads the invoice through the reading layers;
2. validates the result and checks for duplicates;
3. in `Live` mode, creates the supplier if needed and the draft vendor bill, and attaches the original;
4. otherwise, or when anything is in doubt, keeps the invoice in review with the reason shown on the site.

## Features

- **Upload** PDFs and photos (JPEG, PNG, WebP; HEIC is converted in the browser) by button, camera or drag and drop. The API checks the file's content, not its name, and accepts up to 20 MB.
- **File library** with folders, Recent, Needs review, search, a recycle bin, multiple selection, keyboard navigation and a details pane.
- **Layered reading:** the AT QR code first, then Azure AI Document Intelligence, Gemini or Groq, each asked only for the fields still missing or in doubt.
- **Validation** of VAT numbers (check digit), dates, VAT rates and totals.
- **Duplicate detection** by file hash, by supplier and document number, and by ATCUD, plus a lookup of the bills already in Odoo.
- **Retries:** a rate-limited or unavailable service puts the invoice back in the queue with a growing delay. After too many failures, or too long a wait, it goes to review.
- **Review** beside the original. Each correction is recorded with its author and time, and the invoice is checked again before the draft is created.
- **Draft vendor bills in Odoo** through its JSON-2 API, creating the supplier when needed and attaching the original. A dry-run mode, the default, writes nothing.
- **Dashboard** of invoices by status, review reason and who completed them, of the calls made to each reading service, with CSV export.
- **Sign-in** with Microsoft Entra External ID, multifactor authentication and two roles, `Member` and `Admin`.
- **Dark mode** by default, with a light theme one click away.

## Design decisions

- **Cheapest reliable source first.** The AT QR code is free and exact, so it is always read first. Document Intelligence and the AI services are asked only for the fields still missing, doubtful or in conflict. *Trade-off:* more orchestration code in exchange for fewer paid or rate-limited calls.
- **Defer instead of wait.** When a service is rate-limited or out of quota, the invoice goes back to the queue with a retry time, keeping the readings already made. *Trade-off:* an invoice can take longer to finish, but no billable time is spent sleeping.
- **One message at a time.** The queue trigger processes one invoice per instance, and the infrastructure caps the instances. *Trade-off:* low throughput, but calls to rate-limited services stay predictable.
- **Odoo writes behind an allow-list.** One Odoo client makes every call, with a fixed set of read methods. Writes happen only in `Live` mode and only for suppliers, supplier tags, draft bills and their attachments. *Trade-off:* any new kind of write needs a code change.
- **People post the bills.** The app creates drafts only, so nothing reaches the accounts without a person. *Trade-off:* someone still opens Odoo to post each draft.
- **Domain logic without I/O.** `OdooInvoiceIntake.Core` holds the reading layers, validation, tax rules and workflow behind interfaces, with no Azure dependency. *Trade-off:* more interfaces and adapters, in exchange for logic that unit and property-based tests cover directly.
- **Deny by default.** Every HTTP function is listed in an access policy with the role it needs, and tokens are checked for issuer, audience, scope and algorithm. *Trade-off:* a new endpoint is refused until it is added to the policy.
- **No keys for Azure services.** The Function App reaches Cosmos DB, Storage and Document Intelligence with its managed identity, and deployments sign in with OIDC. *Trade-off:* local runs use the emulators or an Azure CLI sign-in instead.
- **Free tiers by design.** Flex Consumption with no always-ready instances, Static Web Apps Free, a free-tier Cosmos DB account and Document Intelligence F0. A budget runbook stops the Function Apps once the budget is spent. *Trade-off:* that stop is not a hard cap, because cost data lags by hours.
- **A static site.** The Blazor WebAssembly site is static files with a Content Security Policy, and its settings hold no secrets. *Trade-off:* the first visit downloads the .NET runtime, so it loads slower than a plain web page.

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

## Quick start

You need the .NET 10 SDK, Azure Functions Core Tools v4 and Docker. This runs everything locally with emulators, a local administrator and Odoo in dry-run mode.

```sh
# Emulators
docker run -d --name invoice-intake-cosmos -p 8081:8081 mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-latest
docker run -d --name invoice-intake-azurite -p 10000-10002:10000-10002 mcr.microsoft.com/azure-storage/azurite \
  azurite --blobHost 0.0.0.0 --queueHost 0.0.0.0 --tableHost 0.0.0.0

# Settings: then add "Cosmos__Key" (the emulator key) under Values
cp src/OdooInvoiceIntake.Functions/local.settings.example.json src/OdooInvoiceIntake.Functions/local.settings.json

# API, in one terminal
cd src/OdooInvoiceIntake.Functions && func start

# Site, in another terminal from the repository root
dotnet run --project src/OdooInvoiceIntake.Web
```

Open `http://localhost:5080`. Gemini is on by default: give it a key, or set `Gemini__Enabled` to `false` so invoices without a QR code go to review. [Getting started](docs/getting-started.md) has the details.

## Tests

```sh
dotnet build OdooInvoiceIntake.slnx
dotnet test --solution OdooInvoiceIntake.slnx
dotnet format OdooInvoiceIntake.slnx --verify-no-changes
```

The suite has unit, property-based (CsCheck), Blazor component (bUnit) and emulator integration tests, all with synthetic data. The emulator tests run only when `INVOICE_INTAKE_EMULATORS=1` and `INVOICE_INTAKE_COSMOS_KEY` are set.

CI builds with warnings as errors, checks formatting, runs the tests and scans the history for secrets with gitleaks. Packages are restored in locked mode.

## Adapting to other countries

The current rules are written for Portuguese invoices:

- the QR code format of the Portuguese tax authority (AT) and the ATCUD;
- the Portuguese VAT number check digit and the buyer check;
- VAT rates mapped to Odoo purchase taxes, with intra-EU and non-EU regimes;
- dates and times in Europe/Lisbon, and Portuguese number formats on the site and in the CSV export.

Another country, or another Odoo chart of accounts, needs its own tax map at least, and usually changes to the validation and the QR reader. The tax ids are configuration; the rules are code in `OdooInvoiceIntake.Core`.

## Documentation

- [Getting started](docs/getting-started.md): local run in detail, optional services and project layout
- [Configuration](docs/configuration.md): settings, local authentication, uploads, quotas and CSV export
- [Deployment and operations](docs/deployment.md): External ID, Bicep, GitHub OIDC
- [Contributing](CONTRIBUTING.md): conventions, lock files and Git hooks
- [Security policy](SECURITY.md)

## License

[MIT](LICENSE) © Alan Viana

Not affiliated with Odoo S.A. or Microsoft. Odoo is a trademark of Odoo S.A.
