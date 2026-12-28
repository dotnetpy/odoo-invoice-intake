using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Functions.Accounting;

/// <summary>The accounting operations on Odoo, through <see cref="OdooClient"/> and its write guard.</summary>
public sealed partial class OdooAccounting(OdooClient odoo, IOptions<OdooOptions> options, ILogger<OdooAccounting> logger) : IAccounting
{
    private int? _partnerTag;
    private string? _attachmentField;

    public async Task<ImmutableArray<PurchaseTax>> PurchaseTaxesAsync(CancellationToken cancellationToken)
    {
        var rows = await odoo.CallAsync("account.tax", "search_read", new JsonObject
        {
            ["domain"] = Domain(["type_tax_use", "=", "purchase"], ["amount_type", "=", "percent"]),
            ["fields"] = new JsonArray("id", "name", "amount"),
        }, cancellationToken).ConfigureAwait(false);
        return [.. Rows(rows).Select(row => new PurchaseTax(
            row["id"]!.GetValue<int>(),
            row["name"]?.GetValue<string>() ?? "",
            decimal.Parse(row["amount"]!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)))];
    }

    // Odoo keeps Portuguese VAT ids with the PT prefix, but older records may lack it.
    public async Task<KnownPartner?> FindPartnerAsync(VatId vatId, CancellationToken cancellationToken)
    {
        var variants = vatId.Country == "PT"
            ? new JsonArray($"PT{vatId.Number}", vatId.Number)
            : new JsonArray(vatId.Canonical);
        var rows = await odoo.CallAsync("res.partner", "search_read", new JsonObject
        {
            ["domain"] = Domain(["vat", "in", variants]),
            ["fields"] = new JsonArray("id", "name"),
            ["limit"] = 1,
        }, cancellationToken).ConfigureAwait(false);
        return Rows(rows)
            .Select(row => new KnownPartner(row["id"]!.GetValue<int>(), row["name"]?.GetValue<string>() ?? ""))
            .FirstOrDefault();
    }

    public async Task<int> CreatePartnerAsync(VatId vatId, string name, CancellationToken cancellationToken)
    {
        var tag = await PartnerTagAsync(cancellationToken).ConfigureAwait(false);
        var ids = await odoo.CallAsync("res.partner", "create", new JsonObject
        {
            ["vals_list"] = new JsonArray(new JsonObject
            {
                ["name"] = name,
                ["is_company"] = true,
                ["vat"] = vatId.Country + vatId.Number,
                ["category_id"] = new JsonArray(new JsonArray(4, tag)),
            }),
        }, cancellationToken).ConfigureAwait(false);
        var id = FirstId(ids) ?? throw new AccountingException(AccountingFailure.Rejected, "odoo res.partner.create returned no id");
        LogPartnerCreated(id, vatId);

        return id;
    }

    public async Task<bool> BillExistsAsync(int partnerId, string reference, CancellationToken cancellationToken)
    {
        var count = await odoo.CallAsync("account.move", "search_count", new JsonObject
        {
            ["domain"] = Domain(["move_type", "=", "in_invoice"], ["partner_id", "=", partnerId], ["ref", "=", reference]),
        }, cancellationToken).ConfigureAwait(false);
        return count?.GetValue<int>() > 0;
    }

    public async Task<ExistingBill?> FindBillAsync(string invoiceId, CancellationToken cancellationToken)
    {
        var ids = await odoo.CallAsync("account.move", "search", new JsonObject
        {
            ["domain"] = Domain(["move_type", "=", "in_invoice"], ["narration", "ilike", BillNote.Marker(invoiceId)]),
            ["limit"] = 1,
        }, cancellationToken).ConfigureAwait(false);
        if (FirstId(ids) is not { } id)
        {
            return null;
        }

        var attachments = await odoo.CallAsync("ir.attachment", "search_count", new JsonObject
        {
            ["domain"] = Domain(["res_model", "=", "account.move"], ["res_id", "=", id]),
        }, cancellationToken).ConfigureAwait(false);
        return new ExistingBill(id, attachments?.GetValue<int>() > 0);
    }

