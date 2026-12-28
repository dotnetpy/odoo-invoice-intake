using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Core.Reading;

/// <summary>What happened to one layer while reading an invoice.</summary>
public enum AttemptResult
{
    /// <summary>The reading was used.</summary>
    Used,

    /// <summary>A reading from an earlier attempt was used again, without calling the service.</summary>
    Reused,

    /// <summary>A photo reserve read something, but not enough to post without Gemini.</summary>
    NotConclusive,

    /// <summary>The service gave no reading; see the failure.</summary>
    Failed,

    /// <summary>The service is waiting for its quota or rate limit and was not called.</summary>
    Skipped,
}

public sealed record LayerAttempt(ExtractionSource Source, AttemptResult Result, ReadFailure? Failure = null, string Detail = "");

/// <summary>A layer's reading, kept so a retry does not pay for the same service twice.</summary>
public sealed record LayerReading(ExtractionSource Source, InvoiceData Data);

/// <summary>The invoice must wait: a service is limited or unavailable.</summary>
public sealed record Deferral(ExtractionSource Source, ReadFailure Reason, DateTimeOffset RetryAt);

/// <summary>
/// The result of reading an invoice. When <see cref="Deferral"/> is set the invoice goes back to
/// the queue, and <see cref="Readings"/> are passed to the next attempt; otherwise
/// <see cref="Merge"/> is what was read, to be validated.
/// </summary>
public sealed record CascadeOutcome(
    MergeResult Merge,
    ImmutableArray<LayerReading> Readings,
    ImmutableArray<LayerAttempt> Attempts,
    Deferral? Deferral)
{
    public bool IsDeferred => Deferral is not null;

    /// <summary>The layers whose readings went into the result, in order.</summary>
    public ImmutableArray<ExtractionSource> LayersUsed =>
        [.. Attempts.Where(a => a.Result is AttemptResult.Used or AttemptResult.Reused).Select(a => a.Source)];
}

public sealed record CascadeSettings
{
    public double ConfidenceThreshold { get; init; } = LayerMerge.DefaultThreshold;

