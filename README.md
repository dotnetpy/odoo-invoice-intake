# Odoo Invoice Intake

[![CI](https://github.com/dotnetpy/odoo-invoice-intake/actions/workflows/ci.yml/badge.svg)](https://github.com/dotnetpy/odoo-invoice-intake/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Odoo Invoice Intake turns supplier invoices, uploaded as PDFs or photos, into draft vendor bills in Odoo. It comes from an automation used by the finance team of a real company. It reads each invoice, checks the tax data, catches duplicates and creates the draft with the original attached. The app only creates drafts: a person reviews anything in doubt and posts the bills in Odoo. The tax rules and QR code reading currently target Portuguese invoices ([adapting to other countries](#adapting-to-other-countries)).

## Problem and solution

Entering supplier invoices by hand is slow and easy to get wrong. Someone reads each document, types the supplier's VAT number, dates, VAT lines and totals, checks it was not entered before, and attaches the original. Invoices arrive as clean PDFs, scans and phone photos.

This app does the reading and checking:

- **Upload** of PDFs and photos by button, camera or drag and drop.
- **File library** with folders, search and a recycle bin.
- **Layered reading:** the AT QR code first, then AI services only for the fields still missing.
- **Validation and duplicate detection**, including the bills already in Odoo.
- **Review** beside the original, with every correction recorded.
- **Dashboard** of invoices and service usage, with CSV export.
- **Sign-in** with Microsoft Entra External ID, multifactor authentication and two roles.

[All features](docs/features.md)

![Review of an invoice whose totals do not match, beside the original](docs/images/review.png)

*Review beside the original: each field shows where it was read and how confident the reading was.*

## Architecture

```mermaid
flowchart TD
    upload["Upload<br/>(PDF or photo)"] --> blob[("Blob Storage<br/>original")]
    blob --> cosmos[("Cosmos DB<br/>invoice record")]
    cosmos --> queue[["Storage queue"]]
    queue --> processor["Queue processor"]
    processor --> layers["Reading layers<br/>AT QR code, then Document Intelligence,<br/>Gemini or Groq for missing fields"]
    layers -- "service limited:<br/>retry later" --> queue
    layers --> validation["Validation and<br/>duplicate checks"]
    validation -- "valid, Live mode" --> draft["Draft vendor bill<br/>in Odoo"]
    validation -- "same invoice as before" --> duplicate["Kept as a duplicate"]
    validation -- "in doubt, or dry run" --> review["Review on the site"]
    review -- "corrected" --> queue
```

The API and the processor are Azure Functions. The site is Blazor WebAssembly on Static Web Apps, and sign-in uses Microsoft Entra External ID. [Components and steps](docs/architecture.md)

## Design decisions

- **Cheapest reliable source first.** The AT QR code is free and exact, so it is always read first. Paid or rate-limited services are asked only for the fields still missing, doubtful or in conflict. *Trade-off:* more orchestration code in exchange for fewer calls.
- **Defer instead of wait.** When a service is rate-limited or out of quota, the invoice goes back to the queue with a retry time, keeping the readings already made. *Trade-off:* an invoice can take longer to finish, but no billable time is spent sleeping.
- **Odoo writes behind an allow-list.** One Odoo client makes every call, with a fixed set of read methods. Writes happen only in `Live` mode and only for suppliers, supplier tags, draft bills and their attachments. *Trade-off:* any new kind of write needs a code change.
- **Domain logic without I/O.** `OdooInvoiceIntake.Core` holds the reading layers, validation, tax rules and workflow behind interfaces, with no Azure dependency. *Trade-off:* more interfaces and adapters, in exchange for logic that unit and property-based tests cover directly.
- **Free tiers by design.** Flex Consumption with no always-ready instances, Static Web Apps Free, a free-tier Cosmos DB account and Document Intelligence F0. A budget runbook stops the Function Apps once the budget is spent. *Trade-off:* that stop is not a hard cap, because cost data lags by hours.

[More decisions](docs/design-decisions.md)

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

## More screenshots

All screenshots come from a local run with synthetic suppliers, invoices and VAT numbers, and Odoo in dry-run mode. The file library is inspired by OneDrive, which the finance team already knows.

**Library**, with the invoices that need review:

![Library with invoices that need review](docs/images/library.png)

**Dashboard** of a period by status, review reason and reading service:

![Dashboard](docs/images/dashboard.png)

**On a phone:**

<img src="docs/images/library-mobile.png" alt="Library on a phone" width="260">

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

Open `http://localhost:5080`. Gemini is on by default: give it a key, or add `"Gemini__Enabled": "false"` under `Values` so invoices without a QR code go to review. [Getting started](docs/getting-started.md) has the details.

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

- [Getting started](docs/getting-started.md): local run in detail and optional services
- [Features](docs/features.md): everything the app does, in detail
- [Architecture](docs/architecture.md): Azure components, upload and processing steps, projects
- [Design decisions](docs/design-decisions.md): the decisions not covered above
- [Configuration](docs/configuration.md): settings, local authentication, uploads, quotas and CSV export
- [Deployment and operations](docs/deployment.md): External ID, Bicep, GitHub OIDC
- [Contributing](CONTRIBUTING.md): conventions, lock files and Git hooks
- [Security policy](SECURITY.md)

## License

[MIT](LICENSE) © Alan Viana

Not affiliated with Odoo S.A. or Microsoft. Odoo is a trademark of Odoo S.A.