    public async Task<int> CreateDraftBillAsync(DraftBillRequest request, CancellationToken cancellationToken)
    {
        var lines = new JsonArray();
        foreach (var line in request.Lines)
        {
            lines.Add(new JsonArray(0, 0, new JsonObject
            {
                ["name"] = line.Description,
                ["quantity"] = 1,
                ["price_unit"] = line.Amount,
                ["tax_ids"] = new JsonArray(new JsonArray(6, 0, new JsonArray([.. line.TaxIds.Select(id => (JsonNode)id)]))),
            }));
        }

        var ids = await odoo.CallAsync("account.move", "create", new JsonObject
        {
            ["vals_list"] = new JsonArray(new JsonObject
            {
                ["move_type"] = "in_invoice",
                ["partner_id"] = request.PartnerId,
                ["ref"] = request.Reference,
                ["invoice_date"] = request.InvoiceDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["narration"] = request.Note,
                ["invoice_line_ids"] = lines,
            }),
        }, cancellationToken).ConfigureAwait(false);
        var billId = FirstId(ids) ?? throw new AccountingException(AccountingFailure.Rejected, "odoo account.move.create returned no id");

        try
        {
            await AttachAsync(billId, request.AttachmentName, request.Attachment, cancellationToken).ConfigureAwait(false);
        }
        catch (AccountingException)
        {
            // Never leave a bill without its document: remove the new draft, so a retry starts clean.
            // If that fails too, the retry finds the draft by its marker and attaches the file then.
            try
            {
                await odoo.CallAsync("account.move", "unlink", new JsonObject { ["ids"] = new JsonArray(billId) }, CancellationToken.None).ConfigureAwait(false);
                LogDraftRemoved(billId);
            }
            catch (AccountingException)
            {
                LogDraftLeft(billId);
            }

            throw;
        }

        LogDraftCreated(billId);
        return billId;
    }

    public async Task AttachAsync(int billId, string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        // Odoo works the media type out from the content and the name.
        var field = await AttachmentFieldAsync(cancellationToken).ConfigureAwait(false);
        await odoo.CallAsync("ir.attachment", "create", new JsonObject
        {
            ["vals_list"] = new JsonArray(new JsonObject
            {
                ["name"] = name,
                [field] = Convert.ToBase64String(content.Span),
                ["res_model"] = "account.move",
                ["res_id"] = billId,
            }),
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> PartnerTagAsync(CancellationToken cancellationToken)
    {
        if (_partnerTag is { } known)
        {
            return known;
        }

        var name = options.Value.PartnerTag;
        var ids = await odoo.CallAsync("res.partner.category", "search", new JsonObject
        {
            ["domain"] = Domain(["name", "=", name]),
            ["limit"] = 1,
        }, cancellationToken).ConfigureAwait(false);
        var tag = FirstId(ids);
        if (tag is null)
        {
            var created = await odoo.CallAsync("res.partner.category", "create", new JsonObject
            {
                ["vals_list"] = new JsonArray(new JsonObject { ["name"] = name }),
            }, cancellationToken).ConfigureAwait(false);
            tag = FirstId(created) ?? throw new AccountingException(AccountingFailure.Rejected, "odoo res.partner.category.create returned no id");
        }

        _partnerTag = tag;
        return tag.Value;
    }

    // "datas" up to Odoo 19; "raw" where "datas" no longer exists.
    private async Task<string> AttachmentFieldAsync(CancellationToken cancellationToken)
    {
        if (_attachmentField is null)
        {
            var fields = await odoo.CallAsync("ir.attachment", "fields_get", new JsonObject
            {
                ["attributes"] = new JsonArray("type"),
            }, cancellationToken).ConfigureAwait(false);
            _attachmentField = fields is JsonObject known && known.ContainsKey("datas") ? "datas" : "raw";
        }

        return _attachmentField;
    }

    private static JsonArray Domain(params JsonArray[] conditions) => [.. conditions];

    private static IEnumerable<JsonObject> Rows(JsonNode? rows) =>
        rows is JsonArray array ? array.OfType<JsonObject>() : [];

    private static int? FirstId(JsonNode? ids) => ids switch
    {
        JsonArray { Count: > 0 } array => FirstId(array[0]),
        JsonValue value when value.TryGetValue<int>(out var id) => id,
        _ => null,
    };

    private void LogPartnerCreated(int partnerId, VatId vatId)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var masked = Nif.Mask(vatId.Canonical);
            LogPartnerCreatedMasked(partnerId, masked);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created supplier {PartnerId} ({Nif})")]
    private partial void LogPartnerCreatedMasked(int partnerId, string nif);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created draft bill {BillId}")]
    private partial void LogDraftCreated(int billId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Attachment failed; removed the new draft bill {BillId}")]
    private partial void LogDraftRemoved(int billId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Attachment failed and draft bill {BillId} could not be removed; the retry attaches the file")]
    private partial void LogDraftLeft(int billId);
}