    /// <summary>Wait used when a service is rate limited and does not say how long.</summary>
    public TimeSpan RateLimitWait { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan UnavailableWait { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Wait used when a quota is used up and the service does not say until when.</summary>
    public TimeSpan QuotaWait { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Reads an invoice layer by layer, in a fixed order.
/// <list type="bullet">
/// <item>PDF: AT QR code, Document Intelligence, Gemini.</item>
/// <item>Photo: AT QR code, Gemini. Only when Gemini fails, quota included, Groq and then Document
/// Intelligence are tried, and a reserve counts only when the result is complete, valid and has the
/// supplier NIF.</item>
/// </list>
/// After the QR code, a layer runs only when a field is missing, doubtful or in conflict, or the
/// data fails validation. Readers get only the pending fields. Nothing waits inside: a limited or
/// unavailable service defers the invoice.
/// </summary>
public sealed class ReadingCascade
{
    // Validation failures that another layer may fix by reading these fields again.
    private static readonly Dictionary<ReviewReason, InvoiceField[]> FieldsByReason = new()
    {
        [ReviewReason.MissingSupplier] = [InvoiceField.SupplierNif, InvoiceField.SupplierName],
        [ReviewReason.InvalidSupplierNif] = [InvoiceField.SupplierNif],
        [ReviewReason.InvalidBuyerNif] = [InvoiceField.BuyerNif],
        [ReviewReason.MissingDate] = [InvoiceField.IssueDate],
        [ReviewReason.DateInFuture] = [InvoiceField.IssueDate],
        [ReviewReason.DateTooOld] = [InvoiceField.IssueDate],
        [ReviewReason.MissingTotal] = [InvoiceField.Total],
        [ReviewReason.MissingVat] = [InvoiceField.VatLines, InvoiceField.TotalVat],
        [ReviewReason.TotalsMismatch] = [InvoiceField.VatLines, InvoiceField.TotalVat, InvoiceField.Total],
    };

    private static readonly ExtractionSource[] PhotoReserves = [ExtractionSource.Groq, ExtractionSource.DocumentIntelligence];

    private readonly IQrScanner _qr;
    private readonly Dictionary<ExtractionSource, IInvoiceReader> _readers;
    private readonly ServiceGate _gate;
    private readonly TimeProvider _time;
    private readonly CascadeSettings _settings;

    public ReadingCascade(IQrScanner qr, IEnumerable<IInvoiceReader> readers, ServiceGate gate, TimeProvider time, CascadeSettings settings)
    {
        _qr = qr;
        _readers = readers.ToDictionary(r => r.Source);
        _gate = gate;
        _time = time;
        _settings = settings;
    }

    /// <param name="document">The file.</param>
    /// <param name="validate">The validation rules, used to decide whether to read further.</param>
    /// <param name="previous">Readings from an earlier, deferred attempt.</param>
    /// <param name="manual">Values typed in review: they win, and no layer is called for them.</param>
    /// <param name="cancellationToken">Cancels the reading.</param>
    public async Task<CascadeOutcome> ReadAsync(
        InvoiceDocument document,
        Func<InvoiceData, ImmutableArray<ValidationIssue>> validate,
        IReadOnlyList<LayerReading>? previous = null,
        InvoiceData? manual = null,
        CancellationToken cancellationToken = default)
    {
        var run = new Run(this, document, validate, previous ?? [], manual, cancellationToken);
        run.ReadQr();
        if (document.IsPhoto)
        {
            await run.ReadPhotoAsync().ConfigureAwait(false);
        }
        else
        {
            await run.ReadPdfAsync().ConfigureAwait(false);
        }

        return run.Outcome();
    }

    private sealed class Run(
        ReadingCascade cascade,
        InvoiceDocument document,
        Func<InvoiceData, ImmutableArray<ValidationIssue>> validate,
        IReadOnlyList<LayerReading> previous,
        InvoiceData? manual,
        CancellationToken cancellationToken)
    {
        private readonly List<LayerReading> _readings = [];
        private readonly List<LayerAttempt> _attempts = [];
        private Deferral? _deferral;

        private double Threshold => cascade._settings.ConfidenceThreshold;

        public void ReadQr()
        {
            foreach (var payload in cascade._qr.Scan(document, cancellationToken))
            {
                var parsed = AtQrCode.Parse(payload);
                if (parsed.IsValid)
                {
                    _readings.Add(new LayerReading(ExtractionSource.Qr, parsed.Code.ToInvoiceData()));
                    _attempts.Add(new LayerAttempt(ExtractionSource.Qr, AttemptResult.Used));
                    return;
                }
            }
        }

        public async Task ReadPdfAsync()
        {
            if (!Pending().IsEmpty)
            {
                var docIntel = await CallAsync(ExtractionSource.DocumentIntelligence).ConfigureAwait(false);
                if (docIntel.Reading is { } reading)
                {
                    Use(reading);
                }
                else if (docIntel.Failure is ReadFailure.RateLimited or ReadFailure.Unavailable)
                {
                    Defer(ExtractionSource.DocumentIntelligence, docIntel);
                    return;
                }

                // Monthly quota used up, or the file refused: Gemini reads it instead.
            }

            if (!Pending().IsEmpty)
            {
                var gemini = await CallAsync(ExtractionSource.Gemini).ConfigureAwait(false);
                if (gemini.Reading is { } reading)
                {
                    Use(reading);
                }
                else if (gemini.Failure is ReadFailure.RateLimited or ReadFailure.QuotaExhausted or ReadFailure.Unavailable)
                {
                    Defer(ExtractionSource.Gemini, gemini);
                }
            }
        }

        public async Task ReadPhotoAsync()
        {
            if (Pending().IsEmpty)
            {
                return;
            }

            var gemini = await CallAsync(ExtractionSource.Gemini).ConfigureAwait(false);
            if (gemini.Reading is { } geminiReading)
            {
                Use(geminiReading);
                return;
            }

            foreach (var reserve in PhotoReserves)
            {
                var attempt = await CallAsync(reserve).ConfigureAwait(false);
                if (attempt.Reading is not { } reading)
                {
                    continue;
                }

                if (IsConclusive(reading))
                {
                    Use(reading);
                    return;
                }

                _attempts[^1] = _attempts[^1] with { Result = AttemptResult.NotConclusive };
            }

            // No reserve was enough: Gemini's failure stands.
            if (gemini.Failure is ReadFailure.RateLimited or ReadFailure.QuotaExhausted or ReadFailure.Unavailable)
            {
                Defer(ExtractionSource.Gemini, gemini);
            }
        }

        public CascadeOutcome Outcome() =>
            new(Merge(_readings), [.. _readings], [.. _attempts], _deferral);

        private bool IsConclusive(LayerReading reading)
        {
            List<LayerReading> candidate = [.. _readings, reading];
            var merged = Merge(candidate);
            return merged.Data.SupplierNif is not null && Pending(candidate).IsEmpty && validate(merged.Data).IsEmpty;
        }

        private ImmutableArray<InvoiceField> Pending() => Pending(_readings);

        private ImmutableArray<InvoiceField> Pending(List<LayerReading> readings)
        {
            if (readings.Count == 0 && manual is null)
            {
                return [.. Enum.GetValues<InvoiceField>()];
            }

            var merged = Merge(readings);
            var fields = new List<InvoiceField>(LayerMerge.PendingFields(merged.Data, Threshold));
            fields.AddRange(merged.Conflicts);
            foreach (var issue in validate(merged.Data))
            {
                fields.AddRange(FieldsByReason.GetValueOrDefault(issue.Reason, []));
            }

            return [.. fields.Distinct().Order()];
        }

        private MergeResult Merge(List<LayerReading> readings) =>
            ManualValues.Apply(LayerMerge.Merge([.. readings.Select(r => r.Data)], Threshold), manual);

        private void Use(LayerReading reading) => _readings.Add(reading);

        private void Defer(ExtractionSource source, Call call) =>
            _deferral = new Deferral(source, call.Failure!.Value, call.RetryAt!.Value);

        private async Task<Call> CallAsync(ExtractionSource source)
        {
            if (previous.FirstOrDefault(p => p.Source == source) is { } earlier)
            {
                return Record(new Call(earlier, AttemptResult.Reused, null, null), source, "");
            }

            if (cascade._gate.IsBlocked(source, out var until, out var blockedFor))
            {
                return Record(new Call(null, AttemptResult.Skipped, blockedFor, until), source, "waiting");
            }

            if (!cascade._readers.TryGetValue(source, out var reader))
            {
                return Record(new Call(null, AttemptResult.Failed, ReadFailure.NotConfigured, null), source, "not configured");
            }

            var known = Merge(_readings).Data;
            var outcome = await reader.ReadAsync(document, new ReadRequest(known, Pending()), cancellationToken).ConfigureAwait(false);
            if (outcome.IsRead)
            {
                return Record(new Call(new LayerReading(source, outcome.Data), AttemptResult.Used, null, null), source, "");
            }

            var retryAt = cascade._time.GetUtcNow() + (outcome.RetryAfter ?? outcome.Failure switch
            {
                ReadFailure.RateLimited => cascade._settings.RateLimitWait,
                ReadFailure.QuotaExhausted => cascade._settings.QuotaWait,
                _ => cascade._settings.UnavailableWait,
            });
            if (outcome.Failure is ReadFailure.RateLimited or ReadFailure.QuotaExhausted)
            {
                cascade._gate.Block(source, outcome.Failure.Value, retryAt);
            }

            return Record(new Call(null, AttemptResult.Failed, outcome.Failure, retryAt), source, outcome.Detail);
        }

        private Call Record(Call call, ExtractionSource source, string detail)
        {
            _attempts.Add(new LayerAttempt(source, call.Result, call.Failure, detail));
            return call;
        }
    }

    private sealed record Call(LayerReading? Reading, AttemptResult Result, ReadFailure? Failure, DateTimeOffset? RetryAt);
}
