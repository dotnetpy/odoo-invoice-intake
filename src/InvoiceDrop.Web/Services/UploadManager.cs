using System.Text.Json;
using InvoiceDrop.Core.Library;
using InvoiceDrop.Core.Processing;

namespace InvoiceDrop.Web.Services;

public enum UploadState
{
    Waiting,
    Uploading,
    Done,
    Duplicate,
    Failed,
    Cancelled,
}

/// <summary>One file in the progress panel.</summary>
public sealed class UploadItem(PickedFile file, string? folderId)
{
    public PickedFile File { get; internal set; } = file;

    public string Name => File.Name;

    public string? FolderId { get; } = folderId;

    public UploadState State { get; internal set; } = UploadState.Waiting;

    public long Loaded { get; internal set; }

    public long Total { get; internal set; } = file.Size;

    /// <summary>Why it failed, in words for the user.</summary>
    public string? Error { get; internal set; }

    /// <summary>A retry may succeed: the failure was the network or the server, not the file.</summary>
    public bool CanRetry { get; internal set; }

    /// <summary>The invoice created, or the one this file duplicates.</summary>
    public string? InvoiceId { get; internal set; }

    public double Percent => Total <= 0 ? 0 : Math.Min(100, Loaded * 100d / Total);

    public bool IsActive => State is UploadState.Waiting or UploadState.Uploading;
}

/// <summary>
/// Uploads files a few at a time, after checking size and content in the browser. The API checks
/// again; this only saves sending what it would refuse.
/// </summary>
public sealed class UploadManager
{
    public const int MaxParallel = 3;

    public const long MaxBytes = 20L * 1024 * 1024;

    private readonly LibraryScript _script;
    private readonly ApiSettings _api;
    private readonly ApiToken _token;
    private readonly List<UploadItem> _items = [];

    public UploadManager(LibraryScript script, ApiSettings api, ApiToken token)
    {
        _script = script;
        _api = api;
        _token = token;
        script.UploadProgressed += OnProgress;
        script.UploadEnded += OnEnded;
    }

    /// <summary>Something in the list changed.</summary>
    public event Action? Changed;

    /// <summary>A file reached the library: lists should refresh.</summary>
    public event Action<UploadItem>? Uploaded;

    public IReadOnlyList<UploadItem> Items => _items;

    public int ActiveCount => _items.Count(i => i.IsActive);

    public async Task AddAsync(IEnumerable<PickedFile> files, string? folderId)
    {
        foreach (var picked in files)
        {
            var item = new UploadItem(picked, folderId);
            _items.Add(item);
            await CheckAsync(item);
        }

        Changed?.Invoke();
        await PumpAsync();
    }

    public async Task CancelAsync(UploadItem item)
    {
        if (!item.IsActive)
        {
            return;
        }

        var wasUploading = item.State == UploadState.Uploading;
        item.State = UploadState.Cancelled;
        item.Error = "Cancelado.";
        item.CanRetry = true;
        if (wasUploading)
        {
            await _script.CancelAsync(item.File.Key);
        }

        Changed?.Invoke();
        await PumpAsync();
    }

    public async Task RetryAsync(UploadItem item)
    {
        if (!item.CanRetry || item.IsActive)
        {
            return;
        }

        item.State = UploadState.Waiting;
        item.Error = null;
        item.Loaded = 0;
        Changed?.Invoke();
        await PumpAsync();
    }

    public async Task CancelAllAsync()
    {
        foreach (var item in _items.Where(i => i.IsActive).ToList())
        {
            await CancelAsync(item);
        }
    }

    /// <summary>Removes finished items from the panel.</summary>
    public async Task ClearFinishedAsync()
    {
        foreach (var item in _items.Where(i => !i.IsActive).ToList())
        {
            _items.Remove(item);
            await _script.ForgetAsync(item.File.Key);
        }

        Changed?.Invoke();
    }

    /// <summary>Checks one file: size, then what its first bytes say it is. HEIC is converted when the browser can.</summary>
    internal async Task CheckAsync(UploadItem item)
    {
        if (item.File.Size == 0)
        {
            Refuse(item, Texts.Error("empty"));
            return;
        }

        var head = Head(item.File);
        if (FileTypes.Detect(head) is null && IsHeic(head, item.Name))
        {
            var converted = await _script.ConvertHeicAsync(item.File.Key);
            if (converted is null)
            {
                Refuse(item, "Fotografia HEIC que este navegador não consegue converter. Exporte-a como JPEG ou, no iPhone, escolha Definições > Câmara > Formatos > Mais compatível.");
                return;
            }

            item.File = converted;
            item.Total = converted.Size;
            head = Head(converted);
        }

        if (item.File.Size > MaxBytes)
        {
            Refuse(item, Texts.Error("too_large"));
        }
        else if (FileTypes.Detect(head) is null)
        {
            Refuse(item, Texts.Error("unsupported_type"));
        }
    }

    internal static bool IsHeic(ReadOnlySpan<byte> head, string name)
    {
        if (head.Length >= 12 && head[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = head[8..12];
            return brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("heif"u8)
                || brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8) || brand.SequenceEqual("hevc"u8);
        }

        return name.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".heif", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] Head(PickedFile file)
    {
        try
        {
            return Convert.FromBase64String(file.Head);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private static void Refuse(UploadItem item, string error)
    {
        item.State = UploadState.Failed;
        item.Error = error;
        item.CanRetry = false;
    }

    private async Task PumpAsync()
    {
        while (_items.Count(i => i.State == UploadState.Uploading) < MaxParallel
            && _items.FirstOrDefault(i => i.State == UploadState.Waiting) is { } item)
        {
            item.State = UploadState.Uploading;
            item.Loaded = 0;
            if (!await _script.UploadAsync(item.File.Key, _api.Invoices, item.FolderId, await _token.GetAsync()))
            {
                item.State = UploadState.Failed;
                item.Error = "O ficheiro já não está disponível. Escolha-o de novo.";
                item.CanRetry = false;
            }

            Changed?.Invoke();
        }
    }

    private void OnProgress(string key, long loaded, long total)
    {
        if (Find(key) is { State: UploadState.Uploading } item)
        {
            item.Loaded = loaded;
            item.Total = total;
            Changed?.Invoke();
        }
    }

    private async void OnEnded(string key, int status, string? body)
    {
        if (Find(key) is not { State: UploadState.Uploading } item)
        {
            return;
        }

        Finish(item, status, body);
        Changed?.Invoke();
        if (item.State is UploadState.Done or UploadState.Duplicate)
        {
            Uploaded?.Invoke(item);
        }

        await PumpAsync();
    }

    internal static void Finish(UploadItem item, int status, string? body)
    {
        var answer = Parse(body, ApiJsonContext.Default.UploadAnswer);
        if (status is >= 200 and < 300 && answer is not null)
        {
            item.Loaded = item.Total;
            item.InvoiceId = answer.Status == InvoiceStatus.Duplicate ? answer.DuplicateOf ?? answer.Id : answer.Id;
            item.State = answer.Status == InvoiceStatus.Duplicate ? UploadState.Duplicate : UploadState.Done;
            item.Error = null;
            return;
        }

        item.State = UploadState.Failed;
        item.CanRetry = status is 0 or 408 or 429 or >= 500;
        item.Error = Texts.Error(status == 0 ? "offline" : Parse(body, ApiJsonContext.Default.ApiError)?.Error ?? "error");
    }

    private static T? Parse<T>(string? body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        if (string.IsNullOrEmpty(body))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize(body, type);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private UploadItem? Find(string key) => _items.FirstOrDefault(i => i.File.Key == key);
}
