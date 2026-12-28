using System.Collections.Immutable;
using System.Globalization;
using Microsoft.AspNetCore.Components;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Web.Pages;

/// <summary>
/// The review of one invoice: the document beside its fields, the reasons in plain words, the
/// source of each value and the corrections, checked by the API before they are sent.
/// </summary>
public sealed partial class Review : IDisposable
{
    private static readonly InvoiceField[] Corrigible =
    [
        InvoiceField.SupplierNif, InvoiceField.SupplierName, InvoiceField.DocumentType, InvoiceField.DocumentNumber,
        InvoiceField.Atcud, InvoiceField.IssueDate, InvoiceField.TotalVat, InvoiceField.Total, InvoiceField.Currency,
        InvoiceField.SupplyType, InvoiceField.BuyerNif,
    ];

    private readonly CancellationTokenSource _stopping = new();
    private InvoiceDetail? _detail;
    private InvoiceDetail? _preview;
    private Dictionary<InvoiceField, string> _initial = [];
    private Dictionary<InvoiceField, string> _values = [];
    private List<LineText> _lines = [];
    private string _initialLines = "";
    private Dictionary<InvoiceField, string> _fieldErrors = [];
    private ImmutableArray<ValidationIssue> _checkIssues = [];
    private bool _checked;
    private bool _sent;
    private bool _busy;
    private bool _missing;
    private string? _problem;
    private string? _announcement;
    private string? _loadedId;
    private string? _previous;
    private string? _next;
    private string? _position;
    private Tab _tab = Tab.Form;
    private string? _documentUrl;
    private string? _documentFor;

    private enum Tab
    {
        Document,
        Form,
    }

    [Parameter]
    public string Id { get; set; } = "";

    [Inject]
    private LibraryApi Api { get; set; } = default!;

    [Inject]
    private OriginalFiles Files { get; set; } = default!;

