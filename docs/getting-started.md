# Getting started

This guide runs the whole app on your machine: the API and the queue processor against local emulators, the site without sign-in, and Odoo in dry-run mode. Nothing here needs an Azure subscription.

## Prerequisites

Required:

- .NET SDK 10.0, version 10.0.405 or later (see `global.json`)
- Azure Functions Core Tools v4
- Docker, for the Cosmos DB emulator and Azurite

Optional:

- a Gemini API key, to read invoices that have no AT QR code;
- the Azure CLI, signed in, to use Document Intelligence locally;
- `gitleaks`, for the pre-commit hook (see [CONTRIBUTING.md](../CONTRIBUTING.md)).

## 1. Start the emulators

```sh
docker run -d --name invoice-intake-cosmos -p 8081:8081 mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-latest
docker run -d --name invoice-intake-azurite -p 10000-10002:10000-10002 mcr.microsoft.com/azure-storage/azurite \
  azurite --blobHost 0.0.0.0 --queueHost 0.0.0.0 --tableHost 0.0.0.0
```

## 2. Create the local settings

```sh
cp src/OdooInvoiceIntake.Functions/local.settings.example.json src/OdooInvoiceIntake.Functions/local.settings.json
```

Add `"Cosmos__Key"` under `Values`, set to the emulator's well-known key from the [Cosmos DB emulator documentation](https://learn.microsoft.com/azure/cosmos-db/emulator). `local.settings.json` is git-ignored.

The example file already sets:

- `Auth__Mode` to `Development`: every request is signed in as a local administrator. The API refuses this mode on Azure.
- `Cosmos__CreateIfMissing` to `true`: the database and container are created on start.
- `Host:CORS` to the site's local address, `http://localhost:5080`.

`Odoo:Mode` defaults to `DryRun`, so Odoo is only read, never written. Odoo itself is optional: without it, validated invoices stop at review.

## 3. Choose the reading services

The AT QR code is always read, with no service and no key. Gemini is enabled by default and needs a key and a model for the API to start. Keep keys in the Functions project's user secrets, never in a file:

```sh
dotnet user-secrets set "Gemini:ApiKey" "<key>" --project src/OdooInvoiceIntake.Functions
dotnet user-secrets set "Gemini:Model" "<model>" --project src/OdooInvoiceIntake.Functions
```

To run without any external service, add `"Gemini__Enabled": "false"` under `Values` instead. Invoices without a QR code then go to review, where you can type their data.

Groq and Document Intelligence are off until `Groq:ApiKey` or `DocumentIntelligence:Endpoint` is set. See [configuration.md](configuration.md) for every setting.

## 4. Start the API and the site

In one terminal:

```sh
cd src/OdooInvoiceIntake.Functions
func start
```

In a second terminal, from the repository root:

```sh
dotnet run --project src/OdooInvoiceIntake.Web
```

The site is at `http://localhost:5080` and the API at `http://localhost:7071/api`. The site skips sign-in because the `Auth` section of `src/OdooInvoiceIntake.Web/wwwroot/appsettings.json` is empty.

Upload a PDF or a photo from the site, or without it:

```sh
curl -F file=@invoice.pdf http://localhost:7071/api/invoices
```

Use synthetic or test invoices only.

## 5. Run the tests

```sh
dotnet test --solution OdooInvoiceIntake.slnx
```

The emulator integration tests are skipped unless both emulators run and these are set:

```sh
export INVOICE_INTAKE_EMULATORS=1
export INVOICE_INTAKE_COSMOS_KEY="<emulator key>"
```

## Project layout

| Path | Responsibility |
|---|---|
| `src/OdooInvoiceIntake.Core` | Domain model, reading layers, validation, tax rules and processing workflow; no Azure and no I/O |
| `src/OdooInvoiceIntake.Functions` | HTTP API, queue processor, storage, Odoo client, document readers, token validation |
| `src/OdooInvoiceIntake.Web` | Blazor WebAssembly site: library, review and dashboard |
| `tests/OdooInvoiceIntake.Tests` | Unit, property-based, component and emulator tests |
| `infra` | Bicep templates for the application and the External ID setup script |
| `infra/shared` | Subscription-wide resources: Cosmos DB, Document Intelligence and the budget guard |

## Next steps

- [Configuration](configuration.md): all settings, quotas and CSV export.
- [Deployment and operations](deployment.md): deploying to your own Azure subscription and External ID tenant.
