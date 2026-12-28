using Microsoft.JSInterop;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>A file the browser holds until it is uploaded; <see cref="Head"/> is its first bytes, base64.</summary>
public sealed record PickedFile(string Key, string Name, long Size, string? Type, string Head);

/// <summary>The JavaScript module and its callbacks into .NET.</summary>
public sealed class LibraryScript(IJSRuntime js) : IAsyncDisposable
{
    private IJSObjectReference? _module;
    private DotNetObjectReference<LibraryScript>? _self;

    public event Action<bool>? DragChanged;

    /// <summary>Files dropped or chosen; the target is a folder id, "root", or null for where the user is.</summary>
    public event Action<IReadOnlyList<PickedFile>, string?>? FilesArrived;

    public event Action<string, long, long>? UploadProgressed;

    public event Action<string, int, string?>? UploadEnded;

    public async ValueTask StartAsync()
    {
        if (_module is not null)
        {
            return;
        }

        _module = await js.InvokeAsync<IJSObjectReference>("import", "./js/library.js");
        _self = DotNetObjectReference.Create(this);
        await _module.InvokeVoidAsync("start", _self);
    }

    public ValueTask WatchInputAsync(object input) => CallAsync("watchInput", input);

    public ValueTask PickAsync(object input) => CallAsync("pick", input);

    public async ValueTask<PickedFile?> ConvertHeicAsync(string key) =>
        _module is null ? null : await _module.InvokeAsync<PickedFile?>("convertHeic", key);

    public async ValueTask<bool> UploadAsync(string key, Uri url, string? folderId, string? token) =>
        _module is not null && await _module.InvokeAsync<bool>("upload", key, url.ToString(), folderId, token);

    /// <summary>A page-local address for bytes already read (the original, fetched with the token).</summary>
    public async ValueTask<string?> ObjectUrlAsync(byte[] content, string mediaType)
    {
        await StartAsync();
        return _module is null ? null : await _module.InvokeAsync<string>("objectUrl", content, mediaType);
    }

    public ValueTask ReleaseUrlAsync(string url) => CallAsync("releaseUrl", url);

    public ValueTask OpenBytesAsync(byte[] content, string mediaType) => CallAsync("openBytes", content, mediaType);

    public ValueTask CancelAsync(string key) => CallAsync("cancel", key);

    public ValueTask ForgetAsync(string key) => CallAsync("forget", key);

    public ValueTask FocusItemAsync(string id) => CallAsync("focus", id);

    public ValueTask FocusAsync(string selector) => CallAsync("focusSelector", selector);

    public ValueTask OpenAsync(Uri url) => CallAsync("openUrl", url.ToString());

    public ValueTask DownloadAsync(Uri url) => CallAsync("download", url.ToString());

    public ValueTask SaveAsync(string name, string mediaType, byte[] content) => CallAsync("saveBytes", name, mediaType, content);

    [JSInvokable("DragChanged")]
    public void OnDragChanged(bool active) => DragChanged?.Invoke(active);

    [JSInvokable("FilesArrived")]
    public void OnFilesArrived(PickedFile[] files, string? target) => FilesArrived?.Invoke(files, target);

    [JSInvokable("UploadProgress")]
    public void OnUploadProgress(string key, long loaded, long total) => UploadProgressed?.Invoke(key, loaded, total);

    [JSInvokable("UploadFinished")]
    public void OnUploadFinished(string key, int status, string? body) => UploadEnded?.Invoke(key, status, body);

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            try
            {
                await _module.InvokeVoidAsync("stop");
                await _module.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // The page is gone; nothing to stop.
            }
        }

        _self?.Dispose();
    }

    private async ValueTask CallAsync(string name, params object?[] args)
    {
        if (_module is not null)
        {
            await _module.InvokeVoidAsync(name, args);
        }
    }
}
