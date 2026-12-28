using System.Globalization;
using Microsoft.AspNetCore.Components.Routing;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Web.Pages;

/// <summary>
/// The figures of a period: the invoices received by their status, the most frequent reasons, the
/// layer that completed each reading, the oldest pending invoices and the calls against the free tiers.
/// The period is in the address (<c>?period=7-days</c> or <c>?from=…&amp;to=…</c>), so it can be shared.
/// </summary>
public sealed partial class Dashboard : IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private IReadOnlyList<Period> _presets = [];
    private Period _period = null!;
    private DashboardReport? _report;
    private string? _problem;
    private bool _customOpen;
    private bool _exporting;
    private DateOnly? _customFrom;
    private DateOnly? _customTo;
    private string? _customError;
    private string? _loadedKey;

    protected override void OnInitialized()
    {
        Nav.LocationChanged += OnLocationChanged;
        Apply();
    }

    protected override Task OnInitializedAsync() => LoadAsync();

    public void Dispose()
    {
        Nav.LocationChanged -= OnLocationChanged;
        _stopping.Cancel();
        _stopping.Dispose();
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => _ = InvokeAsync(async () =>
    {
        if (!Nav.ToBaseRelativePath(Nav.Uri).StartsWith("dashboard", StringComparison.Ordinal))
        {
            return;
        }

        Apply();
        if (_period.From.ToString("O", CultureInfo.InvariantCulture) + _period.To.ToString("O", CultureInfo.InvariantCulture) != _loadedKey)
        {
            await LoadAsync();
            StateHasChanged();
        }
    });

    // Reads the period from the address; the current month when it names none.
    private void Apply()
    {
        _presets = Period.Presets(Time.GetUtcNow());
        var query = new Uri(Nav.Uri).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]), StringComparer.Ordinal);
        if (Day(query.GetValueOrDefault("from")) is { } first && Day(query.GetValueOrDefault("to")) is { } last && last >= first && last.DayNumber - first.DayNumber < 400)
        {
            _period = Period.Days(Period.Custom, "Custom", first, last.AddDays(1));
            _customFrom = first;
            _customTo = last;
            return;
        }

        _period = _presets.FirstOrDefault(p => p.Key == query.GetValueOrDefault("period")) ?? _presets.Single(p => p.Key == "this-month");
        _customFrom ??= Period.Day(_period.From);
        _customTo ??= Period.LastDay(_period.To);
    }

    private static DateOnly? Day(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private async Task LoadAsync()
    {
        _problem = null;
        _loadedKey = _period.From.ToString("O", CultureInfo.InvariantCulture) + _period.To.ToString("O", CultureInfo.InvariantCulture);
        try
        {
            _report = await Api.DashboardAsync(_period.From, _period.To, _stopping.Token);
        }
        catch (ApiException error)
        {
            _report = null;
            _problem = Texts.Error(error.Code);
        }
    }

    private Task ChooseAsync(Period preset)
    {
        _customOpen = false;
        Nav.NavigateTo($"dashboard?period={preset.Key}");
        return Task.CompletedTask;
    }

    private Task ApplyCustomAsync()
    {
        _customError = null;
        if (_customFrom is not { } first || _customTo is not { } last)
        {
            _customError = "Choose both dates.";
        }
        else if (last < first)
        {
            _customError = "The end date is before the start date. Swap the dates.";
        }
        else if (last.DayNumber - first.DayNumber >= 400)
        {
            _customError = "Choose a period of 400 days or less.";
        }
        else
        {
            Nav.NavigateTo(string.Create(CultureInfo.InvariantCulture, $"dashboard?from={first:yyyy-MM-dd}&to={last:yyyy-MM-dd}"));
        }

        return Task.CompletedTask;
    }

    private async Task ExportAsync()
    {
        _exporting = true;
        _problem = null;
        try
        {
            var invoices = await Api.ListAsync(LibraryView.Report, null, null, new ReportFilter(_period.From, _period.To), _stopping.Token);
            await Script.SaveAsync(CsvExport.FileName(_period.From, _period.To), "text/csv;charset=utf-8", CsvExport.Build(invoices));
        }
        catch (ApiException error)
        {
            _problem = Texts.Error(error.Code);
        }
        finally
        {
            _exporting = false;
        }
    }

    private static string Width(int count, int max) =>
        string.Create(CultureInfo.InvariantCulture, $"width: {(max == 0 ? 0 : Math.Max(2.0, 100.0 * count / max)):0.#}%");

    private static string Usage(int used, int? limit) => limit is { } l
        ? string.Create(Texts.Culture, $"{used} of {l} ({(double)used / l:P0})")
        : used.ToString(Texts.Culture);

    private static string NextStep(PendingItem item) => item.Invoice.Status switch
    {
        InvoiceStatus.NeedsReview when item.Issues.Length > 0 => string.Join(" ", item.Issues.Select(i => i.Reason).Distinct().Select(r => Texts.Reason(r).NextStep).Distinct()),
        InvoiceStatus.NeedsReview => "Open the invoice and review its data.",
        InvoiceStatus.Queued when item.NextAttemptAt is { } next => $"Waiting for a reading service; next attempt at {Texts.Time(next)}.",
        InvoiceStatus.Queued => "Queued; it will be read soon.",
        _ => "Being read now.",
    };
}
