# Architecture

The [README](../README.md) shows how one invoice flows through the app. This page shows the Azure components and how they connect.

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

## Upload

1. The API checks the file type by its content and claims the file's SHA-256 hash. If another invoice already holds the hash, the upload is kept as a duplicate and stops here.
2. The original goes to Blob Storage, the invoice record to Cosmos DB, and a message to the queue.
3. If the message cannot be queued, the record, the blob and the hash claim are removed, so the upload can be sent again.

## Processing

The processor takes one message at a time and:

1. reads the invoice through the reading layers;
2. goes back to the queue with a retry time when a service is limited or unavailable;
3. validates the result and checks for duplicates, in the app and then in Odoo;
4. in `Live` mode, creates the supplier if needed and the draft vendor bill, and attaches the original;
5. otherwise, or when anything is in doubt, keeps the invoice in review with the reason shown on the site.

## Projects

| Path | Responsibility |
|---|---|
| `src/OdooInvoiceIntake.Core` | Domain model, reading layers, validation, tax rules and processing workflow; no Azure and no I/O |
| `src/OdooInvoiceIntake.Functions` | HTTP API, queue processor, storage, Odoo client, document readers, token validation |
| `src/OdooInvoiceIntake.Web` | Blazor WebAssembly site: library, review and dashboard |
| `tests/OdooInvoiceIntake.Tests` | Unit, property-based, component and emulator tests |
| `infra` | Bicep templates for the application and the External ID setup script |
| `infra/shared` | Subscription-wide resources: Cosmos DB, Document Intelligence and the budget guard |
