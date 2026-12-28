using System.Collections.Concurrent;
using OdooInvoiceIntake.Core.Extraction;

namespace OdooInvoiceIntake.Core.Reading;

/// <summary>
/// Remembers services that asked to wait, so they are not called again before then. A service
/// out of quota is skipped at once and the next invoice goes straight to the reserves.
/// </summary>
public sealed class ServiceGate(TimeProvider time)
{
    private readonly ConcurrentDictionary<ExtractionSource, (DateTimeOffset Until, ReadFailure Failure)> _blocked = new();

    public void Block(ExtractionSource source, ReadFailure failure, DateTimeOffset until) =>
        _blocked.AddOrUpdate(source, (until, failure), (_, current) => current.Until >= until ? current : (until, failure));

    /// <summary>Whether the service is waiting, and until when.</summary>
    public bool IsBlocked(ExtractionSource source, out DateTimeOffset until, out ReadFailure failure)
    {
        (until, failure) = (default, default);
        if (!_blocked.TryGetValue(source, out var entry))
        {
            return false;
        }

        if (entry.Until > time.GetUtcNow())
        {
            (until, failure) = entry;
            return true;
        }

        _blocked.TryRemove(KeyValuePair.Create(source, entry));
        return false;
    }
}
