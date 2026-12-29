# Features

The [README](../README.md) lists the main features. This page has the details.

## Upload

- PDFs and photos: JPEG, PNG and WebP. HEIC photos are converted to JPEG in the browser when it can decode them, and refused with an explanation otherwise.
- Upload by button, by camera on a phone, or by dragging files onto the page or onto a folder.
- The API checks the file's content, not its name, and accepts up to 20 MB.
- The same file uploaded twice is caught at once by its SHA-256 hash and kept as a duplicate.

## File library

- Folders, with rename, move and delete.
- Views: My files, Recent, Needs review, Recycle bin, and search.
- Multiple selection, keyboard navigation, list and grid layouts, sorting and filters.
- A details pane with the review reasons, the next step, the data read and the draft prepared for Odoo.
- Discarded invoices go to the recycle bin and can be restored. Discarding does not change Odoo.

## Reading

- The AT QR code is read first, with ZXing-C++.
- Then Azure AI Document Intelligence, Gemini or Groq, each asked only for the fields still missing or in doubt. The order is in [design-decisions.md](design-decisions.md).
- Readings already made are kept when an invoice waits for a service, so a retry does not pay for the same call twice.

## Validation and duplicates

- VAT numbers (check digit), the buyer's VAT number, dates, VAT rates against the configured Odoo taxes, and totals.
- Duplicate detection by file hash, by supplier and document number, and by ATCUD.
- A lookup of the bills already in Odoo before a draft is created.

## Retries

- A rate-limited or unavailable service puts the invoice back in the queue with a delay that grows after each temporary failure.
- After too many failures, or too long a wait, the invoice goes to review with the reason.
- A queue message that fails every delivery attempt moves to the poison queue, and the invoice goes to review.

## Review

- The original beside the data, with the source and confidence of each field.
- Corrections are checked before they are saved, and recorded with their author and time.
- A corrected invoice goes back to the queue and passes the same checks as any other before the draft is prepared.

## Odoo

- Draft vendor bills through the JSON-2 API, with the original attached.
- The supplier is created when needed, with a tag that marks it as created by the app.
- A dry-run mode, the default, reads from Odoo and keeps the prepared draft on the invoice, without writing anything.

## Dashboard

- Invoices of a period by status, the most frequent review reasons, and the reading that completed each invoice.
- The oldest invoices still pending, from any period.
- Calls made to each reading service today and this month, compared with optional limits.
- Every number opens the list of those invoices, and the list exports to CSV.

## Sign-in and roles

- Microsoft Entra External ID, with multifactor authentication.
- Two roles: `Member` for everyday work, `Admin` to delete folders as well.

## Interface

- English text, with Portuguese number and date formats.
- Dark mode by default, with a light theme one click away.
- Works on phones: the side menu folds away and the list stacks its columns.
