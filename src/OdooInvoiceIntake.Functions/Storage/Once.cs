namespace OdooInvoiceIntake.Functions.Storage;

/// <summary>Runs a setup step once; a failed or cancelled run is tried again on the next call.</summary>
internal sealed class Once(Func<Task> action)
{
    private readonly Lock _lock = new();
    private Task? _task;

    public Task RunAsync()
    {
        lock (_lock)
        {
            if (_task is null || _task.IsFaulted || _task.IsCanceled)
            {
                _task = action();
            }

            return _task;
        }
    }
}
