# Design decisions

The [README](../README.md) covers the five main decisions. These are the others, each with its trade-off.

## Reading order

The AT QR code is always read first. For PDFs, Document Intelligence comes next and Gemini last. For photos, Gemini comes next; Groq and then Document Intelligence are reserves used only when Gemini fails, and a reserve counts only when its result is complete, valid and has the supplier's VAT number.

## One message at a time

The queue trigger processes one invoice per instance (`batchSize: 1`), and the infrastructure caps the Function App at 4 instances.

*Trade-off:* low throughput, but calls to rate-limited services stay predictable.

## People post the bills

The app creates draft vendor bills only. Posting, and so any effect on the accounts, stays a human decision in Odoo.

*Trade-off:* someone still opens Odoo to post each draft.

## Deny by default

Every HTTP function is listed in an access policy with the role it needs, and a function missing from the list is refused. Tokens are checked for issuer, audience, scope and signature algorithm. Only the health endpoint is anonymous, and the development sign-in mode is refused when running on Azure.

*Trade-off:* a new endpoint is refused until it is added to the policy.

## No keys for Azure services

The Function App reaches Cosmos DB, Storage and Document Intelligence with its managed identity, and the storage account has shared-key access disabled. Deployments sign in to Azure with OIDC, so no Azure secret is stored in GitHub.

*Trade-off:* local runs use the emulators or an Azure CLI sign-in instead.

## A static site

The Blazor WebAssembly site is static files served by Static Web Apps, with a Content Security Policy and security headers. Its settings, such as the API address and the sign-in authority, are public by nature and hold no secrets.

*Trade-off:* the first visit downloads the .NET runtime, so it loads slower than a plain web page.