    [Inject]
    private LibraryState State { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    private static IEnumerable<InvoiceField> EditableFields => Corrigible;

    private ImmutableArray<ValidationIssue> Issues => _checked ? _checkIssues : _detail?.Issues ?? [];

    private bool LinesChanged => LinesKey(_lines) != _initialLines;

    protected override async Task OnParametersSetAsync()
    {
        if (Id != _loadedId)
        {
            _loadedId = Id;
            _sent = false;
            await LoadAsync();
        }
    }

    public void Dispose()
    {
        if (_documentUrl is { } url)
        {
            _ = Files.ReleaseAsync(url).AsTask();
        }

        _stopping.Cancel();
        _stopping.Dispose();
    }

    private async Task LoadAsync()
    {
        _problem = null;
        try
        {
            _detail = await Api.DetailAsync(Id, _stopping.Token);
            _missing = _detail is null;
            if (_detail is not null)
            {
                Reset(_detail);
            }

            await LoadNeighboursAsync();
            await LoadDocumentAsync();
        }
        catch (ApiException error)
        {
            _problem = Texts.Error(error.Code);
        }
    }

    // The original, read once per invoice with the session's token.
    private async Task LoadDocumentAsync()
    {
        if (_detail is not { Summary: { HasOriginal: true } summary } || _documentFor == summary.Id)
        {
            return;
        }

        if (_documentUrl is { } old)
        {
            await Files.ReleaseAsync(old);
            _documentUrl = null;
        }

        _documentFor = summary.Id;
        StateHasChanged();
        _documentUrl = await Files.UrlAsync(summary, _stopping.Token);
    }

    private async Task LoadNeighboursAsync()
    {
        var queue = await Api.ListAsync(LibraryView.Review, null, null, _stopping.Token);
        var ids = queue.Select(i => i.Id).ToList();
        var index = ids.IndexOf(Id);
        if (index < 0)
        {
            _previous = null;
            _next = ids.FirstOrDefault(id => id != Id);
            _position = ids.Count > 0 ? $"{ids.Count} to review" : null;
            return;
        }

        _previous = index > 0 ? ids[index - 1] : null;
        _next = index < ids.Count - 1 ? ids[index + 1] : null;
        _position = string.Create(Texts.Culture, $"{index + 1} of {ids.Count}");
    }

    private void Reset(InvoiceDetail detail)
    {
        _preview = null;
        _checked = false;
        _checkIssues = [];
        _fieldErrors = [];
        _initial = detail.Fields.ToDictionary(f => f.Field, f => Editable(f.Field, f.Value));
        _values = new Dictionary<InvoiceField, string>(_initial);
        var lines = detail.VatLines.IsDefault ? [] : detail.VatLines;
        _lines = [.. lines.Select(l => new LineText(Amount(l.Base), Amount(l.Vat), l.Rate is { } r ? r.ToString("0.##", Texts.Culture) : ""))];
        _initialLines = LinesKey(_lines);
    }

    private void Go(string? id)
    {
        if (id is not null)
        {
            Nav.NavigateTo($"review/{Uri.EscapeDataString(id)}");
        }
    }

    private string Value(InvoiceField field) => _values.GetValueOrDefault(field, "");

    private bool Changed(InvoiceField field) => Value(field).Trim() != _initial.GetValueOrDefault(field, "");

    private void Set(InvoiceField field, object? value)
    {
        _values[field] = value?.ToString() ?? "";
        _fieldErrors.Remove(field);
    }

    private void SetLine(int index, int part, object? value)
    {
        var text = value?.ToString() ?? "";
        var line = _lines[index];
        _lines[index] = part switch
        {
            0 => line with { Base = text },
            1 => line with { Vat = text },
            _ => line with { Rate = text },
        };
        _fieldErrors.Remove(InvoiceField.VatLines);
    }

    private void AddLine() => _lines.Add(new LineText("", "", ""));

    private void RemoveLine(int index)
    {
        _lines.RemoveAt(index);
        _fieldErrors.Remove(InvoiceField.VatLines);
    }

    private string? Source(InvoiceField field)
    {
        var shown = (_preview ?? _detail)?.Fields.FirstOrDefault(f => f.Field == field);
        return shown?.Source is { } source
            ? $"{Texts.Source(source)}{(shown.Confidence is { } c && source != ExtractionSource.Manual ? string.Create(Texts.Culture, $" · {c:P0}") : "")}"
            : null;
    }

    private CorrectionRequest Request(bool submit) => new(
        [.. Corrigible.Where(Changed).Select(field => new FieldEdit(field, Value(field)))],
        LinesChanged ? [.. _lines.Select(l => new VatLineEdit(l.Base, l.Vat, l.Rate))] : null,
        submit);

    private Task CheckAsync() => SendAsync(submit: false);

    private Task SubmitAsync() => SendAsync(submit: true);

    private async Task SendAsync(bool submit)
    {
        if (_detail is null || _busy)
        {
            return;
        }

        _busy = true;
        _problem = null;
        try
        {
            var answer = await Api.CorrectAsync(_detail.Summary.Id, Request(submit), _stopping.Token);
            _fieldErrors = answer.FieldErrors.GroupBy(e => e.Field).ToDictionary(g => g.Key, g => g.First().Code);
            _checkIssues = answer.Issues;
            _checked = true;
            _preview = answer.Detail;
            if (submit && answer.Result == LibraryResult.Done && answer.Detail is { } saved)
            {
                _detail = saved;
                Reset(saved);
                _sent = true;
                _announcement = "Corrections saved and the invoice sent for processing.";
                await State.RefreshCountsAsync(_stopping.Token);
                await LoadNeighboursAsync();
            }
            else
            {
                _announcement = _fieldErrors.Count > 0
                    ? $"{Texts.Count(_fieldErrors.Count, "field needs", "fields need")} correcting."
                    : _checkIssues.Length > 0 ? "Some rules are still not met." : "The values meet the rules.";
            }
        }
        catch (ApiException error) when (error.Code is "not_allowed" or "changed")
        {
            _problem = error.Code == "changed"
                ? "The invoice has changed in the meantime. The data was reloaded; review it and send again."
                : "This invoice no longer needs review. The data was reloaded.";
            await LoadAsync();
        }
        catch (ApiException error)
        {
            _problem = Texts.Error(error.Code);
        }
        finally
        {
            _busy = false;
        }
    }

    private static string ReadOnlyNote(InvoiceSummary summary) => summary.Status switch
    {
        InvoiceStatus.Posted => "Already sent to Odoo as a draft. Make any changes in Odoo.",
        InvoiceStatus.Discarded => "It is in the Recycle bin. Restore it to review it.",
        InvoiceStatus.Queued or InvoiceStatus.Processing => "It is being processed. Come back when it is done.",
        InvoiceStatus.Duplicate => "A duplicate refused at upload: the file was not kept, so there is nothing to correct. You can discard it.",
        _ => "This invoice cannot be corrected in its current state.",
    };

    private static string InputType(InvoiceField field) => field == InvoiceField.IssueDate ? "date" : "text";

    private static string? InputMode(InvoiceField field) => field switch
    {
        InvoiceField.Total or InvoiceField.TotalVat => "decimal",
        _ => null,
    };

    // The API's invariant text, as the form shows it: amounts with a comma, dates as the date input wants.
    private static string Editable(InvoiceField field, string? value) => value is null
        ? ""
        : field switch
        {
            InvoiceField.Total or InvoiceField.TotalVat => Texts.DecimalCommas(value),
            _ => value,
        };

    private static string Shown(InvoiceField field, string value) => field switch
    {
        InvoiceField.IssueDate when DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) => Texts.Date(date),
        InvoiceField.SupplyType when Enum.TryParse<SupplyType>(value, out var supply) => Texts.Supply(supply),
        _ => Texts.DecimalCommas(value),
    };

    private static string Amount(decimal value) => value.ToString("0.00", Texts.Culture);

    private static string LinesKey(IEnumerable<LineText> lines) =>
        string.Join("|", lines.Select(l => $"{l.Base.Trim()};{l.Vat.Trim()};{l.Rate.Trim()}"));

    private sealed record LineText(string Base, string Vat, string Rate);
}
