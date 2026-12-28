using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Library;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>What the menu and the pages share: the counts, the folders and where the user is.</summary>
public sealed class LibraryState(LibraryApi api)
{
    public LibraryCounts? Counts { get; private set; }

    /// <summary>The signed-in user and their roles, as the API sees them.</summary>
    public CallerInfo? Caller { get; private set; }

    /// <summary>Signed in, but without a role in the app.</summary>
    public bool AccessDenied { get; private set; }

    public ImmutableArray<FolderInfo> Folders { get; private set; } = [];

    /// <summary>The folder open in the library; null at the top or in another view. Files dropped elsewhere go here.</summary>
    public string? CurrentFolderId { get; set; }

    /// <summary>The last connection problem, shown until a call works again.</summary>
    public string? Problem { get; private set; }

    public event Action? Changed;

    public FolderInfo? Folder(string? id) => id is null ? null : Folders.FirstOrDefault(f => f.Id == id);

    /// <summary>The folders from the top down to <paramref name="id"/>.</summary>
    public IReadOnlyList<FolderInfo> PathTo(string? id)
    {
        var path = new List<FolderInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var folder = Folder(id); folder is not null && seen.Add(folder.Id); folder = Folder(folder.ParentId))
        {
            path.Insert(0, folder);
        }

        return path;
    }

    public async Task RefreshCallerAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Caller = await api.MeAsync(cancellationToken);
            AccessDenied = false;
        }
        catch (ApiException error) when (error.Code == "forbidden")
        {
            AccessDenied = true;
        }
        catch (ApiException error)
        {
            Problem = Texts.Error(error.Code);
        }
        finally
        {
            Changed?.Invoke();
        }
    }

    public async Task RefreshCountsAsync(CancellationToken cancellationToken = default)
    {
        await RunAsync(async () => Counts = await api.CountsAsync(cancellationToken));
    }

    public async Task RefreshFoldersAsync(CancellationToken cancellationToken = default)
    {
        await RunAsync(async () => Folders = await api.FoldersAsync(cancellationToken));
    }

    /// <summary>Runs a call, keeping its connection problem for the banner.</summary>
    public async Task<bool> RunAsync(Func<Task> call)
    {
        try
        {
            await call();
            Problem = null;
            return true;
        }
        catch (ApiException error) when (error.Code is "offline" or "unauthorized")
        {
            Problem = Texts.Error(error.Code);
            return false;
        }
        finally
        {
            Changed?.Invoke();
        }
    }
}
